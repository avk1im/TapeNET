using AiNET.Providers;
using Microsoft.Extensions.AI;
using Xunit;

namespace AiNET.Tests;


/// <summary>
/// Shares one OpenVINO GenAI model, its device variants and a client on the preferred
///  device across <see cref="OnnxGenAiOpenVinoTests"/>.
/// </summary>
public sealed class OnnxGenAiOpenVinoFixture : IDisposable
{
    /// <summary>Environment variable pointing to a GenAI model folder built for OpenVINO.</summary>
    public const string EnvModelPath = "ONNX_GENAI_OV_MODEL_PATH";

    public OnnxGenAiOpenVinoFixture()
    {
        var path = OnnxGenAiModelFixture.ResolveModelPath(EnvModelPath, OnnxExecutionProviders.OpenVino);
        if (path is null)
        {
            SkipReason = $"Set {EnvModelPath} to an ONNX Runtime GenAI model folder built for OpenVINO, or place a " +
                         $"'{OnnxGenAiModelFixture.DefaultModelPrefix}<version>…' OpenVINO model folder under " +
                         $"{OnnxGenAiModelFixture.DefaultModelsRoot}, to run this test.";
            return;
        }

        ModelUri = new Uri(path);
        if (!OnnxGenAiModelInfo.TryRead(path, out var info, out var error) ||
            !OnnxExecutionProviders.TryGetDevices(info, out var devices, out error))
        {
            SkipReason = error;
            return;
        }
        if (devices.Count == 0)
        {
            SkipReason = $"No OpenVINO device of the class '{info.DeviceType}' the model targets.";
            return;
        }

        Devices = devices;
        Client  = Provider.CreateChatClient(OnnxGenAiModelFixture.Config(ModelUri)) as OnnxGenAiChatClient;
    }

    public OnnxGenAiProvider Provider { get; } = new();
    public Uri? ModelUri { get; }

    /// <summary>The model's devices, preferred first; empty when the tests are skipped.</summary>
    internal IReadOnlyList<OnnxEpDevice> Devices { get; } = [];

    /// <summary>The shared client on the preferred device, or <c>null</c> when the tests are skipped.</summary>
    public OnnxGenAiChatClient? Client { get; }

    /// <summary>Why the tests are skipped; <c>null</c> when they run.</summary>
    public string? SkipReason { get; }

    public void Dispose() => Client?.Dispose();
}


/// <summary>
/// Integration tests for <see cref="OnnxGenAiProvider"/> hardware acceleration via the
///  OpenVINO execution provider plugin, against a GenAI model built for OpenVINO:
///  <c>ONNX_GENAI_OV_MODEL_PATH</c> when set, otherwise the latest-version
///  <c>phi-&lt;version&gt;…</c> OpenVINO model folder under <c>%USERPROFILE%\ONNX\Models</c>.
///  Skipped when there is no such model or no OpenVINO device of its class.
/// Reference model: Foundry Local's <c>Phi-3.5-mini-instruct-openvino-gpu</c> (≈2 GB).
/// The preferred device compiles into the default OpenVINO cache
///  (<see cref="OnnxExecutionProviders.DefaultCacheDir"/>), so later runs load faster.
/// </summary>
public sealed class OnnxGenAiOpenVinoTests(OnnxGenAiOpenVinoFixture fixture) : IClassFixture<OnnxGenAiOpenVinoFixture>
{
    // OpenVINO's int4 quantization answers "Reply with exactly the word: pong" with "Ping";
    //  this one is answered reliably on every device.
    private const string Prompt   = "What is the capital of France? Answer with one word.";
    private const string Expected = "Paris";

    private static readonly ChatOptions Greedy = new() { Temperature = 0, MaxOutputTokens = 16 };

    private OnnxGenAiChatClient RequireClient()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        Skip.If(fixture.Client is null, "No client for the OpenVINO model.");
        return fixture.Client!;   // non-null: Skip.If threw otherwise
    }

    [SkippableFact]
    public async Task ProbeAsync_ListsDeviceVariants_PreferredFirst()
    {
        RequireClient();
        var modelName = Path.GetFileName(fixture.ModelUri!.LocalPath.TrimEnd(Path.DirectorySeparatorChar));

        var probe = await fixture.Provider.ProbeAsync(fixture.ModelUri, apiKey: null, CancellationToken.None);

        Assert.True(probe.IsHealthy, probe.ErrorMessage);
        IReadOnlyList<string> expected = fixture.Devices.Count == 1
            ? [modelName]
            : [.. fixture.Devices.Select(d => OnnxGenAiModelVariant.FormatId(modelName, d))];
        Assert.Equal(expected, probe.DiscoveredChatModels);
        if (fixture.Devices.Any(d => d.IsDiscrete))
            Assert.True(fixture.Devices[0].IsDiscrete, "A discrete GPU should be preferred.");
    }

    [SkippableFact]
    public async Task GetResponseAsync_PreferredDevice_Answers()
    {
        var client = RequireClient();

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, Prompt)], Greedy);

        Assert.Equal(fixture.Devices[0].Id, client.Device);
        Assert.Equal(OnnxExecutionProviders.OpenVino, client.ExecutionProvider);
        Assert.Contains(Expected, response.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<|", response.Text);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.True(client.IsModelLoaded);
    }

    [SkippableFact]
    public async Task GetStreamingResponseAsync_PreferredDevice_YieldsUpdates()
    {
        var client = RequireClient();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, Prompt)], Greedy))
            updates.Add(update);

        Assert.Contains(Expected, string.Concat(updates.Select(u => u.Text)), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ChatFinishReason.Stop, updates[^1].FinishReason);
    }

    [SkippableFact]
    public async Task SelectOtherDevice_ById_WithoutCache_Answers()
    {
        RequireClient();
        Skip.If(fixture.Devices.Count < 2, "The model offers a single device only.");
        var modelName = Path.GetFileName(fixture.ModelUri!.LocalPath.TrimEnd(Path.DirectorySeparatorChar));
        var device    = fixture.Devices[^1];

        // No cache: keeps a model-sized compiled blob for this device out of the user's cache.
        using var client = (OnnxGenAiChatClient?)fixture.Provider.CreateChatClient(
            OnnxGenAiModelFixture.Config(fixture.ModelUri, new Dictionary<string, string> { [OnnxGenAiProvider.OptionCacheDir] = "" })
            with { ChatModelId = OnnxGenAiModelVariant.FormatId(modelName, device) });

        Assert.NotNull(client);
        Assert.Equal(device.Id, client.Device);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, Prompt)], Greedy);

        Assert.Contains(Expected, response.Text, StringComparison.OrdinalIgnoreCase);
    }
}
