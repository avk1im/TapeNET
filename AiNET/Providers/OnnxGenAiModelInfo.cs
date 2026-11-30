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
internal sealed record OnnxGenAiModelInfo(string Folder, string Name, string? ModelType, int? ContextLength)
{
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
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            error = $"Cannot read {ConfigFileName}: {ex.Message}";
            return false;
        }

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        info = new OnnxGenAiModelInfo(fullPath, Path.GetFileName(fullPath), modelType, contextLength);
        return true;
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

    /// <summary>
    /// Picks the model named <paramref name="modelId"/> (case-insensitive) from
    ///  <paramref name="models"/>, falling back to the first one when the id is
    ///  empty or unknown. <paramref name="models"/> must not be empty.
    /// </summary>
    public static OnnxGenAiModelInfo Select(IReadOnlyList<OnnxGenAiModelInfo> models, string? modelId) =>
        models.FirstOrDefault(m => string.Equals(m.Name, modelId, StringComparison.OrdinalIgnoreCase))
        ?? models[0];
}
