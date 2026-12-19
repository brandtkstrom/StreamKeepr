using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Domain;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Tests.Hosting;
using StreamKeepr.Tests.Storage;

namespace StreamKeepr.Tests.Records;

/// <summary>
/// Every record-store writer and reader at once, over one database as one process uses it:
/// session metadata and viewer writes, finalize, delete (with its WAL checkpoint), chat writes,
/// and chat replay reads. Each call is timed: Microsoft.Data.Sqlite retries a busy database until
/// its command timeout instead of failing at <see cref="RecordStoreConnection.BusyTimeoutMilliseconds"/>,
/// so success alone would hide a long lock wait; the slowest call must finish inside it.
/// </summary>
public sealed class RecordStoreConcurrencyTests
{
    private const int Sessions = 6;
    private const int MetadataChanges = 10;
    private const int ViewerSampleCount = 20;
    private const int ChatMessagesPerSession = 400;
    private const int ChatReads = 25;

    /// <summary>Generous against CI noise, but far below what a deadlock would take.</summary>
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Session_writes_finalize_delete_chat_writes_and_chat_reads_share_the_store_without_busy_failures()
    {
        var logs = new ListLoggerProvider();
        using ILoggerFactory loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
        using var context = new SessionStoreTestContext(loggers: loggers);
        var chatOptions = new ChatOptions();
        var chat = new ChatLogStore(
            Options.Create(new StorageOptions { RecordingsRoot = context.Root }),
            Options.Create(chatOptions),
            context.RecordStore.Contexts,
            context.Clock,
            loggers.CreateLogger<ChatLogStore>());
        using var timelines = new RecordingTimelineCache(
            FilePartPlaylistSource.Instance,
            new RecordingLibrary(TimeProvider.System, loggers.CreateLogger<RecordingLibrary>()),
            context.RecordStore.Contexts,
            Options.Create(new StorageOptions { RecordingsRoot = context.Root }),
            Options.Create(chatOptions),
            loggers.CreateLogger<RecordingTimelineCache>());
        var reader = new ChatReader(chat, timelines);

        var latencies = new ConcurrentBag<TimeSpan>();
        var sessions = new List<Session>();
        for (int i = 0; i < Sessions; i++)
        {
            LiveStream live = context.Live with { StreamId = $"{100 + i}" };
            Session session = Session.For(live, $"channel{i}", context.Root);
            WriteMedia(session);
            await context.Store.OpenAsync(session, live, CancellationToken.None);
            sessions.Add(session);
        }

        // Even sessions are deleted after finalizing; odd ones keep chat and are read meanwhile.
        Session[] deleted = [.. sessions.Where((_, i) => i % 2 == 0)];
        Session[] kept = [.. sessions.Where((_, i) => i % 2 == 1)];
        RecordingSummary[] keptSummaries = [.. kept.Select(session => context.Library.Find(session.Id)!)];
        foreach (RecordingSummary summary in keptSummaries)
            chat.OpenSession(summary, ChatSources.Anonymous);

        using var start = new ManualResetEventSlim();
        var operations = new List<Task>();
        foreach (Session session in sessions)
        {
            bool delete = deleted.Contains(session);
            operations.Add(Task.Run(async () =>
            {
                start.Wait();
                await WriteSessionAsync(context, session, delete, latencies);
            }));
        }

        foreach (RecordingSummary summary in keptSummaries)
        {
            operations.Add(Task.Run(() =>
            {
                start.Wait();
                WriteChat(chat, summary, latencies);
            }));
            operations.Add(Task.Run(async () =>
            {
                start.Wait();
                for (int read = 0; read < ChatReads; read++)
                {
                    await TimedAsync(latencies, () => reader.QueryAsync(summary, 0, 600, 300, 0, user: null, ct: CancellationToken.None));
                    await TimedAsync(latencies, () => reader.QueryTailAsync(summary, 600, 100, 0, user: null, ct: CancellationToken.None));
                }
            }));
        }

        start.Set();
        await Task.WhenAll(operations).WaitAsync(Deadline);

        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Warning);
        TimeSpan slowest = latencies.Max();
        Assert.True(
            slowest < TimeSpan.FromMilliseconds(RecordStoreConnection.BusyTimeoutMilliseconds),
            $"the slowest store call took {slowest}, past the {RecordStoreConnection.BusyTimeoutMilliseconds} ms busy timeout");

