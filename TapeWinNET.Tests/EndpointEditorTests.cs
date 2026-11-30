using AiNET;
using Xunit;

namespace TapeWinNET.Tests;


/// <summary>
/// Unit tests for the pure input → endpoint conversion of <see cref="EndpointEditor"/>.
///  The file/folder/address dialogs themselves are not unit-tested.
/// </summary>
public sealed class EndpointEditorTests
{
    // ── Url ──────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("http://localhost:11434")]
    [InlineData("https://api.example.com/v1")]
    [InlineData("  http://192.168.1.50:8000/v3  ")]
    public void TryBuildEndpoint_Url_AcceptsHttpAddresses(string input)
    {
        Assert.True(EndpointEditor.TryBuildEndpoint(AiEndpointKind.Url, input, out var uri));
        Assert.Equal(new Uri(input.Trim()), uri);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://")]
    [InlineData("localhost:11434")]         // would parse as scheme "localhost"
    [InlineData("192.168.1.50:11434")]
    [InlineData("ftp://server/models")]
    [InlineData("file:///C:/models/model.onnx")]
    [InlineData("not a url")]
    public void TryBuildEndpoint_Url_RejectsNonHttpInput(string? input)
    {
        Assert.False(EndpointEditor.TryBuildEndpoint(AiEndpointKind.Url, input, out var uri));
        Assert.Null(uri);
    }

    // ── File / Folder ────────────────────────────────────────────────────────

    [Theory]
    [InlineData(AiEndpointKind.File,   @"C:\Models\mini\model.onnx")]
    [InlineData(AiEndpointKind.Folder, @"C:\Models\phi-3.5-mini")]
    public void TryBuildEndpoint_LocalPath_YieldsFileUri(AiEndpointKind kind, string path)
    {
        Assert.True(EndpointEditor.TryBuildEndpoint(kind, path, out var uri));
        Assert.True(uri.IsFile);
        Assert.StartsWith("file:///", uri.AbsoluteUri);
        Assert.Equal(path, uri.LocalPath);
    }

    [Theory]
    [InlineData(AiEndpointKind.File)]
    [InlineData(AiEndpointKind.Folder)]
    public void TryBuildEndpoint_QuotedPath_IsUnquoted(AiEndpointKind kind)
    {
        Assert.True(EndpointEditor.TryBuildEndpoint(kind, "\"C:\\My Models\\x\"", out var uri));
        Assert.Equal(@"C:\My Models\x", uri.LocalPath);
    }

    [Theory]
    [InlineData(AiEndpointKind.File)]
    [InlineData(AiEndpointKind.Folder)]
    public void TryBuildEndpoint_FileUriString_IsAccepted(AiEndpointKind kind)
    {
        Assert.True(EndpointEditor.TryBuildEndpoint(kind, "file:///C:/Models/My%20Model", out var uri));
        Assert.Equal(@"C:\Models\My Model", uri.LocalPath);
    }

    [Fact]
    public void TryBuildEndpoint_UncPath_IsAccepted()
    {
        Assert.True(EndpointEditor.TryBuildEndpoint(AiEndpointKind.Folder, @"\\nas\share\models\phi", out var uri));
        Assert.True(uri.IsUnc);
        Assert.Equal(@"\\nas\share\models\phi", uri.LocalPath);
    }

    [Fact]
    public void TryBuildEndpoint_Folder_TrimsTrailingSeparator()
    {
        Assert.True(EndpointEditor.TryBuildEndpoint(AiEndpointKind.Folder, @"C:\Models\phi\", out var uri));
        Assert.Equal(@"C:\Models\phi", uri.LocalPath);
    }

    [Fact]
    public void TryBuildEndpoint_Folder_NormalizesDotSegments()
    {
        Assert.True(EndpointEditor.TryBuildEndpoint(AiEndpointKind.Folder, @"C:\Models\x\..\phi", out var uri));
        Assert.Equal(@"C:\Models\phi", uri.LocalPath);
    }

    [Theory]
    [InlineData(@"C:\Models\a#b\model.onnx")]
    [InlineData(@"C:\Models\100%\model.onnx")]
    public void TryBuildEndpoint_SpecialCharacters_RoundTripThroughLocalPath(string path)
    {
        Assert.True(EndpointEditor.TryBuildEndpoint(AiEndpointKind.File, path, out var uri));
        Assert.Equal(path, uri.LocalPath);
    }

    [Theory]
    [InlineData(AiEndpointKind.File,   null)]
    [InlineData(AiEndpointKind.File,   "")]
    [InlineData(AiEndpointKind.File,   @"models\model.onnx")]      // relative
    [InlineData(AiEndpointKind.File,   @"C:model.onnx")]           // drive-relative
    [InlineData(AiEndpointKind.Folder, @"\models\phi")]            // root-relative
    [InlineData(AiEndpointKind.Folder, "http://localhost:11434")]
    [InlineData(AiEndpointKind.Folder, "file://")]
    public void TryBuildEndpoint_NonQualifiedPath_IsRejected(AiEndpointKind kind, string? input)
    {
        Assert.False(EndpointEditor.TryBuildEndpoint(kind, input, out var uri));
        Assert.Null(uri);
    }

    // ── LocalPathOf ──────────────────────────────────────────────────────────

    [Fact]
    public void LocalPathOf_FileUri_ReturnsPath() =>
        Assert.Equal(@"C:\Models\phi", EndpointEditor.LocalPathOf(new Uri(@"C:\Models\phi")));

    [Fact]
    public void LocalPathOf_HttpOrNull_ReturnsNull()
    {
        Assert.Null(EndpointEditor.LocalPathOf(new Uri("http://localhost:11434")));
        Assert.Null(EndpointEditor.LocalPathOf(null));
    }

    // ── Prompt / caption / filter text ───────────────────────────────────────

    [Fact]
    public void BuildFileFilter_AppendsAllFiles()
    {
        Assert.Equal("ONNX model (*.onnx)|*.onnx|All files (*.*)|*.*",
            EndpointEditor.BuildFileFilter("ONNX model (*.onnx)|*.onnx"));
        Assert.Equal("All files (*.*)|*.*", EndpointEditor.BuildFileFilter(null));
    }

    [Fact]
    public void BuildUrlPrompt_BuiltIn_ShowsDefault()
    {
        var prompt = EndpointEditor.BuildUrlPrompt(Descriptor(new Uri("http://localhost:11434")), "Ollama", isBuiltIn: true);
        Assert.Equal("Endpoint address for Ollama (default http://localhost:11434/):", prompt);
    }

    [Fact]
    public void BuildUrlPrompt_Added_ShowsExample()
    {
        var prompt = EndpointEditor.BuildUrlPrompt(Descriptor(null), "OpenAI-compatible", isBuiltIn: false);
        Assert.Contains("for example http://", prompt);
    }

    [Fact]
    public void BuildUrlPrompt_NoDescriptor_FallsBackToExample()
    {
        var prompt = EndpointEditor.BuildUrlPrompt(null, "Retired", isBuiltIn: false);
        Assert.StartsWith("Endpoint address for Retired (for example http://", prompt);
    }

    [Fact]
    public void BuildUrlPrompt_Hint_IsAppendedOnNewLine()
    {
        var prompt = EndpointEditor.BuildUrlPrompt(Descriptor(null, hint: "Gateway root"), "X", isBuiltIn: true);
        Assert.Equal("Endpoint address for X:\nGateway root", prompt);
    }

    [Fact]
    public void BuildCaption_IncludesHintWhenPresent()
    {
        Assert.Equal("Edit Provider: ONNX", EndpointEditor.BuildCaption("Edit Provider", "ONNX", null));
        Assert.Equal("Edit Provider: ONNX — Folder with genai_config.json",
            EndpointEditor.BuildCaption("Edit Provider", "ONNX", "Folder with genai_config.json"));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static AiProviderDescriptor Descriptor(Uri? defaultEndpoint, string? hint = null) =>
        new(AiProviderKind.OpenAiCompatible, AiProviderLocation.LocalNetwork, "Test",
            defaultEndpoint, RequiresApiKey: false, AiCapabilities.Chat, EndpointHint: hint);
}
