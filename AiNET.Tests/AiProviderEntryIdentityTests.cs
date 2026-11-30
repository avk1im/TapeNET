using Xunit;

namespace AiNET.Tests;


/// <summary>
/// Tests for <see cref="AiProviderEntry.Identity"/> / <see cref="AiProviderEntry.EndpointIdentity"/>:
///  network endpoints de-duplicate on their origin, local (<c>file://</c>) endpoints on their full path.
/// </summary>
public class AiProviderEntryIdentityTests
{
    private static AiProviderEntry User(AiProviderKind kind, Uri endpoint) =>
        AiProviderEntry.ForUser(kind, endpoint, displayName: null, sortOrder: 0);

    [Fact]
    public void NetworkEndpoints_CompareOnOriginOnly()
    {
        var a = User(AiProviderKind.Ollama, new Uri("http://Box:11434"));
        var b = User(AiProviderKind.Ollama, new Uri("http://box:11434/v1"));
        var c = User(AiProviderKind.Ollama, new Uri("http://box:11435"));

        Assert.Equal(a.Identity, b.Identity);
        Assert.NotEqual(a.Identity, c.Identity);
    }

    [Fact]
    public void FileEndpoints_DifferentFolders_AreDistinct()
    {
        var a = User(AiProviderKind.OnnxGenAi, new Uri(@"C:\Models\phi-3.5"));
        var b = User(AiProviderKind.OnnxGenAi, new Uri(@"C:\Models\qwen-2.5"));

        Assert.NotEqual(a.Identity, b.Identity);
    }

    [Fact]
    public void FileEndpoints_SameFolder_IgnoreCaseAndTrailingSeparator()
    {
        var a = User(AiProviderKind.OnnxGenAi, new Uri(@"C:\Models\Phi-3.5"));
        var b = User(AiProviderKind.OnnxGenAi, new Uri(@"c:\models\phi-3.5\"));

        Assert.Equal(a.Identity, b.Identity);
    }

    [Fact]
    public void FileEndpoint_NeverEqualsNetworkEndpoint()
    {
        Assert.NotEqual(
            AiProviderEntry.EndpointIdentity(new Uri(@"C:\Models")),
            AiProviderEntry.EndpointIdentity(new Uri("http://localhost")));
    }

    [Fact]
    public void BuiltIn_IdentityIsBareKind_RegardlessOfEndpoint()
    {
        var entry = AiProviderEntry.ForBuiltIn(new Providers.OnnxGenAiProvider().Descriptor, 0)
            with { Endpoint = new Uri(@"C:\Models\phi-3.5") };

        Assert.Equal(nameof(AiProviderKind.OnnxGenAi), entry.Identity);
    }

    [Fact]
    public void Registry_AddsTwoModelFolders_ButNotTheSameOneTwice()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"AiNET_RegistryTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        AiProviderRegistry.OverrideStoragePathForTests(Path.Combine(tempDir, "providers.json"));
        LanHostsRegistry.OverrideStoragePathForTests(Path.Combine(tempDir, "lan-hosts.json"));
        try
        {
            var registry = new AiProviderRegistry(AiProviderCatalog.CreateDefault(AiCapabilities.Chat));

            Assert.NotNull(registry.Add(AiProviderKind.OnnxGenAi, new Uri(Path.Combine(tempDir, "phi"))));
            Assert.NotNull(registry.Add(AiProviderKind.OnnxGenAi, new Uri(Path.Combine(tempDir, "qwen"))));
            Assert.Null(registry.Add(AiProviderKind.OnnxGenAi, new Uri(Path.Combine(tempDir, "PHI") + '\\')));

            Assert.Equal(2, registry.Entries.Count(e => e is { Kind: AiProviderKind.OnnxGenAi, IsBuiltIn: false }));
        }
        finally
        {
            AiProviderRegistry.OverrideStoragePathForTests(null);
            LanHostsRegistry.OverrideStoragePathForTests(null);
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
