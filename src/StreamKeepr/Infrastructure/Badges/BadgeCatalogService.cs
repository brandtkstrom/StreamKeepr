using StreamKeepr.Infrastructure.Catalogs;
using StreamKeepr.Infrastructure.Twitch;

namespace StreamKeepr.Infrastructure.Badges;

/// <summary>The badge catalog scopes and the freshness of the copies that served them.</summary>
internal sealed record BadgeCatalogResult(
    bool Available,
    bool Stale,
    DateTimeOffset? FetchedAt,
    IReadOnlyList<BadgeCatalogEntry> Global,
    IReadOnlyList<BadgeCatalogEntry> Channel)
{
    public static BadgeCatalogResult Unavailable { get; } = new(false, false, null, [], []);
}

/// <summary>
/// Caches Twitch's global badge catalog once and each channel's catalog by broadcaster ID for an
/// hour through the shared <see cref="CatalogCache{T}"/>. Every cache key has its own in-flight
/// refresh, stale fallback, and failure boundary, so one scope failing never discards the
/// other's catalog. A failure with no cache leaves that scope empty and never surfaces as an
/// error. Badge failures never affect chat, emotes, capture, recording, or health. The provider
/// seam is not shared with emotes: badges are not emotes (ADR-0011).
/// </summary>
internal sealed class BadgeCatalogService
{
    /// <summary>Badges change rarely; an hour keeps the app off Helix without visible drift.</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(60);

    /// <summary>Each scope refresh and the channel-ID lookup gets its own budget of this length.</summary>
    public static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(3);

    /// <summary>One channel catalog is small; this only bounds an unbounded recording library.</summary>
    private const int ChannelCacheLimit = 256;

    private const string GlobalKey = "global";

    private static readonly IReadOnlyList<BadgeCatalogEntry> NoEntries = [];

    private readonly IBadgeSource _source;
    private readonly ITwitchUserIdResolver _resolver;
    private readonly TimeProvider _clock;
    private readonly ILogger<BadgeCatalogService> _logger;
    private readonly CatalogCache<BadgeCatalogEntry> _global;
    private readonly CatalogCache<BadgeCatalogEntry> _channels;

    public BadgeCatalogService(
        IBadgeSource source,
        ITwitchUserIdResolver resolver,
        TimeProvider clock,
        ILogger<BadgeCatalogService> logger)
    {
        _source = source;
        _resolver = resolver;
        _clock = clock;
        _logger = logger;
        _global = new(clock, CacheTtl, capacity: 1);
        _channels = new(clock, CacheTtl, ChannelCacheLimit);
    }

    /// <summary>
    /// Returns the global and channel scopes for a recording's channel login. A blank or
    /// unresolved login is not an error: the result carries the global catalog and no channel one.
    /// </summary>
    public async Task<BadgeCatalogResult> GetCatalogAsync(string login, CancellationToken ct)
    {
        // Every scope gets its own three-second budget, so one slow dependency cannot cancel
        // another. The global refresh starts before resolution so both make progress together.
        Task<CatalogScope<BadgeCatalogEntry>?> globalTask = RefreshAsync(
            _global, GlobalKey, "global", null, ct, _source.GetGlobalAsync);

        string? channelId;
        try
        {
            channelId = await ResolveChannelAsync(login, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller left. Observe the refresh already in flight, then propagate.
            await Task.WhenAll(globalTask).ConfigureAwait(false);
            throw;
        }

        Task<CatalogScope<BadgeCatalogEntry>?> channelTask = channelId is null
            ? Task.FromResult<CatalogScope<BadgeCatalogEntry>?>(null)
            : RefreshAsync(
                _channels,
                channelId,
                "channel",
                channelId,
                ct,
                token => _source.GetChannelAsync(channelId, token));

        await Task.WhenAll(globalTask, channelTask).ConfigureAwait(false);

        return Combine(
            await globalTask.ConfigureAwait(false),
            await channelTask.ConfigureAwait(false));
    }

    private async Task<string?> ResolveChannelAsync(string login, CancellationToken callerCt)
    {
        if (string.IsNullOrWhiteSpace(login))
            return null;

        using var budget = new CatalogBudget(_clock, FetchTimeout, callerCt);
        try
        {
            return await _resolver.ResolveAsync(login, budget.Token);
        }
        catch (OperationCanceledException exception) when (!callerCt.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Badge channel ID resolution timed out for {Login}; serving global badges only: {Reason}",
                login,
                CatalogFailure.Describe(exception).Reason);
            return null;
        }
    }

    /// <summary>Refreshes one scope under its own budget through the shared cache.</summary>
    private async Task<CatalogScope<BadgeCatalogEntry>?> RefreshAsync(
        CatalogCache<BadgeCatalogEntry> cache,
        string key,
        string scope,
        string? channelId,
        CancellationToken callerCt,
        Func<CancellationToken, Task<IReadOnlyList<BadgeCatalogEntry>>> fetch)
    {
        using var budget = new CatalogBudget(_clock, FetchTimeout, callerCt);
        return await cache.GetAsync(
            key,
            fetch,
            budget.Token,
            callerCt,
            exception => LogRefreshFailure(scope, channelId, exception));
    }

    /// <summary>
    /// Rolls up the two scopes: available when either served a catalog (including an empty one),
    /// stale when any served scope was past its TTL, and fetchedAt is the oldest fetch time.
    /// </summary>
    private static BadgeCatalogResult Combine(
        CatalogScope<BadgeCatalogEntry>? global, CatalogScope<BadgeCatalogEntry>? channel)
    {
        if (CatalogScope.Rollup([global, channel]) is not { } freshness)
            return BadgeCatalogResult.Unavailable;

        return new BadgeCatalogResult(
            Available: true,
            Stale: freshness.Stale,
            FetchedAt: freshness.FetchedAt,
            Global: global?.Entries ?? NoEntries,
            Channel: channel?.Entries ?? NoEntries);
    }

    private void LogRefreshFailure(string scope, string? channelId, Exception exception)
    {
        (int? httpStatus, string reason) = CatalogFailure.Describe(exception);

        // The exception message is our own text; no token, request, or response body is logged.
        _logger.LogWarning(
            exception,
            "Badge catalog refresh failed for {Scope} badges " +
            "(channel {ChannelId}, HTTP {HttpStatus}): {Reason}",
            scope,
            channelId,
            httpStatus,
            reason);
    }
}
