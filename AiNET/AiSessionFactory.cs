using System.Diagnostics;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiNET;


/// <summary>
/// Entry point for creating an <see cref="IAiSession"/>.
/// Runs the full discovery → selection → smoke-test flow described in
/// the design doc §2.5.
/// </summary>
public static class AiSessionFactory
{
    /// <summary>
    /// Discovers available providers, presents a selection UI (via
    /// <paramref name="interaction"/>), and returns a ready-to-use
    /// <see cref="IAiSession"/>.
    /// </summary>
    /// <param name="autouseLast">Try and reuse the last-used provider specified
    /// by <paramref name="preferences"/> if available.</param>
    /// <param name="catalog">Registry of all provider adapters.</param>
    /// <param name="interaction">
    /// Host-supplied UI callbacks for status reporting, provider selection,
    /// and credential prompting.
    /// </param>
    /// <param name="preferences">
    /// Persisted user preferences that may shortcut the interactive flow
    /// (e.g. <see cref="AiProviderPreferences.AutoUseIfSingle"/>).
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="logger">Optional logger; uses <see cref="NullLogger"/> if omitted.</param>
    /// <param name="secretStore">
    /// Optional persistent credential store. When supplied, previously saved
    ///  API keys are reused (avoiding a prompt on every launch) and newly
    ///  verified keys are written back. Pass <c>null</c> to keep keys
    ///  in-memory for the session only.
    /// </param>
    /// <returns>
    /// A live <see cref="IAiSession"/>, or <c>null</c> if the user
    /// cancelled or all providers are unavailable.
    /// </returns>
    public static async Task<IAiSession?> BuildAsync(
        bool autouseLast,
        IAiProviderCatalog catalog,
        IAiInteraction interaction,
        AiProviderPreferences preferences,
        CancellationToken ct,
        ILogger? logger = null,
        IAiSecretStore? secretStore = null,
        IAiProviderRegistry? registry = null)
    {
        logger ??= NullLogger.Instance;
        AiProviderConfig? config = null;
        IAiProvider? provider = null;

        // ── 1. Report status ────────────────────────────────────────────────
        await interaction.ShowStatusAsync("Discovering AI providers…", ct);

        // ── 2. First of all, check if the preferred provider / model can be used right away ─────────
        if (autouseLast &&
            preferences.LastProviderKind is { } providerKind && preferences.LastEndpoint is { } endpoint)
        {
            provider = catalog.Find(providerKind);
            if (provider != null)
            {
                var chatModelId = preferences.LastChatModelId;
                var embeddingModelId = preferences.LastEmbeddingModelId;

                // Reuse a previously stored key, otherwise the probe below is
                //  guaranteed to fail for any provider that requires one.
                var storedKey = secretStore?.Load(AiSecretKey.For(providerKind, endpoint));

                config = new AiProviderConfig(
                    provider.Descriptor,
                    endpoint,
                    ApiKey: storedKey,
                    ChatModelId: chatModelId,
                    EmbeddingModelId: embeddingModelId);
                logger.LogInformation(
                    "Probing the last-used provider '{Provider}' / chat model '{ChatModel}' / embedding model '{EmbeddingModel}'…",
                    provider.Descriptor.DisplayName, chatModelId, embeddingModelId);

                // Probe the last-used provider defined by 'config':
                var probeResult = await provider.ProbeAsync(config.Endpoint, config.ApiKey, ct);
                if (probeResult.IsHealthy)
                {
                    // Guard against a saved model id the provider no longer offers
                    //  (e.g. after a service renames or retires a model, or a device
                    //  variant changes; see AiChatModelId.Match).
                    //  Falling back to a discovered model beats failing on first use.
                    if (chatModelId is not null &&
                        probeResult.DiscoveredChatModels.Count > 0 &&
                        !probeResult.DiscoveredChatModels.Contains(chatModelId))
                    {
                        var replacement = AiChatModelId.Match(chatModelId, probeResult.DiscoveredChatModels)
                                          ?? probeResult.DiscoveredChatModels[0];
                        logger.LogWarning(
                            "Last-used chat model '{ChatModel}' is no longer offered by '{Provider}' — falling back to '{Replacement}'.",
                            chatModelId, provider.Descriptor.DisplayName, replacement);
                        config = config with { ChatModelId = replacement };
                    }

                    logger.LogInformation(
                        "Last-used provider '{Provider}' is healthy — skipping discovery.",
                        provider.Descriptor.DisplayName);
                    // we'll skip steps 3-5 -> go straight to credential prompting and verification (step 6)
                }
                else
                {
                    var errDetail = probeResult.ErrorMessage ?? "connection failed";
                    logger.LogWarning(
                        "Last-used provider '{Provider}' is not healthy: {Error} — proceeding with full discovery.",
                        provider.Descriptor.DisplayName, errDetail);
                    config = null;
                    provider = null; // fall back to full discovery flow
                }
            }
        }

        if (config is null || provider is null)
        {
            // ── 3. Run discovery (parallel, with per-provider progress) ─────────
            // The provider registry, when supplied, is authoritative; the legacy
            //  flat LAN host list is only a fallback.
            var lanHosts = registry is null ? new LanHostsRegistry().GetAll() : [];

            var options = new AiProviderDiscoveryOptions(
                ProbeLocalhost: true,
                LanEndpoints: lanHosts.Count > 0 ? lanHosts : null,
                CheckEnvironmentVariables: true,
                SecretStore: secretStore,
                Registry: registry,
                KnownCloudEndpoints: preferences.LastEndpoint is { } lastEp &&
                                     preferences.LastProviderKind is { } lastKind
                    ? new Dictionary<AiProviderKind, Uri> { [lastKind] = lastEp }
                    : null);

            var discovery = new AiProviderDiscovery(catalog, logger);
            var probes = await discovery.DiscoverAsync(
                options, ct,
                onProviderDiscovering: (name, token) =>
                    interaction.ShowProviderDiscoveryAsync(name, token));

            logger.LogDebug("Discovery completed: {Total} probe(s), {Healthy} healthy.",
                probes.Count, probes.Count(p => p.IsHealthy));

            // ── 4. Select provider ──────────────────────────────────────────────

            var healthy = probes.Where(p => p.IsHealthy).ToList();

            if (healthy.Count == 1 && preferences.AutoUseIfSingle)
            {
                // Auto-use the single healthy provider
                var probe = healthy[0];
#pragma warning disable CA1826 // Do not use Enumerable methods on indexable collections -- or default case!
                var modelId = probe.DiscoveredChatModels.FirstOrDefault();
                config = new AiProviderConfig(
                    probe.Descriptor,
                    probe.Endpoint,
                    ApiKey: null,
                    ChatModelId: modelId,
                    EmbeddingModelId: probe.DiscoveredEmbeddingModels.FirstOrDefault());
#pragma warning restore CA1826 // Do not use Enumerable methods on indexable collections
                logger.LogInformation(
                    "Auto-selected single healthy provider '{Provider}' with model '{Model}'.",
                    probe.Descriptor.DisplayName, modelId);
            }
            else
            {
                // Let the user choose
                config = await interaction.ChooseProviderAsync(probes, ct);
                if (config is null)
                {
                    logger.LogInformation("User cancelled provider selection — AI unavailable.");
                    return null;
                }
                else if (config.IsNone)
                {
                    logger.LogInformation("User selected 'No provider' — AI unavailable.");
                    return null;
                }
            }

            // ── 5. Resolve the provider adapter ────────────────────────────────
            provider = catalog.Find(config.Descriptor.Kind);
            if (provider is null)
            {
                logger.LogError("No provider registered for kind '{Kind}'.", config.Descriptor.Kind);
                return null;
            }
        } // if (config is null || provider is null)

        Debug.Assert(config is not null, "Config should have been set by provider selection or auto-reuse.");
        Debug.Assert(provider is not null, "Provider should have been resolved from catalog or auto-reuse.");

        return await BuildFromConfigAsync(config, catalog, interaction, ct, logger, secretStore);
    }

