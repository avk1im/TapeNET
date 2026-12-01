using System.Diagnostics.CodeAnalysis;

using AiNET.Providers;
using Xunit;

namespace AiNET.Tests;


/// <summary>
/// Unit tests for the hardware acceleration of <see cref="OnnxGenAiProvider"/> that do
///  <b>not</b> require a real model or device: execution provider parsing, device
///  filtering, model variants and the handling of unavailable execution providers.
/// </summary>
public class OnnxExecutionProvidersTests : IDisposable
{
    private const string OvGpuConfig = """
        { "model": { "type": "phi3", "context_length": 4096,
            "decoder": { "filename": "model.onnx", "session_options": { "provider_options": [
                { "OpenVINO": { "device_type": "GPU", "enable_causallm": "True" } } ] } } } }
        """;

    private const string CudaConfig = """
        { "model": { "type": "phi3",
            "decoder": { "session_options": { "provider_options": [ { "cuda": { } } ] } } } }
        """;

    private const string CpuConfig = """
        { "model": { "type": "phi3", "decoder": { "session_options": { "provider_options": [ ] } } } }
        """;

    private static readonly OnnxEpDevice IGpu = new("GPU.0", "Intel(R) Graphics (iGPU)", IsDiscrete: false);
    private static readonly OnnxEpDevice DGpu = new("GPU.1", "Intel(R) Arc(TM) Pro B60 Graphics (dGPU)", IsDiscrete: true);
    private static readonly OnnxEpDevice Npu  = new("NPU", "Intel(R) AI Boost", IsDiscrete: false);
    private static readonly OnnxEpDevice Cpu  = new("CPU", "Intel(R) Core(TM) Ultra 9 285K", IsDiscrete: false);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"OnnxEpTest_{Guid.NewGuid():N}");
    private readonly OnnxGenAiProvider _provider = new();

    public OnnxExecutionProvidersTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Writes a stub model folder (zero-byte model file) with <paramref name="config"/>.</summary>
    private string WriteModel(string name, string config)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        File.WriteAllText(Path.Combine(dir, OnnxGenAiModelInfo.ConfigFileName), config);
        File.WriteAllText(Path.Combine(dir, "model.onnx"), string.Empty);
        return dir;
    }

    private static OnnxGenAiModelInfo Model(string name, string? provider = null) =>
        new(Path.Combine(Path.GetTempPath(), name), name, "phi3", 4096, provider);

    // ── Model info ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(OvGpuConfig, "OpenVINO", "GPU")]
    [InlineData(CudaConfig,  "cuda",     null)]
    [InlineData(CpuConfig,   null,       null)]
    [InlineData("{}",        null,       null)]
    public void ModelInfo_ReadsDeclaredExecutionProvider(string config, string? provider, string? device)
    {
        var dir = WriteModel("m", config);

        Assert.True(OnnxGenAiModelInfo.TryRead(dir, out var info, out var error), error);
        Assert.Equal(provider, info.ExecutionProvider);
        Assert.Equal(device,   info.DeviceType);
    }

    // ── Device filtering ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("GPU",   new[] { "GPU.1", "GPU.0" })]   // discrete first
    [InlineData("GPU.0", new[] { "GPU.1", "GPU.0" })]   // a declared GPU.n stands for the class
    [InlineData("gpu",   new[] { "GPU.1", "GPU.0" })]
    [InlineData("NPU",   new[] { "NPU" })]
    [InlineData(null,    new[] { "CPU" })]              // OpenVINO's default device
    [InlineData("AUTO:GPU,CPU", new string[0])]         // composite: used as declared
    [InlineData("FPGA",  new string[0])]
    public void FilterDevices_KeepsDeclaredClass_DiscreteFirst(string? declared, string[] expected)
    {
        var devices = OnnxExecutionProviders.FilterDevices([Npu, IGpu, Cpu, DGpu, IGpu], declared);

        Assert.Equal(expected, devices.Select(d => d.Id));
    }

    [Theory]
    [InlineData("NPU", "OpenVINO NPU device")]
    [InlineData("GPU", "OpenVINO GPU device")]
    [InlineData(null,  "OpenVINO CPU device")]
    public void TrySelectDevices_NoDeviceOfDeclaredClass_Fails(string? declared, string message)
    {
        Assert.False(OnnxExecutionProviders.TrySelectDevices([], declared, out var devices, out var error));
        Assert.Empty(devices);
        Assert.Contains(message, error);
    }

    [Fact]
    public void TrySelectDevices_Composite_SucceedsWithoutDevices()
    {
        Assert.True(OnnxExecutionProviders.TrySelectDevices([IGpu, DGpu], "AUTO:GPU,CPU", out var devices, out var error));
        Assert.Empty(devices);
        Assert.Null(error);
    }

    [Fact]
    public void TrySelectDevices_Matching_ListsThem()
    {
        Assert.True(OnnxExecutionProviders.TrySelectDevices([Npu, IGpu, DGpu], "GPU", out var devices, out _));
        Assert.Equal([DGpu, IGpu], devices);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("cpu")]
    [InlineData("CPU")]
    public void TryEnsureAvailable_Cpu_IsAlwaysAvailable(string? provider)
    {
        Assert.True(OnnxExecutionProviders.TryEnsureAvailable(provider, out var error));
        Assert.Null(error);
    }

    [SkippableFact]
    public void TryEnsureAvailable_Cuda_InCpuBuild_TellsHowToBuild()
    {
        Skip.If(OnnxExecutionProviders.FindNativeLibrary(OnnxExecutionProviders.CudaLibraryFileName) is not null,
            "This is a CUDA build of ONNX Runtime.");

        Assert.False(OnnxExecutionProviders.TryEnsureAvailable(OnnxExecutionProviders.Cuda, out var error));
        Assert.Contains("-p:OnnxRuntimeFlavor=Cuda", error);
    }

    [Fact]
    public void TryEnsureAvailable_UnknownProvider_IsLeftToGenAi()
    {
        Assert.True(OnnxExecutionProviders.TryEnsureAvailable("dml", out _));
    }

    // ── Variants ──────────────────────────────────────────────────────────────

    /// <summary>A device resolver: CPU models have no devices, "ov" models two GPUs, "cuda" ones fail.</summary>
    private static bool FakeResolve(OnnxGenAiModelInfo model, out IReadOnlyList<OnnxEpDevice> devices,
                                    [NotNullWhen(false)] out string? error)
    {
        devices = model.ExecutionProvider switch
        {
            "ov"     => [DGpu, IGpu],
            "ov-one" => [DGpu],
            _        => [],
        };
        error = model.ExecutionProvider == "cuda" ? "CUDA missing" : null;
        return error is null;
    }

    [Fact]
    public void List_ExpandsMultiDeviceModels_KeepsOrder()
    {
        var variants = OnnxGenAiModelVariant.List(
            [Model("a-cpu"), Model("b-ov", "ov"), Model("c-ov1", "ov-one")], FakeResolve, out var error);

        Assert.Null(error);
        Assert.Equal(
        [
            ("a-cpu", (string?)null),
            ($"b-ov [GPU.1: {DGpu.Name}]", "GPU.1"),
            ($"b-ov [GPU.0: {IGpu.Name}]", "GPU.0"),
            ("c-ov1", "GPU.1"),   // a single device needs no suffix
        ], variants.Select(v => (v.Id, v.Device)));
    }

    [Fact]
    public void List_UnavailableProvider_SkipsModel_ReportsFirstError()
    {
        var variants = OnnxGenAiModelVariant.List(
            [Model("a-cuda", "cuda"), Model("b-cpu"), Model("c-cuda", "cuda")], FakeResolve, out var error);

        Assert.Equal("b-cpu", Assert.Single(variants).Id);
        Assert.Equal("a-cuda: CUDA missing", error);

        // A single model's error is not prefixed with its name.
        Assert.Empty(OnnxGenAiModelVariant.List([Model("a-cuda", "cuda")], FakeResolve, out error));
        Assert.Equal("CUDA missing", error);
    }

    [Theory]
    [InlineData("b-ov [GPU.0: Intel(R) Graphics (iGPU)]", "b-ov", "GPU.0")]   // exact
    [InlineData("B-OV [gpu.0: intel(r) graphics (igpu)]", "b-ov", "GPU.0")]   // case-insensitive
    [InlineData("b-ov",                                   "b-ov", "GPU.1")]   // model name: preferred device
    [InlineData("b-ov [GPU.7: Gone]",                     "b-ov", "GPU.1")]   // stale device
    [InlineData("a-cpu",                                  "a-cpu", null)]
    [InlineData("unknown",                                "a-cpu", null)]     // first variant
    [InlineData(null,                                     "a-cpu", null)]
    public void Select_ByIdOrModelName(string? id, string model, string? device)
    {
        var variants = OnnxGenAiModelVariant.List([Model("a-cpu"), Model("b-ov", "ov")], FakeResolve, out _);

        var selected = OnnxGenAiModelVariant.Select(variants, id);

        Assert.Equal(model,  selected.Model.Name);
        Assert.Equal(device, selected.Device);
    }

    // ── Provider with unavailable execution providers ─────────────────────────

    [SkippableFact]
    public async Task ProbeAsync_CudaModelInCpuBuild_IsUnhealthyWithBuildHint()
    {
        Skip.If(OnnxExecutionProviders.FindNativeLibrary(OnnxExecutionProviders.CudaLibraryFileName) is not null,
            "This is a CUDA build of ONNX Runtime.");
        var dir = WriteModel("cuda-model", CudaConfig);

        var probe = await _provider.ProbeAsync(new Uri(dir), apiKey: null, CancellationToken.None);

        Assert.False(probe.IsHealthy);
        Assert.Contains("-p:OnnxRuntimeFlavor=Cuda", probe.ErrorMessage);
        Assert.Null(_provider.CreateChatClient(Config(new Uri(dir))));
    }

    [SkippableFact]
    public async Task ProbeAsync_ModelsRoot_SkipsUnavailableCudaModel()
    {
        Skip.If(OnnxExecutionProviders.FindNativeLibrary(OnnxExecutionProviders.CudaLibraryFileName) is not null,
            "This is a CUDA build of ONNX Runtime.");
        WriteModel("a-cuda", CudaConfig);
        WriteModel("b-cpu",  CpuConfig);

        var probe = await _provider.ProbeAsync(new Uri(_root), apiKey: null, CancellationToken.None);

        Assert.True(probe.IsHealthy, probe.ErrorMessage);
        Assert.Equal(["b-cpu"], probe.DiscoveredChatModels);
    }

    // ── Cache folder option ───────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"D:\OvCache")]
    public void CreateChatClient_CacheDirOption_DefaultsToLocalAppData(string? cacheDir)
    {
        var dir     = WriteModel("cpu-model", CpuConfig);
        var options = cacheDir is null ? null : new Dictionary<string, string> { [OnnxGenAiProvider.OptionCacheDir] = cacheDir };

        using var client = (OnnxGenAiChatClient?)_provider.CreateChatClient(Config(new Uri(dir), options));

        Assert.NotNull(client);
        Assert.Equal(cacheDir ?? OnnxExecutionProviders.DefaultCacheDir, client.CacheDir);
        Assert.Null(client.Device);
        Assert.False(client.IsModelLoaded);
    }

    private AiProviderConfig Config(Uri endpoint, IReadOnlyDictionary<string, string>? options = null) =>
        new(_provider.Descriptor, endpoint, ApiKey: null, ChatModelId: null, EmbeddingModelId: null, Options: options);
}
