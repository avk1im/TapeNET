using AiNET.Providers;
using Microsoft.Extensions.AI;
using Xunit;

namespace AiNET.Tests;


/// <summary>
/// Unit tests for <see cref="OnnxGenAiProvider"/> and <see cref="OnnxGenAiModelInfo"/>
///  that do <b>not</b> require a real model: folder-layout probing, option parsing
///  and client-factory semantics against stub folders.
/// </summary>
public class OnnxGenAiProviderTests : IDisposable
{
    private const string StubConfig =
        """{ "model": { "type": "phi3", "context_length": 4096 }, "search": { "max_length": 4096 } }""";

    private readonly string _tempDir;
    private readonly string _modelDir;
    private readonly OnnxGenAiProvider _provider = new();

    public OnnxGenAiProviderTests()
    {
        _tempDir  = Path.Combine(Path.GetTempPath(), $"OnnxGenAiTest_{Guid.NewGuid():N}");
        _modelDir = Path.Combine(_tempDir, "stub-model");
        Directory.CreateDirectory(_modelDir);
    }

    public void Dispose() => Directory.Delete(_tempDir, recursive: true);

    /// <summary>Writes a complete stub model folder (zero-byte model file).</summary>
    private void WriteValidStub(string config = StubConfig)
    {
        File.WriteAllText(Path.Combine(_modelDir, OnnxGenAiModelInfo.ConfigFileName), config);
        File.WriteAllText(Path.Combine(_modelDir, "model.onnx"), string.Empty);
    }

    private AiProviderConfig Config(Uri endpoint, string? chatModelId = null,
                                    Dictionary<string, string>? options = null) =>
        new(_provider.Descriptor, endpoint, null, chatModelId, null, options);

    private Uri ModelUri => new(_modelDir);

    // ── Descriptor & catalog ──────────────────────────────────────────────────

    [Fact]
    public void Descriptor_IsLocalChatOnlyFolderProvider()
    {
        var d = _provider.Descriptor;
        Assert.Equal(AiProviderKind.OnnxGenAi,      d.Kind);
        Assert.Equal(AiProviderLocation.Local,      d.Location);
        Assert.Equal(AiCapabilities.Chat,           d.Capabilities);
        Assert.Equal(AiEndpointKind.Folder,         d.EndpointKind);
        Assert.Equal(OnnxGenAiProvider.DefaultModelsRoot, d.DefaultEndpoint);
        Assert.EndsWith(Path.Combine("ONNX", "Models"), d.DefaultEndpoint!.LocalPath);
        Assert.False(d.RequiresApiKey);
        Assert.Contains(OnnxGenAiModelInfo.ConfigFileName, d.EndpointHint);
    }

    [Fact]
    public void Catalog_RegistersGenAiProvider()
    {
        Assert.IsType<OnnxGenAiProvider>(AiProviderCatalog.CreateDefault().Find(AiProviderKind.OnnxGenAi));
    }

    [Fact]
    public void Catalog_ChatOnly_KeepsGenAi_DropsEmbeddingsOnlyOnnx()
    {
        var all      = AiProviderCatalog.CreateDefault();
        var chatOnly = AiProviderCatalog.CreateDefault(AiCapabilities.Chat);

        Assert.NotNull(all.Find(AiProviderKind.Onnx));
        Assert.Null(chatOnly.Find(AiProviderKind.Onnx));
        Assert.NotNull(chatOnly.Find(AiProviderKind.OnnxGenAi));
        Assert.All(chatOnly.Providers, p => Assert.True(p.Descriptor.Capabilities.HasFlag(AiCapabilities.Chat)));
        Assert.Equal(all.Providers.Count - 1, chatOnly.Providers.Count);
    }

    // ── Probe ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ProbeAsync_ValidFolder_IsHealthy_ReportsFolderNameAsModel()
    {
        WriteValidStub();

        var result = await _provider.ProbeAsync(ModelUri, null, CancellationToken.None);

        Assert.True(result.IsHealthy, result.ErrorMessage);
        Assert.Equal(["stub-model"], result.DiscoveredChatModels);
        Assert.Empty(result.DiscoveredEmbeddingModels);
    }

