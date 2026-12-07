// Viewer-count chart for the Stats panel's Stream section (player contract §10, StatsPanel card).
// The figures and geometry are pure so Vitest covers them without a browser; drawViewerChart
// only owns the chart's SVG and label children. StatsPanel.razor.js owns fetching and events.

import { formatCount } from "/js/stats.js";
import { formatTimecode } from "/js/timecode.js";
import { formatMediaGapTooltip, mediaToWall } from "/js/recording-timeline.js";

/** Consecutive viewer samples strictly more than 90 s apart draw a dashed bridge instead of a solid segment. */
export const NO_SAMPLE_GAP_SEC = 90;

// Uncovered start/end stretches use the same 1 s threshold as RecordingTimeline so whole-second
// rounding on /viewers durationSec never produces a phantom band.
const UNCOVERED_MIN_SEC = 1;

function viewers(count) {
  return `${formatCount(count)} ${count === 1 ? "viewer" : "viewers"}`;
}

/** Human-readable wall-clock duration for the screen-reader table ("10 min", "30 s", "1 min 30 s"). */
export function formatGapDuration(seconds) {
  const total = Number.isFinite(seconds) && seconds > 0 ? Math.round(seconds) : 0;
  if (total < 60) return `${total} s`;
  const hours = Math.floor(total / 3600);
  const minutes = Math.floor((total % 3600) / 60);
  const secs = total % 60;
  if (hours > 0) return minutes > 0 ? `${hours} hr ${minutes} min` : `${hours} hr`;
  return secs > 0 ? `${minutes} min ${secs} s` : `${minutes} min`;
}

/** Screen-reader table value for a media gap row: "not recorded, 10 min" or "ad break, 1 min 30 s". */
export function formatMediaGapTableValue(gap) {
  const label = gap?.kind === "ad" ? "ad break" : "not recorded";
  return `${label}, ${formatGapDuration(gap?.seconds ?? 0)}`;
}

/** The hover tooltip: "38:00 · 1,658 viewers", plus a second line over a no-media band. */
export function formatViewerTip(seconds, count, band = null) {
  const base = `${formatTimecode(seconds)} · ${viewers(count)}`;
  if (!band) return base;
  const gapLine = formatMediaGapTooltip(band);
  return gapLine ? `${base}\n${gapLine}` : base;
}

/** Gridline labels: 0 · 500 · 1k · 2.5k · 2M. */
export function formatCompactCount(value) {
  if (!Number.isFinite(value)) return "";
  const trim = (number) => String(Math.round(number * 10) / 10);
  if (Math.abs(value) >= 1e6) return `${trim(value / 1e6)}M`;
  if (Math.abs(value) >= 1e3) return `${trim(value / 1e3)}k`;
  return String(Math.round(value));
}

/** Now (latest), Peak (maximum and its first time) and Average (rounded mean); null when empty. */
export function viewerSummary(samples) {
  const list = Array.isArray(samples) ? samples : [];
  if (list.length === 0) return { now: null, peak: null, peakAt: null, average: null };

  let peak = list[0];
  let total = 0;
  for (const sample of list) {
    if (sample.count > peak.count) peak = sample;
    total += sample.count;
  }

  return {
    now: list.at(-1).count,
    peak: peak.count,
    peakAt: peak.at,
    average: Math.round(total / list.length),
  };
}

/**
 * The estimated count at the playhead. Exact on a sample; linear between the surrounding
 * samples; clamped to the first/last sample outside the series. `estimated` is true when the
 * interpolation crosses different sample counts; equal neighbours resolve exactly even between
 * samples, so the caller need not mark them.
 * Samples are oldest first, so this is a binary search: it runs on every playhead event.
 */
