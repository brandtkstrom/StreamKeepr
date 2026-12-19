using Serilog.Events;

namespace StreamKeepr.Hosting;

/// <summary>
/// Chooses the level of the one request-completion event. Failures remain visible: 5xx and
/// unhandled exceptions are <see cref="LogEventLevel.Error"/> and other 4xx responses are
/// <see cref="LogEventLevel.Warning"/>. A 499 on the media surface or a chat read is
/// <see cref="LogEventLevel.Debug"/> because a player abort is expected. Successful requests
/// on quiet paths (health probes, media, Blazor transport, static assets, player APIs) are
/// <see cref="LogEventLevel.Verbose"/>, which the shipped minimum level drops before the
/// event is built; everything else is <see cref="LogEventLevel.Information"/>.
/// </summary>
internal static class RequestLogPolicy
{
    // Sources of truth: MapHealthChecks in Program.cs, RecordingsMedia and LiveIndexEndpoint
    // (/media), and the ProgressEndpoint/ChatEndpoint/EmoteEndpoint routes (/api/recordings).
    // RequestLogPolicyTests pins the endpoint route constants to these prefixes. The health
    // routes are literals in Program.cs; RequestLoggingHostTests probes /health/live through the host.
    private static readonly PathString[] QuietPrefixes =
    [
        "/health",
        "/media",
        "/_blazor",
        "/_framework",
        "/_content",
        "/api/recordings",
    ];

    /// <summary>The <c>RequestLoggingOptions.GetLevel</c> callback.</summary>
    public static LogEventLevel GetLevel(HttpContext context, double elapsedMs, Exception? exception) =>
        GetLevel(context.Request.Path, context.Response.StatusCode, exception);

    public static LogEventLevel GetLevel(PathString path, int statusCode, Exception? exception)
    {
        if (exception is not null || statusCode >= StatusCodes.Status500InternalServerError)
            return LogEventLevel.Error;

        // A client-closed request on the media surface or a chat read (the chat pane
        // aborts superseded reads) is expected. It is still an unhandled exception (Error) if
        // one reaches the middleware.
        if (statusCode == StatusCodes.Status499ClientClosedRequest && IsAbortableRead(path))
            return LogEventLevel.Debug;

        if (statusCode >= StatusCodes.Status400BadRequest)
            return LogEventLevel.Warning;

        return IsQuiet(path) ? LogEventLevel.Verbose : LogEventLevel.Information;
    }

    private static bool IsAbortableRead(PathString path) =>
        path.StartsWithSegments("/media", StringComparison.OrdinalIgnoreCase)
        || IsChatRead(path);

    // ChatEndpoint.Route: /api/recordings/{id}/chat.
    private static bool IsChatRead(PathString path) =>
        path.StartsWithSegments("/api/recordings", StringComparison.OrdinalIgnoreCase)
        && path.Value!.EndsWith("/chat", StringComparison.OrdinalIgnoreCase);

    private static bool IsQuiet(PathString path) =>
        QuietPrefixes.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
        || IsStaticAsset(path);

    // MapStaticAssets serves wwwroot from the root, so static files are recognized by
    // extension. Media extensions are covered by the /media prefix, not listed here.
    private static bool IsStaticAsset(PathString path) =>
        path.HasValue && StaticAssetExtensions.Contains(Path.GetExtension(path.Value));

    private static readonly HashSet<string> StaticAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".js", ".mjs", ".css", ".map", ".png", ".jpg", ".jpeg", ".gif", ".svg", ".ico", ".webp",
        ".webmanifest", ".woff", ".woff2", ".ttf", ".otf",
    };
}
