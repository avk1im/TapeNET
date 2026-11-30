using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntimeGenAI;
using Xunit;

namespace AiNET.Tests;


/// <summary>
/// Spike guard (Design-Ai.md §4.1, "Runtime and packaging"): ONNX Runtime GenAI and the
///  plain ONNX Runtime used for embeddings must load side by side in one
///  process. GenAI's CPU package does not bundle its own ORT; it binds to the
///  <c>onnxruntime.dll</c> from <c>Microsoft.ML.OnnxRuntime</c>, so a version
///  mismatch would surface here as a native load/entry-point failure.
/// </summary>
public sealed class OnnxRuntimeCoexistenceTests
{
    private const string ExpectedOrtVersionPrefix = "1.31.";

    [Fact]
    public void OnnxRuntime_ReportsPinnedVersion()
    {
        Assert.StartsWith(ExpectedOrtVersionPrefix, OrtEnv.Instance().GetVersionString());
    }

    [Fact]
    public void GenAi_LoadsAlongsideOnnxRuntime()
    {
        // Initialize plain ORT first, as the help embeddings do at startup.
        _ = OrtEnv.Instance().GetVersionString();

        // No OgaHandle here: disposing one calls OgaShutdown, which tears down
        //  GenAI's process-wide state under the integration tests running in parallel.
        var missing = Path.Combine(Path.GetTempPath(), $"NoGenAiModel_{Guid.NewGuid():N}");

        // Reaching GenAI's own "config not found" error proves the native GenAI
        //  library and its ORT dependency loaded and bound correctly; a broken
        //  setup throws DllNotFoundException / EntryPointNotFoundException instead.
        Assert.Throws<OnnxRuntimeGenAIException>(() => new Config(missing));
    }
}