export function viewerCountEstimateAt(samples, seconds) {
  const list = Array.isArray(samples) ? samples : [];
  if (list.length === 0 || !Number.isFinite(seconds))
    return { count: null, estimated: false };

  if (seconds <= list[0].at)
    return { count: list[0].count, estimated: seconds < list[0].at };

  const last = list[list.length - 1];
  if (seconds >= last.at)
    return { count: last.count, estimated: seconds > last.at };

  let low = 0;
  let high = list.length - 1;
  let index = 0;
  while (low <= high) {
    const middle = (low + high) >> 1;
    if (list[middle].at <= seconds) {
      index = middle;
      low = middle + 1;
    } else {
      high = middle - 1;
    }
  }

  const previous = list[index];
  const next = list[index + 1];
  if (!next || seconds === previous.at)
    return { count: previous.count, estimated: false };

  const span = next.at - previous.at;
  if (!(span > 0))
    return { count: previous.count, estimated: false };

  const ratio = (seconds - previous.at) / span;
  const count = Math.round(previous.count + (next.count - previous.count) * ratio);
  return { count, estimated: previous.count !== next.count };
}

/**
 * The viewer estimate at a media playhead: maps it to wall time through the timeline's pieces
 * (identity without them), then applies `viewerCountEstimateAt`. The one derivation behind the
 * Viewers tile, the title-row chip and the Statistics overlay's Stream row.
 * @param {{ samples?: { at: number, count: number }[] } | null | undefined} viewers
 * @param {{ pieces?: { wallStart: number, mediaStart: number, seconds: number }[] } | null | undefined} timeline
 * @param {number} mediaSec
 */
export function estimateViewersAtMedia(viewers, timeline, mediaSec) {
  const wallAt = mediaToWall(timeline?.pieces ?? [], mediaSec);
  return { wallAt, ...viewerCountEstimateAt(viewers?.samples ?? [], wallAt) };
}

/** One sentence for the chart's role="img" label. */
export function viewerChartLabel(samples, { live = false, mediaGaps = [] } = {}) {
  const list = Array.isArray(samples) ? samples : [];
  if (list.length === 0) return "No viewer data for this recording.";

  const gapCount = Array.isArray(mediaGaps) ? mediaGaps.length : 0;
  const gapSuffix = gapCount > 0
    ? `, with ${gapCount} ${gapCount === 1 ? "media gap" : "media gaps"}`
    : "";

  const prefix = "Viewer count over the recording:";
  if (list.length === 1)
    return `${prefix} ${viewers(list[0].count)} at ${formatTimecode(list[0].at)}${gapSuffix}.`;

  const summary = viewerSummary(list);
  const last = `${formatCount(summary.now)} ${live ? "now" : "at the end"}`;
  return `${prefix} from ${formatCount(list[0].count)} at the start to a peak of ` +
    `${formatCount(summary.peak)} at ${formatTimecode(summary.peakAt)}, ${last}${gapSuffix}.`;
}

// The plot is drawn in a fixed 1000 × 100 viewBox stretched to the chart (preserveAspectRatio
// none, non-scaling strokes); labels and the playhead are HTML positioned in percent.
export const VIEWER_CHART_WIDTH = 1000;
export const VIEWER_CHART_HEIGHT = 100;

// Candidate x-axis steps in seconds, dense enough that most durations get four or five labels.
const TIME_STEPS = [
  1, 2, 5, 10, 15, 20, 30, 45, 60, 90, 120, 180, 240, 300, 360, 480, 600, 900, 1200, 1800,
  2400, 3600, 5400, 7200, 10800, 14400, 21600, 28800, 43200, 86400,
  // Days upwards: a live session can outgrow the hour-scale steps, and the axis still owes
  // four or five labels rather than one per day.
  172800, 259200, 345600, 604800, 1209600, 2592000, 5184000, 10368000,
];
const MIN_TIME_LABELS = 4;
const MAX_TIME_LABELS = 5;
const MIN_TOP = 10;

/** The y-axis maximum: the first 1/2/5 × 10ⁿ at or above the peak (never below 10). */
function niceTop(peak) {
  if (!(peak > MIN_TOP)) return MIN_TOP;
  const magnitude = 10 ** Math.floor(Math.log10(peak));
  for (const mantissa of [1, 2, 5, 10]) {
    if (mantissa * magnitude >= peak) return mantissa * magnitude;
  }
  return 10 * magnitude;
}

