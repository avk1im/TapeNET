using System.Text.Json;

using AiNET.Providers;
using Microsoft.Extensions.AI;
using Xunit;

namespace AiNET.Tests;


/// <summary>
/// Unit tests for the pure helpers in <see cref="OnnxGenAiPromptFormatter"/>:
///  chat templates, token budgeting and search-option mapping.
/// </summary>
public class OnnxGenAiPromptFormatterTests
{
    private static readonly ChatMessage[] Conversation =
    [
        new(ChatRole.System,    "Be brief."),
        new(ChatRole.User,      "Hi"),
        new(ChatRole.Assistant, "Hello!"),
        new(ChatRole.Tool,      "tool output"),
        new(ChatRole.User,      "Bye"),
    ];

    // ── Templates ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null,      nameof(OnnxGenAiChatTemplate.Auto))]
    [InlineData("",        nameof(OnnxGenAiChatTemplate.Auto))]
    [InlineData("bogus",   nameof(OnnxGenAiChatTemplate.Auto))]
    [InlineData("42",      nameof(OnnxGenAiChatTemplate.Auto))]
    [InlineData("model",   nameof(OnnxGenAiChatTemplate.Model))]
    [InlineData(" PHI3 ",  nameof(OnnxGenAiChatTemplate.Phi3))]
    [InlineData("chatml",  nameof(OnnxGenAiChatTemplate.ChatMl))]
    public void ParseTemplate_MapsValues(string? value, string expected)
    {
        Assert.Equal(Template(expected), OnnxGenAiPromptFormatter.ParseTemplate(value));
    }

    [Theory]
    [InlineData("qwen2",  nameof(OnnxGenAiChatTemplate.ChatMl))]
    [InlineData("Qwen3",  nameof(OnnxGenAiChatTemplate.ChatMl))]
    [InlineData("phi3",   nameof(OnnxGenAiChatTemplate.Phi3))]
    [InlineData(null,     nameof(OnnxGenAiChatTemplate.Phi3))]
    public void BuiltInForModelType_PicksFamilyFormat(string? modelType, string expected)
    {
        Assert.Equal(Template(expected), OnnxGenAiPromptFormatter.BuiltInForModelType(modelType));
    }

    [Fact]
    public void FormatBuiltIn_Phi3_DropsToolMessages_EndsWithAssistantPrompt()
    {
        var prompt = OnnxGenAiPromptFormatter.FormatBuiltIn(OnnxGenAiChatTemplate.Phi3, Conversation);

        Assert.Equal(
            "<|system|>\nBe brief.<|end|>\n" +
            "<|user|>\nHi<|end|>\n" +
            "<|assistant|>\nHello!<|end|>\n" +
            "<|user|>\nBye<|end|>\n" +
            "<|assistant|>\n",
            prompt);
    }

    [Fact]
    public void FormatBuiltIn_ChatMl_FormatsRoles()
    {
        var prompt = OnnxGenAiPromptFormatter.FormatBuiltIn(OnnxGenAiChatTemplate.ChatMl,
            [new(ChatRole.System, "S"), new(ChatRole.User, "U")]);

        Assert.Equal(
            "<|im_start|>system\nS<|im_end|>\n" +
            "<|im_start|>user\nU<|im_end|>\n" +
            "<|im_start|>assistant\n",
            prompt);
    }

    [Fact]
    public void FormatBuiltIn_EmptySystemMessage_IsDropped()
    {
        var prompt = OnnxGenAiPromptFormatter.FormatBuiltIn(OnnxGenAiChatTemplate.Phi3,
            [new(ChatRole.System, "  "), new(ChatRole.User, "U")]);

        Assert.Equal("<|user|>\nU<|end|>\n<|assistant|>\n", prompt);
    }