    /// <summary>
    /// Silently restores the provider / model persisted in <paramref name="preferences"/>:
    ///  probes it with any stored credential and builds a session when healthy.
    ///  Never prompts the user.
    /// </summary>
    /// <returns>
    /// A live <see cref="IAiSession"/>, or <c>null</c> when nothing is stored or
    ///  the stored provider is unavailable, unhealthy, or lacks a stored key.
    /// </returns>
    public static async Task<IAiSession?> TryRestoreAsync(
        IAiProviderCatalog catalog,
        AiProviderPreferences preferences,
        CancellationToken ct,
        ILogger? logger = null,
        IAiSecretStore? secretStore = null)
    {
        logger ??= NullLogger.Instance;
        if (preferences.LastProviderKind is not { } kind || preferences.LastEndpoint is not { } endpoint)
            return null;

        var provider = catalog.Find(kind);
        if (provider is null)
            return null;

        var apiKey = secretStore?.Load(AiSecretKey.For(kind, endpoint));
        if (provider.Descriptor.RequiresApiKey && string.IsNullOrEmpty(apiKey))
        {
            logger.LogWarning("Stored provider '{Provider}' has no stored key.", provider.Descriptor.DisplayName);
            return null;
        }

        AiProviderProbeResult probe;
        try
        {
            probe = await provider.ProbeAsync(endpoint, apiKey, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Probing stored provider '{Provider}' failed.", provider.Descriptor.DisplayName);
            return null;
        }

        if (!probe.IsHealthy)
        {
            logger.LogWarning("Stored provider '{Provider}' is not healthy: {Error}",
                provider.Descriptor.DisplayName, probe.ErrorMessage ?? "connection failed");
            return null;
        }

        // The stored model must still be offered; otherwise the selection no longer works.
        //  A changed variant of it (e.g. its device) is fine; see AiChatModelId.Match.
        var chatModelId = preferences.LastChatModelId;
        if (chatModelId is not null && probe.DiscoveredChatModels.Count > 0 &&
            !probe.DiscoveredChatModels.Contains(chatModelId))
        {
            if (AiChatModelId.Match(chatModelId, probe.DiscoveredChatModels) is not { } match)
            {
                logger.LogWarning("Stored chat model '{ChatModel}' is no longer offered by '{Provider}'.",
                    chatModelId, provider.Descriptor.DisplayName);
                return null;
            }

            logger.LogInformation("Stored chat model '{ChatModel}' is now offered as '{Match}' by '{Provider}'.",
                chatModelId, match, provider.Descriptor.DisplayName);
            chatModelId = match;
        }

        var config = new AiProviderConfig(
            provider.Descriptor, endpoint, apiKey, chatModelId, preferences.LastEmbeddingModelId);

        logger.LogInformation("Restored stored provider '{Provider}'.", config.DisplayLabel);
        return new AiSession(catalog, config,
            provider.CreateChatClient(config), provider.CreateEmbeddingGenerator(config));
    }

    /// <summary>
    /// Builds a session for an explicitly chosen provider configuration, e.g. one
    ///  selected by the user in a provider-management UI. Skips discovery and
    ///  selection; prompts for credentials when required and verifies them.
    /// </summary>
    /// <returns>
    /// A live <see cref="IAiSession"/>, or <c>null</c> if the user cancelled the
    ///  credential prompt or the provider could not be reached.
    /// </returns>
    public static async Task<IAiSession?> BuildFromConfigAsync(
        AiProviderConfig config,
        IAiProviderCatalog catalog,
        IAiInteraction interaction,
        CancellationToken ct,
        ILogger? logger = null,
        IAiSecretStore? secretStore = null)
    {
        logger ??= NullLogger.Instance;
        if (config.IsNone)
            return null;

        var provider = catalog.Find(config.Descriptor.Kind);
        if (provider is null)
        {
            logger.LogError("No provider registered for kind '{Kind}'.", config.Descriptor.Kind);
            return null;
        }

        // ── 6. Prompt for credentials and verify — retry until valid or cancelled ──
        //  We loop here so that a failed API-key / bad-endpoint can be corrected
        //  without restarting the whole selection flow.
        while (true)
        {
            // Prompt for API key if required and not yet present. Try the
            //  persistent store first so a returning user is not re-prompted.
            if (config.Descriptor.RequiresApiKey && string.IsNullOrEmpty(config.ApiKey))
            {
                var secretKey = AiSecretKey.For(config);
                var stored    = secretStore?.Load(secretKey);

                if (!string.IsNullOrEmpty(stored))
                {
                    logger.LogDebug("Reusing stored credential for '{Provider}'.",
                        config.Descriptor.DisplayName);
                    config = config with { ApiKey = stored };
                }
                else
                {
                    var key = await interaction.PromptApiKeyAsync(config.Descriptor, ct);
                    if (key is null)
                    {
                        logger.LogInformation("User cancelled API key prompt — AI unavailable.");
                        return null;
                    }
                    config = config with { ApiKey = key };
                }
            }

            // Verify the credentials with a lightweight probe
            await interaction.ShowStatusAsync($"Verifying {config.DisplayLabel}…", ct);
            var verify = await provider.ProbeAsync(config.Endpoint, config.ApiKey, ct);

            if (verify.IsHealthy)
            {
                // Persist the working key so the next launch starts silently.
                if (config.Descriptor.RequiresApiKey && !string.IsNullOrEmpty(config.ApiKey))
                {
                    try
                    {
                        secretStore?.Save(AiSecretKey.For(config), config.ApiKey);
                    }
                    catch (Exception ex)
                    {
                        // A failed save must never block an otherwise-working session.
                        logger.LogWarning(ex, "Could not persist the credential for '{Provider}'.",
                            config.Descriptor.DisplayName);
                    }
                }
                break;   // credentials accepted — fall through to session creation
            }

            // Probe failed — report and decide whether to retry
            var errDetail = verify.ErrorMessage ?? "connection failed";
            logger.LogWarning("Credential verification failed for '{Provider}': {Error}",
                config.DisplayLabel, errDetail);
            await interaction.ShowWarningAsync(
                $"Could not connect to {config.DisplayLabel}: {errDetail}", ct);

            // Only re-prompting for a rejected key can help. A network or
            //  endpoint failure would just loop, so bail out instead.
            if (!config.Descriptor.RequiresApiKey || !verify.IsAuthFailure)
            {
                logger.LogInformation("Failure is not credential-related — AI unavailable.");
                return null;
            }

            // The stored key was rejected — discard it so we do not reuse it.
            secretStore?.Delete(AiSecretKey.For(config));
            config = config with { ApiKey = null };   // force re-prompt on next iteration
        }

        // ── 7. Build the session ────────────────────────────────────────────
        var chatClient = provider.CreateChatClient(config);
        var embeddingGenerator = provider.CreateEmbeddingGenerator(config);

        logger.LogInformation(
            "AI session created for '{Provider}' (chat={HasChat}, embeddings={HasEmbed}).",
            config.Descriptor.DisplayName, chatClient is not null, embeddingGenerator is not null);

        return new AiSession(catalog, config, chatClient, embeddingGenerator);
    }

    // ── Convenience overload: builds the default catalog ───────────────────

    /// <summary>
    /// Builds the default <see cref="AiProviderCatalog"/> containing all
    /// built-in providers and the platform-default credential store, then runs
    /// <see cref="BuildAsync"/>.
    /// </summary>
    public static Task<IAiSession?> BuildAsync(
        IAiInteraction interaction,
        AiProviderPreferences preferences,
        CancellationToken ct,
        ILogger? logger = null) =>
        BuildAsync(autouseLast: false, AiProviderCatalog.CreateDefault(), interaction, preferences,
                   ct, logger, AiSecretStore.CreateDefault());
}
