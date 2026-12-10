using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

/// <summary>
/// An <see cref="ISessionTimingReader"/> that answers from memory, so a timeline test needs no
/// record store. It counts reads, so a test can prove one query consults it exactly once.
/// </summary>
internal sealed class InMemorySessionTiming : ISessionTimingReader
{
    private int _reads;
    /// <inheritdoc />
    public int DefaultLeadInSeconds { get; set; }

    /// <summary>Stored lead-ins by session id; a session that is absent gets the default.</summary>
    public Dictionary<string, int> StoredLeadIn { get; } = new(StringComparer.Ordinal);

    /// <summary>The ad breaks every session answers with.</summary>
    public List<AdBreak> AdBreaks { get; } = [];

    /// <summary>How many times a query has read timing.</summary>
    public int Reads => Volatile.Read(ref _reads);

    /// <summary>The scope of the most recent read, so a test can prove what a query asked for.</summary>
    public SessionScope? LastScope { get; private set; }

    /// <inheritdoc />
    public Task<SessionTiming> ReadAsync(SessionScope scope, CancellationToken ct)
    {
        Interlocked.Increment(ref _reads);
        LastScope = scope;
        int leadIn = StoredLeadIn.TryGetValue(scope.Id, out int stored) ? stored : DefaultLeadInSeconds;
        return Task.FromResult(new SessionTiming(leadIn, AdBreaks));
    }
}