function timeTicks(domain) {
  const ticksFor = (step) => {
    const ticks = [0];
    for (let at = step; at < domain; at += step) ticks.push(at);
    // An interior label within half a step of the end would collide with the end label.
    if (ticks.length > 1 && domain - ticks.at(-1) < step / 2) ticks.pop();
    ticks.push(domain);
    return ticks;
  };

  // The smallest step with four or five labels; failing that (a very short recording) the
  // smallest with at most five.
  const fits = (candidate, minimum) => {
    const count = ticksFor(candidate).length;
    return count >= minimum && count <= MAX_TIME_LABELS;
  };
  const step = TIME_STEPS.find((candidate) => fits(candidate, MIN_TIME_LABELS))
    ?? TIME_STEPS.find((candidate) => fits(candidate, 0))
    ?? TIME_STEPS.at(-1);
  return ticksFor(step).map((at) => ({
    at,
    label: formatTimecode(at),
    fraction: at / domain,
  }));
}

const round2 = (value) => Math.round(value * 100) / 100;

/**
 * Derives wall-clock no-media bands from explicit `mediaGaps` plus any uncovered stretch
 * before the first piece or after the last piece. Bands narrower than 1 px at `widthPx`
 * are widened to 1 px (centered on their midpoint, clamped inside the plot).
 */
function computeNoMediaBands(domain, pieces, mediaGaps, widthPx) {
  const spans = [];
  const gapList = Array.isArray(mediaGaps) ? mediaGaps : [];
  for (const gap of gapList) {
    if (!gap || !Number.isFinite(gap.wallStart) || !Number.isFinite(gap.seconds) || !(gap.seconds > 0)) {
      continue;
    }
    spans.push({
      start: gap.wallStart,
      end: gap.wallStart + gap.seconds,
      seconds: gap.seconds,
      kind: gap.kind === "ad" ? "ad" : "unrecorded",
      mediaAt: Number.isFinite(gap.mediaAt) ? gap.mediaAt : 0,
    });
  }

  const pieceList = Array.isArray(pieces) ? pieces : [];
  if (pieceList.length > 0) {
    const first = pieceList[0];
    if (first.wallStart > UNCOVERED_MIN_SEC && !spans.some((s) => s.start <= 0.1)) {
      spans.push({
        start: 0,
        end: first.wallStart,
        seconds: first.wallStart,
        kind: "unrecorded",
        mediaAt: first.mediaStart,
      });
    }

    const last = pieceList[pieceList.length - 1];
    const lastWallEnd = last.wallStart + last.seconds;
    const lastMediaEnd = last.mediaStart + last.seconds;
    if (domain - lastWallEnd > UNCOVERED_MIN_SEC && !spans.some((s) => s.end >= domain - 0.1)) {
      spans.push({
        start: lastWallEnd,
        end: domain,
        seconds: domain - lastWallEnd,
        kind: "unrecorded",
        mediaAt: lastMediaEnd,
      });
    }
  }

  const effectiveWidthPx = Number.isFinite(widthPx) && widthPx > 0 ? widthPx : VIEWER_CHART_WIDTH;
  const minBandWidth = VIEWER_CHART_WIDTH / effectiveWidthPx;

  return spans
    .map((span) => ({
      ...span,
      start: Math.max(0, span.start),
      end: Math.min(domain, span.end),
    }))
    .filter((span) => span.end > span.start)
    .sort((a, b) => a.start - b.start)
    .map((span) => {
      const rawX1 = (span.start / domain) * VIEWER_CHART_WIDTH;
      const rawX2 = (span.end / domain) * VIEWER_CHART_WIDTH;
      const rawWidth = rawX2 - rawX1;
      let x = rawX1;
      let width = rawWidth;
      if (rawWidth < minBandWidth) {
        width = minBandWidth;
        const center = (rawX1 + rawX2) / 2;
        x = Math.max(0, Math.min(VIEWER_CHART_WIDTH - width, center - width / 2));
      }
      return {
        ...span,
        x: round2(x),
        width: round2(width),
      };
    });
}

/**
 * Maps samples onto the wall-clock recording timeline. x runs from 0 to the recording duration
 * (or the last sample, if later); y from 0 to a rounded maximum. Samples must be oldest first.
 * Consecutive samples strictly more than 90 s apart form dashed `no-samples` bridges instead
 * of solid segments.
 */
