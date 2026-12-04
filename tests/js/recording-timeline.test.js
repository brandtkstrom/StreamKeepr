import { afterEach, describe, expect, it, vi } from "vitest";
import {
  EMPTY_TIMELINE,
  TIMELINE_REFRESH_MS,
  fetchTimeline,
  formatMediaGapTooltip,
  mediaToWall,
  parseTimeline,
  publishTimeline,
  resetTimelineStore,
  subscribeTimeline,
  timelineFor,
  timelineUrl,
  wallToMedia,
} from "/js/recording-timeline.js";

describe("recording-timeline.js", () => {
  afterEach(() => {
    resetTimelineStore();
  });

  it("builds the encoded timeline endpoint URL and exports 60 s refresh cadence", () => {
    expect(TIMELINE_REFRESH_MS).toBe(60_000);
    expect(timelineUrl("rec/1 2")).toBe("/api/recordings/rec%2F1%202/timeline");
    expect(EMPTY_TIMELINE.loaded).toBe(false);
    expect(EMPTY_TIMELINE.pieces).toEqual([]);
    expect(EMPTY_TIMELINE.mediaGaps).toEqual([]);
  });

  it("parses valid pieces and mediaGaps while dropping malformed entries", () => {
    const parsed = parseTimeline(
      {
        v: 1,
        recordingId: "r1",
        state: "complete",
        mediaDurationSec: 1200,
        wallDurationSec: 1922,
        pieces: [
          { wallStart: 0, mediaStart: 0, seconds: 600 },
          { wallStart: -1, mediaStart: 0, seconds: 10 },
          { wallStart: 1232, mediaStart: 600, seconds: 600 },
        ],
        mediaGaps: [
          { kind: "unrecorded", wallStart: 600, mediaAt: 600, seconds: 632 },
          { kind: "ad", wallStart: 1500, mediaAt: 868, seconds: 90 },
          { kind: "unknown", wallStart: 100, mediaAt: 100, seconds: 30 },
          { kind: "ad", wallStart: 200, mediaAt: 200, seconds: 0 },
        ],
      },
      "r1",
    );

    expect(parsed).toEqual({
      recordingId: "r1",
      state: "complete",
      mediaDurationSec: 1200,
      wallDurationSec: 1922,
      pieces: [
        { wallStart: 0, mediaStart: 0, seconds: 600 },
        { wallStart: 1232, mediaStart: 600, seconds: 600 },
      ],
      mediaGaps: [
        { kind: "unrecorded", wallStart: 600, mediaAt: 600, seconds: 632 },
        { kind: "ad", wallStart: 1500, mediaAt: 868, seconds: 90 },
      ],
      loaded: true,
    });
  });

  it("fetches timeline with cache no-store, handles 404 as empty, rejects non-2xx, and ignores mismatched id", async () => {
    const okFetch = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: () => Promise.resolve({
        v: 1,
        recordingId: "r1",
        state: "complete",
        mediaDurationSec: 600,
        wallDurationSec: 600,
        pieces: [{ wallStart: 0, mediaStart: 0, seconds: 600 }],
        mediaGaps: [],
      }),
    });

    const controller = new AbortController();
    const loaded = await fetchTimeline("r1", { fetch: okFetch, signal: controller.signal });
    expect(okFetch).toHaveBeenCalledWith("/api/recordings/r1/timeline", {
      signal: controller.signal,
      cache: "no-store",
      headers: { Accept: "application/json" },
    });
    expect(loaded?.pieces).toHaveLength(1);

    const notFound = await fetchTimeline("r1", {
      fetch: vi.fn().mockResolvedValue({ ok: false, status: 404 }),
    });
    expect(notFound).toMatchObject({ recordingId: "r1", pieces: [], mediaGaps: [], loaded: true });

    const mismatched = await fetchTimeline("r1", {
      fetch: vi.fn().mockResolvedValue({
        ok: true,
        status: 200,
        json: () => Promise.resolve({ v: 1, recordingId: "r2", pieces: [], mediaGaps: [] }),
      }),
    });
    expect(mismatched).toBeNull();

    await expect(
      fetchTimeline("r1", { fetch: vi.fn().mockResolvedValue({ ok: false, status: 503 }) }),
    ).rejects.toThrow(/503/);
  });

  describe("mediaToWall and wallToMedia", () => {
    const pieces = [
      { wallStart: 10, mediaStart: 0, seconds: 600 },
      { wallStart: 1242, mediaStart: 600, seconds: 300 },
      { wallStart: 1632, mediaStart: 900, seconds: 300 },
    ];

    it("maps media seconds to wall seconds across unrecorded and ad-break gaps", () => {
      expect(mediaToWall(pieces, 0)).toBe(10);
      expect(mediaToWall(pieces, 300)).toBe(310);
      expect(mediaToWall(pieces, 599.9)).toBeCloseTo(609.9, 5);
      // At an exact gap boundary (mediaAt = 600), map to the start of the piece after the gap.
      expect(mediaToWall(pieces, 600)).toBe(1242);
      expect(mediaToWall(pieces, 750)).toBe(1392);
      expect(mediaToWall(pieces, 900)).toBe(1632);
      // Past the last piece extrapolates smoothly for live playback between refreshes.
      expect(mediaToWall(pieces, 1250)).toBe(1982);
    });

    it("maps wall seconds to media seconds, snapping voids to the first recorded moment after them", () => {
      // Before piece 0 (leading void) -> first recorded moment (0)
      expect(wallToMedia(pieces, 5)).toBe(0);
      // Inside piece 0
      expect(wallToMedia(pieces, 310)).toBe(300);
      // Inside unrecorded gap (610..1242) -> next piece's mediaStart (600)
      expect(wallToMedia(pieces, 900)).toBe(600);
      // Inside piece 1
      expect(wallToMedia(pieces, 1392)).toBe(750);
      // Inside ad break (1542..1632) -> next piece's mediaStart (900)
      expect(wallToMedia(pieces, 1600)).toBe(900);
      // After last piece (> 1932) -> media end (1200)
      expect(wallToMedia(pieces, 2100)).toBe(1200);
    });

    it("falls back to clamped identity when pieces are empty or input is invalid", () => {
      expect(mediaToWall([], 42)).toBe(42);
      expect(wallToMedia([], 42)).toBe(42);
      expect(mediaToWall([], -5)).toBe(0);
      expect(wallToMedia([], NaN)).toBe(0);
    });
  });

  describe("formatMediaGapTooltip", () => {
    it("formats single unrecorded, single ad break, merged mixed, and merged all-ad tooltips", () => {
      expect(formatMediaGapTooltip({ kind: "unrecorded", seconds: 632 })).toBe("Not recorded · 10:32");
      expect(formatMediaGapTooltip({ kind: "ad", seconds: 90 })).toBe("Ad break · 1:30");
      expect(
        formatMediaGapTooltip([
          { kind: "unrecorded", seconds: 120 },
          { kind: "ad", seconds: 90 },
          { kind: "unrecorded", seconds: 42 },
        ]),
      ).toBe("3 media gaps · 4:12");
      expect(
        formatMediaGapTooltip([
          { kind: "ad", seconds: 90 },
          { kind: "ad", seconds: 90 },
        ]),
      ).toBe("2 ad breaks · 3:00");
      expect(formatMediaGapTooltip([])).toBe("");
    });
  });

  it("publishes and subscribes to the latest recording timeline in the shared store", () => {
    const received = [];
    const unsubscribe = subscribeTimeline((data) => received.push(data.recordingId));

    const t1 = parseTimeline({ recordingId: "r1", pieces: [], mediaGaps: [] }, "r1");
    publishTimeline(t1);
    expect(timelineFor("r1")).toBe(t1);
    expect(timelineFor("r2")).toBeNull();
    expect(received).toEqual(["r1"]);

    unsubscribe();
    const t2 = parseTimeline({ recordingId: "r2", pieces: [], mediaGaps: [] }, "r2");
    publishTimeline(t2);
    expect(timelineFor("r1")).toBeNull();
    expect(timelineFor("r2")).toBe(t2);
    expect(received).toEqual(["r1"]);
  });
});
