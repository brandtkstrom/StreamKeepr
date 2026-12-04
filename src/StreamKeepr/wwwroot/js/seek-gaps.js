// Pure seek-bar media-gap helpers (ADR-0019, player-contract §5).
// Handles filtering boundary gaps, 6 px pixel-distance merging, ±4 px hover hit testing,
// unmerged Shift+Arrow navigation, and the visually hidden aria-describedby summary.

import { formatTimecode } from "/js/timecode.js";

export const CUT_MERGE_PX = 6;
export const CUT_HIT_PX = 4;

// Timeline seconds are rounded to 0.1 s on the wire; treat positions within 0.05 s of a gap's
// mediaAt as standing on that gap so Shift+Arrow does not get stuck on floating-point jitter.
const GAP_NAV_EPSILON_SEC = 0.05;

/**
 * Returns media gaps that produce a seek-bar cut, sorted by `mediaAt`.
 * A gap at 0 or at/beyond the media end has no cut (player-contract §5).
 * @param {{ kind: "unrecorded" | "ad", wallStart: number, mediaAt: number, seconds: number }[]} mediaGaps
 * @param {number} duration
 */
export function visibleSeekGaps(mediaGaps, duration) {
  if (!Array.isArray(mediaGaps) || !Number.isFinite(duration) || !(duration > 0)) return [];
  return mediaGaps
    .filter(
      (g) =>
        g
        && Number.isFinite(g.mediaAt)
        && g.mediaAt > 0
        && g.mediaAt < duration
        && Number.isFinite(g.seconds)
        && g.seconds > 0,
    )
    .sort((a, b) => a.mediaAt - b.mediaAt);
}

/**
 * Computes rendered cuts for the seek bar, merging cuts closer than `mergePx` (default 6 px)
 * at the bar's current width. When `barWidthPx <= 0` (e.g. before layout), returns unmerged cuts
 * positioned by ratio so they still render cleanly once laid out.
 * @param {{ kind: "unrecorded" | "ad", wallStart: number, mediaAt: number, seconds: number }[]} mediaGaps
 * @param {number} duration
 * @param {number} barWidthPx
 * @param {number} [mergePx]
 */
export function mergeSeekCuts(mediaGaps, duration, barWidthPx, mergePx = CUT_MERGE_PX) {
  const gaps = visibleSeekGaps(mediaGaps, duration);
  if (gaps.length === 0) return [];

  const hasWidth = Number.isFinite(barWidthPx) && barWidthPx > 0;
  const clusters = [];

  for (const gap of gaps) {
    const x = hasWidth ? (gap.mediaAt / duration) * barWidthPx : 0;
    const prev = clusters.at(-1);
    if (prev && hasWidth && x - prev.lastX < mergePx) {
      prev.gaps.push(gap);
      prev.lastX = x;
    } else {
      clusters.push({ gaps: [gap], lastX: x });
    }
  }

  return clusters.map((cluster) => {
    const first = cluster.gaps[0];
    const last = cluster.gaps[cluster.gaps.length - 1];
    const mediaAt = (first.mediaAt + last.mediaAt) / 2;
    const ratio = mediaAt / duration;
    const totalSeconds = cluster.gaps.reduce((sum, g) => sum + g.seconds, 0);
    const allAd = cluster.gaps.every((g) => g.kind === "ad");
    const allUnrecorded = cluster.gaps.every((g) => g.kind === "unrecorded");
    const kind = allAd ? "ad" : allUnrecorded ? "unrecorded" : "mixed";

    return {
      mediaAt,
      ratio,
      x: hasWidth ? ratio * barWidthPx : 0,
      gaps: cluster.gaps,
      kind,
      totalSeconds,
    };
  });
}

/**
 * Finds the closest cut within `hitPx` (default ±4 px) of the pointer's ratio along the bar.
 * @param {ReturnType<typeof mergeSeekCuts>} cuts
 * @param {number} ratio
 * @param {number} barWidthPx
 * @param {number} [hitPx]
 */
