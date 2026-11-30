using Microsoft.Extensions.AI;

namespace AiNET.Providers;


/// <summary>
/// Provider adapter for in-process <b>ONNX Runtime GenAI</b> chat models
///  (e.g. <c>microsoft/Phi-3.5-mini-instruct-onnx</c>). No server and no network:
///  the model runs inside the host process on the CPU.
/// </summary>
/// <remarks>
/// <para>
/// <b>Capability:</b> chat only (<see cref="AiCapabilities.Chat"/>); no tool calling.
///  Embeddings are offered by the separate <see cref="OnnxProvider"/>.
/// </para>
/// <para>
/// <b>Configuration convention:</b><br/>
/// <see cref="AiProviderConfig.Endpoint"/> must be a <c>file://</c> URI to either
///  a model <b>folder</b> holding <c>genai_config.json</c>, <c>tokenizer.json</c>
///  and the <c>*.onnx</c> (+ <c>*.onnx.data</c>) files, or a <b>models root</b>
///  whose immediate subfolders are such model folders. Model folder names are
///  reported as the chat model ids; <see cref="AiProviderConfig.ChatModelId"/>
///  selects one of a models root (default: the first by name).
///  The default endpoint is <see cref="DefaultModelsRoot"/>.
/// </para>
/// <para>
/// <b>Options</b> (all optional): <see cref="OptionChatTemplate"/>,
///  <see cref="OptionMaxLength"/>, <see cref="OptionMaxOutputTokens"/>.
/// </para>
/// </remarks>
/// <param name="validateLoad">
/// When <see langword="true"/>, <see cref="ProbeAsync"/> fully loads the model
///  and tokenizer to diagnose broken folders. Slow (seconds, GBs of RAM), so off by default.
/// </param>
public sealed class OnnxGenAiProvider(bool validateLoad = false) : IAiProvider
{
    // ── Well-known option keys ────────────────────────────────────────────────

    /// <summary>
    /// Key in <see cref="AiProviderConfig.Options"/> selecting the prompt format:
    ///  <c>auto</c> (default: the model's own template, else a built-in one by model type),
    ///  <c>model</c>, <c>phi3</c> or <c>chatml</c>.
    /// </summary>
    public const string OptionChatTemplate = "ChatTemplate";

    /// <summary>
    /// Key in <see cref="AiProviderConfig.Options"/> capping the total token
    ///  budget (prompt + output). GenAI reserves its KV cache for this length,
    ///  so it bounds memory. Default <see cref="OnnxGenAiChatClient.DefaultMaxLength"/>.
    /// </summary>
    public const string OptionMaxLength = "MaxLength";

    /// <summary>
    /// Key in <see cref="AiProviderConfig.Options"/> for the output token budget
    ///  used when <see cref="ChatOptions.MaxOutputTokens"/> is not set.
    ///  Default <see cref="OnnxGenAiChatClient.DefaultMaxOutputTokens"/>.
    /// </summary>
    public const string OptionMaxOutputTokens = "MaxOutputTokens";

    // ── Descriptor ────────────────────────────────────────────────────────────

