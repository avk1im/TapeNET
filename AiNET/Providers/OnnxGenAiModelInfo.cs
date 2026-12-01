using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace AiNET.Providers;


/// <summary>
/// Cheap, load-free facts about an ONNX Runtime GenAI model folder, read from
///  its <c>genai_config.json</c>. Used by the provider probe and the chat client.
/// </summary>
/// <param name="Folder">Full path of the model folder.</param>
/// <param name="Name">Model name shown to the user: the folder name.</param>
/// <param name="ModelType">GenAI model type (e.g. <c>phi3</c>, <c>qwen2</c>), when present.</param>
/// <param name="ContextLength">Model context window in tokens, when present.</param>
/// <param name="ExecutionProvider">
/// GenAI name of the execution provider the model was built for (e.g. <c>OpenVINO</c>,
///  <c>cuda</c>), read from <c>model.decoder.session_options.provider_options</c>;
///  <c>null</c> for a CPU model (no provider declared).
/// </param>
/// <param name="DeviceType">
/// The declared <c>device_type</c> provider option (e.g. <c>GPU</c>, <c>NPU</c>), when present.
/// </param>
internal sealed record OnnxGenAiModelInfo(string Folder, string Name, string? ModelType, int? ContextLength,
                                          string? ExecutionProvider = null, string? DeviceType = null)
{
    private const string DeviceTypeOption = "device_type";

    public const string ConfigFileName = "genai_config.json";
    private const string OnnxPattern   = "*.onnx";

    /// <summary>
    /// Validates <paramref name="folder"/> as a GenAI model folder: it must exist,
    ///  hold a parseable <c>genai_config.json</c> and at least one <c>*.onnx</c> file.
    /// </summary>
    public static bool TryRead(string folder,
                               [NotNullWhen(true)] out OnnxGenAiModelInfo? info,
                               [NotNullWhen(false)] out string? error)
    {
        info  = null;
        error = null;

        if (!Directory.Exists(folder))
        {
            error = $"Model folder not found: {folder}";
            return false;
        }

        var configPath = Path.Combine(folder, ConfigFileName);
        if (!File.Exists(configPath))
        {
            error = $"{ConfigFileName} not found in {folder} (not an ONNX Runtime GenAI model folder).";
            return false;
        }

        if (!Directory.EnumerateFiles(folder, OnnxPattern).Any())
        {
            error = $"No {OnnxPattern} model file found in {folder}.";
            return false;
        }

        string? modelType = null;
        int? contextLength = null;
        string? executionProvider = null;
        string? deviceType = null;
        try
        {
            using var stream = File.OpenRead(configPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.Object)
            {
                if (model.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
                    modelType = type.GetString();
                if (model.TryGetProperty("context_length", out var ctx) && ctx.TryGetInt32(out var n) && n > 0)
                    contextLength = n;
                (executionProvider, deviceType) = ReadDecoderProvider(model);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            error = $"Cannot read {ConfigFileName}: {ex.Message}";
            return false;
        }

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        info = new OnnxGenAiModelInfo(fullPath, Path.GetFileName(fullPath), modelType, contextLength,
                                      executionProvider, deviceType);
        return true;
    }

    /// <summary>
    /// The first provider in <c>decoder.session_options.provider_options</c> (an array of
    ///  single-key objects such as <c>{ "OpenVINO": { "device_type": "GPU" } }</c>) and its
    ///  <c>device_type</c>. GenAI tries the providers in order, so the first is the target.
    /// </summary>
    private static (string? Provider, string? DeviceType) ReadDecoderProvider(JsonElement model)
    {
        if (!model.TryGetProperty("decoder", out var decoder) || decoder.ValueKind != JsonValueKind.Object ||
            !decoder.TryGetProperty("session_options", out var session) || session.ValueKind != JsonValueKind.Object ||
            !session.TryGetProperty("provider_options", out var providers) || providers.ValueKind != JsonValueKind.Array)
            return (null, null);

        foreach (var entry in providers.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var provider in entry.EnumerateObject())
            {
                var device = provider.Value.ValueKind == JsonValueKind.Object &&
                             provider.Value.TryGetProperty(DeviceTypeOption, out var d) &&
                             d.ValueKind == JsonValueKind.String
                    ? d.GetString()
                    : null;
                return (provider.Name, string.IsNullOrWhiteSpace(device) ? null : device);
            }
        }
        return (null, null);
    }

    /// <summary>
    /// Finds the GenAI models at <paramref name="folder"/>: the folder itself when it
    ///  is a valid model folder, otherwise its valid <b>immediate</b> subfolders
    ///  (a "models root"), sorted by name. Subfolders that are not GenAI models
    ///  (e.g. an embedding model) are skipped silently.
    /// </summary>
    /// <param name="folder">A model folder or a folder of model folders.</param>
    /// <param name="models">The models found; empty on failure.</param>
    /// <param name="isModelsRoot">Whether the models were found in subfolders of <paramref name="folder"/>.</param>
    /// <param name="error">Why no model was found.</param>
    /// <returns>Whether at least one model was found.</returns>
    public static bool TryFindModels(string folder,
                                     out IReadOnlyList<OnnxGenAiModelInfo> models,
                                     out bool isModelsRoot,
                                     [NotNullWhen(false)] out string? error)
    {
        models       = [];
        isModelsRoot = false;

        if (TryRead(folder, out var single, out error))
        {
            models = [single];
            return true;
        }

        // A missing folder, or a model folder with a broken config, is reported as is.
        if (!Directory.Exists(folder) || File.Exists(Path.Combine(folder, ConfigFileName)))
            return false;

        try
        {
            models = [.. Directory.EnumerateDirectories(folder)
                .Select(sub => TryRead(sub, out var info, out _) ? info : null)
                .OfType<OnnxGenAiModelInfo>()
                .OrderBy(info => info.Name, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Cannot list model folders in {folder}: {ex.Message}";
            return false;
        }

        if (models.Count == 0)
        {
            error = $"No ONNX Runtime GenAI model found in {folder}: neither the folder nor " +
                    $"any of its subfolders holds {ConfigFileName} and a {OnnxPattern} file.";
            return false;
        }

        isModelsRoot = true;
        error        = null;
        return true;
    }
}
