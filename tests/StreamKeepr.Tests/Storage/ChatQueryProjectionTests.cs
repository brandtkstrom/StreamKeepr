using System.Text.Json;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Tests.Storage;

public sealed class ChatQueryProjectionTests
{
    [Fact]
    public void Projects_stored_badges_emotes_reply_and_action_to_the_wire_shape()
    {
        ChatQueryMessage message = ChatQueryProjection.From(RichRow(), 12.3456, redactReply: false);

        Assert.Equal("m1", message.Id);
        Assert.Equal(12.346, message.Mt);
        Assert.Equal(1234, message.At);
        Assert.Equal("42", message.Uid);
        Assert.Equal("alice", message.Login);
        Assert.Equal("Alice", message.Display);
        Assert.Equal("#FF0000", message.Color);
        Assert.Equal(new ChatQueryBadge("subscriber", "12", "13"), Assert.Single(message.Badges));
        Assert.Equal("Kappa hi", message.Text);
        ChatQueryEmote emote = Assert.Single(message.Emotes);
        Assert.Equal("25", emote.Id);
        Assert.Equal(new ChatQueryEmoteRange(0, 4), Assert.Single(emote.Ranges));
        Assert.Equal(100, message.Bits);
        Assert.Equal(new ChatQueryReply("p1", "bob", "Bob", "parent"), message.Reply);
        Assert.True(message.Action);
        Assert.True(message.Highlighted);
        Assert.True(message.FirstMessage);
    }

    [Fact]
    public void Pins_the_wire_message_json_names()
    {
        ChatQueryMessage message = ChatQueryProjection.From(RichRow(), 12.3456, redactReply: false);

        // Default options, not the API's web defaults: the names must not depend on them.
        using JsonDocument json = JsonDocument.Parse(
            JsonSerializer.Serialize(message, new JsonSerializerOptions()));
        JsonElement root = json.RootElement;
        Assert.Equal("m1", root.GetProperty("id").GetString());
        Assert.Equal(12.346, root.GetProperty("mt").GetDouble());
        Assert.Equal(1234, root.GetProperty("at").GetInt64());
        Assert.Equal("42", root.GetProperty("uid").GetString());
        Assert.Equal("alice", root.GetProperty("login").GetString());
        Assert.Equal("Alice", root.GetProperty("display").GetString());
        Assert.Equal("#FF0000", root.GetProperty("color").GetString());
        JsonElement badge = root.GetProperty("badges")[0];
        Assert.Equal("subscriber", badge.GetProperty("set").GetString());
        Assert.Equal("12", badge.GetProperty("version").GetString());
        Assert.Equal("13", badge.GetProperty("info").GetString());
        Assert.Equal("Kappa hi", root.GetProperty("text").GetString());
        JsonElement emote = root.GetProperty("emotes")[0];
        Assert.Equal("25", emote.GetProperty("id").GetString());
        JsonElement range = emote.GetProperty("ranges")[0];
        Assert.Equal(0, range.GetProperty("from").GetInt32());
        Assert.Equal(4, range.GetProperty("to").GetInt32());
        Assert.Equal(100, root.GetProperty("bits").GetInt32());
        JsonElement reply = root.GetProperty("reply");
        Assert.Equal("p1", reply.GetProperty("id").GetString());
        Assert.Equal("bob", reply.GetProperty("login").GetString());
        Assert.Equal("Bob", reply.GetProperty("display").GetString());
        Assert.Equal("parent", reply.GetProperty("text").GetString());
        Assert.True(root.GetProperty("action").GetBoolean());
        Assert.True(root.GetProperty("highlighted").GetBoolean());
        Assert.True(root.GetProperty("firstMessage").GetBoolean());
    }

    [Fact]
    public void Refuses_a_row_without_text()
    {
        var row = new ChatMessageRow
        {
            Id = 8,
            SessionId = "session",
            MessageId = "m2",
            Login = "alice",
            Display = "Alice",
            BadgesJson = "[]",
            EmotesJson = "[]",
            Text = null,
        };

        Assert.Throws<InvalidOperationException>(
            () => ChatQueryProjection.From(row, 0, redactReply: false));
    }

    private static ChatMessageRow RichRow() => new()
    {
        Id = 7,
        SessionId = "session",
        MessageId = "m1",
        At = 1234,
        UserId = "42",
        Login = "alice",
        Display = "Alice",
        Color = "#FF0000",
        BadgesJson = """[{"set":"subscriber","version":"12","info":"13"}]""",
        Text = "Kappa hi",
        EmotesJson = """[{"id":"25","ranges":[{"from":0,"to":4}]}]""",
        Bits = 100,
        ReplyMessageId = "p1",
        ReplyLogin = "bob",
        ReplyDisplay = "Bob",
        ReplyText = "parent",
        IsAction = true,
        IsHighlighted = true,
        IsFirstMessage = true,
    };
}