export function findSeekCutNear(cuts, ratio, barWidthPx, hitPx = CUT_HIT_PX) {
  if (!Array.isArray(cuts) || cuts.length === 0) return null;
  if (!Number.isFinite(ratio) || !Number.isFinite(barWidthPx) || !(barWidthPx > 0)) return null;

  const pointerX = ratio * barWidthPx;
  let closest = null;
  let bestDistance = hitPx;

  for (const cut of cuts) {
    const distance = Math.abs(cut.x - pointerX);
    if (distance <= bestDistance) {
      bestDistance = distance;
      closest = cut;
    }
  }

  return closest;
}

/**
 * Returns the `mediaAt` of the previous (`direction < 0`) or next (`direction > 0`) media gap
 * relative to `currentTime`, walking every unmerged visible gap (player-contract §5).
 * Returns `null` when already at or beyond the first/last gap.
 * @param {{ kind: "unrecorded" | "ad", wallStart: number, mediaAt: number, seconds: number }[]} mediaGaps
 * @param {number} currentTime
 * @param {number} duration
 * @param {-1 | 1} direction
 */
export function adjacentMediaGapTime(mediaGaps, currentTime, duration, direction) {
  if (!Number.isFinite(currentTime) || !direction) return null;
  const gaps = visibleSeekGaps(mediaGaps, duration);
  if (gaps.length === 0) return null;

  if (direction > 0) {
    for (const gap of gaps) {
      if (gap.mediaAt > currentTime + GAP_NAV_EPSILON_SEC) return gap.mediaAt;
    }
    return null;
  }

  for (let i = gaps.length - 1; i >= 0; i--) {
    if (gaps[i].mediaAt < currentTime - GAP_NAV_EPSILON_SEC) return gaps[i].mediaAt;
  }
  return null;
}

/**
 * Formats a wall-clock duration in plain words for screen-reader descriptions:
 * e.g. 600 -> "10 minutes", 90 -> "1 minute 30 seconds", 45 -> "45 seconds", 3660 -> "1 hour 1 minute".
 * @param {number} seconds
 */
export function formatGapDurationWords(seconds) {
  const total = Number.isFinite(seconds) && seconds > 0 ? Math.max(1, Math.round(seconds)) : 0;
  if (total === 0) return "0 seconds";

  const hours = Math.floor(total / 3600);
  const minutes = Math.floor((total % 3600) / 60);
  const secs = total % 60;
  const parts = [];

  if (hours > 0) parts.push(`${hours} ${hours === 1 ? "hour" : "hours"}`);
  if (minutes > 0) parts.push(`${minutes} ${minutes === 1 ? "minute" : "minutes"}`);
  if (hours === 0 && secs > 0) parts.push(`${secs} ${secs === 1 ? "second" : "seconds"}`);

  return parts.join(" ");
}

/**
 * Formats the visually hidden `aria-describedby` text listing every unmerged gap
 * (player-contract §5): e.g. "2 media gaps: 1:02:13, not recorded for 10 minutes; …".
 * Returns `""` when there are no visible gaps.
 * @param {{ kind: "unrecorded" | "ad", wallStart: number, mediaAt: number, seconds: number }[]} mediaGaps
 * @param {number} duration
 */
export function formatSeekGapsDescription(mediaGaps, duration) {
  const gaps = visibleSeekGaps(mediaGaps, duration);
  if (gaps.length === 0) return "";

  const header = gaps.length === 1 ? "1 media gap" : `${gaps.length} media gaps`;
  const items = gaps.map((gap) => {
    const kindText = gap.kind === "ad" ? "ad break" : "not recorded";
    return `${formatTimecode(gap.mediaAt)}, ${kindText} for ${formatGapDurationWords(gap.seconds)}`;
  });

  return `${header}: ${items.join("; ")}`;
}
