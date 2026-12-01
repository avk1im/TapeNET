using System.Text.RegularExpressions;

using AiNET.Providers;
using Microsoft.Extensions.AI;
using Xunit;

namespace AiNET.Tests;


/// <summary>
/// Shares one loaded GenAI chat client across <see cref="OnnxGenAiIntegrationTests"/>:
///  loading a multi-GB model per test would dominate the run time.
/// </summary>
public sealed class OnnxGenAiModelFixture : IDisposable
{
    /// <summary>Environment variable pointing to a GenAI model folder.</summary>
    public const string EnvModelPath = "ONNX_GENAI_MODEL_PATH";

    /// <summary>
    /// Folder searched when <see cref="EnvModelPath"/> is not set (the provider's
    ///  default models root), so the tests also run from Test Explorer without extra setup.
    /// </summary>
    public static readonly string DefaultModelsRoot = OnnxGenAiProvider.DefaultModelsRoot.LocalPath;

    /// <summary>Name prefix of the model folders picked from <see cref="DefaultModelsRoot"/>.</summary>
    public const string DefaultModelPrefix = "phi-";

    public OnnxGenAiModelFixture()
    {
        var path = ResolveModelPath(EnvModelPath, executionProvider: null);
        if (path is null)
            return;

        ModelUri = new Uri(path);
        Client = Provider.CreateChatClient(Config(ModelUri)) as OnnxGenAiChatClient;
    }

    public OnnxGenAiProvider Provider { get; } = new();
    public Uri? ModelUri { get; }

    /// <summary>The shared client, or <c>null</c> when no valid model folder is configured.</summary>
    public OnnxGenAiChatClient? Client { get; }

    public static AiProviderConfig Config(Uri endpoint, IReadOnlyDictionary<string, string>? options = null) =>
        new(new OnnxGenAiProvider().Descriptor, endpoint, ApiKey: null,
            ChatModelId: null, EmbeddingModelId: null, Options: options);

    public void Dispose() => Client?.Dispose();

    // ── Default model lookup ───────────────────────────────────────────────────────

    /// <summary>
    /// The model folder named by the environment variable <paramref name="envModelPath"/>, else
    ///  the latest-version <see cref="DefaultModelPrefix"/> model under <see cref="DefaultModelsRoot"/>
    ///  built for <paramref name="executionProvider"/>; <c>null</c> when there is none.
    /// </summary>
    internal static string? ResolveModelPath(string envModelPath, string? executionProvider)
    {
        var path = Environment.GetEnvironmentVariable(envModelPath);
        return string.IsNullOrWhiteSpace(path)
            ? FindLatestModel(DefaultModelsRoot, DefaultModelPrefix, executionProvider)
            : Path.GetFullPath(path.Trim().Trim('"'));
    }

    /// <summary>
    /// The valid GenAI model folder under <paramref name="root"/> named
    ///  <c>&lt;prefix&gt;&lt;version&gt;…</c> with the highest version (e.g. <c>phi-4-mini</c>
    ///  over <c>phi-3.5-mini-instruct-cpu-int4</c>); ties are broken by name. Only models
    ///  built for <paramref name="executionProvider"/> count (<c>null</c>: CPU models).
    ///  <c>null</c> when there is none.
    /// </summary>
    internal static string? FindLatestModel(string root, string prefix, string? executionProvider = null)
    {
        if (!Directory.Exists(root))
            return null;

        return Directory.EnumerateDirectories(root, prefix + "*")
            .Select(dir => (Dir: dir, Version: ParseVersion(Path.GetFileName(dir), prefix)))
            .Where(c => c.Version is not null &&
                        OnnxGenAiModelInfo.TryRead(c.Dir, out var info, out _) &&
                        string.Equals(info.ExecutionProvider, executionProvider, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.Version)
            .ThenBy(c => c.Dir, StringComparer.OrdinalIgnoreCase)
            .Select(c => c.Dir)
            .FirstOrDefault();
    }

    /// <summary>
    /// The version following <paramref name="prefix"/> in a folder name: <c>phi-3.5-mini</c> → 3.5,
    ///  <c>phi-4-mini</c> → 4.0; <c>null</c> when the name has no version there.
    /// </summary>
    internal static Version? ParseVersion(string name, string prefix)
    {
        var match = Regex.Match(name, $@"^{Regex.Escape(prefix)}(\d+(?:\.\d+){{0,3}})", RegexOptions.IgnoreCase);
        if (!match.Success)
            return null;

        var text = match.Groups[1].Value;
        return Version.TryParse(text.Contains('.') ? text : text + ".0", out var version) ? version : null;
    }
}


/// <summary>
/// Integration tests for <see cref="OnnxGenAiChatClient"/> against a real
///  ONNX Runtime GenAI model folder (one holding <c>genai_config.json</c>):
///  <c>ONNX_GENAI_MODEL_PATH</c> when set, e.g.
/// <code>
/// $env:ONNX_GENAI_MODEL_PATH = "$env:USERPROFILE\ONNX\Models\phi-3.5-mini-instruct-cpu-int4"
/// </code>
///  otherwise the latest-version <c>phi-&lt;version&gt;…</c> CPU model folder under
///  <c>%USERPROFILE%\ONNX\Models</c>. Skipped when neither yields a model.
/// Reference model: <c>microsoft/Phi-3.5-mini-instruct-onnx</c>,
///  <c>cpu_and_mobile/cpu-int4-awq-block-128-acc-level-4</c> (≈2.7 GB).
/// </summary>
public sealed class OnnxGenAiIntegrationTests(OnnxGenAiModelFixture fixture) : IClassFixture<OnnxGenAiModelFixture>
{
    private const string PongPrompt = "Reply with exactly the word: pong";

