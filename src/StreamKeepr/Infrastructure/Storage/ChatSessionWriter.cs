using System.Text;
using StreamKeepr.Configuration;
using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Captures one active session's chat into the record store: messages (deduplicated by id) and
/// other events are buffered and written in batches, when a batch fills, on
/// <see cref="Flush"/>, and on close. It enforces the per-session byte cap and, on finalize,
/// runs the opt-in purge. A failed write is logged, its batch skipped (ADR-0014) and replayed as a gap; it never
/// throws to capture. All methods are serialized by its own lock.
/// </summary>
internal sealed class ChatSessionWriter(
    RecordingSummary summary,
    string source,
    ChatOptions options,
    ChatRecords records,
    ChatTotals stored,
    int batchSize,
    TimeProvider clock,
    ILogger logger)
{
    /// <summary>The <c>Transport</c> recorded on the chat row; both sources speak IRC over WebSocket.</summary>
    private const string Transport = "wss";

    /// <summary>Twitch rarely resends an id far apart; this bounds the dedupe set's memory.</summary>
    private const int RecentIdWindow = 4096;

    /// <summary>Per-row overhead in the stored-bytes estimate: ids, times and flags.</summary>
    private const int RowOverheadBytes = 32;

    private readonly object _gate = new();
    private readonly HashSet<string> _recentIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _recentOrder = new();
    private readonly List<ChatMessageRow> _pendingMessages = [];
    private readonly List<ChatEventRow> _pendingEvents = [];
    private long _pendingBytes;
    private bool _pendingTruncated;
    private bool _closed;
    private bool _truncated = stored.Truncated;
    private int _messageCount = stored.MessageCount;
    private long _lastMessageAt = stored.LastMessageAt;
    private long _approxBytes = stored.Bytes;

    public string Channel => summary.Channel;

    public void Append(ChatSourceEvent evt)
    {
        lock (_gate)
        {
            if (_closed || _truncated)
                return;

            if (evt is ChatSourceEvent.MessageEvent message)
            {
                AppendMessage(message.Message);

                // The message that reaches the cap is kept; nothing after it is.
                if (_approxBytes >= options.MaxBytesPerSession)
                {
                    Truncate();
                    return;
                }
            }
            else if (ToEvent(evt) is { } row)
            {
                _pendingEvents.Add(row);
                if (evt is ChatSourceEvent.Dropped drop)
                    LogDropped(drop);
            }

            if (_pendingMessages.Count + _pendingEvents.Count >= batchSize)
                FlushLocked();
        }
    }

    /// <summary>Writes whatever is buffered; a no-op when nothing is.</summary>
    public void Flush()
    {
        lock (_gate)
            FlushLocked();
    }

    private ChatEventRow? ToEvent(ChatSourceEvent evt)
    {
        ChatEventRow row;
        switch (evt)
        {
            case ChatSourceEvent.Delete delete:
                row = NewEvent(ChatEventKinds.Delete, delete.AtMs);
                row.TargetMessageId = delete.TargetId;
                return row;

            case ChatSourceEvent.Clear clear:
                row = NewEvent(
                    clear.TargetUserId is null && clear.TargetLogin is null
                        ? ChatEventKinds.ClearAll
                        : ChatEventKinds.ClearUser,
                    clear.AtMs);
                row.TargetUserId = clear.TargetUserId;
                row.TargetLogin = clear.TargetLogin;
                return row;

            case ChatSourceEvent.RoomState room:
                row = NewEvent(ChatEventKinds.RoomState, room.AtMs);
                row.EmoteOnly = room.EmoteOnly;
                row.SubscribersOnly = room.SubscribersOnly;
                row.UniqueChat = room.UniqueChat;
                row.SlowSeconds = room.SlowSeconds;
                return row;

            case ChatSourceEvent.Notice notice:
                row = NewEvent(ChatEventKinds.Notice, notice.AtMs);
                row.Reason = notice.Text;
                return row;

            case ChatSourceEvent.Gap gap:
                row = NewEvent(ChatEventKinds.Gap, gap.AtMs);
                row.FromAt = gap.FromMs;
                row.ToAt = gap.ToMs;
                row.Reason = gap.Reason;
                return row;

            case ChatSourceEvent.Dropped dropped:
                row = NewEvent(ChatEventKinds.Dropped, dropped.AtMs);
                row.FromAt = dropped.FromMs;
                row.ToAt = dropped.ToMs;
                row.Count = dropped.Count;
                row.Reason = ChatGapReasons.QueueFull;
                return row;

            default:
                return null;
        }
    }

    /// <summary>
    /// Logged only when the range is kept. A range arriving after the session is closed or
    /// truncated is discarded with it; the truncation warning already covers that loss.
    /// </summary>
    private void LogDropped(ChatSourceEvent.Dropped dropped) =>
        logger.LogWarning(
            "Chat capture for {Channel} dropped {Count} messages between {DroppedFrom} and {DroppedTo} in session {SessionId}; the capture queue was full.",
            summary.Channel,
            dropped.Count,
            DateTimeOffset.FromUnixTimeMilliseconds(dropped.FromMs),
            DateTimeOffset.FromUnixTimeMilliseconds(dropped.ToMs),
            summary.Id);

    public void Close(bool finalize)
    {
        lock (_gate)
        {
            if (_closed)
                return;

            _closed = true;
            FlushLocked();
            if (finalize)
                Finish();

            logger.LogInformation(
                "Chat session {SessionId} for {Channel} closed with {MessageCount} messages ({Bytes} message bytes); finalized: {Finalized}.",
                summary.Id, summary.Channel, _messageCount, _approxBytes, finalize);
        }
    }

    /// <summary>Marks the chat complete and runs the opt-in purge; a session without chat is left without.</summary>
    private void Finish()
    {
        DateTimeOffset now = clock.GetUtcNow();
        try
        {
            if (!records.Finish(summary.Id, now) || options.PurgeDeletedText != ChatPurgeMode.OnFinalize)
                return;
        }
        catch (Exception ex) when (RecordStoreFailures.IsStoreFailure(ex))
        {
            logger.LogWarning(ex, "Chat for {SessionId} could not be stored as complete.", summary.Id);
            return;
        }

        try
        {
            if (records.Purge(summary.Id, now) is null)
                return;
        }
        catch (Exception ex) when (RecordStoreFailures.IsStoreFailure(ex))
        {
            logger.LogWarning(ex, "Chat purge failed for {SessionId}; the log is unchanged and the query path still hides deleted text.",
                summary.Id);
            return;
        }

        CheckpointWriteAheadLog();
    }

    /// <summary>The purge is committed either way; this only decides how soon its old page images leave the disk.</summary>
    private void CheckpointWriteAheadLog()
    {
        try
        {
            if (!records.CheckpointWriteAheadLog())
            {
                logger.LogWarning(
                    "Chat for {SessionId} was purged, but an open reader or another checkpoint kept the write-ahead log from being emptied; purged text stays in it until later writes reuse it.",
                    summary.Id);
            }
        }
        catch (Exception ex) when (RecordStoreFailures.IsStoreFailure(ex))
        {
            logger.LogWarning(ex,
                "Chat for {SessionId} was purged, but the write-ahead log could not be emptied; purged text stays in it until later writes reuse it.",
                summary.Id);
        }
    }

    private void Truncate()
    {
        // Open-ended: nothing after the last stored message is captured for the session.
        long now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        ChatEventRow truncated = NewEvent(ChatEventKinds.Truncated, now);
        truncated.FromAt = _lastMessageAt > 0 ? _lastMessageAt : now;
        truncated.Count = _messageCount;
        _pendingEvents.Add(truncated);
        _pendingTruncated = true;
        _truncated = true;
        FlushLocked();
        logger.LogWarning(
            "Chat for {Session} reached {Limit} bytes; capture stopped for this session.",
            summary.Id, options.MaxBytesPerSession);
    }

    /// <summary>Buffers the message unless it is a recent duplicate.</summary>
    private void AppendMessage(ChatMessage message)
    {
        if (message.Id.Length > 0 && !_recentIds.Add(message.Id))
            return;

        if (message.Id.Length > 0)
        {
            _recentOrder.Enqueue(message.Id);
            while (_recentOrder.Count > RecentIdWindow)
                _recentIds.Remove(_recentOrder.Dequeue());
        }

        ChatMessageRow row = ToRow(message);
        long bytes = EstimateBytes(row);
        _pendingMessages.Add(row);
        _pendingBytes += bytes;
        _messageCount++;
        _lastMessageAt = Math.Max(_lastMessageAt, message.AtMs);
        _approxBytes += bytes;
    }

    private ChatMessageRow ToRow(ChatMessage message) => new()
    {
        SessionId = summary.Id,
        MessageId = message.Id,
        At = message.AtMs,
        Local = message.AtIsLocal ? true : null,
        UserId = message.UserId,
        Login = message.Login,
        Display = message.DisplayName,
        Color = message.Color,
        BadgesJson = ChatRecords.SerializeBadges(
            message.Badges.Select(badge => new StoredChatBadge(badge.Set, badge.Version, badge.Info))),
        Text = message.Text,
        EmotesJson = ChatRecords.SerializeEmotes(
            message.Emotes.Select(emote => new StoredChatEmote(
                emote.Id,
                emote.Ranges.Select(range => new StoredChatRange(range.Start, range.End)).ToArray()))),
        Bits = message.Bits,
        ReplyMessageId = message.Reply?.Id,
        ReplyLogin = message.Reply?.Login,
        ReplyDisplay = message.Reply?.DisplayName,
        ReplyText = message.Reply?.Text,
        IsAction = message.Action,
        IsHighlighted = message.Highlighted,
        IsFirstMessage = message.FirstMessage,
    };

    /// <summary>The UTF-8 size of a row's text columns plus a fixed overhead; the cap's measure.</summary>
    private static long EstimateBytes(ChatMessageRow row) =>
        RowOverheadBytes +
        Utf8(row.MessageId) + Utf8(row.UserId) + Utf8(row.Login) + Utf8(row.Display) +
        Utf8(row.Color) + Utf8(row.BadgesJson) + Utf8(row.Text) + Utf8(row.EmotesJson) +
        Utf8(row.ReplyMessageId) + Utf8(row.ReplyLogin) + Utf8(row.ReplyDisplay) + Utf8(row.ReplyText);

    private static int Utf8(string? value) => value is null ? 0 : Encoding.UTF8.GetByteCount(value);

    private ChatEventRow NewEvent(string kind, long at) => ChatRecords.NewEvent(summary.Id, kind, at);

    /// <summary>
    /// Writes the buffer as one batch. The buffer is cleared first, so a failed batch is logged
    /// and skipped rather than retried forever against a broken store.
    /// </summary>
    private void FlushLocked()
    {
        if (_pendingMessages.Count == 0 && _pendingEvents.Count == 0)
            return;

        var batch = new ChatBatch(
            summary.Id,
            NewSession,
            _pendingMessages.ToArray(),
            _pendingEvents.ToArray(),
            _pendingBytes,
            _lastMessageAt,
            _pendingTruncated);
        _pendingMessages.Clear();
        _pendingEvents.Clear();
        _pendingBytes = 0;
        _pendingTruncated = false;

        try
        {
            records.Write(batch);
        }
        catch (Exception ex) when (RecordStoreFailures.IsStoreFailure(ex))
        {
            logger.LogWarning(ex,
                "Chat for {SessionId} could not be stored; {MessageCount} messages and {EventCount} events were skipped.",
                summary.Id, batch.Messages.Count, batch.Events.Count);

            // Count only what reached the store, for the byte cap and the close log.
            _messageCount -= batch.Messages.Count;
            _approxBytes -= batch.Bytes;
            _pendingEvents.Add(LostBatchGap(batch));

            // Capture stays stopped, so the truncation must reach the store with a later batch
            // or a reopened writer would read the session as open and resume capture.
            if (batch.Truncated)
            {
                _pendingEvents.Add(batch.Events.Single(evt => evt.Kind == ChatEventKinds.Truncated));
                _pendingTruncated = true;
            }
        }
    }

    /// <summary>
    /// A gap over the skipped batch's time range, so replay shows the loss instead of a silent
    /// hole. It is buffered for the next batch; if that one fails too, the next gap widens to
    /// cover this one, so a broken store leaves at most one pending gap.
    /// </summary>
    private ChatEventRow LostBatchGap(ChatBatch batch)
    {
        IEnumerable<long> starts = batch.Messages.Select(message => message.At)
            .Concat(batch.Events.Select(evt => evt.FromAt ?? evt.At));
        IEnumerable<long> ends = batch.Messages.Select(message => message.At)
            .Concat(batch.Events.Select(evt => evt.ToAt ?? evt.At));
        long from = starts.Min();
        long to = ends.Max();
        ChatEventRow gap = NewEvent(ChatEventKinds.Gap, to);
        gap.FromAt = from;
        gap.ToAt = to;
        gap.Reason = ChatGapReasons.StoreFailed;
        return gap;
    }

    private ChatSessionRow NewSession() => new()
    {
        SessionId = summary.Id,
        Source = source,
        Transport = Transport,
        Status = ChatStates.Recording,
        StartedAt = summary.StartedAt,
        LeadInSeconds = options.LeadInSeconds,
    };
}
