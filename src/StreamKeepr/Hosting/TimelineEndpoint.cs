using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StreamKeepr.Configuration;
using StreamKeepr.Infrastructure.Records;
using StreamKeepr.Infrastructure.Storage;

namespace StreamKeepr.Hosting;

/// <summary>
/// Public read-only recording timeline for the seek bar and viewer chart (backend-UI contract §3e,
/// ADR-0019). Viewing is open like media, chat, and viewers; private mode gates it via the
/// fallback policy.
/// </summary>
public static class TimelineEndpoint
{
    public const string Route = "/api/recordings/{id}/timeline";
    public const int Version = 1;

    public static async Task<IResult> HandleAsync(
        string id,
        HttpContext context,
        RecordingLibrary library,
        ChatLogStore chatStore,
        ChatTimelineCache partCache,
        IDbContextFactory<RecordStoreDbContext> records,
        IOptions<ChatOptions> chatOptions,
        TimeProvider clock,
        CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";

        if (library.Find(id) is not { } summary)
            return Results.NotFound();

        ChatSessionRow? chat = await chatStore.FindChatAsync(summary.Id, ct);
        double leadIn = chat?.LeadInSeconds ?? chatOptions.Value.LeadInSeconds;

        IReadOnlyList<TimelinePart> parts = [];
        try
        {
            string directory = chatStore.SessionDirectory(summary);
            parts = await partCache.GetPartsAsync(summary.Id, directory, summary.IsRecording, ct);
        }
        catch (ArgumentException)
        {
            // Unsafe channel/id: treat as having no media rather than failing.
        }

        IReadOnlyList<AdBreak> adBreaks = await AdBreaks.ReadAsync(records, summary.Id, ct);
        RecordingTimeline timeline = RecordingTimeline.Create(summary.StartedAt, leadIn, parts, adBreaks);

        string state = summary.IsRecording ? "recording" : "complete";
        long wallDuration = (long)Math.Round(
            summary.WallDurationAt(clock.GetUtcNow()), MidpointRounding.AwayFromZero);

        TimelinePieceResponse[] pieces = timeline.Pieces
            .Select(piece => new TimelinePieceResponse(
                RoundTenth(piece.WallStart),
                RoundTenth(piece.MediaStart),
                RoundTenth(piece.Seconds)))
            .ToArray();

        TimelineGapResponse[] gaps = timeline.MediaGaps
            .Select(gap => new TimelineGapResponse(
                gap.Kind == MediaGapKind.AdBreak ? "ad" : "unrecorded",
                RoundTenth(gap.WallStart),
                RoundTenth(gap.MediaAt),
                RoundTenth(gap.Seconds)))
            .ToArray();

        return Results.Json(new TimelineResponse(
            Version,
            summary.Id,
            state,
            RoundTenth(timeline.MediaDuration),
            wallDuration,
            pieces,
            gaps));
    }

    private static double RoundTenth(double value)
    {
        double rounded = Math.Round(value, 1, MidpointRounding.AwayFromZero);
        return rounded == 0 ? 0 : rounded;
    }
}

/// <summary>The <c>GET /api/recordings/{id}/timeline</c> body (backend-UI contract §3e).</summary>
public sealed record TimelineResponse(
    int V,
    string RecordingId,
    string State,
    double MediaDurationSec,
    long WallDurationSec,
    IReadOnlyList<TimelinePieceResponse> Pieces,
    IReadOnlyList<TimelineGapResponse> MediaGaps);

/// <summary>One recorded piece in <see cref="TimelineResponse"/>.</summary>
public sealed record TimelinePieceResponse(double WallStart, double MediaStart, double Seconds);

/// <summary>One media gap in <see cref="TimelineResponse"/>.</summary>
public sealed record TimelineGapResponse(string Kind, double WallStart, double MediaAt, double Seconds);
