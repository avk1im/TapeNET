using System.Text;
using System.Text.Json;

using Microsoft.Extensions.AI;

namespace AiNET.Providers;


/// <summary>Prompt format used by <see cref="OnnxGenAiChatClient"/>.</summary>
internal enum OnnxGenAiChatTemplate
{
    /// <summary>The model's own chat template; a built-in one by model type if that fails.</summary>
    Auto,

    /// <summary>The model's own chat template only (from <c>tokenizer_config.json</c>).</summary>
    Model,

    /// <summary>Built-in Phi-3 format: <c>&lt;|user|&gt;…&lt;|end|&gt;&lt;|assistant|&gt;</c>.</summary>
    Phi3,

    /// <summary>Built-in ChatML format (Qwen and others): <c>&lt;|im_start|&gt;user…&lt;|im_end|&gt;</c>.</summary>
    ChatMl,
}


/// <summary>
/// Pure helpers of <see cref="OnnxGenAiChatClient"/>: chat-template formatting,
///  token budgeting and search-option mapping. No GenAI dependency, so all of
///  this is unit-testable without a model.
/// </summary>
internal static class OnnxGenAiPromptFormatter
{
    // GenAI search option names (genai_config.json "search" section).
    public const string SearchMaxLength   = "max_length";
    public const string SearchTemperature = "temperature";
    public const string SearchTopP        = "top_p";
    public const string SearchTopK        = "top_k";
    public const string SearchDoSample    = "do_sample";

    private const string RoleSystem    = "system";
    private const string RoleUser      = "user";
    private const string RoleAssistant = "assistant";

    // ── Templates ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Parses an option value (case-insensitive); unknown or empty values yield
    ///  <see cref="OnnxGenAiChatTemplate.Auto"/>.
    /// </summary>
    public static OnnxGenAiChatTemplate ParseTemplate(string? value) =>
        Enum.TryParse<OnnxGenAiChatTemplate>(value?.Trim(), ignoreCase: true, out var t) &&
        Enum.IsDefined(t)
            ? t
            : OnnxGenAiChatTemplate.Auto;

    /// <summary>
    /// Built-in fallback format for a GenAI model type: ChatML for Qwen models,
    ///  Phi-3 otherwise (the design's reference model family).
    /// </summary>
    public static OnnxGenAiChatTemplate BuiltInForModelType(string? modelType) =>
        modelType?.StartsWith("qwen", StringComparison.OrdinalIgnoreCase) == true
            ? OnnxGenAiChatTemplate.ChatMl
            : OnnxGenAiChatTemplate.Phi3;

    /// <summary>
    /// The conversation as the <c>[{"role":…,"content":…}]</c> JSON expected by
    ///  GenAI's <c>Tokenizer.ApplyChatTemplate</c>.
    /// </summary>
    public static string ToTemplateJson(IEnumerable<ChatMessage> messages) =>
        JsonSerializer.Serialize(Normalize(messages)
            .Select(m => new Dictionary<string, string> { ["role"] = m.Role, ["content"] = m.Content }));

    /// <summary>
    /// Renders the conversation with a built-in template, ending with the
    ///  assistant generation prompt.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// For <see cref="OnnxGenAiChatTemplate.Auto"/>/<see cref="OnnxGenAiChatTemplate.Model"/>,
    ///  which are not built-in.
    /// </exception>
    public static string FormatBuiltIn(OnnxGenAiChatTemplate template, IEnumerable<ChatMessage> messages)
    {
        var sb = new StringBuilder();
        switch (template)
        {
            case OnnxGenAiChatTemplate.Phi3:
                foreach (var (role, content) in Normalize(messages))
                    sb.Append("<|").Append(role).Append("|>\n").Append(content).Append("<|end|>\n");
                sb.Append("<|assistant|>\n");
                break;

            case OnnxGenAiChatTemplate.ChatMl:
                foreach (var (role, content) in Normalize(messages))
                    sb.Append("<|im_start|>").Append(role).Append('\n').Append(content).Append("<|im_end|>\n");
                sb.Append("<|im_start|>assistant\n");
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(template), template, "Not a built-in template.");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Maps chat messages to template roles. Tool messages are dropped (no tool
    ///  support), as are empty system messages, matching the Phi-3 template.
    /// </summary>
    private static IEnumerable<(string Role, string Content)> Normalize(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            var role =
                message.Role == ChatRole.System    ? RoleSystem :
                message.Role == ChatRole.User      ? RoleUser :
                message.Role == ChatRole.Assistant ? RoleAssistant :
                null;
            if (role is null)
                continue;

            var content = message.Text ?? string.Empty;
            if (role == RoleSystem && string.IsNullOrWhiteSpace(content))
                continue;

            yield return (role, content);
        }
    }

    // ── Budget ────────────────────────────────────────────────────────────────

    /// <summary>
    /// The GenAI <c>max_length</c> (prompt + output tokens) for one request.
    /// </summary>
    /// <remarks>
    /// Never left at the model default: GenAI reserves the KV cache for the whole
    ///  <c>max_length</c>, and model configs commonly declare the full context
    ///  window (Phi-3.5: 131072 tokens ≈ tens of GB).
    /// </remarks>
    /// <param name="promptTokens">Encoded prompt length.</param>
    /// <param name="maxOutputTokens">Requested output budget.</param>
    /// <param name="maxLengthCap">Configured total cap (memory bound).</param>
    /// <param name="contextLength">Model context window, when known.</param>
    /// <exception cref="InvalidOperationException">
    /// When the prompt leaves no room for output within the cap.
    /// </exception>
    public static int ComputeMaxLength(int promptTokens, int maxOutputTokens, int maxLengthCap, int? contextLength)
    {
        var cap = contextLength is > 0 ? Math.Min(maxLengthCap, contextLength.Value) : maxLengthCap;
        if (promptTokens >= cap)
            throw new InvalidOperationException(
                $"The prompt ({promptTokens} tokens) exceeds the local model's token limit ({cap}). " +
                $"Shorten the request or raise the '{OnnxGenAiProvider.OptionMaxLength}' option.");

        return (int)Math.Min((long)promptTokens + Math.Max(1, maxOutputTokens), cap);
    }

    // ── Search options ────────────────────────────────────────────────────────

    /// <summary>
    /// GenAI search options for <paramref name="options"/>. Unset sampling
    ///  values keep the model's <c>genai_config.json</c> defaults.
    /// </summary>
    /// <returns>Name/value pairs; values are <see cref="double"/> or <see cref="bool"/>.</returns>
    public static IReadOnlyList<KeyValuePair<string, object>> BuildSearchOptions(ChatOptions? options, int maxLength)
    {
        List<KeyValuePair<string, object>> result = [new(SearchMaxLength, (double)maxLength)];
        if (options is null)
            return result;

        if (options.Temperature is float temperature)
        {
            // Temperature 0 means greedy decoding; GenAI expects do_sample=false then.
            var sample = temperature > 0;
            result.Add(new(SearchDoSample, sample));
            if (sample)
                result.Add(new(SearchTemperature, (double)temperature));
        }
        if (options.TopP is float topP and > 0)
            result.Add(new(SearchTopP, (double)topP));
        if (options.TopK is int topK and > 0)
            result.Add(new(SearchTopK, (double)topK));

        return result;
    }
}