export function viewerChartGeometry(
  samples,
  { durationSec = 0, pieces = [], mediaGaps = [], widthPx = VIEWER_CHART_WIDTH } = {},
) {
  const list = Array.isArray(samples) ? samples : [];
  const lastAt = list.at(-1)?.at ?? 0;
  const domain = Math.max(Number.isFinite(durationSec) ? durationSec : 0, lastAt, 1);
  const top = niceTop(viewerSummary(list).peak ?? 0);

  const points = list.map((sample) => ({
    at: sample.at,
    count: sample.count,
    x: round2((sample.at / domain) * VIEWER_CHART_WIDTH),
    y: round2(VIEWER_CHART_HEIGHT - (sample.count / top) * VIEWER_CHART_HEIGHT),
  }));

  const solidRuns = [];
  const bridges = [];
  if (points.length === 1) {
    solidRuns.push([points[0]]);
  } else if (points.length > 1) {
    let run = [points[0]];
    for (let i = 1; i < points.length; i++) {
      if (points[i].at - points[i - 1].at > NO_SAMPLE_GAP_SEC) {
        if (run.length >= 2) solidRuns.push(run);
        bridges.push([points[i - 1], points[i]]);
        run = [points[i]];
      } else {
        run.push(points[i]);
      }
    }
    if (run.length >= 2) solidRuns.push(run);
  }

  const linePath = solidRuns
    .map((run) => run.map((point, index) => `${index === 0 ? "M" : "L"}${point.x} ${point.y}`).join(" "))
    .join(" ");
  const areaPath = solidRuns
    .map((run) => {
      const topEdge = run.map((point, index) => `${index === 0 ? "M" : "L"}${point.x} ${point.y}`).join(" ");
      return `${topEdge} L${run.at(-1).x} ${VIEWER_CHART_HEIGHT} L${run[0].x} ${VIEWER_CHART_HEIGHT} Z`;
    })
    .join(" ");
  const noSamplesPath = bridges
    .map(([from, to]) => `M${from.x} ${from.y} L${to.x} ${to.y}`)
    .join(" ");

  const noMediaBands = computeNoMediaBands(domain, pieces, mediaGaps, widthPx);

  return {
    width: VIEWER_CHART_WIDTH,
    height: VIEWER_CHART_HEIGHT,
    domain,
    top,
    points,
    linePath,
    areaPath,
    noSamplesPath,
    bridges,
    noMediaBands,
    xTicks: timeTicks(domain),
    yTicks: [0, 0.5, 1].map((fraction) => ({
      value: top * fraction,
      label: formatCompactCount(top * fraction),
      fraction,
    })),
  };
}

const clamp01 = (value) => Math.min(1, Math.max(0, Number.isFinite(value) ? value : 0));

/** Wall-clock time under a horizontal fraction (0..1) of the plot. */
export function viewerChartTimeAt(geometry, fraction) {
  return clamp01(fraction) * geometry.domain;
}

/** The sample nearest a horizontal fraction of the plot, or null without samples. */
export function viewerChartPointAt(geometry, fraction) {
  if (!geometry?.points?.length) return null;
  const target = clamp01(fraction) * geometry.width;
  let nearest = geometry.points[0];
  for (const point of geometry.points) {
    if (Math.abs(point.x - target) < Math.abs(nearest.x - target)) nearest = point;
  }
  return nearest;
}

/** The no-media band under a horizontal fraction of the plot, or null if over recorded media. */
export function viewerChartBandAt(geometry, fraction) {
  if (!geometry?.noMediaBands?.length) return null;
  const target = clamp01(fraction) * geometry.width;
  for (const band of geometry.noMediaBands) {
    if (target >= band.x && target <= band.x + band.width) return band;
  }
  return null;
}

const SVG_NS = "http://www.w3.org/2000/svg";
const percent = (fraction) => `${round2(clamp01(fraction) * 100)}%`;
let clipCounter = 0;

