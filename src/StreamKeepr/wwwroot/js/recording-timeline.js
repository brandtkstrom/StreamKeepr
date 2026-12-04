// Shared /api/recordings/{id}/timeline client, store, and media↔wall mapping (ADR-0019,
// backend-ui-contract §3e, player-contract §§5, 10). Consumed by both the video player's seek bar
// and the wall-clock viewer chart / viewer count readouts.

import { formatTimecode } from "/js/timecode.js";

export const TIMELINE_REFRESH_MS = 60_000;

export const EMPTY_TIMELINE = Object.freeze({
  recordingId: null,
  state: null,
  mediaDurationSec: 0,
  wallDurationSec: 0,
  pieces: Object.freeze([]),
  mediaGaps: Object.freeze([]),
  loaded: false,
});

const VALID_GAP_KINDS = new Set(["unrecorded", "ad"]);

export function timelineUrl(recordingId) {
  return `/api/recordings/${encodeURIComponent(recordingId)}/timeline`;
}

/**
 * Validates and normalizes a `/api/recordings/{id}/timeline` response payload.
 * @param {unknown} body
 * @param {string} recordingId
 */
export function parseTimeline(body, recordingId) {
  const rawPieces = Array.isArray(body?.pieces) ? body.pieces : [];
  const pieces = rawPieces
    .filter(
      (p) =>
        p
        && Number.isFinite(p.wallStart) && p.wallStart >= 0
        && Number.isFinite(p.mediaStart) && p.mediaStart >= 0
        && Number.isFinite(p.seconds) && p.seconds >= 0,
    )
    .map((p) => ({
      wallStart: p.wallStart,
      mediaStart: p.mediaStart,
      seconds: p.seconds,
    }));

  const rawGaps = Array.isArray(body?.mediaGaps) ? body.mediaGaps : [];
  const mediaGaps = rawGaps
    .filter(
      (g) =>
        g
        && VALID_GAP_KINDS.has(g.kind)
        && Number.isFinite(g.wallStart) && g.wallStart >= 0
        && Number.isFinite(g.mediaAt) && g.mediaAt >= 0
        && Number.isFinite(g.seconds) && g.seconds > 0,
    )
    .map((g) => ({
      kind: g.kind,
      wallStart: g.wallStart,
      mediaAt: g.mediaAt,
      seconds: g.seconds,
    }));

  return {
    recordingId,
    state: typeof body?.state === "string" ? body.state : null,
    mediaDurationSec: Number.isFinite(body?.mediaDurationSec) && body.mediaDurationSec >= 0
      ? body.mediaDurationSec
      : 0,
    wallDurationSec: Number.isFinite(body?.wallDurationSec) && body.wallDurationSec >= 0
      ? body.wallDurationSec
      : 0,
    pieces,
    mediaGaps,
    loaded: true,
  };
}

/**
 * Fetches `/api/recordings/{id}/timeline`.
 * A 404 returns an empty loaded timeline; non-2xx responses throw; a mismatched `recordingId`
 * returns `null` so the caller ignores stale payloads.
 * @param {string} recordingId
 * @param {{ fetch?: typeof globalThis.fetch, signal?: AbortSignal }} [options]
 */
export async function fetchTimeline(recordingId, { fetch = globalThis.fetch?.bind(globalThis), signal } = {}) {
  if (!recordingId || typeof fetch !== "function") return null;

  const response = await fetch(timelineUrl(recordingId), {
    signal,
    cache: "no-store",
    headers: { Accept: "application/json" },
  });

  if (response.status === 404) {
    return parseTimeline({ recordingId, pieces: [], mediaGaps: [] }, recordingId);
  }
  if (!response.ok) {
    throw new Error(`Recording timeline returned HTTP ${response.status}.`);
  }

  const body = await response.json();
  if (body?.recordingId !== recordingId) return null;
  return parseTimeline(body, recordingId);
}

