using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntimeGenAI;

namespace AiNET.Providers;


/// <summary>A device an execution provider can run a model on.</summary>
/// <param name="Id">The provider's device id, passed as <c>device_type</c> (OpenVINO: <c>GPU.1</c>, <c>NPU</c>).</param>
/// <param name="Name">Hardware name for display (e.g. <c>Intel(R) Arc(TM) Pro B60 Graphics (dGPU)</c>).</param>
/// <param name="IsDiscrete">Whether the device is a discrete GPU; preferred over integrated ones.</param>
internal sealed record OnnxEpDevice(string Id, string Name, bool IsDiscrete);


/// <summary>
/// Hardware acceleration for <see cref="OnnxGenAiProvider"/>: makes the execution
///  provider (EP) a GenAI model was built for usable, lists its devices and loads
///  the model on one of them.
/// </summary>
/// <remarks>
/// <para>
/// A GenAI model targets one EP, declared in its <c>genai_config.json</c>
///  (see <see cref="OnnxGenAiModelInfo.ExecutionProvider"/>); models are not portable
///  across EPs (e.g. a generic CPU model runs on OpenVINO, but produces garbage).
///  Hence the EP follows the model, and only the device is selectable.
/// </para>
/// <list type="bullet">
/// <item><b>CPU</b> (no EP declared): always available.</item>
/// <item><b>OpenVINO</b>: the Intel plugin EP (<see cref="OpenVinoPluginFileName"/>, from the
///  <c>Intel.ML.OnnxRuntime.EP.OpenVINO</c> package) is registered with ONNX Runtime once per
///  process when found next to the application. Devices of the model's declared class
///  (e.g. every <c>GPU.n</c> for <c>GPU</c>) are selectable, discrete GPUs first.</item>
/// <item><b>CUDA</b>: needs the CUDA build of ONNX Runtime (<see cref="CudaLibraryFileName"/>);
///  runs on the default GPU.</item>
/// <item>Other EPs (e.g. <c>dml</c>): left to GenAI, which reports when the build lacks them.</item>
/// </list>
/// </remarks>
internal static class OnnxExecutionProviders
{
    // ── GenAI provider names (as in genai_config.json) and native libraries ──────

    public const string Cpu      = "cpu";
    public const string OpenVino = "OpenVINO";
    public const string Cuda     = "cuda";

    public const string OpenVinoPluginFileName  = "onnxruntime_providers_openvino_plugin.dll";
    public const string OpenVinoPluginPackage   = "Intel.ML.OnnxRuntime.EP.OpenVINO";
    public const string CudaLibraryFileName     = "onnxruntime_providers_cuda.dll";

    // ORT EP name of the OpenVINO plugin devices; the plugin also offers "….AUTO" devices.
    private const string OpenVinoEpName           = "OpenVINOExecutionProvider";
    private const string OpenVinoRegistrationName = "AiNET.OpenVINO";

    // OpenVINO device metadata and provider option keys.
    private const string OvDeviceKey        = "ov_device";
    private const string OvFullNameKey      = "FULL_DEVICE_NAME";
    private const string OvDeviceTypeKey    = "DEVICE_TYPE";
    private const string OvDiscrete         = "discrete";
    private const string OvDefaultDevice    = "CPU";
    private const string HwDescriptionKey   = "Description";
    private const string DeviceTypeOption   = "device_type";
    private const string CacheDirOption     = "cache_dir";

    /// <summary>
    /// Default OpenVINO compiled-model cache, <c>%LocalAppData%\AiNET\OpenVINO\cache</c>.
    ///  Cuts model load times (e.g. 8 s → 2 s) at the cost of a model-sized blob per model and device.
    /// </summary>
    public static readonly string DefaultCacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiNET", "OpenVINO", "cache");

    // The plugin is registered at most once per process; the value is the error, if any.
    private static readonly Lazy<string?> _openVinoRegistration = new(RegisterOpenVino, isThreadSafe: true);

    public static bool IsCpu(string? provider) => provider is null || Is(provider, Cpu);

    private static bool Is(string? provider, string name) =>
        string.Equals(provider, name, StringComparison.OrdinalIgnoreCase);

    // ── Availability ──────────────────────────────────────────────────────────

    /// <summary>
    /// Makes <paramref name="provider"/> usable in this process (registering the
    ///  OpenVINO plugin on first use) or tells why it is not.
    /// </summary>
    public static bool TryEnsureAvailable(string? provider, [NotNullWhen(false)] out string? error)
    {
        error = IsCpu(provider)          ? null
              : Is(provider, OpenVino)   ? _openVinoRegistration.Value
              : Is(provider, Cuda)       ? (FindNativeLibrary(CudaLibraryFileName) is null
                    ? $"The model targets the CUDA execution provider, which this build of ONNX Runtime lacks " +
                      $"({CudaLibraryFileName} not found). Build with -p:OnnxRuntimeFlavor=Cuda."
                    : null)
              : null;
        return error is null;
    }

    private static string? RegisterOpenVino()
    {
        var path = FindNativeLibrary(OpenVinoPluginFileName);
        if (path is null)
            return $"The model targets the OpenVINO execution provider, but its plugin ({OpenVinoPluginFileName}) " +
                   $"was not found next to the application. Add the {OpenVinoPluginPackage} package " +
                   "(TapeWin: build with -p:OnnxOpenVinoPlugin=true).";
        try
        {
            // GenAI shares ONNX Runtime's process-wide environment, so it sees the plugin's devices.
            OrtEnv.Instance().RegisterExecutionProviderLibrary(OpenVinoRegistrationName, path);
            return null;
        }
        catch (OnnxRuntimeException ex)
        {
            return $"Cannot register the OpenVINO execution provider plugin {path}: {ex.Message}";
        }
    }

