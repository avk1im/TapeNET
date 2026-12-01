using Xunit;

namespace AiNET.Tests;


/// <summary>Unit tests for <see cref="AiChatModelId"/>: variant ids and stored-id matching.</summary>
public class AiChatModelIdTests
{
    private const string Dgpu = "phi [GPU.1: Intel(R) Arc(TM) Pro B60 Graphics (dGPU)]";
    private const string Igpu = "phi [GPU.0: Intel(R) Graphics (iGPU)]";

    private static readonly string[] Offered = ["alpha", Dgpu, Igpu, "zeta [x]"];

    [Theory]
    [InlineData("phi", "GPU.1", "Arc B60", "phi [GPU.1: Arc B60]")]
    [InlineData("phi", "GPU.1", null,      "phi [GPU.1]")]
    [InlineData("phi", "GPU.1", "",        "phi [GPU.1]")]
    public void Format_AppendsVariantSuffix(string model, string variant, string? description, string expected)
    {
        Assert.Equal(expected, AiChatModelId.Format(model, variant, description));
    }

    [Theory]
    [InlineData(Dgpu,               "phi",           "GPU.1")]
    [InlineData("phi [GPU.1]",      "phi",           "GPU.1")]
    [InlineData("phi",              "phi",           null)]
    [InlineData("llama3:8b",        "llama3:8b",     null)]
    [InlineData("a [b] [NPU: x]",   "a [b]",         "NPU")]   // the last suffix counts
    [InlineData("[GPU.1]",          "[GPU.1]",       null)]    // no model part
    [InlineData("phi []",           "phi []",        null)]    // empty variant
    public void GetModelAndVariant_SplitSuffix(string id, string model, string? variant)
    {
        Assert.Equal(model,   AiChatModelId.GetModel(id));
        Assert.Equal(variant, AiChatModelId.GetVariant(id));
    }

    [Theory]
    [InlineData(Igpu,                                Igpu)]      // offered as is
    [InlineData("PHI [gpu.0: intel(r) graphics (igpu)]", Igpu)]  // case-insensitive
    [InlineData("phi [GPU.0: Renamed by a driver]",  Igpu)]      // same variant, new description
    [InlineData("phi [GPU.7: Gone]",                 Dgpu)]      // variant gone: preferred one
    [InlineData("phi",                               Dgpu)]      // was single-device: preferred one
    [InlineData("alpha [GPU.1: Removed]",            "alpha")]   // now single-device
    [InlineData("zeta",                              "zeta [x]")]
    [InlineData("omega",                             null)]      // model gone
    [InlineData(null,                                null)]
    [InlineData(" ",                                 null)]
    public void Match_KeepsModelAndVariantWherePossible(string? id, string? expected)
    {
        Assert.Equal(expected, AiChatModelId.Match(id, Offered));
    }

    [Fact]
    public void Match_PrefersExactCase()
    {
        Assert.Equal("Phi", AiChatModelId.Match("Phi", ["phi", "Phi"]));
    }
}
