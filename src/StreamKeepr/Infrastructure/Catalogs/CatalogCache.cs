using System.Collections.Concurrent;

namespace StreamKeepr.Infrastructure.Catalogs;

/// <summary>
/// The scoped-catalog refresh policy shared by the emote and badge catalogs: fresh reuse inside
/// the TTL, one in-flight refresh per key, stale fallback when a refresh fails, and a bounded
/// key count. A slot with a refresh in flight is never evicted; when every slot is in flight the
/// request fetches through a temporary slot and leaves the cache untouched. The catalogs keep
/// only provider composition, ordering, and payload normalization (ADR-0011).
/// </summary>
internal sealed class CatalogCache<T>(TimeProvider clock, TimeSpan ttl, int capacity)
    where T : notnull
{
    /// <summary>For a cache whose key set is already bounded by the caller.</summary>
    public const int Unbounded = int.MaxValue;

    private readonly ConcurrentDictionary<string, SingleFlightSlot<CatalogScope<T>>> _slots =
        new(StringComparer.Ordinal);

    private readonly object _admissionGate = new();

    public int Count => _slots.Count;

    /// <summary>
    /// Returns the key's fresh scope, refreshes it under the key's single-flight gate, or falls
    /// back to its stale scope. A failure with no cached scope returns null. A failed refresh is
    /// reported to <paramref name="onFailure"/> and never cached. <paramref name="work"/> is the
    /// budget-linked token the fetch runs under; <paramref name="callerCt"/> is the caller's own
    /// token, which propagates as cancellation instead of being treated as a failure.
    /// </summary>
    public async Task<CatalogScope<T>?> GetAsync(
        string key,
        Func<CancellationToken, Task<IReadOnlyList<T>>> fetch,
        CancellationToken work,
        CancellationToken callerCt,
        Action<Exception> onFailure)
    {
        SingleFlightSlot<CatalogScope<T>> slot = SlotFor(key);

        if (IsFresh(slot.Value, clock.GetUtcNow()))
            return slot.Value;

        // The budget may have expired already. A budget timeout serves what is cached; the
        // caller leaving is not a timeout.
        if (work.IsCancellationRequested)
        {
            callerCt.ThrowIfCancellationRequested();
            return Served(slot.Value);
        }

        bool acquired = false;
        try
        {
            try
            {
                await slot.Gate.WaitAsync(work);
                acquired = true;
            }
            catch (OperationCanceledException) when (!callerCt.IsCancellationRequested)
            {
                // Another refresh is still running and this caller's budget ran out.
                return Served(slot.Value);
            }

            // A refresh that finished while this caller waited is reused.
            if (IsFresh(slot.Value, clock.GetUtcNow()))
                return slot.Value;

            try
            {
                IReadOnlyList<T> entries = await fetch(work);
                var scope = new CatalogScope<T>(entries, clock.GetUtcNow());
                slot.Value = scope;
                return scope;
            }
            catch (Exception exception) when (!callerCt.IsCancellationRequested)
            {
                onFailure(exception);
                return Served(slot.Value);
            }
        }
        finally
        {
            if (acquired)
                slot.Gate.Release();
        }
    }

    private SingleFlightSlot<CatalogScope<T>> SlotFor(string key)
    {
        if (_slots.TryGetValue(key, out SingleFlightSlot<CatalogScope<T>>? existing))
            return existing;

        lock (_admissionGate)
        {
            if (_slots.TryGetValue(key, out existing))
                return existing;

            // Trim one below the capacity so the slot about to be added still leaves at most
            // `capacity` keys. A slot is protected only while its refresh is in flight (the gate
            // is held), whether or not it already holds a stale value; an idle slot, including
            // an empty one whose refresh failed, may be evicted.
            BoundedSlotCache.Trim(
                _slots,
                capacity == Unbounded ? Unbounded : capacity - 1,
                clock.GetUtcNow(),
                ttl,
                static scope => scope.FetchedAt,
                static slot => slot.Gate.CurrentCount > 0);

            return _slots.Count < capacity
                ? _slots.GetOrAdd(key, static _ => new SingleFlightSlot<CatalogScope<T>>())
                : new SingleFlightSlot<CatalogScope<T>>();
        }
    }

    private bool IsFresh(CatalogScope<T>? cached, DateTimeOffset now) =>
        cached is not null && now - cached.FetchedAt < ttl;

    /// <summary>Marks a cached scope stale when it is older than the TTL at the moment it is read.</summary>
    private CatalogScope<T>? Served(CatalogScope<T>? cached) =>
        cached is null ? null : cached with { Stale = !IsFresh(cached, clock.GetUtcNow()) };
}
