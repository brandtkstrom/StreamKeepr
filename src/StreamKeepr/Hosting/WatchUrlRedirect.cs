using StreamKeepr.Infrastructure.Storage;
using StreamKeepr.Ui;

namespace StreamKeepr.Hosting;

/// <summary>
/// Sends a recording link that is not written the canonical way to its canonical address. The
/// stream id alone names the recording, so the channel segment is a claim about it: when that claim
/// is missing, differently cased, or another channel's, the recording is still known and the honest
/// answer is the one address the streamer would share rather than a 404.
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
        if (IsRedirectable(context.Request.Method) &&
            WatchUrl.TryParse(context.Request.Path.Value, out string? channel, out string? streamId) &&
            library.FindByStreamId(streamId) is { } recording &&
            !string.Equals(channel, recording.Channel, StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status301MovedPermanently;
            context.Response.Headers.Location =
                string.Concat(WatchUrl.For(recording.Channel, recording.StreamId), context.Request.QueryString);
            return;
        }

        await next(context);
    }

    /// <summary>
    /// A browser rewrites a 301 into a GET, so answering one for a state-changing method would
    /// silently drop it. Those requests are left to the page and its antiforgery check.
    /// </summary>
    private static bool IsRedirectable(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
}
