using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Infrastructure.Retention;

/// <summary>
/// The retention period and session expiry (ADR-0017). The period is an app setting: Off, or a
/// whole number of days. Expiry is computed from it and a session's end time, never stored.
/// </summary>
public interface IRetention
{
    const int MinDays = 1;
    const int MaxDays = 365;

    /// <summary>What Settings prefills when an admin switches retention on.</summary>
    const int SuggestedDays = 5;

    /// <summary>Raised after the stored period changes.</summary>
    event Action? Changed;

    /// <summary>The app-wide period in days; null while retention is Off.</summary>
    int? Days { get; }

    /// <summary>
    /// The period that applies to <paramref name="session"/>; null while retention is Off. Today
    /// always the app-wide value, including for sessions of removed channels. The one seam for
    /// future per-channel periods.
    /// </summary>
    TimeSpan? PeriodFor(RecordingSummary session);

    /// <summary>
    /// The session's end time plus its period. Null while retention is Off, for an open
    /// session (which has no end), and for a Kept session (which never expires).
    /// </summary>
    DateTimeOffset? ExpiryOf(RecordingSummary session);

    /// <summary>True once the clock has reached <see cref="ExpiryOf"/>; reaching it counts.</summary>
    bool IsExpired(RecordingSummary session);

    /// <summary>
    /// The same rule, asked of the stored record, so a delete decided under the session lock can
    /// reach a verdict without a library entry. Kept means kept individually or by its channel.
    /// </summary>
    bool IsExpired(SessionRecord record);

    /// <summary>
    /// How many complete sessions would already be expired now if the period were
    /// <paramref name="days"/> (null is Off, which expires nothing).
    /// </summary>
    int CountExpiredUnder(int? days);

    /// <summary>
    /// How many of <paramref name="channel"/>'s complete sessions would be expired now if the
    /// channel were not Kept: the ones neither individually kept nor open, already past the
    /// period. Zero while retention is Off. Un-keeping a channel is confirmed with this count.
    /// </summary>
    int CountExpiredIfUnkept(string channel);

    /// <summary>
    /// Stores the period. Callers authorize first.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A value outside 1 to 365.</exception>
    Task SetDaysAsync(int? days, CancellationToken ct);
}

/// <summary>
/// Holds the period in memory and mirrors it to the <c>RetentionSettings</c> row. At startup a
/// missing row is written once from <c>Retention:Days</c>; an existing row is never overwritten
/// and the config key is not read again.
/// </summary>
internal sealed class RetentionStore(
    IDbContextFactory<RecordStoreDbContext> records,
    RecordStoreState recordStore,
    RecordingLibrary library,
    ChannelStore channels,
    IOptions<RetentionOptions> options,
    TimeProvider clock,
    ILogger<RetentionStore> logger) : IRetention, IHostedService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    // 0 is Off: stored values are 1 to 365, and an int read is atomic.
    private volatile int _days;

    public event Action? Changed;

    public int? Days => _days is > 0 and var days ? days : null;

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => LoadAsync(cancellationToken);

    Task IHostedService.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public TimeSpan? PeriodFor(RecordingSummary session) => Period;

    private TimeSpan? Period => Days is { } days ? TimeSpan.FromDays(days) : null;

    public DateTimeOffset? ExpiryOf(RecordingSummary session) =>
        ExpiryOf(session.IsRecording, session.EndedAt, Period, channels.IsKept(session));

    public bool IsExpired(RecordingSummary session) =>
        IsExpiredAt(session.IsRecording, session.EndedAt, Period, channels.IsKept(session), clock.GetUtcNow());

    public bool IsExpired(SessionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        bool kept = record.IsKept || channels.IsKept(record.Channel);
        return IsExpiredAt(
            record.Status is SessionStatus.Recording, record.EndedAt, Period, kept, clock.GetUtcNow());
    }

    public int CountExpiredIfUnkept(string channel)
    {
        TimeSpan? period = Days is { } days ? TimeSpan.FromDays(days) : null;
        DateTimeOffset now = clock.GetUtcNow();
        return library.All.Count(session =>
            string.Equals(session.Channel, channel, StringComparison.OrdinalIgnoreCase) &&
            IsExpiredAt(session.IsRecording, session.EndedAt, period, session.IsKept, now));
    }

    public int CountExpiredUnder(int? days)
    {
        if (days is not { } value)
            return 0;

        TimeSpan period = TimeSpan.FromDays(value);
        DateTimeOffset now = clock.GetUtcNow();
        return library.All.Count(session => IsExpiredAt(
            session.IsRecording, session.EndedAt, period, channels.IsKept(session), now));
    }

    /// <summary>Reads the stored period, first writing it from configuration if there is none.</summary>
    public async Task LoadAsync(CancellationToken ct)
    {
        recordStore.EnsurePrepared();

        await _gate.WaitAsync(ct);
        try
        {
            await using RecordStoreDbContext db = await records.CreateDbContextAsync(ct);
            RetentionSettingRow? row = await db.RetentionSettings.SingleOrDefaultAsync(ct);
            if (row is null)
            {
                int? seed = options.Value.Days;
                row = new RetentionSettingRow { Days = seed };
                db.RetentionSettings.Add(row);
                await db.SaveChangesAsync(ct);
                logger.LogInformation(
                    "Seeded the retention period as {State} from {Section}.",
                    seed is { } days ? $"{days} days" : "Off",
                    RetentionOptions.SectionName);
            }

            _days = row.Days ?? 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetDaysAsync(int? days, CancellationToken ct)
    {
        if (days is < IRetention.MinDays or > IRetention.MaxDays)
        {
            throw new ArgumentOutOfRangeException(
                nameof(days), days, $"Retention must be Off or {IRetention.MinDays} to {IRetention.MaxDays} days.");
        }

        bool changed;
        await _gate.WaitAsync(ct);
        try
        {
            await using RecordStoreDbContext db = await records.CreateDbContextAsync(ct);
            RetentionSettingRow? row = await db.RetentionSettings.SingleOrDefaultAsync(ct);
            changed = row is null ? days is not null : row.Days != days;
            if (row is null)
                db.RetentionSettings.Add(new RetentionSettingRow { Days = days });
            else
                row.Days = days;

            await db.SaveChangesAsync(ct);
            _days = days ?? 0;
        }
        finally
        {
            _gate.Release();
        }

        if (changed)
            Changed?.Invoke();
    }

    // The one expiry rule: reaching the expiry instant counts as expired. Both the library entry
    // and the stored record feed it, so there is one rule and no second copy to drift.
    private static bool IsExpiredAt(
        bool isRecording, DateTimeOffset? endedAt, TimeSpan? period, bool kept, DateTimeOffset now) =>
        ExpiryOf(isRecording, endedAt, period, kept) is { } expiry && now >= expiry;

    private static DateTimeOffset? ExpiryOf(
        bool isRecording, DateTimeOffset? endedAt, TimeSpan? period, bool kept) =>
        period is { } span && !kept && !isRecording && endedAt is { } ended
            ? ended + span
            : null;
}