    [Fact]
    public async Task ProbeAsync_MissingFolder_IsUnhealthy()
    {
        var result = await _provider.ProbeAsync(
            new Uri(Path.Combine(_tempDir, "nope")), null, CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Contains("not found", result.ErrorMessage);
    }

    [Fact]
    public async Task ProbeAsync_MissingConfig_IsUnhealthy()
    {
        File.WriteAllText(Path.Combine(_modelDir, "model.onnx"), string.Empty);

        var result = await _provider.ProbeAsync(ModelUri, null, CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Contains(OnnxGenAiModelInfo.ConfigFileName, result.ErrorMessage);
    }

    [Fact]
    public async Task ProbeAsync_NoOnnxFile_IsUnhealthy()
    {
        File.WriteAllText(Path.Combine(_modelDir, OnnxGenAiModelInfo.ConfigFileName), StubConfig);

        var result = await _provider.ProbeAsync(ModelUri, null, CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Contains("*.onnx", result.ErrorMessage);
    }

    [Fact]
    public async Task ProbeAsync_InvalidConfigJson_IsUnhealthy()
    {
        WriteValidStub("{ not json");

        var result = await _provider.ProbeAsync(ModelUri, null, CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Contains(OnnxGenAiModelInfo.ConfigFileName, result.ErrorMessage);
    }

    [Fact]
    public async Task ProbeAsync_HttpEndpoint_IsUnhealthy()
    {
        var result = await _provider.ProbeAsync(
            new Uri("http://localhost:1234"), null, CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Contains("file://", result.ErrorMessage);
    }

    // ── Model info ────────────────────────────────────────────────────────────

    [Fact]
    public void ModelInfo_ReadsTypeAndContextLength()
    {
        WriteValidStub();

        Assert.True(OnnxGenAiModelInfo.TryRead(_modelDir + Path.DirectorySeparatorChar, out var info, out _));
        Assert.Equal("stub-model", info.Name);
        Assert.Equal("phi3",       info.ModelType);
        Assert.Equal(4096,         info.ContextLength);
    }

    [Fact]
    public void ModelInfo_MissingModelSection_LeavesFactsNull()
    {
        WriteValidStub("{}");

        Assert.True(OnnxGenAiModelInfo.TryRead(_modelDir, out var info, out _));
        Assert.Null(info.ModelType);
        Assert.Null(info.ContextLength);
    }

    // ── Client factory ────────────────────────────────────────────────────────

    [Fact]
    public void CreateChatClient_InvalidFolder_ReturnsNull()
    {
        Assert.Null(_provider.CreateChatClient(Config(ModelUri)));
    }

    [Fact]
    public void CreateChatClient_HttpEndpoint_ReturnsNull()
    {
        Assert.Null(_provider.CreateChatClient(Config(new Uri("http://localhost:1234"))));
    }

    [Fact]
    public void CreateChatClient_ValidFolder_IsLazyWithDefaults()
    {
        WriteValidStub();

        using var client = _provider.CreateChatClient(Config(ModelUri));

        var genAi = Assert.IsType<OnnxGenAiChatClient>(client);
        Assert.False(genAi.IsModelLoaded);
        Assert.Equal("stub-model", genAi.Metadata.DefaultModelId);
        Assert.Same(genAi, client.GetService<OnnxGenAiChatClient>());
        Assert.Equal(OnnxGenAiChatTemplate.Auto,                  genAi.Template);
        Assert.Equal(OnnxGenAiChatClient.DefaultMaxLength,        genAi.MaxLength);
        Assert.Equal(OnnxGenAiChatClient.DefaultMaxOutputTokens,  genAi.MaxOutputTokens);
    }

    [Fact]
    public void CreateChatClient_AppliesOptions_SingleFolderReportsItsOwnName()
    {
        WriteValidStub();

        // A single model folder is used as is; a stray model id does not rename it.
        using var client = _provider.CreateChatClient(Config(ModelUri, "my-model", new()
        {
            [OnnxGenAiProvider.OptionChatTemplate]    = "ChatML",
            [OnnxGenAiProvider.OptionMaxLength]       = "2048",
            [OnnxGenAiProvider.OptionMaxOutputTokens] = "256",
        }));

        var genAi = Assert.IsType<OnnxGenAiChatClient>(client);
        Assert.Equal("stub-model",                 genAi.Metadata.DefaultModelId);
        Assert.Equal(OnnxGenAiChatTemplate.ChatMl, genAi.Template);
        Assert.Equal(2048,                         genAi.MaxLength);
        Assert.Equal(256,                          genAi.MaxOutputTokens);
    }

    [Fact]
    public void CreateChatClient_InvalidNumericOptions_FallBackToDefaults()
    {
        WriteValidStub();

        using var client = _provider.CreateChatClient(Config(ModelUri, options: new()
        {
            [OnnxGenAiProvider.OptionMaxLength]       = "-5",
            [OnnxGenAiProvider.OptionMaxOutputTokens] = "lots",
        }));

        var genAi = Assert.IsType<OnnxGenAiChatClient>(client);
        Assert.Equal(OnnxGenAiChatClient.DefaultMaxLength,       genAi.MaxLength);
        Assert.Equal(OnnxGenAiChatClient.DefaultMaxOutputTokens, genAi.MaxOutputTokens);
    }

    [Fact]
    public async Task Dispose_UnloadedClient_ThenRequestThrowsObjectDisposed()
    {
        WriteValidStub();
        var client = _provider.CreateChatClient(Config(ModelUri))!;

        client.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => client.GetResponseAsync("hello"));
    }

    [Fact]
    public void CreateEmbeddingGenerator_AlwaysNull()
    {
        WriteValidStub();
        Assert.Null(_provider.CreateEmbeddingGenerator(Config(ModelUri)));
    }

    // ── Models root (a folder of model folders) ───────────────────────────────────

    private Uri RootUri => new(_tempDir);

    /// <summary>
    /// Turns <see cref="_tempDir"/> into a models root: the stub model plus
    ///  <c>b-model</c>, <c>A-model</c> and a non-GenAI <c>embedder</c> folder.
    /// </summary>
    private void WriteModelsRoot()
    {
        WriteValidStub();
        foreach (var name in new[] { "b-model", "A-model" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(_tempDir, name)).FullName;
            File.WriteAllText(Path.Combine(dir, OnnxGenAiModelInfo.ConfigFileName), StubConfig);
            File.WriteAllText(Path.Combine(dir, "model.onnx"), string.Empty);
        }

        // An embedding model folder: ONNX file but no genai_config.json.
        var embedder = Directory.CreateDirectory(Path.Combine(_tempDir, "embedder")).FullName;
        File.WriteAllText(Path.Combine(embedder, "model.onnx"), string.Empty);
    }

    [Fact]
    public async Task ProbeAsync_ModelsRoot_ListsValidSubfoldersSorted()
    {
        WriteModelsRoot();

        var result = await _provider.ProbeAsync(RootUri, null, CancellationToken.None);

        Assert.True(result.IsHealthy, result.ErrorMessage);
        Assert.Equal(["A-model", "b-model", "stub-model"], result.DiscoveredChatModels);
    }

    [Fact]
    public async Task ProbeAsync_RootWithoutModels_IsUnhealthy()
    {
        // _modelDir exists but is empty, so neither the root nor its subfolder is a model.
        var result = await _provider.ProbeAsync(RootUri, null, CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Contains("No ONNX Runtime GenAI model found", result.ErrorMessage);
    }

    [Fact]
    public async Task ProbeAsync_ModelFolderWithBrokenConfig_ReportsConfigError()
    {
        // A folder holding genai_config.json is a model folder, so its own error wins
        //  over the models-root lookup.
        WriteValidStub("{ not json");

        var result = await _provider.ProbeAsync(ModelUri, null, CancellationToken.None);

        Assert.False(result.IsHealthy);
        Assert.Contains("Cannot read", result.ErrorMessage);
    }

    [Theory]
    [InlineData("b-model",    "b-model")]
    [InlineData("B-MODEL",    "b-model")]   // ids match case-insensitively
    [InlineData("stub-model", "stub-model")]
    [InlineData("unknown",    "A-model")]   // falls back to the first by name
    [InlineData(null,         "A-model")]
    public void CreateChatClient_ModelsRoot_SelectsByChatModelId(string? chatModelId, string expected)
    {
        WriteModelsRoot();

        using var client = _provider.CreateChatClient(Config(RootUri, chatModelId));

        var genAi = Assert.IsType<OnnxGenAiChatClient>(client);
        Assert.Equal(expected, genAi.Metadata.DefaultModelId);
        Assert.False(genAi.IsModelLoaded);
    }

    [Fact]
    public void TryFindModels_SingleModelFolder_IsNotRoot()
    {
        WriteModelsRoot();

        Assert.True(OnnxGenAiModelInfo.TryFindModels(_modelDir, out var models, out var isRoot, out _));
        Assert.False(isRoot);
        Assert.Equal("stub-model", Assert.Single(models).Name);

        Assert.True(OnnxGenAiModelInfo.TryFindModels(_tempDir, out models, out isRoot, out _));
        Assert.True(isRoot);
        Assert.Equal(3, models.Count);
    }

    [Fact]
    public void TryFindModels_MissingFolder_ReportsNotFound()
    {
        Assert.False(OnnxGenAiModelInfo.TryFindModels(
            Path.Combine(_tempDir, "nope"), out var models, out _, out var error));
        Assert.Empty(models);
        Assert.Contains("not found", error);
    }
}