    /// <summary>
    /// The conventional local models root, <c>%USERPROFILE%\ONNX\Models</c>,
    ///  used as the default endpoint. Need not exist: the probe then just fails.
    /// </summary>
    public static Uri DefaultModelsRoot { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ONNX", "Models"));

    private static readonly AiProviderDescriptor _descriptor = new(
        Kind:            AiProviderKind.OnnxGenAi,
        Location:        AiProviderLocation.Local,
        DisplayName:     "ONNX GenAI (in-process)",
        DefaultEndpoint: DefaultModelsRoot,
        RequiresApiKey:  false,
        Capabilities:    AiCapabilities.Chat,
        EndpointKind:    AiEndpointKind.Folder,
        EndpointHint:    $"Model folder (containing {OnnxGenAiModelInfo.ConfigFileName}), " +
                         "or a folder of model folders");

    /// <inheritdoc/>
    public AiProviderDescriptor Descriptor => _descriptor;

    /// <summary>Whether <see cref="ProbeAsync"/> performs a full model load.</summary>
    public bool ValidateLoad { get; } = validateLoad;

    // ── Probe ─────────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    /// <remarks>
    /// Checks the folder layout only (<c>genai_config.json</c> plus at least one
    ///  <c>*.onnx</c>, in the folder itself or in its immediate subfolders); the
    ///  multi-GB models are <b>not</b> loaded unless <see cref="ValidateLoad"/> is set.
    /// </remarks>
    public async Task<AiProviderProbeResult> ProbeAsync(Uri endpoint, string? apiKey, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (!endpoint.IsFile)
                return Unhealthy(endpoint, sw,
                    $"Endpoint must be a file:// URI pointing to the model folder; got '{endpoint}'.");

            if (!OnnxGenAiModelInfo.TryFindModels(
                    OnnxProvider.FileUriToPath(endpoint), out var models, out _, out var error))
                return Unhealthy(endpoint, sw, error);

            if (ValidateLoad)
            {
                await Task.Run(() =>
                {
                    foreach (var info in models)
                    {
                        ct.ThrowIfCancellationRequested();
                        using var model     = new Microsoft.ML.OnnxRuntimeGenAI.Model(info.Folder);
                        using var tokenizer = new Microsoft.ML.OnnxRuntimeGenAI.Tokenizer(model);
                    }
                }, ct).ConfigureAwait(false);
            }

            sw.Stop();
            return new AiProviderProbeResult(
                _descriptor, endpoint,
                IsHealthy:                 true,
                DiscoveredChatModels:      [.. models.Select(m => m.Name)],
                DiscoveredEmbeddingModels: [],
                Latency:      sw.Elapsed,
                ErrorMessage: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Unhealthy(endpoint, sw, ex.Message);
        }
    }

    // ── Client factories ──────────────────────────────────────────────────────

    /// <inheritdoc/>
    /// <remarks>
    /// Cheap: validates the folder layout and returns a client that loads the
    ///  model lazily on its first request. For a models root, the subfolder named
    ///  by <see cref="AiProviderConfig.ChatModelId"/> is used (else the first by name);
    ///  a single model folder is used as is. The client reports the folder name
    ///  as its model id. Returns <c>null</c> for a non-file endpoint or when no
    ///  model is found.
    /// </remarks>
    public IChatClient? CreateChatClient(AiProviderConfig config)
    {
        if (!config.Endpoint.IsFile ||
            !OnnxGenAiModelInfo.TryFindModels(
                OnnxProvider.FileUriToPath(config.Endpoint), out var models, out _, out _))
            return null;

        var info     = OnnxGenAiModelInfo.Select(models, config.ChatModelId);
        var options  = config.Options;
        var template = OnnxGenAiPromptFormatter.ParseTemplate(GetOption(options, OptionChatTemplate));

        return new OnnxGenAiChatClient(
            info,
            modelId:         info.Name,
            template:        template,
            maxLength:       GetPositiveInt(options, OptionMaxLength) ?? OnnxGenAiChatClient.DefaultMaxLength,
            maxOutputTokens: GetPositiveInt(options, OptionMaxOutputTokens) ?? OnnxGenAiChatClient.DefaultMaxOutputTokens);
    }

    /// <inheritdoc/>
    /// <remarks>GenAI chat models do not provide embeddings — always <c>null</c>.</remarks>
    public IEmbeddingGenerator<string, Embedding<float>>? CreateEmbeddingGenerator(AiProviderConfig config) => null;

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string? GetOption(IReadOnlyDictionary<string, string>? options, string key) =>
        options?.TryGetValue(key, out var value) == true ? value : null;

    private static int? GetPositiveInt(IReadOnlyDictionary<string, string>? options, string key) =>
        int.TryParse(GetOption(options, key), out var n) && n > 0 ? n : null;

    private static AiProviderProbeResult Unhealthy(
        Uri endpoint, System.Diagnostics.Stopwatch sw, string message)
    {
        sw.Stop();
        return new AiProviderProbeResult(
            _descriptor, endpoint,
            IsHealthy:                 false,
            DiscoveredChatModels:      [],
            DiscoveredEmbeddingModels: [],
            Latency:      sw.Elapsed,
            ErrorMessage: message);
    }
}
