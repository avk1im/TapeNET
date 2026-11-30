using AiNET;
using TapeWinNET.Services;
using Xunit;

namespace TapeWinNET.Tests;


/// <summary>
/// Tests for the provider catalog TapeWin offers via <see cref="AppAiSessionHost.CreateCatalog"/>.
/// </summary>
public sealed class AppAiSessionHostCatalogTests
{
    [Fact]
    public void CreateCatalog_OffersChatProvidersOnly()
    {
        var catalog = AppAiSessionHost.CreateCatalog();

        Assert.NotEmpty(catalog.Providers);
        Assert.All(catalog.Providers, p => Assert.True(p.Descriptor.Capabilities.HasFlag(AiCapabilities.Chat)));
    }

    [Fact]
    public void CreateCatalog_HidesEmbeddingsOnlyOnnx_KeepsOnnxGenAi()
    {
        var catalog = AppAiSessionHost.CreateCatalog();

        Assert.Null(catalog.Find(AiProviderKind.Onnx));
        Assert.NotNull(catalog.Find(AiProviderKind.OnnxGenAi));
    }
}
