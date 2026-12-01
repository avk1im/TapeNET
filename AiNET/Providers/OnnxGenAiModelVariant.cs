using System.Diagnostics.CodeAnalysis;

namespace AiNET.Providers;


/// <summary>
/// A selectable chat model of <see cref="OnnxGenAiProvider"/>: a model folder, optionally
///  pinned to one device of its execution provider. <see cref="Id"/> is what the probe
///  reports and <see cref="AiProviderConfig.ChatModelId"/> selects.
/// </summary>
/// <param name="Model">The model folder.</param>
/// <param name="Id">
/// The model name, suffixed with the device when the model offers several
///  (<c>phi-3.5-ov [GPU.1: Intel(R) Arc(TM) Pro B60 Graphics (dGPU)]</c>).
/// </param>
/// <param name="Device">The device id to load on; <c>null</c> for the model's declared device.</param>
internal sealed record OnnxGenAiModelVariant(OnnxGenAiModelInfo Model, string Id, string? Device)
{
    /// <summary>Resolves a model's devices; see <see cref="OnnxExecutionProviders.TryGetDevices"/>.</summary>
    internal delegate bool DeviceResolver(OnnxGenAiModelInfo model, out IReadOnlyList<OnnxEpDevice> devices,
                                          [NotNullWhen(false)] out string? error);

    /// <summary>The id of <paramref name="model"/> on <paramref name="device"/>.</summary>
    public static string FormatId(string model, OnnxEpDevice device) =>
        AiChatModelId.Format(model, device.Id, device.Name);

    /// <summary>
    /// Lists the usable variants of <paramref name="models"/>, keeping their order: one per
    ///  device when the model offers several (preferred device first), else one plain variant.
    ///  Models whose execution provider is unavailable are skipped; <paramref name="error"/>
    ///  tells why for the first of them.
    /// </summary>
    public static IReadOnlyList<OnnxGenAiModelVariant> List(IReadOnlyList<OnnxGenAiModelInfo> models, out string? error) =>
        List(models, OnnxExecutionProviders.TryGetDevices, out error);

    /// <inheritdoc cref="List(IReadOnlyList{OnnxGenAiModelInfo}, out string?)"/>
    internal static IReadOnlyList<OnnxGenAiModelVariant> List(
        IReadOnlyList<OnnxGenAiModelInfo> models, DeviceResolver resolve, out string? error)
    {
        error = null;
        var variants = new List<OnnxGenAiModelVariant>();
        foreach (var model in models)
        {
            if (!resolve(model, out var devices, out var modelError))
            {
                error ??= models.Count > 1 ? $"{model.Name}: {modelError}" : modelError;
                continue;
            }

            if (devices.Count <= 1)
                variants.Add(new(model, model.Name, devices.FirstOrDefault()?.Id));
            else
                variants.AddRange(devices.Select(d => new OnnxGenAiModelVariant(model, FormatId(model.Name, d), d.Id)));
        }
        return variants;
    }

    /// <summary>
    /// Picks the variant <paramref name="id"/> names, as <see cref="AiChatModelId.Match"/> does: a bare
    ///  model name, or a variant id whose device is gone, picks that model's preferred device. Falls back
    ///  to the first variant when the id is empty or unknown. <paramref name="variants"/> must not be empty.
    /// </summary>
    public static OnnxGenAiModelVariant Select(IReadOnlyList<OnnxGenAiModelVariant> variants, string? id)
    {
        var match = AiChatModelId.Match(id, [.. variants.Select(v => v.Id)]);
        return variants.FirstOrDefault(v => v.Id == match) ?? variants[0];
    }
}
