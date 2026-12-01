namespace StreamKeepr.Infrastructure.Catalogs;

/// <summary>
/// One cached catalog scope. <see cref="Stale"/> is decided when the scope is read, so a later
/// scope's fetch can never retroactively make an earlier fresh catalog stale.
/// </summary>
internal sealed record CatalogScope<T>(
    IReadOnlyList<T> Entries, DateTimeOffset FetchedAt, bool Stale = false);

/// <summary>The freshness of several scopes taken together.</summary>
internal readonly record struct CatalogFreshness(bool Stale, DateTimeOffset FetchedAt);

internal static class CatalogScope
{
    /// <summary>
    /// Rolls scopes up into one freshness: stale when any served scope is stale, fetched at the
    /// oldest fetch time. Returns null when no scope was served, which a caller reads as
    /// "unavailable". An empty served catalog still counts as served.
    /// </summary>
    public static CatalogFreshness? Rollup<T>(IEnumerable<CatalogScope<T>?> scopes)
    {
        bool any = false;
        bool stale = false;
        DateTimeOffset oldest = DateTimeOffset.MaxValue;
        foreach (CatalogScope<T>? scope in scopes)
        {
            if (scope is null)
                continue;

            any = true;
            stale |= scope.Stale;
            if (scope.FetchedAt < oldest)
                oldest = scope.FetchedAt;
        }

        return any ? new CatalogFreshness(stale, oldest) : null;
    }
}
