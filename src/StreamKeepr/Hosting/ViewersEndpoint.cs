using Microsoft.EntityFrameworkCore;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Hosting;

/// <summary>
/// Public read-only viewer-count samples for the Stats viewer chart (player contract §10). Like
/// chat and media, viewing is open; the private-home-use scope is the exposure boundary.
/// </summary>
public static class ViewersEndpoint
{
    public const string Route = "/api/recordings/{id}/viewers";

    public static async Task<IResult> HandleAsync(
        string id,
        HttpContext context,
        RecordingLibrary library,
        IDbContextFactory<RecordStoreDbContext> records,
        TimeProvider clock,
        CancellationToken ct)
    {
        // Samples grow while live; this applies to 404s as well.
        context.Response.Headers.CacheControl = "no-store";

        if (library.Find(id) is not { } summary)
            return Results.NotFound();

        IReadOnlyList<ViewerSample> samples = await ViewerSamples.ReadAsync(records, summary.Id, ct);
        // Whole seconds, as in the issue's schema; sample offsets keep their 0.1 s precision.
        long duration = (long)Math.Round(
            summary.WallDurationAt(clock.GetUtcNow()), MidpointRounding.AwayFromZero);
        return Results.Json(new ViewersResponse(ViewerSamples.Version, summary.Id, duration, samples));
    }
}

/// <summary>The <c>GET /api/recordings/{id}/viewers</c> body.</summary>
public sealed record ViewersResponse(
    int V, string RecordingId, long DurationSec, IReadOnlyList<ViewerSample> Samples);
