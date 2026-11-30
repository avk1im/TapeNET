namespace AiNET;

/// <summary>
/// Default implementation of <see cref="IAiProviderCatalog"/>.
/// Thread-safe for concurrent reads; registration is expected at startup.
/// </summary>
public sealed class AiProviderCatalog : IAiProviderCatalog
{
    private readonly List<IAiProvider> _providers = [];
    private readonly object _lock = new();

    /// <inheritdoc/>
    public IReadOnlyList<IAiProvider> Providers
    {
        get
        {
            lock (_lock)
                return [.. _providers];
        }
    }

    /// <inheritdoc/>
    public void Register(IAiProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (_lock)
            _providers.Add(provider);
    }

    /// <inheritdoc/>
    public IAiProvider? Find(AiProviderKind kind)
    {
        lock (_lock)
            return _providers.FirstOrDefault(p => p.Descriptor.Kind == kind);
    }

    // ── Factory ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a catalog pre-populated with all built-in provider adapters.
    /// </summary>
    public static AiProviderCatalog CreateDefault() => CreateDefault(AiCapabilities.None);

    /// <summary>
    /// Creates a catalog with the built-in provider adapters that offer <b>all</b>
    ///  of the <paramref name="required"/> capabilities, e.g. <see cref="AiCapabilities.Chat"/>
    ///  for a host that has no use for an embeddings-only provider.
    /// </summary>
    public static AiProviderCatalog CreateDefault(AiCapabilities required)
    {
        IAiProvider[] providers =
        [
            new Providers.OllamaProvider(),
            new Providers.LmStudioProvider(),
            new Providers.OvmsProvider(),
            new Providers.OnnxProvider(),
            new Providers.OnnxGenAiProvider(),
            new Providers.OpenAiCompatibleProvider(),
            new Providers.OpenAiProvider(),
            new Providers.AzureOpenAiProvider(),
            new Providers.AnthropicProvider(),
        ];

        var catalog = new AiProviderCatalog();
        foreach (var provider in providers.Where(p => p.Descriptor.Capabilities.HasFlag(required)))
            catalog.Register(provider);
        return catalog;
    }
}
