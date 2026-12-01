using StreamKeepr.Infrastructure.Catalogs;
using StreamKeepr.Infrastructure.Twitch;

namespace StreamKeepr.Infrastructure.Emotes;

internal sealed record EmoteCatalogItem(
    string Provider, EmoteCatalogEntry Entry, EmoteImageSet Image);

internal sealed record EmoteCatalogResult(
    bool Available,
    bool Stale,
    DateTimeOffset? FetchedAt,
    IReadOnlyList<EmoteCatalogItem> Entries)
{
    public static EmoteCatalogResult Unavailable { get; } = new(false, false, null, []);
}

/// <summary>
/// Aggregates enabled provider catalogs. Global refreshes start before channel-ID resolution so
/// a slow resolver cannot keep a cold global catalog from being fetched inside the shared
/// three-second budget; channel scopes start once an ID is known. Global catalogs are cached
/// once per provider and channel catalogs once per provider and channel ID, both for five
/// minutes by the shared <see cref="CatalogCache{T}"/>. A failed refresh serves that scope's
/// cached catalog when one exists and otherwise leaves the scope out. This service keeps only
/// provider composition, ordering, dedupe, and payload normalization.
/// </summary>
internal sealed class EmoteCatalogService
{
    public static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan ProviderTimeout = TimeSpan.FromSeconds(3);

    private const int ChannelCacheLimit = 128;

    private readonly IEnumerable<IEmoteProvider> _providers;
    private readonly ITwitchUserIdResolver _resolver;
    private readonly IEmoteProviderSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger<EmoteCatalogService> _logger;

    // The global cache is bounded by the provider count; channel entries get an explicit cap.
    private readonly CatalogCache<EmoteCatalogEntry> _globalCatalogs;
    private readonly CatalogCache<EmoteCatalogEntry> _channelCatalogs;

    public EmoteCatalogService(
        IEnumerable<IEmoteProvider> providers,
        ITwitchUserIdResolver resolver,
        IEmoteProviderSettings settings,
        TimeProvider clock,
        ILogger<EmoteCatalogService> logger)
    {
        _providers = providers;
        _resolver = resolver;
        _settings = settings;
        _clock = clock;
        _logger = logger;
        _globalCatalogs = new(clock, CacheTtl, CatalogCache<EmoteCatalogEntry>.Unbounded);
        _channelCatalogs = new(clock, CacheTtl, ChannelCacheLimit);
    }

    public async Task<EmoteCatalogResult> GetCatalogAsync(string login, CancellationToken ct)
    {
        // Enablement is an app setting (ADR-0011 addendum); a disabled provider is never called.
        IEmoteProvider[] enabled = _providers.Where(provider => _settings.IsEnabled(provider.Id)).ToArray();
        if (enabled.Length == 0)
            return EmoteCatalogResult.Unavailable;

        // One shared budget covers the whole provider fan-out and the channel-ID lookup.
        using var budget = new CatalogBudget(_clock, ProviderTimeout, ct);
        CancellationToken work = budget.Token;

        // Start every global refresh before resolution. A slow resolver then cannot consume the
        // budget before a cold global catalog has started fetching (REQ-012).
        Task<CatalogScope<EmoteCatalogEntry>?>[] globalTasks = enabled
            .Select(provider => RefreshGlobalAsync(provider, work, ct))
            .ToArray();

        string? channelId;
        try
        {
            channelId = await ResolveChannelAsync(login, work, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller left. Observe the refreshes already in flight, then propagate.
            await ObserveAsync(globalTasks);
            throw;
        }

        Task<CatalogScope<EmoteCatalogEntry>?>[] channelTasks = channelId is null
            ? []
            : enabled
                .Select(provider => RefreshChannelAsync(provider, channelId, work, ct))
                .ToArray();

        // Wait for both sets before reading either result, so caller cancellation never leaves
        // a started refresh unobserved.
        await ObserveAsync([.. globalTasks, .. channelTasks]);
        CatalogScope<EmoteCatalogEntry>?[] globals = await Task.WhenAll(globalTasks);
        CatalogScope<EmoteCatalogEntry>?[] channels = await Task.WhenAll(channelTasks);

        var entries = new List<EmoteCatalogItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var served = new List<CatalogScope<EmoteCatalogEntry>>(enabled.Length * 2);

        for (int index = 0; index < enabled.Length; index++)
        {
            IEmoteProvider provider = enabled[index];

            // Channel before global within a provider; providers in registration order.
            foreach (CatalogScope<EmoteCatalogEntry>? scope in new[]
            {
                channelId is null ? null : channels[index],
                globals[index],
            })
            {
                if (scope is null)
                    continue;

                served.Add(scope);
                foreach (EmoteCatalogEntry entry in scope.Entries)
                {
                    if (!seen.Add(entry.Code))
                        continue;

                    entries.Add(new EmoteCatalogItem(
                        provider.Id, entry, provider.GetImageSet(entry)));
                }
            }
        }

        return CatalogScope.Rollup(served) is { } freshness
            ? new EmoteCatalogResult(true, freshness.Stale, freshness.FetchedAt, entries)
            : EmoteCatalogResult.Unavailable;
    }

    private static Task ObserveAsync(IEnumerable<Task> tasks) =>
        Task.WhenAll(tasks).ContinueWith(
            static _ => { },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private async Task<string?> ResolveChannelAsync(
        string login, CancellationToken work, CancellationToken callerCt)
    {
        if (string.IsNullOrWhiteSpace(login))
            return null;

        try
        {
            return await _resolver.ResolveAsync(login, work);
        }
        catch (OperationCanceledException exception) when (!callerCt.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Emote channel ID resolution timed out for {Login}; serving global emotes only: {Reason}",
                login,
                CatalogFailure.Describe(exception).Reason);
            return null;
        }
    }

    private Task<CatalogScope<EmoteCatalogEntry>?> RefreshGlobalAsync(
        IEmoteProvider provider, CancellationToken work, CancellationToken callerCt) =>
        _globalCatalogs.GetAsync(
            provider.Id,
            async token => Normalize(await provider.GetGlobalAsync(token)),
            work,
            callerCt,
            exception => LogRefreshFailure(provider, "global", null, exception));

    private Task<CatalogScope<EmoteCatalogEntry>?> RefreshChannelAsync(
        IEmoteProvider provider,
        string channelId,
        CancellationToken work,
        CancellationToken callerCt) =>
        _channelCatalogs.GetAsync(
            $"{provider.Id}:{channelId}",
            async token => Normalize(await provider.GetChannelAsync(channelId, token)),
            work,
            callerCt,
            exception => LogRefreshFailure(provider, "channel", channelId, exception));

    private void LogRefreshFailure(
        IEmoteProvider provider, string scope, string? channelId, Exception exception)
    {
        (int? httpStatus, string reason) = CatalogFailure.Describe(exception);

        // ChannelId and HttpStatus stay null rather than "global"/"none" so sinks can filter
        // on real IDs and numeric statuses; Scope already says which catalog failed.
        _logger.LogWarning(
            exception,
            "Emote catalog refresh failed for {ProviderId} {Scope} emotes " +
            "(channel {ChannelId}, HTTP {HttpStatus}): {Reason}",
            provider.Id,
            scope,
            channelId,
            httpStatus,
            reason);
    }

    private static IReadOnlyList<EmoteCatalogEntry> Normalize(
        IEnumerable<EmoteCatalogEntry> entries) =>
        entries
            .Where(EmoteCatalogRules.IsUsable)
            .Take(EmoteCatalogRules.MaxEntriesPerCatalog)
            .ToArray();
}
