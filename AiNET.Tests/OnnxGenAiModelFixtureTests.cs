using Xunit;

namespace AiNET.Tests;


/// <summary>
/// Unit tests for the default model lookup of <see cref="OnnxGenAiModelFixture"/>
///  (latest <c>phi-&lt;version&gt;</c> folder), using stub model folders.
/// </summary>
public class OnnxGenAiModelFixtureTests : IDisposable
{
    private const string Prefix = OnnxGenAiModelFixture.DefaultModelPrefix;

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"OnnxGenAiLookup_{Guid.NewGuid():N}");

    public OnnxGenAiModelFixtureTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Creates a stub model folder; <paramref name="valid"/> = false omits the model file.</summary>
    private string AddModel(string name, bool valid = true)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "genai_config.json"), "{}");
        if (valid)
            File.WriteAllText(Path.Combine(dir, "model.onnx"), string.Empty);
        return dir;
    }

    [Theory]
    [InlineData("phi-3.5-mini-instruct-cpu-int4", "3.5")]
    [InlineData("phi-4-mini-instruct",            "4.0")]
    [InlineData("Phi-10",                         "10.0")]
    [InlineData("phi-3.10.2-x",                   "3.10.2")]
    public void ParseVersion_ReadsVersionAfterPrefix(string name, string expected)
    {
        Assert.Equal(Version.Parse(expected), OnnxGenAiModelFixture.ParseVersion(name, Prefix));
    }

    [Theory]
    [InlineData("phi-mini")]
    [InlineData("qwen-2.5")]
    [InlineData("my-phi-4")]
    public void ParseVersion_NoVersionAfterPrefix_IsNull(string name)
    {
        Assert.Null(OnnxGenAiModelFixture.ParseVersion(name, Prefix));
    }

    [Fact]
    public void FindLatestModel_PicksHighestValidVersion()
    {
        AddModel("phi-3.5-mini-instruct-cpu-int4");
        var expected = AddModel("phi-4-mini-instruct");
        AddModel("phi-10-broken", valid: false);   // highest version, but not a model folder
        AddModel("qwen-9");                        // other family
        AddModel("phi-latest");                    // no version

        Assert.Equal(expected, OnnxGenAiModelFixture.FindLatestModel(_root, Prefix));
    }

    [Fact]
    public void FindLatestModel_SameVersion_TieBrokenByName()
    {
        var expected = AddModel("phi-3.5-a");
        AddModel("phi-3.5-b");

        Assert.Equal(expected, OnnxGenAiModelFixture.FindLatestModel(_root, Prefix));
    }

    [Fact]
    public void FindLatestModel_NoCandidates_IsNull()
    {
        Assert.Null(OnnxGenAiModelFixture.FindLatestModel(_root, Prefix));
        Assert.Null(OnnxGenAiModelFixture.FindLatestModel(Path.Combine(_root, "missing"), Prefix));
    }
}