    /// <summary>
    /// Finds a native library next to the application or in its
    ///  <c>runtimes\&lt;rid&gt;\native</c> folder (non-RID-specific builds); <c>null</c> if absent.
    /// </summary>
    internal static string? FindNativeLibrary(string fileName)
    {
        var baseDir = AppContext.BaseDirectory;
        var rid = $"win-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
        return new[] { baseDir, Path.Combine(baseDir, "runtimes", rid, "native") }
            .Select(dir => Path.Combine(dir, fileName))
            .FirstOrDefault(File.Exists);
    }

    // ── Devices ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves the devices <paramref name="model"/> can be loaded on: empty for a model
    ///  whose EP has no selectable devices (CPU, CUDA, …). Fails when the EP is unavailable
    ///  or offers no device of the class the model targets.
    /// </summary>
    public static bool TryGetDevices(OnnxGenAiModelInfo model,
                                     out IReadOnlyList<OnnxEpDevice> devices,
                                     [NotNullWhen(false)] out string? error)
    {
        devices = [];
        if (!TryEnsureAvailable(model.ExecutionProvider, out error))
            return false;
        if (Is(model.ExecutionProvider, OpenVino))
            return TrySelectDevices(EnumerateOpenVinoDevices(), model.DeviceType, out devices, out error);
        return true;
    }

    /// <summary>
    /// The <see cref="FilterDevices">devices of the declared class</see>; fails when there is none,
    ///  unless the declaration is composite (used as declared, without selectable devices).
    /// </summary>
    internal static bool TrySelectDevices(IEnumerable<OnnxEpDevice> available, string? declaredDevice,
                                          out IReadOnlyList<OnnxEpDevice> devices,
                                          [NotNullWhen(false)] out string? error)
    {
        devices = FilterDevices(available, declaredDevice);
        error   = devices.Count == 0 && !IsComposite(declaredDevice)
            ? $"The model targets an OpenVINO {DeviceClass(declaredDevice)} device, but none was found."
            : null;
        return error is null;
    }

    private static IEnumerable<OnnxEpDevice> EnumerateOpenVinoDevices()
    {
        foreach (var device in OrtEnv.Instance().GetEpDevices())
        {
            if (device.EpName != OpenVinoEpName)
                continue;

            var ep = device.EpMetadata.Entries;
            if (!ep.TryGetValue(OvDeviceKey, out var id) || string.IsNullOrEmpty(id))
                continue;

            var name = ep.TryGetValue(OvFullNameKey, out var fullName) && !string.IsNullOrWhiteSpace(fullName)
                ? fullName
                : device.HardwareDevice.Metadata.Entries.TryGetValue(HwDescriptionKey, out var description)
                    ? description
                    : id;
            var isDiscrete = ep.TryGetValue(OvDeviceTypeKey, out var type) &&
                             string.Equals(type, OvDiscrete, StringComparison.OrdinalIgnoreCase);
            yield return new OnnxEpDevice(id, name, isDiscrete);
        }
    }

    /// <summary>
    /// The devices of the class <paramref name="declaredDevice"/> names (<c>GPU</c> or
    ///  <c>GPU.1</c> → every <c>GPU.n</c>), discrete first: a model compiled for one
    ///  class (e.g. GPU) does not run on another (e.g. NPU). Composite selections such
    ///  as <c>AUTO:GPU,CPU</c> are used as declared (no devices).
    /// </summary>
    internal static IReadOnlyList<OnnxEpDevice> FilterDevices(IEnumerable<OnnxEpDevice> devices, string? declaredDevice)
    {
        if (IsComposite(declaredDevice))
            return [];

        var deviceClass = DeviceClass(declaredDevice);
        return [.. devices
            .Where(d => string.Equals(d.Id, deviceClass, StringComparison.OrdinalIgnoreCase) ||
                        d.Id.StartsWith(deviceClass + ".", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(d => d.IsDiscrete)
            .ThenBy(d => d.Id, StringComparer.OrdinalIgnoreCase)];
    }

    // Composite selections (AUTO:…, HETERO:…, MULTI:…) name several devices.
    private static bool IsComposite(string? declaredDevice) => declaredDevice?.Contains(':') == true;

    // "GPU.1" → "GPU"; none declared → OpenVINO's default device.
    private static string DeviceClass(string? declaredDevice) => (declaredDevice ?? OvDefaultDevice).Split('.')[0];

    // ── Loading ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Loads <paramref name="info"/> for its declared EP, on <paramref name="device"/> when
    ///  given (else the declared one), caching compiled models in <paramref name="cacheDir"/>
    ///  when given (OpenVINO only).
    /// </summary>
    /// <exception cref="InvalidOperationException">The model's EP is not available.</exception>
    public static Model LoadModel(OnnxGenAiModelInfo info, string? device, string? cacheDir)
    {
        if (!TryEnsureAvailable(info.ExecutionProvider, out var error))
            throw new InvalidOperationException(error);

        using var config = new Config(info.Folder);
        if (info.ExecutionProvider is { } provider && Is(provider, OpenVino))
        {
            // Overrides only these options; the model's own (e.g. enable_causallm) stay in effect.
            if (!string.IsNullOrEmpty(device))
                config.SetProviderOption(provider, DeviceTypeOption, device);
            if (TryCreateDirectory(cacheDir))
                config.SetProviderOption(provider, CacheDirOption, cacheDir);
        }
        return new Model(config);
    }

    private static bool TryCreateDirectory([NotNullWhen(true)] string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            Directory.CreateDirectory(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;   // the cache is an optimization only
        }
    }
}
