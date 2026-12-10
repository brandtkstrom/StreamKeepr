using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Infrastructure.Retention;

/// <summary>What one sweep did: sessions deleted, skipped (busy or already gone), and failed.</summary>
public readonly record struct SweepResult(int Deleted, int Skipped, int Failed);

/// <summary>
/// Deletes expired sessions (ADR-0017): once after recovery has rebuilt the library, then every
/// <see cref="Interval"/>. It deletes through the same core as a manual Delete, so it honours
/// the export lease and the session lock. It never touches an open or kept session, and does
/// nothing while retention is Off; both rules live in <see cref="IRetention.IsExpired"/>.
/// </summary>
public sealed class ExpiredRecordingSweep(
    RecordingLibrary library,
    IRetention retention,
    IRecordingDeleter deleter,
    TimeProvider clock,
    ILogger<ExpiredRecordingSweep> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // StartAsync must return promptly; the wait for recovery and the first run happen here.
            await Task.Yield();
            logger.LogDebug("The retention sweep is waiting for the library to load.");
            await library.WhenLoadedAsync(stoppingToken).ConfigureAwait(false);

            using var timer = new PeriodicTimer(Interval, clock);
            do
            {
                try
                {
                    await SweepAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // One bad run must not end the hourly sweep.
                    logger.LogError(ex, "The retention sweep failed; it will run again in {Interval}.", Interval);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }

    /// <summary>One run over a snapshot of the library; a failure on one session never stops the rest.</summary>
    public async Task<SweepResult> SweepAsync(CancellationToken ct)
    {
        int deleted = 0, skipped = 0, failed = 0;
        RecordingSummary[] expired = [.. library.All.Where(retention.IsExpired)];

        foreach (RecordingSummary session in expired)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await deleter.TryDeleteAsync(session.Id, ct, record => retention.IsExpired(record)).ConfigureAwait(false))
                {
                    deleted++;
                    logger.LogInformation(
                        "Retention sweep deleted recording {RecordingId}, which expired at {ExpiresAt:O}.",
                        session.Id, retention.ExpiryOf(session));
                }
                else
                {
                    skipped++;
                    logger.LogInformation(
                        "Retention sweep skipped recording {RecordingId}: it is being exported or deleted, or is no longer expired. It will be checked again next run.",
                        session.Id);
                }
            }
            catch (KeyNotFoundException)
            {
                // Deleted by hand between the snapshot and now: nothing is left to do.
                skipped++;
                logger.LogDebug("Retention sweep found recording {RecordingId} already deleted.", session.Id);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failed++;
                logger.LogWarning(
                    ex, "Retention sweep could not delete recording {RecordingId}; it stays listed.", session.Id);
            }
        }

        logger.LogInformation(
            "Retention sweep: {Deleted} deleted, {Skipped} skipped, {Failed} failed.",
            deleted, skipped, failed);
        return new SweepResult(deleted, skipped, failed);
    }
}
