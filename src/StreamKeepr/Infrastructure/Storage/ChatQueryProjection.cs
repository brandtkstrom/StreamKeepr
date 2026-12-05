using StreamKeepr.Infrastructure.Records;

namespace StreamKeepr.Infrastructure.Storage;

/// <summary>
/// Projects a record-store chat row into the query's wire message. The stored badge and emote
/// JSON is parsed into the storage shapes and then mapped to the independent wire shapes, so
/// a storage or wire change cannot silently rewrite the other's contract. <paramref name="redactReply"/>
/// is the query's tombstone decision for the quoted parent.
/// </summary>
internal static class ChatQueryProjection
{
    public static ChatQueryMessage From(ChatMessageRow row, double media, bool redactReply)
    {
        ArgumentNullException.ThrowIfNull(row);

        string text = row.Text ?? throw new InvalidOperationException(
            $"Chat message row {row.Id} has no text; only shown messages are projected.");

        ChatQueryReply? reply = row.ReplyMessageId is null || redactReply
            ? null
            : new ChatQueryReply(
                row.ReplyMessageId, row.ReplyLogin, row.ReplyDisplay, row.ReplyText);

        return new ChatQueryMessage(
            row.MessageId,
            Math.Round(media, 3),
            row.At,
            row.UserId,
            row.Login,
            row.Display,
            row.Color,
            Badges(row.BadgesJson),
            text,
            Emotes(row.EmotesJson),
            row.Bits,
            reply,
            row.IsAction,
            row.IsHighlighted,
            row.IsFirstMessage);
    }

    private static ChatQueryBadge[] Badges(string json) =>
        ChatRecords.DeserializeList<StoredChatBadge>(json)
            .Select(badge => new ChatQueryBadge(badge.Set, badge.Version, badge.Info))
            .ToArray();

    private static ChatQueryEmote[] Emotes(string json) =>
        ChatRecords.DeserializeList<StoredChatEmote>(json)
            .Select(emote => new ChatQueryEmote(
                emote.Id,
                emote.Ranges.Select(range => new ChatQueryEmoteRange(range.Start, range.End)).ToArray()))
            .ToArray();
}
