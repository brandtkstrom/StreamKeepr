using Microsoft.Extensions.Time.Testing;
using StreamKeepr.Infrastructure.Catalogs;

namespace StreamKeepr.Tests.Catalogs;

public sealed class CatalogCacheTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero));

    private readonly List<Exception> _failures = [];

    [Fact]
    public async Task A_fresh_scope_is_reused_without_fetching()
    {
        CatalogCache<string> cache = Create();
        var fetches = new FetchCounter("a");

        CatalogScope<string>? first = await Get(cache, "k", fetches);
        _clock.Advance(Ttl - TimeSpan.FromSeconds(1));
        CatalogScope<string>? second = await Get(cache, "k", fetches);

        Assert.Equal(1, fetches.Calls);
        Assert.Same(first, second);
        Assert.False(second!.Stale);
    }

    [Fact]
    public async Task A_scope_older_than_the_ttl_is_fetched_again()
    {
        CatalogCache<string> cache = Create();
        var fetches = new FetchCounter("a");

        await Get(cache, "k", fetches);
        _clock.Advance(Ttl);
        CatalogScope<string>? refreshed = await Get(cache, "k", fetches);

        Assert.Equal(2, fetches.Calls);
        Assert.False(refreshed!.Stale);
        Assert.Equal(_clock.GetUtcNow(), refreshed.FetchedAt);
    }

    [Fact]
    public async Task Concurrent_callers_share_one_in_flight_fetch()
    {
        CatalogCache<string> cache = Create();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;

        Task<IReadOnlyList<string>> Fetch(CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            return Gated(release.Task, ["a"]);
        }

        Task<CatalogScope<string>?> first = cache.GetAsync("k", Fetch, Budget(), Budget(), Record);
        Task<CatalogScope<string>?> second = cache.GetAsync("k", Fetch, Budget(), Budget(), Record);
        release.SetResult();

        CatalogScope<string>?[] results = await Task.WhenAll(first, second);

        Assert.Equal(1, calls);
        Assert.Same(results[0], results[1]);
    }

    [Fact]
    public async Task A_failed_refresh_serves_the_stale_scope_and_reports_the_failure()
    {
        CatalogCache<string> cache = Create();
        await Get(cache, "k", new FetchCounter("a"));
        _clock.Advance(Ttl);

        CatalogScope<string>? served = await Get(cache, "k", FetchCounter.Failing());

        Assert.True(served!.Stale);
        Assert.Equal(["a"], served.Entries);
        Assert.Single(_failures);
    }

    [Fact]
    public async Task A_failed_refresh_with_no_cache_serves_nothing()
    {
        CatalogCache<string> cache = Create();

        CatalogScope<string>? served = await Get(cache, "k", FetchCounter.Failing());

        Assert.Null(served);
        Assert.Single(_failures);
    }

    [Fact]
    public async Task A_failed_refresh_is_not_cached_so_the_next_call_fetches_again()
    {
        CatalogCache<string> cache = Create();
        await Get(cache, "k", FetchCounter.Failing());

        CatalogScope<string>? served = await Get(cache, "k", new FetchCounter("a"));

        Assert.Equal(["a"], served!.Entries);
    }

    [Fact]
    public async Task Eviction_keeps_the_cache_within_capacity_by_dropping_other_keys()
    {
        CatalogCache<string> cache = Create(capacity: 2);
        var fetches = new FetchCounter("a");

        await Get(cache, "one", fetches);
        await Get(cache, "two", fetches);
        await Get(cache, "three", fetches);

        Assert.True(cache.Count <= 2);
    }

    [Fact]
    public async Task An_in_flight_refresh_is_not_evicted_and_a_full_cache_fetches_without_caching()
    {
        CatalogCache<string> cache = Create(capacity: 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int slowCalls = 0;
        Task<CatalogScope<string>?> inFlight = cache.GetAsync(
            "slow",
            _ =>
            {
                Interlocked.Increment(ref slowCalls);
                return Gated(release.Task, ["slow"]);
            },
            Budget(),
            Budget(),
            Record);

        // Every slot is in flight: the second key is served from a temporary slot, not cached.
        var other = new FetchCounter("other");
        CatalogScope<string>? served = await Get(cache, "other", other);
        CatalogScope<string>? servedAgain = await Get(cache, "other", other);
        Assert.Equal(["other"], served!.Entries);
        Assert.Equal(2, other.Calls);
        Assert.Equal(1, cache.Count);

        // The in-flight slot survived, so a duplicate request still joins it.
        Task<CatalogScope<string>?> joiner = cache.GetAsync(
            "slow", _ => Task.FromResult<IReadOnlyList<string>>(["dup"]), Budget(), Budget(), Record);
        release.SetResult();
        CatalogScope<string>?[] results = await Task.WhenAll(inFlight, joiner);

        Assert.Equal(1, slowCalls);
        Assert.Equal(["slow"], results[1]!.Entries);
        Assert.NotNull(servedAgain);
    }

    [Fact]
    public async Task A_refresh_in_flight_on_a_stale_slot_is_not_evicted()
    {
        CatalogCache<string> cache = Create(capacity: 1);
        await Get(cache, "k", new FetchCounter("old"));
        _clock.Advance(Ttl);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task<CatalogScope<string>?> refresh = cache.GetAsync(
            "k",
            _ =>
            {
                Interlocked.Increment(ref calls);
                return Gated(release.Task, ["new"]);
            },
            Budget(),
            Budget(),
            Record);

        // The cache is full and its only slot is refreshing, so another key must not displace it.
        await Get(cache, "other", new FetchCounter("x"));
        Task<CatalogScope<string>?> joiner = cache.GetAsync(
            "k", _ => Task.FromResult<IReadOnlyList<string>>(["dup"]), Budget(), Budget(), Record);
        release.SetResult();
        CatalogScope<string>?[] results = await Task.WhenAll(refresh, joiner);

        Assert.Equal(1, calls);
        Assert.Equal(["new"], results[1]!.Entries);
    }

    [Fact]
    public async Task A_key_whose_refresh_failed_does_not_keep_a_slot_forever()
    {
        CatalogCache<string> cache = Create(capacity: 1);
        await Get(cache, "broken", FetchCounter.Failing());

        CatalogScope<string>? served = await Get(cache, "healthy", new FetchCounter("a"));
        CatalogScope<string>? reused = await Get(cache, "healthy", new FetchCounter("b"));

        Assert.Equal(["a"], served!.Entries);
        Assert.Same(served, reused);
    }

    [Fact]
    public async Task An_expired_work_budget_serves_the_stale_scope_without_fetching()
    {
        CatalogCache<string> cache = Create();
        await Get(cache, "k", new FetchCounter("a"));
        _clock.Advance(Ttl);
        using var expired = new CancellationTokenSource();
        await expired.CancelAsync();
        var fetches = new FetchCounter("b");

        CatalogScope<string>? served = await cache.GetAsync(
            "k", fetches.FetchAsync, expired.Token, CancellationToken.None, Record);

        Assert.Equal(0, fetches.Calls);
        Assert.True(served!.Stale);
    }

    [Fact]
    public async Task A_budget_that_expires_while_waiting_on_another_refresh_serves_stale()
    {
        CatalogCache<string> cache = Create();
        await Get(cache, "k", new FetchCounter("a"));
        _clock.Advance(Ttl);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CatalogScope<string>?> leader = cache.GetAsync(
            "k", _ => Gated(release.Task, ["b"]), Budget(), Budget(), Record);
        using var waiterBudget = new CancellationTokenSource();

        Task<CatalogScope<string>?> waiter = cache.GetAsync(
            "k", _ => Task.FromResult<IReadOnlyList<string>>(["c"]),
            waiterBudget.Token, CancellationToken.None, Record);
        await waiterBudget.CancelAsync();
        CatalogScope<string>? served = await waiter;
        release.SetResult();
        await leader;

        Assert.True(served!.Stale);
        Assert.Equal(["a"], served.Entries);
    }

    [Fact]
    public async Task Caller_cancellation_propagates_instead_of_serving_a_scope()
    {
        CatalogCache<string> cache = Create();
        using var caller = new CancellationTokenSource();
        Task<CatalogScope<string>?> pending = cache.GetAsync(
            "k",
            async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return ["never"];
            },
            caller.Token,
            caller.Token,
            Record);

        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(_failures);
    }

    [Fact]
    public async Task Caller_cancellation_before_the_call_throws_even_with_a_fresh_cache_miss()
    {
        CatalogCache<string> cache = Create();
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.GetAsync(
            "k", new FetchCounter("a").FetchAsync, caller.Token, caller.Token, Record));
    }

    [Fact]
    public void Rollup_takes_the_oldest_fetch_time_and_ors_the_stale_flags()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        CatalogScope<string> fresh = new(["a"], now);
        CatalogScope<string> old = new(["b"], now.AddMinutes(-9), Stale: true);

        CatalogFreshness? rollup = CatalogScope.Rollup([fresh, null, old]);

        Assert.Equal(new CatalogFreshness(true, now.AddMinutes(-9)), rollup);
    }

    [Fact]
    public void Rollup_of_no_scopes_is_null()
    {
        Assert.Null(CatalogScope.Rollup<string>([null, null]));
    }

    private CatalogCache<string> Create(int capacity = 128) => new(_clock, Ttl, capacity);

    private static CancellationToken Budget() => CancellationToken.None;

    private void Record(Exception exception) => _failures.Add(exception);

    private Task<CatalogScope<string>?> Get(
        CatalogCache<string> cache, string key, FetchCounter fetches) =>
        cache.GetAsync(key, fetches.FetchAsync, Budget(), Budget(), Record);

    private static async Task<IReadOnlyList<string>> Gated(Task gate, string[] result)
    {
        await gate;
        return result;
    }

    private sealed class FetchCounter(string? entry)
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public static FetchCounter Failing() => new(null);

        public Task<IReadOnlyList<string>> FetchAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return entry is null
                ? Task.FromException<IReadOnlyList<string>>(new HttpRequestException("boom"))
                : Task.FromResult<IReadOnlyList<string>>([entry]);
        }
    }
}
