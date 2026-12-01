using System.Runtime.CompilerServices;
using System.Threading.Channels;

using Microsoft.Extensions.AI;
using Microsoft.ML.OnnxRuntimeGenAI;

namespace AiNET.Providers;


/// <summary>
/// <see cref="IChatClient"/> over an in-process ONNX Runtime GenAI model.
/// </summary>
/// <remarks>
/// <para>
/// The model and tokenizer are loaded lazily on the first request (seconds, GBs
///  of RAM) and released on <see cref="Dispose"/>. Hosts can check
///  <see cref="IsModelLoaded"/> (via <c>GetService&lt;OnnxGenAiChatClient&gt;()</c>)
///  to tell the user the first answer will be slow. The model is loaded for the
///  execution provider its <c>genai_config.json</c> declares, on the device chosen
///  by the provider (see <see cref="OnnxExecutionProviders.LoadModel"/>).
/// </para>
/// <para>
/// Generation is serialized (one generator per model at a time) and runs on a
///  dedicated thread; decoded tokens are streamed back through a channel.
///  Cancellation is honored between tokens. Tool calling is not supported:
///  <see cref="ChatOptions.Tools"/> is ignored.
/// </para>
/// </remarks>
public sealed class OnnxGenAiChatClient : IChatClient
{
    /// <summary>Default total token cap (prompt + output); bounds the KV-cache memory.</summary>
    public const int DefaultMaxLength = 8192;

    /// <summary>Default output budget when <see cref="ChatOptions.MaxOutputTokens"/> is unset.</summary>
    public const int DefaultMaxOutputTokens = 1024;

    private const string ProviderName = "onnxruntime-genai";

    private readonly OnnxGenAiModelInfo _info;
    private readonly OnnxGenAiChatTemplate _template;
    private readonly int _maxLength;
    private readonly int _maxOutputTokens;
    private readonly string? _device;
    private readonly string? _cacheDir;

    // Guards model load/use/disposal: one generation at a time.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private Model? _model;
    private Tokenizer? _tokenizer;
    private int[] _eosTokenIds = [];
    private OnnxGenAiChatTemplate? _resolvedTemplate;
    private volatile bool _disposed;

    internal OnnxGenAiChatClient(OnnxGenAiModelInfo info, string modelId,
                                 OnnxGenAiChatTemplate template, int maxLength, int maxOutputTokens,
                                 string? device = null, string? cacheDir = null)
    {
        _info            = info;
        _template        = template;
        _maxLength       = maxLength;
        _maxOutputTokens = maxOutputTokens;
        _device          = device;
        _cacheDir        = cacheDir;
        Metadata = new ChatClientMetadata(ProviderName, new Uri(info.Folder), modelId);
    }

    /// <summary>Provider name, model folder and model id.</summary>
    public ChatClientMetadata Metadata { get; }

    /// <summary>
    /// <see langword="true"/> once the model has been loaded, i.e. requests no
    ///  longer pay the initial load time.
    /// </summary>
    public bool IsModelLoaded => Volatile.Read(ref _model) is not null;

    // Configured settings, exposed for unit tests.
    internal OnnxGenAiChatTemplate Template => _template;
    internal int MaxLength => _maxLength;
    internal int MaxOutputTokens => _maxOutputTokens;
    internal string? Device => _device;
    internal string? CacheDir => _cacheDir;
    internal string? ExecutionProvider => _info.ExecutionProvider;

    // ───────────────────────────────────────────────────────────────────────
    //  IChatClient
    // ───────────────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        await GetStreamingResponseAsync(messages, options, cancellationToken)
            .ToChatResponseAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var snapshot = messages.ToList();
        var responseId = Guid.NewGuid().ToString("N");
        var createdAt = DateTimeOffset.UtcNow;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var ct = linked.Token;

        await _gate.WaitAsync(ct).ConfigureAwait(false);

        // The producer owns the gate from here on and releases it when done.
        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var producer = Task.Factory.StartNew(
            () => GenerateGated(snapshot, options, channel.Writer, ct),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            await foreach (var piece in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, piece)
                {
                    ResponseId = responseId,
                    MessageId  = responseId,
                    ModelId    = Metadata.DefaultModelId,
                    CreatedAt  = createdAt,
                };
            }

