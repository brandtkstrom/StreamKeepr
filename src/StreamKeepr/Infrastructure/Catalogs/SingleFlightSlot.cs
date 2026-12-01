using System.Collections.Concurrent;

namespace StreamKeepr.Infrastructure.Catalogs;

/// <summary>
/// One cached value with a single-flight gate. The gate serialises refreshes for one cache key;
/// callers check <see cref="Value"/> before waiting and again after acquiring the gate.
/// </summary>
internal sealed class SingleFlightSlot<T> where T : class
{
    private T? _value;

    public SemaphoreSlim Gate { get; } = new(1, 1);

    public T? Value
    {
        get => Volatile.Read(ref _value);
        set => Volatile.Write(ref _value, value);
    }
}

/// <summary>
/// Keeps a cache dictionary bounded: above <paramref name="limit"/> entries it first removes
/// expired slots, then arbitrary slots until the size is back under the limit. The second pass
/// is what bounds the cache when every entry is still fresh. A caller can protect slots with
/// <c>canRemove</c>; if every remaining entry is protected, the cache can stay above the limit
/// until a later trim.
/// </summary>
internal static class BoundedSlotCache
{
    public static void Trim<T>(
        ConcurrentDictionary<string, SingleFlightSlot<T>> cache,
        int limit,
        DateTimeOffset now,
        TimeSpan ttl,
        Func<T, DateTimeOffset> fetchedAt,
        Func<SingleFlightSlot<T>, bool>? canRemove = null)
        where T : class
    {
        if (cache.Count <= limit)
            return;

        foreach (KeyValuePair<string, SingleFlightSlot<T>> entry in cache)
        {
            if (canRemove is not null && !canRemove(entry.Value))
                continue;

            if (entry.Value.Value is not { } value || now - fetchedAt(value) >= ttl)
                cache.TryRemove(entry.Key, out _);
        }

        foreach (string key in cache.Keys)
        {
            if (cache.Count <= limit)
                break;

            if (canRemove is not null &&
                cache.TryGetValue(key, out SingleFlightSlot<T>? slot) &&
                !canRemove(slot))
            {
                continue;
            }

            cache.TryRemove(key, out _);
        }
    }
}