/**
 * Maps media seconds to wall-clock seconds since `StartedAt` using `pieces` (media order).
 * At an exact gap boundary (`mediaAt`), maps to the start of the piece after the gap.
 * Falls back to identity (clamped to >= 0) when `pieces` is empty.
 * @param {{ wallStart: number, mediaStart: number, seconds: number }[]} pieces
 * @param {number} mediaSec
 */
export function mediaToWall(pieces, mediaSec) {
  if (!Number.isFinite(mediaSec)) return 0;
  const clamped = Math.max(0, mediaSec);
  if (!Array.isArray(pieces) || pieces.length === 0) return clamped;

  if (clamped < pieces[0].mediaStart) return pieces[0].wallStart;

  for (let i = 0; i < pieces.length; i++) {
    const piece = pieces[i];
    const isLast = i === pieces.length - 1;
    if (isLast) {
      return piece.wallStart + Math.max(0, clamped - piece.mediaStart);
    }
    if (piece.seconds > 0 && clamped < piece.mediaStart + piece.seconds) {
      return piece.wallStart + (clamped - piece.mediaStart);
    }
  }

  const last = pieces[pieces.length - 1];
  return last.wallStart + last.seconds;
}

/**
 * Maps wall-clock seconds since `StartedAt` to media seconds using `pieces` (media order).
 * Inside a no-media span, returns the first recorded moment after it (the next piece's
 * `mediaStart`, which equals the gap's `mediaAt`); after the last piece, returns the media end.
 * Falls back to identity (clamped to >= 0) when `pieces` is empty.
 * @param {{ wallStart: number, mediaStart: number, seconds: number }[]} pieces
 * @param {number} wallSec
 */
export function wallToMedia(pieces, wallSec) {
  if (!Number.isFinite(wallSec)) return 0;
  const clamped = Math.max(0, wallSec);
  if (!Array.isArray(pieces) || pieces.length === 0) return clamped;

  for (const piece of pieces) {
    if (clamped < piece.wallStart) return piece.mediaStart;
    if (clamped <= piece.wallStart + piece.seconds) {
      return piece.mediaStart + (clamped - piece.wallStart);
    }
  }

  const last = pieces[pieces.length - 1];
  return last.mediaStart + last.seconds;
}

/**
 * Formats the hover tooltip line for a single media gap or a merged group of gaps
 * (player-contract §§5, 10):
 * - Single unrecorded: "Not recorded · 10:32"
 * - Single ad break: "Ad break · 1:30"
 * - Merged all ad breaks: "2 ad breaks · 3:00"
 * - Merged mixed / unrecorded: "3 media gaps · 4:12"
 * @param {{ kind: "unrecorded" | "ad", seconds: number } | { kind: "unrecorded" | "ad", seconds: number }[]} gapOrGaps
 */
export function formatMediaGapTooltip(gapOrGaps) {
  const list = Array.isArray(gapOrGaps) ? gapOrGaps : gapOrGaps ? [gapOrGaps] : [];
  if (list.length === 0) return "";

  if (list.length === 1) {
    const gap = list[0];
    const label = gap.kind === "ad" ? "Ad break" : "Not recorded";
    return `${label} · ${formatTimecode(gap.seconds)}`;
  }

  const totalSeconds = list.reduce((sum, gap) => sum + (Number.isFinite(gap.seconds) ? gap.seconds : 0), 0);
  const allAds = list.every((gap) => gap.kind === "ad");
  const noun = allAds ? "ad breaks" : "media gaps";
  return `${list.length} ${noun} · ${formatTimecode(totalSeconds)}`;
}

// ----- Shared page-level timeline store (mirrors viewer-store.js) -----

let latest = null;
const listeners = new Set();

/** @param {ReturnType<typeof parseTimeline>} data */
export function publishTimeline(data) {
  if (!data?.recordingId) return;
  latest = data;
  for (const listener of [...listeners]) listener(data);
}

export function timelineFor(recordingId) {
  return latest?.recordingId === recordingId ? latest : null;
}

/** @returns {() => void} unsubscribe */
export function subscribeTimeline(listener) {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

/** Tests only: forget everything published. */
export function resetTimelineStore() {
  latest = null;
  listeners.clear();
}