            var result = await producer.ConfigureAwait(false);
            yield return new ChatResponseUpdate
            {
                Role         = ChatRole.Assistant,
                ResponseId   = responseId,
                MessageId    = responseId,
                ModelId      = Metadata.DefaultModelId,
                CreatedAt    = createdAt,
                FinishReason = result.FinishReason,
                Contents     = [new UsageContent(new UsageDetails
                {
                    InputTokenCount  = result.InputTokens,
                    OutputTokenCount = result.OutputTokens,
                    TotalTokenCount  = result.InputTokens + result.OutputTokens,
                })],
            };
        }
        finally
        {
            // Stops the producer when the consumer stops early or fails, and
            //  observes its outcome so no exception goes unobserved.
            linked.Cancel();
            try { await producer.ConfigureAwait(false); }
            catch { /* already surfaced through the channel or cancellation */ }
        }
    }

    /// <inheritdoc/>
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is not null ? null
            : serviceType == typeof(ChatClientMetadata) ? Metadata
            : serviceType.IsInstanceOfType(this) ? this
            : null;
    }

    /// <summary>
    /// Cancels any running generation and releases the model. When a request
    ///  is still in flight (e.g. a model load, which cannot be interrupted),
    ///  the release completes in the background once it finishes.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _disposeCts.Cancel();

        if (_gate.Wait(0))
            ReleaseModel();
        else
            _ = Task.Run(async () =>
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                ReleaseModel();
            });
    }

    // ───────────────────────────────────────────────────────────────────────
    //  Generation
    // ───────────────────────────────────────────────────────────────────────

    private readonly record struct GenerationResult(ChatFinishReason FinishReason, int InputTokens, int OutputTokens);

    /// <summary>Runs one generation; the caller has acquired the gate, which is released here.</summary>
    private GenerationResult GenerateGated(
        IReadOnlyList<ChatMessage> messages, ChatOptions? options, ChannelWriter<string> writer, CancellationToken ct)
    {
        try
        {
            var result = Generate(messages, options, writer, ct);
            writer.TryComplete();
            return result;
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
            throw;
        }
        finally
        {
            // After Dispose, the background release in Dispose acquires the gate next.
            _gate.Release();
        }
    }

    private GenerationResult Generate(
        IReadOnlyList<ChatMessage> messages, ChatOptions? options, ChannelWriter<string> writer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        var (model, tokenizer) = EnsureLoaded();
        ct.ThrowIfCancellationRequested();

        using var sequences = tokenizer.Encode(FormatPrompt(tokenizer, messages));
        var promptTokens = sequences[0].Length;
        var maxLength = OnnxGenAiPromptFormatter.ComputeMaxLength(
            promptTokens, options?.MaxOutputTokens ?? _maxOutputTokens, _maxLength, _info.ContextLength);

        using var generatorParams = new GeneratorParams(model);
        foreach (var (name, value) in OnnxGenAiPromptFormatter.BuildSearchOptions(options, maxLength))
        {
            switch (value)
            {
                case bool flag:     generatorParams.SetSearchOption(name, flag);   break;
                case double number: generatorParams.SetSearchOption(name, number); break;
            }
        }

        using var generator = new Generator(model, generatorParams);
        generator.AppendTokenSequences(sequences);
        using var stream = tokenizer.CreateStream();

        var outputTokens = 0;
        var hitEos = false;
        var atStart = true;     // SentencePiece decoders emit a leading space on the first word
        while (!generator.IsDone())
        {
            ct.ThrowIfCancellationRequested();
            generator.GenerateNextToken();

            var token = generator.GetNextTokens()[0];
            outputTokens++;
            if (Array.IndexOf(_eosTokenIds, token) >= 0)
            {
                hitEos = true;
                continue;
            }

            var piece = stream.Decode(token);
            if (atStart)
            {
                piece = piece.TrimStart();
                atStart = piece.Length == 0;
            }
            if (piece.Length > 0)
                writer.TryWrite(piece);
        }

        var finish = hitEos || promptTokens + outputTokens < maxLength
            ? ChatFinishReason.Stop
            : ChatFinishReason.Length;
        return new GenerationResult(finish, promptTokens, outputTokens);
    }

    /// <summary>Loads model and tokenizer on first use; called under the gate.</summary>
    private (Model Model, Tokenizer Tokenizer) EnsureLoaded()
    {
        if (_model is not null && _tokenizer is not null)
            return (_model, _tokenizer);

        var model = OnnxExecutionProviders.LoadModel(_info, _device, _cacheDir);
        try
        {
            var tokenizer = new Tokenizer(model);
            _eosTokenIds = tokenizer.GetEosTokenIds().ToArray();
            _tokenizer = tokenizer;
            Volatile.Write(ref _model, model);
            return (model, tokenizer);
        }
        catch
        {
            model.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Renders the prompt per the configured template. <c>Auto</c> tries the
    ///  model's template once and remembers a built-in fallback if it fails.
    /// </summary>
    private string FormatPrompt(Tokenizer tokenizer, IReadOnlyList<ChatMessage> messages)
    {
        var template = _resolvedTemplate ?? _template;
        if (template is OnnxGenAiChatTemplate.Phi3 or OnnxGenAiChatTemplate.ChatMl)
            return OnnxGenAiPromptFormatter.FormatBuiltIn(template, messages);

        try
        {
            var prompt = tokenizer.ApplyChatTemplate(
                template_str: null, OnnxGenAiPromptFormatter.ToTemplateJson(messages),
                tools: null, add_generation_prompt: true);
            if (!string.IsNullOrEmpty(prompt))
                return prompt;
            if (template == OnnxGenAiChatTemplate.Model)
                throw new InvalidOperationException("The model's chat template produced an empty prompt.");
        }
        catch (OnnxRuntimeGenAIException) when (template == OnnxGenAiChatTemplate.Auto)
        {
            // No usable template in tokenizer_config.json; fall back below.
        }

        _resolvedTemplate = OnnxGenAiPromptFormatter.BuiltInForModelType(_info.ModelType);
        return OnnxGenAiPromptFormatter.FormatBuiltIn(_resolvedTemplate.Value, messages);
    }

    private void ReleaseModel()
    {
        _tokenizer?.Dispose();
        _tokenizer = null;
        Interlocked.Exchange(ref _model, null)?.Dispose();
    }
}
