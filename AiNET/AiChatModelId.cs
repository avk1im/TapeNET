namespace AiNET;


/// <summary>
/// Chat model ids with an optional variant suffix, <c>"&lt;model&gt; [&lt;variant&gt;: &lt;description&gt;]"</c>
///  (e.g. one local model offered once per device: <c>phi-3.5 [GPU.1: Intel(R) Arc(TM) B60]</c>),
///  and the matching of a stored id against the ids a provider offers now.
/// </summary>
/// <remarks>
/// Variants come and go with the hardware (a device is added or removed, renumbered or
///  renamed by a driver update), so a stored variant id need not be offered verbatim later.
///  <see cref="Match"/> then keeps the model and, where possible, the variant.
/// </remarks>
public static class AiChatModelId
{
    private const string VariantStart        = " [";
    private const char   VariantEnd          = ']';
    private const string DescriptionSeparator = ": ";

    /// <summary>The id of <paramref name="model"/> in <paramref name="variant"/>, optionally described.</summary>
    public static string Format(string model, string variant, string? description = null) =>
        string.IsNullOrEmpty(description)
            ? $"{model}{VariantStart}{variant}{VariantEnd}"
            : $"{model}{VariantStart}{variant}{DescriptionSeparator}{description}{VariantEnd}";

    /// <summary>The model part of <paramref name="id"/>: the id without its variant suffix.</summary>
    public static string GetModel(string id) =>
        TrySplit(id, out var model, out _) ? model : id;

    /// <summary>The variant key of <paramref name="id"/> (without description); <c>null</c> for a plain id.</summary>
    public static string? GetVariant(string id) =>
        TrySplit(id, out _, out var suffix) ? suffix.Split(DescriptionSeparator, 2)[0] : null;

    /// <summary>
    /// The id in <paramref name="offered"/> that <paramref name="id"/> stands for, in order of preference:
    ///  the same id (exact, then case-insensitive), the same model and variant (a renamed variant
    ///  description), else the same model's first offered variant (offered ids list the preferred
    ///  variant first). <c>null</c> when the model is not offered at all.
    /// </summary>
    public static string? Match(string? id, IReadOnlyList<string> offered)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        if (offered.Contains(id))
            return id;

        var model   = GetModel(id);
        var variant = GetVariant(id);
        return offered.FirstOrDefault(o => Equal(o, id))
            ?? (variant is null ? null : offered.FirstOrDefault(o => Equal(GetModel(o), model) && Equal(GetVariant(o), variant)))
            ?? offered.FirstOrDefault(o => Equal(GetModel(o), model));

        static bool Equal(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TrySplit(string id, out string model, out string suffix)
    {
        var start = id.LastIndexOf(VariantStart, StringComparison.Ordinal);
        if (start > 0 && id.Length > start + VariantStart.Length + 1 && id[^1] == VariantEnd)
        {
            model  = id[..start];
            suffix = id[(start + VariantStart.Length)..^1];
            return true;
        }
        model  = id;
        suffix = string.Empty;
        return false;
    }
}