    [Theory]
    [InlineData(nameof(OnnxGenAiChatTemplate.Auto))]
    [InlineData(nameof(OnnxGenAiChatTemplate.Model))]
    public void FormatBuiltIn_NonBuiltIn_Throws(string template)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => OnnxGenAiPromptFormatter.FormatBuiltIn(Template(template), Conversation));
    }

    [Fact]
    public void ToTemplateJson_EmitsRoleContentPairs()
    {
        var json = OnnxGenAiPromptFormatter.ToTemplateJson(Conversation);

        var parsed = JsonSerializer.Deserialize<Dictionary<string, string>[]>(json)!;
        Assert.Equal(["system", "user", "assistant", "user"], parsed.Select(m => m["role"]));
        Assert.Equal(["Be brief.", "Hi", "Hello!", "Bye"],     parsed.Select(m => m["content"]));
    }

    // ── Budget ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(100, 200,  8192, null,   300)]   // prompt + output
    [InlineData(100, 9000, 8192, null,   8192)]  // capped by the configured cap
    [InlineData(100, 9000, 8192, 4096,   4096)]  // capped by the model context
    [InlineData(100, 9000, 8192, 131072, 8192)]  // large context does not lift the cap
    [InlineData(100, 0,    8192, null,   101)]   // at least one output token
    public void ComputeMaxLength_RespectsCaps(int prompt, int output, int cap, int? context, int expected)
    {
        Assert.Equal(expected, OnnxGenAiPromptFormatter.ComputeMaxLength(prompt, output, cap, context));
    }

    [Theory]
    [InlineData(8192, null)]
    [InlineData(5000, 4096)]
    public void ComputeMaxLength_PromptTooLong_Throws(int prompt, int? context)
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => OnnxGenAiPromptFormatter.ComputeMaxLength(prompt, 100, 8192, context));
        Assert.Contains(OnnxGenAiProvider.OptionMaxLength, ex.Message);
    }

    // ── Search options ────────────────────────────────────────────────────────

    [Fact]
    public void BuildSearchOptions_NoOptions_OnlyMaxLength()
    {
        var result = OnnxGenAiPromptFormatter.BuildSearchOptions(null, 500);

        var single = Assert.Single(result);
        Assert.Equal(OnnxGenAiPromptFormatter.SearchMaxLength, single.Key);
        Assert.Equal(500d, single.Value);
    }

    [Fact]
    public void BuildSearchOptions_ZeroTemperature_IsGreedy()
    {
        var result = ToDictionary(OnnxGenAiPromptFormatter.BuildSearchOptions(
            new ChatOptions { Temperature = 0 }, 500));

        Assert.Equal(false, result[OnnxGenAiPromptFormatter.SearchDoSample]);
        Assert.False(result.ContainsKey(OnnxGenAiPromptFormatter.SearchTemperature));
    }

    [Fact]
    public void BuildSearchOptions_Sampling_MapsAllValues()
    {
        var result = ToDictionary(OnnxGenAiPromptFormatter.BuildSearchOptions(
            new ChatOptions { Temperature = 0.5f, TopP = 0.9f, TopK = 40 }, 500));

        Assert.Equal(true,  result[OnnxGenAiPromptFormatter.SearchDoSample]);
        Assert.Equal(0.5d,  (double)result[OnnxGenAiPromptFormatter.SearchTemperature], 5);
        Assert.Equal(0.9d,  (double)result[OnnxGenAiPromptFormatter.SearchTopP], 5);
        Assert.Equal(40d,   result[OnnxGenAiPromptFormatter.SearchTopK]);
    }

    [Fact]
    public void BuildSearchOptions_NonPositiveTopValues_AreOmitted()
    {
        var result = ToDictionary(OnnxGenAiPromptFormatter.BuildSearchOptions(
            new ChatOptions { TopP = 0, TopK = 0 }, 500));

        Assert.False(result.ContainsKey(OnnxGenAiPromptFormatter.SearchTopP));
        Assert.False(result.ContainsKey(OnnxGenAiPromptFormatter.SearchTopK));
    }

    private static Dictionary<string, object> ToDictionary(IEnumerable<KeyValuePair<string, object>> pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value);

    // The template enum is internal, so theory data carries its names.
    private static OnnxGenAiChatTemplate Template(string name) => Enum.Parse<OnnxGenAiChatTemplate>(name);
}
