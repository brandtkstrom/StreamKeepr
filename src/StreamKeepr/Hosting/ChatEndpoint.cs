using System.Globalization;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Hosting;

/// <summary>
/// Public read-only chat window. Viewing is open in Stream Keepr, so this follows media/progress;
/// the private-home-use scope is the exposure boundary.
/// </summary>
public static class ChatEndpoint
{
    public const string Route = "/api/recordings/{id}/chat";
    public const int DefaultLimit = 300;
    public const int MaxLimit = 1000;
    public const double DefaultWindowSeconds = 120;
    public const double MaxWindowSeconds = 600;

    public static async Task<IResult> Handle(
        string id,
        HttpContext context,
        RecordingLibrary library,
        ChatReader reader)
    {
        context.Response.Headers.CacheControl = "no-store";

        if (library.Find(id) is not { } summary)
            return Results.NotFound();

        if (!TryBool(context, "tail", defaultValue: false, out bool tail) ||
            !TryInt(context, "limit", DefaultLimit, out int limit) ||
            !TryDouble(context, "syncOffsetSec", required: false, out double offset))
        {
            return Results.BadRequest();
        }

        if (limit is < 1 or > MaxLimit ||
            Math.Abs(offset) > ChatReader.MaxSyncOffsetSeconds)
        {
            return Results.BadRequest();
        }

        if (!TryUserFilter(context, out ChatUserFilter? user))
            return Results.BadRequest();

        if (tail)
        {
            if (!TryDouble(context, "toSec", required: true, out double playhead) ||
                playhead < 0)
            {
                return Results.BadRequest();
            }

            return await ReadUnlessAbortedAsync(
                context, ct => reader.QueryTailAsync(summary, playhead, limit, offset, user, ct));
        }

        if (!TryDouble(context, "fromSec", required: true, out double from) ||
            from < 0 ||
            !TryDouble(context, "toSec", required: false, out double to))
        {
            return Results.BadRequest();
        }

        double defaultTo = from + DefaultWindowSeconds;
        to = context.Request.Query.ContainsKey("toSec") ? to : defaultTo;
        if (!double.IsFinite(to) || to <= from || to - from > MaxWindowSeconds)
            return Results.BadRequest();

        return await ReadUnlessAbortedAsync(
            context, ct => reader.QueryAsync(summary, from, to, limit, offset, user, ct));
    }

    /// <summary>
    /// Runs one chat read. The pane aborts a read whenever a newer one supersedes it, and a
    /// filtered read can scan the whole log, so aborts are routine: answer 499, the
    /// client-closed convention (see LiveIndexEndpoint), instead of letting the cancellation
    /// surface as an unhandled exception and a 500.
    /// </summary>
    private static async Task<IResult> ReadUnlessAbortedAsync(
        HttpContext context, Func<CancellationToken, Task<ChatQueryResult>> read)
    {
        try
        {
            return Results.Json(await read(context.RequestAborted));
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
            return Results.Empty;
        }
    }

    /// <summary>
    /// The optional chatter filter: <c>userId</c>, or <c>login</c> for a message without an ID,
    /// never both. Absent is unfiltered; anything <see cref="ChatUserFilter.TryCreate"/> refuses
    /// is a bad request.
    /// </summary>
    private static bool TryUserFilter(HttpContext context, out ChatUserFilter? filter)
    {
        IQueryCollection query = context.Request.Query;
        return ChatUserFilter.TryCreate(
            query.TryGetValue("userId", out var userId) ? userId.ToString() : null,
            query.TryGetValue("login", out var login) ? login.ToString() : null,
            out filter);
    }

    private static bool TryDouble(
        HttpContext context, string key, bool required, out double value)
    {
        value = 0;
        if (!context.Request.Query.TryGetValue(key, out var raw))
            return !required;

        return double.TryParse(
            raw.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
               double.IsFinite(value);
    }


    private static bool TryBool(
        HttpContext context, string key, bool defaultValue, out bool value)
    {
        value = defaultValue;
        if (!context.Request.Query.TryGetValue(key, out var raw))
            return true;

        return bool.TryParse(raw.ToString(), out value);
    }

    private static bool TryInt(
        HttpContext context, string key, int defaultValue, out int value)
    {
        value = defaultValue;
        if (!context.Request.Query.TryGetValue(key, out var raw))
            return true;

        return int.TryParse(
            raw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
