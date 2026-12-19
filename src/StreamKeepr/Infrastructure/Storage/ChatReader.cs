using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Reads bounded media-time windows and newest-N tails of a session's chat from the record
/// store and applies tombstones, deduplication, and the per-recording sync offset. A media
/// window becomes a wall-clock <c>At</c> range through the cached recording timeline, so each
/// read is one indexed range query by session.
/// </summary>
public sealed class ChatReader(
    ChatLogStore store,
    RecordingTimelineCache timelines)
{
    /// <summary>The largest per-recording sync nudge, in either direction.</summary>
    public const double MaxSyncOffsetSeconds = 30;

    /// <summary>How far a tail query scans back from its playhead before giving up.</summary>
    private const double TailScanSeconds = 30 * 60;

    /// <summary>
    /// Wall-clock slack around a window's bounds, so a message at a boundary survives the
    /// millisecond rounding of the mapping; anything read beyond the window is filtered out.
    /// </summary>
    private const double BoundarySlackSeconds = 1;

    /// <summary>Rows per read when a tail or a more-chat check pages through the log.</summary>
    private const int PageSize = 500;

    public Task<ChatQueryResult> QueryAsync(
        RecordingSummary summary,
        double fromSec,
        double toSec,
        int limit,
        double syncOffsetSec,
        ChatUserFilter? user,
        CancellationToken ct) =>
        QueryCoreAsync(summary, fromSec, toSec, limit, syncOffsetSec, user, tail: false, ct);

    /// <summary>
    /// Newest <paramref name="limit"/> messages at or before <paramref name="toSec"/>,
    /// scanning backward until the tail is full, the recording starts, or the bounded
    /// scan is exhausted.
    /// </summary>
    public Task<ChatQueryResult> QueryTailAsync(
        RecordingSummary summary,
        double toSec,
        int limit,
        double syncOffsetSec,
        ChatUserFilter? user,
        CancellationToken ct) =>
        QueryCoreAsync(summary, fromSec: 0, toSec, limit, syncOffsetSec, user, tail: true, ct);

    private async Task<ChatQueryResult> QueryCoreAsync(
        RecordingSummary summary,
        double fromSec,
        double toSec,
        int limit,
        double syncOffsetSec,
        ChatUserFilter? user,
        bool tail,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(summary);

        double duration = summary.DurationSeconds ?? double.MaxValue;
        double playhead = Math.Clamp(toSec, 0, duration);
        double emptyFrom = tail ? playhead : fromSec;
        double emptyTo = tail ? playhead : toSec;

        RecordingTimelineResult lookup = await timelines.GetAsync(summary, ct);
        RecordingTimeline timeline = lookup.Timeline;
        int leadIn = (int)timeline.LeadInSeconds;
        if (!lookup.IsPathValid)
        {
            return Empty(
                summary, emptyFrom, emptyTo, syncOffsetSec,
                ChatStates.Unavailable, false, ChatSources.None, leadIn);
        }

        ChatSessionRow? chat = await store.FindChatAsync(summary.Id, ct);
        bool hasChat = chat is not null;
        string source = chat?.Source ?? ChatSources.None;

        if (!timeline.HasParts)
        {
            string state = summary.IsRecording ? ChatStates.Starting : ChatStates.Unavailable;
            return Empty(
                summary, emptyFrom, emptyTo, syncOffsetSec, state, hasChat, source, leadIn);
        }

        // A chatter's messages are sparse, so a filtered tail scans the whole log back to the start
        // instead of giving up after TailScanSeconds with a misleading empty result.
        double from = tail
            ? (user is null ? Math.Max(0, playhead - TailScanSeconds) : 0)
            : Math.Clamp(fromSec, 0, duration);
        double to = tail ? playhead : Math.Clamp(toSec, from, duration);
        double offset = Math.Clamp(syncOffsetSec, -MaxSyncOffsetSeconds, MaxSyncOffsetSeconds);

        IReadOnlyList<ChatEventRow> events = hasChat
            ? await store.ReadEventsAsync(summary.Id, ct)
            : [];
        var log = new LogView(summary.Id, timeline, ChatTombstones.From(events), offset, user);

        List<ChatQueryMessage> messages = [];
        bool hasMoreBefore = false;
        bool hasMoreAfter = false;
        if (hasChat && WallBounds(timeline, from, to, offset) is { } wall)
        {
            if (tail)
            {
                (messages, hasMoreBefore) = await ReadTailAsync(log, wall, from, to, limit, ct);
            }
            else
            {
                (messages, hasMoreBefore, hasMoreAfter) =
                    await ReadWindowAsync(log, wall, from, to, limit, ct);
            }
        }

        // Gaps stay visible whatever the filter hides, so a filtered tail reports them from its
        // whole scan, not from the chatter's first message.
        double gapsFrom = from;
        if (tail)
            from = messages.Count > 0 ? messages[0].Mt : to;

        IReadOnlyList<ChatQueryGap> gaps = BuildGaps(events, timeline, user is null ? from : gapsFrom, to, offset);
        string resultState = summary.IsRecording ? ChatStates.Recording : ChatStates.Complete;
        return new ChatQueryResult(
            summary.Id,
            resultState,
            hasChat,
            source,
            leadIn,
            Math.Round(from, 3),
            Math.Round(to, 3),
            Math.Round(offset, 3),
            messages,
            gaps,
            hasMoreBefore,
            hasMoreAfter);
    }

    /// <summary>
    /// The wall-clock <c>At</c> range that can hold messages shown in [from, to]. A message is
    /// shown at <c>max(0, mapped + offset)</c>, so a window starting at 0 holds everything mapped
    /// before it; otherwise the mapped time lies in [from - offset, to - offset]. Null when the
    /// window covers no recorded part.
    /// </summary>
    private static WallWindow? WallBounds(RecordingTimeline timeline, double from, double to, double offset)
    {
        bool openStart = from <= 0;
        double rawFrom = openStart ? double.NegativeInfinity : from - offset - BoundarySlackSeconds;
        double rawTo = to - offset + BoundarySlackSeconds;
        IReadOnlyList<(DateTimeOffset From, DateTimeOffset To)> ranges = timeline.WallRanges(rawFrom, rawTo);
        if (ranges.Count == 0)
            return null;

        return new WallWindow(
            ranges.Min(range => range.From).ToUnixTimeMilliseconds(),
            ranges.Max(range => range.To).ToUnixTimeMilliseconds(),
            openStart);
    }

    private async Task<(List<ChatQueryMessage> Messages, bool HasMoreBefore, bool HasMoreAfter)>
        ReadWindowAsync(LogView log, WallWindow wall, double from, double to, int limit, CancellationToken ct)
    {
        IReadOnlyList<ChatMessageRow> rows = await store.ReadMessagesAsync(
            log.SessionId, wall.From, wall.To, newestFirst: false, after: null, log.User, int.MaxValue, ct);

        var shown = new List<(ChatMessageRow Row, double Media)>();
        bool hasMoreBefore = false;
        bool hasMoreAfter = false;
        foreach (ChatMessageRow row in rows)
        {
            if (log.Visible(row) is not { } media)
                continue;

            if (media < from)
            {
                hasMoreBefore = true;
                continue;
            }

            if (media > to)
            {
                hasMoreAfter = true;
                continue;
            }

            shown.Add((row, media));
        }

        // Converted after the whole read, so every removed id is known before replies are redacted.
        await NoteRemovedParentsAsync(log, shown.Select(item => item.Row), ct);
        List<ChatQueryMessage> messages = shown.Select(item => log.ToQueryMessage(item.Row, item.Media)).ToList();
        messages.Sort(CompareMessages);

        if (messages.Count > limit)
        {
            hasMoreAfter = true;
            messages.RemoveRange(limit, messages.Count - limit);
        }

        if (!hasMoreBefore && !wall.OpenStart)
            hasMoreBefore = await AnyShownAsync(log, long.MinValue, wall.From - 1, newestFirst: true, ct);

        if (!hasMoreAfter)
            hasMoreAfter = await AnyShownAsync(log, wall.To + 1, long.MaxValue, newestFirst: false, ct);

        return (messages, hasMoreBefore, hasMoreAfter);
    }

    private async Task<(List<ChatQueryMessage> Messages, bool HasMoreBefore)> ReadTailAsync(
        LogView log, WallWindow wall, double scanFrom, double to, int limit, CancellationToken ct)
    {
        // Newest first, page by page, so a busy log stops as soon as the tail is full. The
        // newest copy of a duplicated id wins, the same message set as the window's dedupe.
        var collected = new List<(ChatMessageRow Row, double Media)>();
        bool sawOlder = false;
        ChatCursor? cursor = null;
        while (collected.Count <= limit)
        {
            IReadOnlyList<ChatMessageRow> page = await store.ReadMessagesAsync(
                log.SessionId, wall.From, wall.To, newestFirst: true, cursor, log.User, PageSize, ct);
            foreach (ChatMessageRow row in page)
            {
                if (log.Visible(row) is not { } media || media > to)
                    continue;

                if (media < scanFrom)
                {
                    sawOlder = true;
                    continue;
                }

                collected.Add((row, media));
            }

            if (page.Count < PageSize)
                break;

            cursor = new ChatCursor(page[^1].At, page[^1].Id);
        }

        await NoteRemovedParentsAsync(log, collected.Select(item => item.Row), ct);
        var messages = new List<ChatQueryMessage>(collected.Count);
        foreach ((ChatMessageRow row, double media) in collected)
            messages.Add(log.ToQueryMessage(row, media));
        messages.Sort(CompareMessages);

        // One message beyond the limit proves that an older message exists.
        bool hasMoreBefore = sawOlder || messages.Count > limit;
        if (messages.Count > limit)
            messages.RemoveRange(0, messages.Count - limit);

        if (!hasMoreBefore && !wall.OpenStart)
            hasMoreBefore = await AnyShownAsync(log, long.MinValue, wall.From - 1, newestFirst: true, ct);

        return (messages, hasMoreBefore);
    }

    /// <summary>
    /// A filtered read never loads other chatters' rows, so it cannot see which of them were
    /// removed. Replies quote another chatter, so look up the parents of the shown replies and
    /// remember the removed ones; the result then matches an unfiltered read's redaction.
    /// </summary>
    private async Task NoteRemovedParentsAsync(
        LogView log, IEnumerable<ChatMessageRow> shown, CancellationToken ct)
    {
        if (log.User is null || !log.HasTombstones)
            return;

        string[] parentIds = shown
            .Select(row => row.ReplyMessageId)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        foreach (string[] chunk in parentIds.Chunk(PageSize))
        {
            foreach (ChatMessageRow parent in await store.ReadMessagesByIdAsync(log.SessionId, chunk, ct))
                log.NoteIfRemoved(parent);
        }
    }

    /// <summary>
    /// True when a message in the <c>At</c> range would be shown somewhere in the recording:
    /// it is not removed and falls inside a recorded part. Pages from the window outward and
    /// stops at the first one.
    /// </summary>
    private async Task<bool> AnyShownAsync(
        LogView log, long fromAt, long toAt, bool newestFirst, CancellationToken ct)
    {
        if (fromAt > toAt)
            return false;

        ChatCursor? cursor = null;
        while (true)
        {
            IReadOnlyList<ChatMessageRow> page = await store.ReadMessagesAsync(
                log.SessionId, fromAt, toAt, newestFirst, cursor, log.User, PageSize, ct);
            if (page.Any(row => log.IsShown(row)))
                return true;

            if (page.Count < PageSize)
                return false;

            cursor = new ChatCursor(page[^1].At, page[^1].Id);
        }
    }

    /// <summary>Where a mapped media time shows once the sync offset applies; never before 0.</summary>
    private static double ShownAt(double mapped, double offset) => Math.Max(0, mapped + offset);

    private static int CompareMessages(ChatQueryMessage left, ChatQueryMessage right)
    {
        int byTime = left.Mt.CompareTo(right.Mt);
        return byTime != 0
            ? byTime
            : string.CompareOrdinal(left.Id, right.Id);
    }

    private static IReadOnlyList<ChatQueryGap> BuildGaps(
        IReadOnlyList<ChatEventRow> events,
        RecordingTimeline timeline,
        double from,
        double to,
        double offset)
    {
        var gaps = new List<ChatQueryGap>();
        foreach (ChatEventRow gap in events)
        {
            (double? gapFrom, double? gapTo, double seconds) = gap.Kind switch
            {
                ChatEventKinds.Gap or ChatEventKinds.Dropped when gap.FromAt is { } start &&
                                                                  gap.ToAt is { } end =>
                    (Shifted(timeline.SnapToMedia(DateTimeOffset.FromUnixTimeMilliseconds(start))),
                        Shifted(timeline.SnapToMedia(DateTimeOffset.FromUnixTimeMilliseconds(end))),
                        (end - start) / 1000d),

                // A truncated log is open-ended: nothing after the cap was captured.
                ChatEventKinds.Truncated =>
                    (Shifted(timeline.SnapToMedia(DateTimeOffset.FromUnixTimeMilliseconds(gap.FromAt ?? gap.At))),
                        to, double.NaN),

                _ => (null, null, 0),
            };
            AddGap(gapFrom, gapTo, seconds);
        }

        foreach (MediaGap gap in timeline.MediaGaps)
            AddGap(Shifted(gap.MediaAt), Shifted(gap.MediaAt), gap.Seconds);

        // Gaps sit on the same shifted timeline as messages, so the two never drift apart.
        double? Shifted(double? mapped) => mapped is { } value ? ShownAt(value, offset) : null;

        void AddGap(double? gapFrom, double? gapTo, double seconds)
        {
            if (gapFrom is null || gapTo is null || gapTo < gapFrom ||
                gapTo < from || gapFrom > to)
            {
                return;
            }

            double start = Math.Max(from, gapFrom.Value);
            double end = Math.Min(to, gapTo.Value);
            double length = double.IsNaN(seconds) ? end - start : seconds;
            gaps.Add(new ChatQueryGap(
                Math.Round(start, 3), Math.Round(end, 3), Math.Round(length, 3)));
        }

        gaps.Sort((left, right) => left.From.CompareTo(right.From));
        return gaps;
    }

    private static ChatQueryResult Empty(
        RecordingSummary summary,
        double fromSec,
        double toSec,
        double syncOffsetSec,
        string state,
        bool hasChat,
        string source,
        int leadInSec) =>
        new(
            summary.Id,
            state,
            hasChat,
            source,
            leadInSec,
            fromSec,
            toSec,
            Math.Clamp(syncOffsetSec, -MaxSyncOffsetSeconds, MaxSyncOffsetSeconds),
            [],
            [],
            false,
            false);

    /// <summary>A window's <c>At</c> bounds; an open start also holds chat before the first part.</summary>
    private readonly record struct WallWindow(long From, long To, bool OpenStart);

    /// <summary>
    /// One query's view of a session's log: which rows it shows, where, and how. It remembers the
    /// ids it has admitted (to drop duplicates) and removed (to redact replies that quote them).
    /// </summary>
    private sealed class LogView(
        string sessionId, RecordingTimeline timeline, ChatTombstones tombstones, double offset, ChatUserFilter? user)
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly HashSet<string> _removed = new(StringComparer.Ordinal);

        public string SessionId => sessionId;

        public ChatUserFilter? User => user;

        public bool HasTombstones => !tombstones.IsEmpty;

        /// <summary>Remembers the id of a row that was not read through <see cref="Admit"/> but is removed.</summary>
        public void NoteIfRemoved(ChatMessageRow row)
        {
            if (tombstones.Removes(row))
                _removed.Add(row.MessageId);
        }

        /// <summary>
        /// False for a duplicate id, a deleted or cleared message, and a row whose text a purge
        /// removed; a removed id is remembered so replies quoting it are redacted.
        /// </summary>
        public bool Admit(ChatMessageRow row)
        {
            if (row.Text is null)
                return false;

            if (row.MessageId.Length > 0 && !_seen.Add(row.MessageId))
                return false;

            if (tombstones.Removes(row))
            {
                _removed.Add(row.MessageId);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Where a row shows once admitted, from the filtered chatter, and inside a recorded
        /// part; null otherwise. Admit runs first so a removed or duplicate id is remembered
        /// even when another chatter wrote it.
        /// </summary>
        public double? Visible(ChatMessageRow row) =>
            Admit(row) && Matches(row) ? Media(row) : null;

        private bool Matches(ChatMessageRow row) => user is null || user.Matches(row);

        /// <summary>Like <see cref="Admit"/> and <see cref="Media"/>, without remembering anything.</summary>
        public bool IsShown(ChatMessageRow row) =>
            row.Text is not null && Matches(row) && !tombstones.Removes(row) &&
            timeline.MapToMedia(DateTimeOffset.FromUnixTimeMilliseconds(row.At)) is not null;

        /// <summary>Where the row shows on the media timeline after the offset; null outside every part.</summary>
        public double? Media(ChatMessageRow row) =>
            timeline.MapToMedia(DateTimeOffset.FromUnixTimeMilliseconds(row.At)) is { } mapped
                ? ShownAt(mapped, offset)
                : null;

        public ChatQueryMessage ToQueryMessage(ChatMessageRow row, double media) =>
            ChatQueryProjection.From(row, media, tombstones.RedactsReply(row, _removed));
    }
}
