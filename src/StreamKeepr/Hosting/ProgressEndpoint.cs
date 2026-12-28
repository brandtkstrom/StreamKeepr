using System.Text.Json;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Hosting;

/// <summary>
/// Public <c>PUT /api/recordings/{id}/progress</c>, used by the player's keepalive flush on
/// page hide and route change. Viewing is open, so it needs no sign-in or antiforgery token.
/// </summary>
public static class ProgressEndpoint
{
    public const string Route = "/api/recordings/{id}/progress";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<IResult> HandleAsync(
        string id,
        HttpContext context,
        RecordingLibrary library,
        IViewingStore viewing,
        CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";

        // The body is read here rather than bound so every rejection carries no-store and
        // reads the same way: missing, malformed, non-finite, negative, or without a viewer is a 400.
        ProgressRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<ProgressRequest>(
                context.Request.Body, Json, ct);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }

        if (request?.Viewer is null || !double.IsFinite(request.PositionSec) || request.PositionSec < 0)
            return Results.BadRequest();

        if (library.Find(id) is null)
            return Results.NotFound();

        // The person comes from this request's own sign-in. When that is not who the page was
        // opened as (signed out, or another account, in another tab), the write belongs to nobody
        // here and is dropped (ADR-0025).
        Viewer viewer = Viewer.Of(context.User);
        if (!string.Equals(viewer.Key, request.Viewer, StringComparison.Ordinal))
            return Results.Conflict();

        await viewing.SavePositionAsync(viewer, id, request.PositionSec);
        return Results.NoContent();
    }
}