    // Greedy and short: deterministic and fast on CPU.
    private static readonly ChatOptions Greedy = new() { Temperature = 0, MaxOutputTokens = 16 };

    private OnnxGenAiChatClient RequireClient()
    {
        Skip.If(fixture.Client is null,
            $"Set {OnnxGenAiModelFixture.EnvModelPath} to an ONNX Runtime GenAI model folder, or place a " +
            $"'{OnnxGenAiModelFixture.DefaultModelPrefix}<version>…' model folder under " +
            $"{OnnxGenAiModelFixture.DefaultModelsRoot}, to run this test.");
        return fixture.Client!;   // non-null: Skip.If threw otherwise
    }

    [SkippableFact]
    public async Task ProbeAsync_RealModelFolder_IsHealthy()
    {
        RequireClient();

        var probe = await fixture.Provider.ProbeAsync(fixture.ModelUri!, apiKey: null, CancellationToken.None);

        Assert.True(probe.IsHealthy, probe.ErrorMessage);
        Assert.Single(probe.DiscoveredChatModels);
    }

    [SkippableFact]
    public async Task ProbeAsync_ParentAsModelsRoot_ListsModel_AndClientSelectsIt()
    {
        RequireClient();
        var modelName = Path.GetFileName(fixture.ModelUri!.LocalPath.TrimEnd(Path.DirectorySeparatorChar));
        var root      = new Uri(Path.GetDirectoryName(fixture.ModelUri.LocalPath.TrimEnd(Path.DirectorySeparatorChar))!);

        var probe = await fixture.Provider.ProbeAsync(root, apiKey: null, CancellationToken.None);

        Assert.True(probe.IsHealthy, probe.ErrorMessage);
        Assert.Contains(modelName, probe.DiscoveredChatModels);

        using var client = fixture.Provider.CreateChatClient(
            OnnxGenAiModelFixture.Config(root) with { ChatModelId = modelName });
        var genAi = Assert.IsType<OnnxGenAiChatClient>(client);
        Assert.Equal(modelName, genAi.Metadata.DefaultModelId);
        Assert.False(genAi.IsModelLoaded);   // lazy: selecting a model does not load it
    }

    [SkippableFact]
    public async Task GetResponseAsync_Pong_RepliesPong()
    {
        var client = RequireClient();

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, PongPrompt)], Greedy);

        Assert.Contains("pong", response.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<|", response.Text);   // special tokens are not leaked
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.True(client.IsModelLoaded);
        Assert.NotNull(response.Usage);
        Assert.True(response.Usage.InputTokenCount > 0);
        Assert.True(response.Usage.OutputTokenCount > 0);
    }

    [SkippableFact]
    public async Task GetResponseAsync_WithSystemPrompt_FollowsIt()
    {
        var client = RequireClient();

        var response = await client.GetResponseAsync(
        [
            new ChatMessage(ChatRole.System, "Your name is Zorblax. Always introduce yourself by name."),
            new ChatMessage(ChatRole.User, "Hello! What is your name?"),
        ], Greedy);

        Assert.Contains("Zorblax", response.Text, StringComparison.OrdinalIgnoreCase);
        Assert.False(char.IsWhiteSpace(response.Text[0]), "Response should not start with whitespace");
    }

    [SkippableFact]
    public async Task GetStreamingResponseAsync_YieldsUpdates()
    {
        var client = RequireClient();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, PongPrompt)], Greedy))
            updates.Add(update);

        Assert.True(updates.Count(u => u.Text.Length > 0) >= 1);
        Assert.Contains("pong", string.Concat(updates.Select(u => u.Text)), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ChatFinishReason.Stop, updates[^1].FinishReason);
    }

    [SkippableFact]
    public async Task MaxOutputTokens_LimitsOutput_AndReportsLength()
    {
        var client = RequireClient();

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Count from 1 to 100, separated by commas.")],
            new ChatOptions { Temperature = 0, MaxOutputTokens = 5 });

        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
        Assert.Equal(5, response.Usage?.OutputTokenCount);
    }

    [SkippableFact]
    public async Task Cancellation_StopsGeneration_AndClientStaysUsable()
    {
        var client = RequireClient();

        using var cts = new CancellationTokenSource();
        var received = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Write a long story about a tape drive.")],
                new ChatOptions { Temperature = 0, MaxOutputTokens = 500 }, cts.Token))
            {
                if (update.Text.Length > 0 && ++received == 3)
                    cts.Cancel();
            }
        });
        Assert.Equal(3, received);

        // The generation gate was released: the next request runs normally.
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, PongPrompt)], Greedy);
        Assert.Contains("pong", response.Text, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task BuiltInPhi3Template_RepliesPong()
    {
        RequireClient();
        var options = new Dictionary<string, string> { [OnnxGenAiProvider.OptionChatTemplate] = "phi3" };
        using var client = (OnnxGenAiChatClient)fixture.Provider.CreateChatClient(
            OnnxGenAiModelFixture.Config(fixture.ModelUri!, options))!;

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, PongPrompt)], Greedy);

        Assert.Contains("pong", response.Text, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task Dispose_DuringGeneration_CancelsAndReleasesModel()
    {
        RequireClient();
        var client = (OnnxGenAiChatClient)fixture.Provider.CreateChatClient(
            OnnxGenAiModelFixture.Config(fixture.ModelUri!))!;

        var disposed = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Write a long story about a tape drive.")],
                new ChatOptions { Temperature = 0, MaxOutputTokens = 500 }))
            {
                if (update.Text.Length > 0 && !disposed)
                {
                    client.Dispose();
                    disposed = true;
                }
            }
        });

        // The model is released in the background once the generator stops.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (client.IsModelLoaded && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        Assert.False(client.IsModelLoaded);

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, PongPrompt)]));
    }
}
