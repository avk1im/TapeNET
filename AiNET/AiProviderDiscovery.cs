using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiNET;


/// <summary>
/// Default implementation of <see cref="IAiProviderDiscovery"/>.
/// Probes each endpoint concurrently (one task per endpoint/provider
/// combination) and collects the results.
/// </summary>
public sealed class AiProviderDiscovery(IAiProviderCatalog catalog, ILogger? logger = null)
    : IAiProviderDiscovery
{
    // ── Well-known environment variable names ────────────────────────────────
    private const string EnvOpenAiApiKey         = "OPENAI_API_KEY";
    private const string EnvAzureOpenAiApiKey   = "AZURE_OPENAI_API_KEY";
    private const string EnvAzureOpenAiEndpoint = "AZURE_OPENAI_ENDPOINT";
    private const string EnvAnthropicApiKey     = "ANTHROPIC_API_KEY";

    private static readonly TimeSpan DefaultPerProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    /// <inheritdoc/>
    public async Task<IReadOnlyList<AiProviderProbeResult>> DiscoverAsync(
        AiProviderDiscoveryOptions options, CancellationToken ct,
        Func<string, CancellationToken, Task>? onProviderDiscovering = null)
    {
        var timeout = options.PerProbeTimeout == TimeSpan.Zero
            ? DefaultPerProbeTimeout
            : options.PerProbeTimeout;

        var tasks = new List<Task<AiProviderProbeResult?>>();

        // Local helper: reports progress then starts the probe task.
        Task<AiProviderProbeResult?> Probe(IAiProvider provider, Uri ep, string? apiKey,
                                           string? epLabel = null)
        {
            // Fire-and-forget the progress notification (best-effort; never blocks discovery).
            if (onProviderDiscovering is not null)
            {
                // For LAN probes include the host so each entry is distinguishable.
                var label = epLabel is not null
                    ? $"{provider.Descriptor.DisplayName} @ {epLabel}"
                    : provider.Descriptor.DisplayName;
                _ = onProviderDiscovering(label, ct);
            }

            return ProbeWithTimeoutAsync(provider, ep, apiKey, timeout, ct);
        }

        // ── Registry-driven filtering ───────────────────────────────────────
        //  When a registry is supplied it decides which kinds may be probed at
        //  all. Kinds absent from the registry are allowed through, so a newly
        //  added provider is never silently invisible before it is seeded.
        var registryEntries = options.Registry?.Entries;
        var disabledKinds = registryEntries is null
            ? []
            : registryEntries
                .Where(e => e.IsBuiltIn && !e.IsEnabled)
                .Select(e => e.Kind)
                .ToHashSet();

        bool IsEnabled(AiProviderKind kind) => !disabledKinds.Contains(kind);

        // Built-in endpoint overrides by kind (e.g. Ollama moved to another port,
        //  an Azure resource URL, or a LAN address for the generic provider).
        var builtInOverrides = registryEntries is null
            ? []
            : registryEntries
                .Where(e => e.IsBuiltIn && e.Endpoint is not null)
                .ToDictionary(e => e.Kind, e => e.Endpoint!);

        Uri? BuiltInEndpoint(AiProviderDescriptor descriptor) =>
            builtInOverrides.TryGetValue(descriptor.Kind, out var ov) ? ov : descriptor.DefaultEndpoint;

        // ── Localhost probes ─────────────────────────────────────────────────
        //  Also covers built-in non-cloud providers the user has given an
        //  endpoint (e.g. the generic OpenAI-compatible provider).
        if (options.ProbeLocalhost)
        {
            foreach (var provider in catalog.Providers)
            {
                var descriptor = provider.Descriptor;
                var ep = BuiltInEndpoint(descriptor);
                if (ep is null || descriptor.Location == AiProviderLocation.Cloud)
                    continue;
                if (descriptor.Location != AiProviderLocation.Local &&
                    !builtInOverrides.ContainsKey(descriptor.Kind))
                    continue;
                if (!IsEnabled(descriptor.Kind))
                    continue;

                tasks.Add(Probe(provider, ep, apiKey: null));
            }
        }

        // ── LAN endpoint probes ──────────────────────────────────────────────
        //  Prefer the registry: it carries per-entry kind, enabled state and
        //  priority order, whereas LanEndpoints is a bare URI list.
        if (registryEntries is not null)
        {
            foreach (var entry in registryEntries.Where(e => !e.IsBuiltIn && e.IsEnabled))
            {
                var provider = catalog.Find(entry.Kind);
                var ep       = entry.ResolveEndpoint(provider?.Descriptor);
                if (provider is null || ep is null)
                    continue;

                var epLabel = EndpointLabel(ep);
                tasks.Add(Probe(provider, ep, apiKey: null, epLabel));
            }
        }
        else if (options.LanEndpoints is { Count: > 0 })
        {
            // For each LAN URI, probe every OpenAI-compatible and Ollama provider
            var lanProviders = catalog.Providers
                .Where(p => p.Descriptor.Location == AiProviderLocation.LocalNetwork ||
                            p.Descriptor.Kind == AiProviderKind.OpenAiCompatible)
                .ToList();

            foreach (var ep in options.LanEndpoints)
            {
                // Use host:port as the label so each LAN entry is distinguishable in logs.
                var epLabel = EndpointLabel(ep);
                foreach (var provider in lanProviders)
                    tasks.Add(Probe(provider, ep, apiKey: null, epLabel));
            }
        }

        // ── Environment-variable-based providers ─────────────────────────────
        //  Tracks which cloud kinds were already queued so the stored-credential
        //  sweep below does not probe the same provider twice.
        var queuedCloudKinds = new HashSet<AiProviderKind>();

        if (options.CheckEnvironmentVariables)
        {
            // OpenAI
            var openAiKey = Environment.GetEnvironmentVariable(EnvOpenAiApiKey);
            if (!string.IsNullOrEmpty(openAiKey) && IsEnabled(AiProviderKind.OpenAi))
            {
                var provider = catalog.Find(AiProviderKind.OpenAi);
                if (provider?.Descriptor.DefaultEndpoint is { } ep)
                {
                    tasks.Add(Probe(provider, ep, openAiKey));
                    queuedCloudKinds.Add(AiProviderKind.OpenAi);
                }
            }

            // Anthropic
            var anthropicKey = Environment.GetEnvironmentVariable(EnvAnthropicApiKey);
            if (!string.IsNullOrEmpty(anthropicKey) && IsEnabled(AiProviderKind.Anthropic))
            {
                var provider = catalog.Find(AiProviderKind.Anthropic);
                if (provider?.Descriptor.DefaultEndpoint is { } ep)
                {
                    tasks.Add(Probe(provider, ep, anthropicKey));
                    queuedCloudKinds.Add(AiProviderKind.Anthropic);
                }
            }

            // Azure OpenAI
            var azureKey = Environment.GetEnvironmentVariable(EnvAzureOpenAiApiKey);
            var azureEpStr = Environment.GetEnvironmentVariable(EnvAzureOpenAiEndpoint);
            if (!string.IsNullOrEmpty(azureKey) && !string.IsNullOrEmpty(azureEpStr) &&
                IsEnabled(AiProviderKind.AzureOpenAi) &&
                Uri.TryCreate(azureEpStr, UriKind.Absolute, out var azureEp))
            {
                var provider = catalog.Find(AiProviderKind.AzureOpenAi);
                if (provider is not null)
                {
                    tasks.Add(Probe(provider, azureEp, azureKey));
                    queuedCloudKinds.Add(AiProviderKind.AzureOpenAi);
                }
            }
        }

        // ── Cloud providers with a previously stored credential ──────────────
        //  Lets a returning user's configured cloud provider reappear in the
        //  picker without any environment variable being set.
        if (options.SecretStore is { } store)
        {
            foreach (var provider in catalog.Providers)
            {
                var descriptor = provider.Descriptor;
                if (descriptor.Location != AiProviderLocation.Cloud ||
                    queuedCloudKinds.Contains(descriptor.Kind) ||
                    !IsEnabled(descriptor.Kind))
                {
                    continue;
                }

                // Azure has no fixed endpoint — use the user's override, else a caller-supplied one.
                var ep = BuiltInEndpoint(descriptor);
                if (ep is null &&
                    options.KnownCloudEndpoints?.TryGetValue(descriptor.Kind, out var knownEp) == true)
                {
                    ep = knownEp;
                }
                if (ep is null) continue;

                var storedKey = store.Load(AiSecretKey.For(descriptor.Kind, ep));
                if (string.IsNullOrEmpty(storedKey)) continue;

                tasks.Add(Probe(provider, ep, storedKey));
                queuedCloudKinds.Add(descriptor.Kind);
            }
        }

        // ── Await all probes ─────────────────────────────────────────────────
        var results = await Task.WhenAll(tasks);

        var discovered = results
            .Where(r => r is not null)
            .Select(r => r!);

        // Present results in the user's configured priority order. Kinds the
        //  registry does not know about sort last but keep their relative order.
        if (registryEntries is not null)
        {
            var priority = registryEntries
                .Select((e, i) => (e.Kind, Index: i))
                .GroupBy(x => x.Kind)
                .ToDictionary(g => g.Key, g => g.Min(x => x.Index));

            discovered = discovered.OrderBy(
                r => priority.TryGetValue(r.Descriptor.Kind, out var i) ? i : int.MaxValue);
        }

        return [.. discovered];
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Distinguishes several entries of one kind in progress labels:
    ///  host[:port] for network endpoints, the local path for <c>file://</c> ones.
    /// </summary>
    private static string EndpointLabel(Uri ep) =>
        ep.IsFile ? ep.LocalPath
        : ep.IsDefaultPort ? ep.Host
        : $"{ep.Host}:{ep.Port}";

    private async Task<AiProviderProbeResult?> ProbeWithTimeoutAsync(
        IAiProvider provider,
        Uri endpoint,
        string? apiKey,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);

        try
        {
            return await provider.ProbeAsync(endpoint, apiKey, linked.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TaskCanceledException)
        {
            _logger.LogDebug("Probe timed out for {Provider} at {Endpoint}.",
                provider.Descriptor.DisplayName, endpoint);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Probe failed for {Provider} at {Endpoint}.",
                provider.Descriptor.DisplayName, endpoint);
            return null;
        }
    }
}