        await using RecordStoreDbContext db = await context.RecordStore.Contexts.CreateDbContextAsync();
        string[] remaining = [.. await db.Sessions.AsNoTracking().Select(row => row.Id).ToListAsync()];
        Assert.Equal(kept.Select(session => session.Id).Order(), remaining.Order());
        Assert.All(
            await db.Sessions.AsNoTracking().ToListAsync(),
            row => Assert.Equal(SessionStatus.Complete, row.Status));

        foreach (Session session in kept)
        {
            Assert.Equal(
                ChatMessagesPerSession,
                await db.ChatMessages.CountAsync(row => row.SessionId == session.Id));
            Assert.Equal(
                ViewerSampleCount,
                await db.ViewerSamples.CountAsync(row => row.SessionId == session.Id));
            Assert.Equal(
                MetadataChanges + 1,
                await db.SessionMetadataChanges.CountAsync(row => row.SessionId == session.Id));
        }

        foreach (Session session in deleted)
        {
            Assert.Equal(0, await db.ViewerSamples.CountAsync(row => row.SessionId == session.Id));
            Assert.Equal(0, await db.SessionMetadataChanges.CountAsync(row => row.SessionId == session.Id));
        }
    }

    private static async Task WriteSessionAsync(
        SessionStoreTestContext context, Session session, bool delete, ConcurrentBag<TimeSpan> latencies)
    {
        for (int i = 0; i < Math.Max(MetadataChanges, ViewerSampleCount); i++)
        {
            if (i < MetadataChanges)
            {
                int title = i;
                await TimedAsync(latencies, () => context.Store.AppendMetadataAsync(
                    session,
                    context.Live with { StreamId = session.StreamId, Title = $"Title {title}" },
                    CancellationToken.None));
            }

            if (i < ViewerSampleCount)
            {
                int sample = i;
                await TimedAsync(latencies, () => context.Store.AppendViewerSampleAsync(
                    session, session.StartedAt.AddSeconds(sample), 100 + sample, CancellationToken.None));
            }
        }

        await TimedAsync(latencies, () => context.Store.FinalizeAsync(session, CancellationToken.None));
        if (!delete)
            return;

        // As RecordingAdmin does: the delete runs under the session lock.
        SemaphoreSlim gate = context.Store.LockFor(SessionScope.For(session));
        await gate.WaitAsync();
        try
        {
            await TimedAsync(latencies, () => context.Store.DeleteRecordAsync(SessionScope.For(session), CancellationToken.None));
        }
        finally
        {
            gate.Release();
        }
    }

    private static void WriteChat(ChatLogStore chat, RecordingSummary summary, ConcurrentBag<TimeSpan> latencies)
    {
        long startMs = summary.StartedAt.ToUnixTimeMilliseconds();
        for (int i = 0; i < ChatMessagesPerSession; i++)
        {
            var message = new ChatSourceEvent.MessageEvent(new ChatMessage(
                $"{summary.Id}-{i}",
                summary.Channel,
                startMs + (i * 1_000L),
                AtIsLocal: false,
                UserId: "42",
                Login: "alice",
                DisplayName: "alice",
                Color: null,
                Badges: [],
                Emotes: [],
                Bits: null,
                Reply: null,
                Action: false,
                Text: $"message {i}"));
            Timed(latencies, () => chat.Append(summary.Channel, message));

            // Capture flushes every tick; flush often so writes interleave with everything else.
            if (i % 25 == 0)
                Timed(latencies, chat.Flush);
        }

        Timed(latencies, () => chat.CloseSession(summary.Id, finalize: true));
    }

    private static async Task TimedAsync(ConcurrentBag<TimeSpan> latencies, Func<Task> operation)
    {
        long started = Stopwatch.GetTimestamp();
        await operation();
        latencies.Add(Stopwatch.GetElapsedTime(started));
    }

    private static void Timed(ConcurrentBag<TimeSpan> latencies, Action operation)
    {
        long started = Stopwatch.GetTimestamp();
        operation();
        latencies.Add(Stopwatch.GetElapsedTime(started));
    }

    private static void WriteMedia(Session session)
    {
        Directory.CreateDirectory(session.Directory);
        File.WriteAllText(
            Path.Combine(session.Directory, "p001.m3u8"),
            PlaylistTestData.Playlist(
                6,
                "init_001.mp4",
                PlaylistTestData.Segment(
                    "p001_00001.m4s", session.StartedAt.UtcDateTime.ToString("O"), 6)));
        File.WriteAllBytes(Path.Combine(session.Directory, "init_001.mp4"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(session.Directory, "p001_00001.m4s"), new byte[10]);
    }
}
