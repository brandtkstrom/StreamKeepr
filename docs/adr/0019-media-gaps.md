# Media gaps on the seek bar and a wall-clock viewer chart

## Status

Accepted (2026-12-03).

## Context

A session's media can miss parts of the broadcast in two ways. When a recorder run ends and a later part starts, the time between them is not recorded. When Streamlink skips a Twitch ad break, the time inside a part is missing. The session index stitches parts with `#EXT-X-DISCONTINUITY` and FFmpeg's program date time counts segment durations, so the media timeline closes both kinds of hole without a trace: the player shows a shorter recording with nothing where content is missing.

The viewer chart has a related bug. Viewer samples are stored as seconds since `session.StartedAt` (wall clock), but the chart's playhead and seek use media seconds, so after the first unrecorded stretch the chart, the playhead readout and chart seeks drift by the length of the gap.

## Decision

- **Media gap** is the name for a stretch of broadcast missing from the media: an *unrecorded* stretch between parts, or an *ad break* inside a part (`GLOSSARY.md`). It is never called just "gap", which belongs to the chat log.
- **The player keeps the media timeline.** The seek bar, keyboard, chapters, resume, `sk:playhead` and `PlayerBridge` stay in media seconds. Each media gap is a zero-width, 3 px cut through the track in `warning`. Cuts closer than 6 px at the current bar width merge into one cut. The hover tooltip names the kind and wall-clock length ("Not recorded · 10:32", "Ad break · 1:30", "3 media gaps · 4:12"). The slider describes every gap, and Shift+←/→ jumps to the previous/next gap.
- **The viewer chart is wall-clock.** Its x axis runs from `StartedAt` to the session end (or now), so media gaps have their real width and samples taken during them are still drawn. Spans with no media are drawn as a faint full-height `warning` band with the line dimmed. Spans with no viewer samples are drawn as a dashed `tertiary` bridge at about 40 %. The playhead is mapped media→wall to draw it; pressing inside a span with no media seeks to the first recorded moment after it.
- **One server model, one endpoint.** A pure `RecordingTimeline` derives the recorded pieces (`wallStart`, `mediaStart`, `seconds`) and media gaps (`wallStart`, `mediaAt`, `seconds`, `kind`) from the parsed parts and stored ad breaks. `GET /api/recordings/{id}/timeline` serves it to the seek bar and the chart; `/viewers` stays samples-only. Live clients refetch every 60 s and on Reconnecting→Recording; a gap still open has no "after" and is not shown yet.
- **Thresholds.** An unrecorded stretch counts when the next part's content starts more than 1 s after the previous part's content ends: the same threshold `ChatTimeline` uses. Short gaps are never hidden; only the seek bar's pixel merging groups them.
- **Ad breaks are captured, not measured.** The recorder stores each Streamlink `Detected advertisement break of N seconds` notice as an `AdBreaks` row (session, part, `DetectedAt`, `AnnouncedSeconds`). Its media position is estimated from `DetectedAt` against the part's first program date time, less earlier breaks in that part. Its length is the announced length. Earlier recordings get no backfill.
- **Partial is unchanged.** The library's Partial state still means more than one part. Ad breaks show only in the player.

## Considered options

- **A wall-clock seek bar with voids to scale.** Rejected: every seek, keyboard step, chapter, resume position and `sk:playhead` consumer would need a wall↔media conversion, and the bar would no longer match `video.duration`.
- **A media-time viewer chart.** Rejected by the owner: viewer counts during unrecorded stretches are worth seeing, and the chart describes the broadcast, not just the media.
- **Measuring ad breaks from per-segment wall times.** Rejected: precise, but it means changing how FFmpeg/the recorder stamp segments, which is far more invasive than a marker needs.
- **Hiding short gaps.** Rejected: one rule (1 s) shared with chat replay, with crowding handled visually.
- **Media gaps on the viewers endpoint (`/viewers` v2).** Rejected: the seek bar would depend on a viewer-data endpoint.

## Consequences

- Two clocks are visible on the watch page; the server owns the mapping between them and clients only convert through `pieces`.
- A new `AdBreaks` table, so an EF migration. Recorder ad-break capture is best-effort: a failed write logs one warning and never affects recording.
- Ad-break positions and lengths are approximate (seconds), fine for a marker but not frame-exact.
- `ChatTimeline` and `RecordingTimeline` both derive part timing until chat moves onto `RecordingTimeline` (follow-up).
