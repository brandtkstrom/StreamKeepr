using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Tests.Hosting;

namespace StreamKeepr.Tests.Storage;

public sealed class AdBreaksTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Append_and_read_return_breaks_ordered_by_part_then_detected_at()
    {
        using var context = new SessionStoreTestContext();
        await context.Store.OpenAsync(context.Session, context.Live, Ct);

        DateTimeOffset start = SessionStoreTestContext.StartedAt.ToUniversalTime();
        await context.Store.AppendAdBreakAsync(context.Session, part: 2, start.AddSeconds(120), 60, Ct);
        await context.Store.AppendAdBreakAsync(context.Session, part: 1, start.AddSeconds(90), 30, Ct);
        await context.Store.AppendAdBreakAsync(context.Session, part: 1, start.AddSeconds(20), 45, Ct);

        IReadOnlyList<AdBreak> breaks =
            await AdBreaks.ReadAsync(context.RecordStore.Contexts, context.Session.Id, Ct);

        Assert.Equal(
            [
                new AdBreak(1, start.AddSeconds(20), 45),
                new AdBreak(1, start.AddSeconds(90), 30),
                new AdBreak(2, start.AddSeconds(120), 60),
            ],
            breaks);
    }

    [Fact]
    public async Task Deleting_the_session_record_cascades_its_ad_breaks()
    {
        using var context = new SessionStoreTestContext();
        await context.Store.OpenAsync(context.Session, context.Live, Ct);
        await context.Store.AppendAdBreakAsync(
            context.Session, part: 1, SessionStoreTestContext.StartedAt.AddSeconds(30), 60, Ct);

        await context.Store.DeleteRecordAsync(context.Session.Id, Ct);

        await using RecordStoreDbContext db = context.RecordStore.Contexts.CreateDbContext();
        Assert.Empty(await db.AdBreaks.ToListAsync(Ct));
    }

    [Fact]
    public async Task Append_takes_no_session_lock()
    {
        using var context = new SessionStoreTestContext();
        await context.Store.OpenAsync(context.Session, context.Live, Ct);

        SemaphoreSlim gate = context.Store.LockFor(context.Directory);
        await gate.WaitAsync(Ct);
        try
        {
            await context.Store.AppendAdBreakAsync(
                context.Session, part: 1, SessionStoreTestContext.StartedAt.AddSeconds(15), 30, Ct);
        }
        finally
        {
            gate.Release();
        }

        AdBreak stored = Assert.Single(
            await AdBreaks.ReadAsync(context.RecordStore.Contexts, context.Session.Id, Ct));
        Assert.Equal(30, stored.AnnouncedSeconds);
    }

    [Fact]
    public async Task Write_failure_logs_one_warning_and_does_not_throw()
    {
        using var logs = new ListLoggerProvider();
        using ILoggerFactory loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
        using var context = new SessionStoreTestContext(loggers: loggers);
        await context.Store.OpenAsync(context.Session, context.Live, Ct);
        context.Records.WritesFailing = true;

        await context.Store.AppendAdBreakAsync(
            context.Session, part: 1, SessionStoreTestContext.StartedAt.AddSeconds(10), 60, Ct);

        var warning = Assert.Single(
            logs.Entries,
            entry => entry.Level == LogLevel.Warning);
        Assert.Contains("ad break", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await AdBreaks.ReadAsync(context.RecordStore.Contexts, context.Session.Id, Ct));
    }

    [Fact]
    public async Task Read_without_breaks_or_unknown_session_returns_none()
    {
        using var context = new SessionStoreTestContext();
        await context.Store.OpenAsync(context.Session, context.Live, Ct);

        Assert.Empty(await AdBreaks.ReadAsync(context.RecordStore.Contexts, context.Session.Id, Ct));
        Assert.Empty(await AdBreaks.ReadAsync(context.RecordStore.Contexts, "missing", Ct));
    }
}