function complementIntervals(bands, totalWidth) {
  const sorted = bands
    .map((band) => [Math.max(0, band.x), Math.min(totalWidth, band.x + band.width)])
    .filter(([start, end]) => end > start)
    .sort((a, b) => a[0] - b[0]);
  const result = [];
  let cursor = 0;
  for (const [start, end] of sorted) {
    if (start > cursor) result.push([cursor, start]);
    if (end > cursor) cursor = end;
  }
  if (cursor < totalWidth) result.push([cursor, totalWidth]);
  return result;
}

function svgElement(name, attributes) {
  const node = document.createElementNS(SVG_NS, name);
  for (const [key, value] of Object.entries(attributes)) node.setAttribute(key, String(value));
  return node;
}

function htmlElement(name, attributes, text = "") {
  const node = document.createElement(name);
  for (const [key, value] of Object.entries(attributes)) node.setAttribute(key, value);
  if (text) node.textContent = text;
  return node;
}

/**
 * Redraws the chart: gridlines, no-media bands, area, line and no-sample bridges in the SVG,
 * and the HTML axis labels, chapter ticks, peak ring, playhead and live-edge dot in the chart
 * element. Everything drawn here is presentational; the chart element is role="img" with a
 * summary label, and the samples and media gaps live in the hidden table.
 */
