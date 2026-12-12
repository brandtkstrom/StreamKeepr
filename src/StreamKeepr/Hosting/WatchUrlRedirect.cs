using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Ui;

namespace StreamKeepr.Hosting;

/// <summary>
/// Sends a recording link that is not written the canonical way to its canonical address. The
/// stream id alone names the recording, so the channel segment is a claim about it: when that claim
/// is missing, differently cased, or another channel's, the recording is still known and the honest
/// answer is the one address the streamer would share rather than a 404.
/// <para>
/// The older one-segment address is corrected the same way when the recording has a canonical
/// address to be corrected to. A recording that predates the stream id column has none, so that
/// address is answered by the page instead.
/// </para>
/// <para>
/// Only the path is corrected. The query is carried over untouched, so an autoplay selection or a
/// library view survives the correction, and the redirect is a 301 because the URL does not change
/// meaning; caching it is the point.
/// </para>
/// </summary>
public sealed class WatchUrlRedirect(RequestDelegate next, RecordingLibrary library)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (IsRedirectable(context.Request.Method) && CanonicalTarget(context.Request.Path.Value) is { } target)
        {
            context.Response.StatusCode = StatusCodes.Status301MovedPermanently;
            context.Response.Headers.Location = string.Concat(target, context.Request.QueryString);
            return;
        }

        await next(context);
    }

    /// <summary>
    /// The address the link should have been written with, or null when it is already that address or
    /// names no recording this app knows.
    /// </summary>
    private string? CanonicalTarget(string? path)
    {
        if (path is null)
            return null;

        if (WatchUrl.TryParse(path, out _, out string? streamId))
        {
            return library.FindByStreamId(streamId) is { } recording
                ? Redirected(path, recording.Channel, recording.StreamId)
                : null;
        }

        if (WatchUrl.TryAddress(path, out string? recordingId, out _) &&
            recordingId is { } legacyId &&
            library.Find(legacyId) is { } legacy)
        {
            return Redirected(path, legacy.Channel, legacy.StreamId);
        }

        return null;
    }

    /// <summary>
    /// The canonical address for a recording, or null when the request already asked for precisely
    /// that. Comparing the finished address rather than its parts is what keeps this from answering a
    /// link with itself when the stored channel is not spelled the way the address is built: a login
    /// is ASCII-safe and normalized, so the two are directly comparable. A recording with no channel
    /// or no stream id has no canonical address, so the page answers its link instead.
    /// </summary>
    private static string? Redirected(string path, string channel, string streamId)
    {
        if (string.IsNullOrWhiteSpace(channel) || string.IsNullOrWhiteSpace(streamId))
            return null;

        string target = WatchUrl.For(channel, streamId);
        return string.Equals(path, target, StringComparison.Ordinal) ? null : target;
    }

    /// <summary>
    /// A browser rewrites a 301 into a GET, so answering one for a state-changing method would
    /// silently drop it. Those requests are left to the page and its antiforgery check.
    /// </summary>
    private static bool IsRedirectable(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
}