export function drawViewerChart(chart, svg, geometry, { live = false, chapters = [], pieces = [] } = {}) {
  if (!chart || !svg) return geometry;

  svg.replaceChildren();
  svg.setAttribute("viewBox", `0 0 ${geometry.width} ${geometry.height}`);
  svg.setAttribute("preserveAspectRatio", "none");

  const bands = Array.isArray(geometry.noMediaBands) ? geometry.noMediaBands : [];
  const hasBands = bands.length > 0;
  let recordedClipId = null;
  let noMediaClipId = null;

  if (hasBands) {
    const id = ++clipCounter;
    recordedClipId = `sk-vc-rec-${id}`;
    noMediaClipId = `sk-vc-gap-${id}`;
    const defs = svgElement("defs", {});

    const recClip = svgElement("clipPath", { id: recordedClipId });
    for (const [start, end] of complementIntervals(bands, geometry.width)) {
      recClip.append(svgElement("rect", {
        x: round2(start), y: 0, width: round2(end - start), height: geometry.height,
      }));
    }
    defs.append(recClip);

    const gapClip = svgElement("clipPath", { id: noMediaClipId });
    for (const band of bands) {
      gapClip.append(svgElement("rect", {
        x: band.x, y: 0, width: band.width, height: geometry.height,
      }));
    }
    defs.append(gapClip);
    svg.append(defs);
  }

  const grid = svgElement("g", { class: "grid" });
  for (const tick of geometry.yTicks) {
    const y = geometry.height - tick.fraction * geometry.height;
    grid.append(svgElement("line", {
      x1: 0, x2: geometry.width, y1: y, y2: y, "data-gridline": "", "vector-effect": "non-scaling-stroke",
    }));
  }
  svg.append(grid);

  if (hasBands) {
    const bandGroup = svgElement("g", { class: "no-media-bands" });
    for (const band of bands) {
      bandGroup.append(svgElement("rect", {
        class: "no-media",
        "data-series": "no-media",
        "data-gap-kind": band.kind,
        x: band.x,
        y: 0,
        width: band.width,
        height: geometry.height,
      }));
    }
    svg.append(bandGroup);
  }

  const hasSignal = Boolean(geometry.areaPath || geometry.linePath || geometry.noSamplesPath);
  if (hasSignal) {
    const target = hasBands
      ? svgElement("g", { class: "recorded-signal", "clip-path": `url(#${recordedClipId})` })
      : svg;
    if (geometry.areaPath) {
      target.append(svgElement("path", { class: "area", "data-series": "area", d: geometry.areaPath }));
    }
    if (geometry.linePath) {
      target.append(svgElement("path", {
        class: "line", "data-series": "line", d: geometry.linePath, "vector-effect": "non-scaling-stroke",
      }));
    }
    if (geometry.noSamplesPath) {
      target.append(svgElement("path", {
        class: "no-samples", "data-series": "no-samples", d: geometry.noSamplesPath, "vector-effect": "non-scaling-stroke",
      }));
    }
    if (hasBands) svg.append(target);

    if (hasBands) {
      const gapSignal = svgElement("g", { class: "no-media-signal", "clip-path": `url(#${noMediaClipId})` });
      if (geometry.areaPath) {
        gapSignal.append(svgElement("path", { class: "no-media-area", d: geometry.areaPath }));
      }
      if (geometry.linePath) {
        gapSignal.append(svgElement("path", {
          class: "no-media-line", d: geometry.linePath, "vector-effect": "non-scaling-stroke",
        }));
      }
      if (geometry.noSamplesPath) {
        gapSignal.append(svgElement("path", {
          class: "no-media-line no-samples", d: geometry.noSamplesPath, "vector-effect": "non-scaling-stroke",
        }));
      }
      svg.append(gapSignal);
    }
  }

  svg.append(svgElement("line", {
    class: "xh", "data-crosshair": "", x1: 0, x2: 0, y1: 0, y2: geometry.height,
    visibility: "hidden", "vector-effect": "non-scaling-stroke",
  }));

  chart.querySelector("[data-chart-overlay]")?.remove();
  const overlay = htmlElement("div", { class: "overlay", "data-chart-overlay": "", "aria-hidden": "true" });
  for (const tick of geometry.yTicks) {
    const label = htmlElement("span", { class: "ylab", "data-axis": "y" }, tick.label);
    label.style.top = percent(1 - tick.fraction);
    overlay.append(label);
  }
  geometry.xTicks.forEach((tick, index) => {
    const edge = index === 0 ? " first" : index === geometry.xTicks.length - 1 ? " last" : "";
    const label = htmlElement("span", { class: `xlab${edge}`, "data-axis": "x" }, tick.label);
    label.style.left = percent(tick.fraction);
    overlay.append(label);
  });

  // Chapter starts sit on the baseline, mapped from media time onto the wall-clock axis.
  for (const at of Array.isArray(chapters) ? chapters : []) {
    if (!Number.isFinite(at) || at <= 0) continue;
    const wallAt = mediaToWall(pieces, at);
    if (wallAt <= 0 || wallAt >= geometry.domain) continue;
    const chapter = htmlElement("span", { class: "chapter", "data-chapter": "" });
    chapter.style.left = percent(wallAt / geometry.domain);
    overlay.append(chapter);
  }

  // The recording's first maximum, as a quiet ring under the playhead.
  if (geometry.points.length > 0) {
    const peak = geometry.points.reduce((best, point) => (point.count > best.count ? point : best));
    const ring = htmlElement("span", { class: "peak", "data-peak": "" });
    ring.style.left = percent(peak.x / geometry.width);
    ring.style.top = percent(peak.y / geometry.height);
    overlay.append(ring);
  }

  const playhead = htmlElement("span", { class: "playhead", "data-playhead": "" });
  playhead.append(
    htmlElement("span", { class: "knob", "data-playhead-knob": "" }),
    htmlElement("span", { class: "tag", "data-playhead-tag": "" }));
  overlay.append(playhead);

  const last = geometry.points.at(-1);
  if (live && last) {
    const dot = htmlElement("span", { class: "edge", "data-live-edge": "" });
    dot.style.left = percent(last.x / geometry.width);
    dot.style.top = percent(last.y / geometry.height);
    overlay.append(dot);
  }

  chart.append(overlay);
  return geometry;
}

/** Moves the playhead line, its knob on the series and its timecode tag. */
export function placeViewerPlayhead(chart, geometry, seconds, count) {
  const playhead = chart?.querySelector("[data-playhead]");
  if (!playhead || !geometry) return;

  const at = Math.min(1, Math.max(0, seconds / geometry.domain));
  playhead.style.left = percent(seconds / geometry.domain);
  // The tag reads --at to slide from the line's right (start) to its left (end), staying inside.
  playhead.style.setProperty("--at", String(Number.isFinite(at) ? at : 0));
  const knob = playhead.querySelector("[data-playhead-knob]");
  if (knob) {
    knob.hidden = !Number.isFinite(count);
    if (Number.isFinite(count)) knob.style.top = percent(1 - count / geometry.top);
  }
  const tag = playhead.querySelector("[data-playhead-tag]");
  if (tag) tag.textContent = formatTimecode(seconds);
}
