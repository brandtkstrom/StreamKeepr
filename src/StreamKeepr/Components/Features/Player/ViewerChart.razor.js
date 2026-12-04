import { callDotNet } from "/js/circuit.js";
import { formatCount } from "/js/stats.js";
import { formatTimecode } from "/js/timecode.js";
import {
  EMPTY_TIMELINE,
  fetchTimeline,
  formatMediaGapTooltip,
  mediaToWall,
  publishTimeline,
  wallToMedia,
} from "/js/recording-timeline.js";
import {
  drawViewerChart,
  formatMediaGapTableValue,
  formatViewerTip,
  placeViewerPlayhead,
  viewerChartBandAt,
  viewerChartGeometry,
  viewerChartLabel,
  viewerChartPointAt,
  viewerChartTimeAt,
  viewerCountEstimateAt,
  viewerSummary,
} from "/js/viewer-chart.js";
import { publishViewers } from "/js/viewer-store.js";
import { isLiveState } from "/js/recording-state.js";

// The Viewers panel's chart island (design system: Viewers; the chart itself is #211, wall clock
// and media gaps are ADR-0019). It loads the samples and recording timeline once, or every 60 s
// while live, draws the tile and chart, writes the panel header's hint, and publishes both for
// the title-row chip and Statistics overlay.

// Mirrors the data-sk hooks ViewerChart.razor renders (ViewersPanelTests guards the markup).
const HOOKS = [
  "viewer-readout", "viewer-at", "viewer-count", "viewer-now-label", "viewer-now",
  "viewer-peak", "viewer-peak-at", "viewer-average",
  "viewer-chart", "viewer-svg", "tip-viewers", "table-viewers", "rows-viewers",
];

export const VIEWER_REFRESH_MS = 60_000;

const NO_VIEWERS = Object.freeze({ recordingId: null, durationSec: 0, samples: [], loaded: false });

function viewersUrl(recordingId) {
  return `/api/recordings/${encodeURIComponent(recordingId)}/viewers`;
}

/** Keeps well-formed samples only; the endpoint already orders them oldest first. */
function readSamples(body) {
  const list = Array.isArray(body?.samples) ? body.samples : [];
  return list
    .filter((sample) => Number.isFinite(sample?.at) && Number.isFinite(sample?.count))
    .map((sample) => ({ at: sample.at, count: sample.count }));
}

/** "peak 1,658 at 38:00": the panel header's collapsed summary. */
export function formatViewersPeak(samples) {
  if (!samples?.length) return "";
  const summary = viewerSummary(samples);
  return `peak ${formatCount(summary.peak)} at ${formatTimecode(summary.peakAt)}`;
}

export function createViewerChart(root, {
  dotNet = null,
  fetch = globalThis.fetch?.bind(globalThis),
  refreshMs = VIEWER_REFRESH_MS,
} = {}) {
  const el = Object.fromEntries(HOOKS.map((name) => [name, root.querySelector(`[data-sk="${name}"]`)]));
  const hint = () => root.closest("[data-viewers-panel]")?.querySelector("[data-viewers-hint]") ?? null;
  const listeners = new AbortController();
  const on = (target, type, handler) =>
    target?.addEventListener(type, handler, { signal: listeners.signal });

  let options = {};
  let disposed = false;
  let viewers = NO_VIEWERS;
  let timeline = EMPTY_TIMELINE;
  let geometry = null;
  let request = null;
  let sequence = 0;
  let timer = 0;
  let playheadAt = 0;
  let dragging = false;
  let hoverAt = null;
  let seekInFlight = false;
  let pendingSeek = null;
  let reported = null;
  let lastWidthPx = 0;

  async function reportHasSamples(has) {
    if (reported === has) return;
    reported = has;
    try {
      await callDotNet(dotNet, "SetHasSamples", has);
    } catch (error) {
      console.debug("Stream Keepr: the viewer panel state was not delivered.", error);
    }
  }

  function renderTable(samples, mediaGaps) {
    const entries = [
      ...samples.map((sample, index) => ({ sortAt: sample.at, order: 0, index, sample })),
      ...(Array.isArray(mediaGaps) ? mediaGaps : []).map((gap, index) => ({
        sortAt: gap.wallStart, order: 1, index, gap,
      })),
    ];
    entries.sort((a, b) => (a.sortAt - b.sortAt) || (a.order - b.order) || (a.index - b.index));

    el["rows-viewers"]?.replaceChildren(...entries.map((entry) => {
      const row = document.createElement("tr");
      const time = document.createElement("th");
      time.scope = "row";
      const value = document.createElement("td");
      if (entry.gap) {
        row.setAttribute("data-media-gap", entry.gap.kind);
        time.textContent = formatTimecode(entry.gap.wallStart);
        value.textContent = formatMediaGapTableValue(entry.gap);
      } else {
        time.textContent = formatTimecode(entry.sample.at);
        value.textContent = formatCount(entry.sample.count);
      }
      row.append(time, value);
      return row;
    }));
  }

  function renderPlayhead() {
    if (!geometry) return;
    const wallAt = mediaToWall(timeline.pieces, playheadAt);
    const estimate = viewerCountEstimateAt(viewers.samples, wallAt);
    const count = estimate.count;
    if (el["viewer-at"]) el["viewer-at"].textContent = `Viewers at ${formatTimecode(wallAt)}`;
    if (el["viewer-count"]) el["viewer-count"].textContent = formatCount(count);
    placeViewerPlayhead(el["viewer-chart"], geometry, wallAt, count);
  }

  function showTip(fraction) {
    const tip = el["tip-viewers"];
    const point = viewerChartPointAt(geometry, fraction);
    if (!tip || !point) return;

    const band = viewerChartBandAt(geometry, fraction);
    if (band) {
      const main = document.createElement("span");
      main.textContent = formatViewerTip(point.at, point.count);
      const gapLine = document.createElement("span");
      gapLine.className = "tip-gap";
      gapLine.textContent = formatMediaGapTooltip(band);
      tip.replaceChildren(main, document.createTextNode("\n"), gapLine);
      tip.style.left = `${fraction * 100}%`;
    } else {
      tip.textContent = formatViewerTip(point.at, point.count);
      tip.style.left = `${(point.x / geometry.width) * 100}%`;
    }

    const crosshair = el["viewer-svg"]?.querySelector(".xh");
    if (crosshair) {
      crosshair.setAttribute("x1", String(point.x));
      crosshair.setAttribute("x2", String(point.x));
      crosshair.setAttribute("visibility", "visible");
    }
  }

  function hideTip() {
    if (el["tip-viewers"]) el["tip-viewers"].textContent = "";
    el["viewer-svg"]?.querySelector(".xh")?.setAttribute("visibility", "hidden");
  }

  function render() {
    const { samples } = viewers;
    const has = samples.length > 0;
    const live = isLiveState(options.state);

    el["viewer-chart"]?.setAttribute(
      "aria-label",
      viewerChartLabel(samples, { live, mediaGaps: timeline.mediaGaps }),
    );
    renderTable(samples, timeline.mediaGaps);
    if (el["viewer-now-label"]) el["viewer-now-label"].textContent = live ? "Now" : "Last";

    const node = hint();
    if (node) node.textContent = has ? formatViewersPeak(samples) : "";

    if (!has) {
      geometry = null;
      el["viewer-svg"]?.replaceChildren();
      el["viewer-chart"]?.querySelector("[data-chart-overlay]")?.remove();
      hideTip();
    } else {
      const durationSec = Math.max(viewers.durationSec, timeline.wallDurationSec);
      const rectWidth = el["viewer-chart"]?.getBoundingClientRect?.().width;
      const widthPx = Number.isFinite(rectWidth) && rectWidth > 0 ? rectWidth : undefined;
      if (widthPx) lastWidthPx = widthPx;

      geometry = drawViewerChart(
        el["viewer-chart"],
        el["viewer-svg"],
        viewerChartGeometry(samples, {
          durationSec,
          pieces: timeline.pieces,
          mediaGaps: timeline.mediaGaps,
          widthPx,
        }),
        { live, chapters: options.chapters, pieces: timeline.pieces });
      // A refresh must not leave a stale tooltip: reposition the active one against the new data.
      if (hoverAt !== null) showTip(hoverAt);
      else hideTip();

      const summary = viewerSummary(samples);
      if (el["viewer-now"]) el["viewer-now"].textContent = formatCount(summary.now);
      if (el["viewer-peak"]) el["viewer-peak"].textContent = formatCount(summary.peak);
      if (el["viewer-peak-at"])
        el["viewer-peak-at"].textContent = `at ${formatTimecode(summary.peakAt)}`;
      if (el["viewer-average"]) el["viewer-average"].textContent = formatCount(summary.average);
      renderPlayhead();
    }

    void reportHasSamples(has);
  }

  async function fetchViewersPayload(recordingId, signal) {
    const response = await fetch(viewersUrl(recordingId), {
      signal,
      cache: "no-store",
      headers: { Accept: "application/json" },
    });

    // An unknown recording has no samples; any other failure keeps what is shown.
    let body = { recordingId, durationSec: 0, samples: [] };
    if (response.ok) body = await response.json();
    else if (response.status !== 404)
      throw new Error(`Viewer samples returned HTTP ${response.status}.`);

    if (body?.recordingId !== recordingId) return null;
    return {
      recordingId,
      durationSec: Number.isFinite(body.durationSec) ? body.durationSec : 0,
      samples: readSamples(body),
      loaded: true,
    };
  }

  async function load() {
    const recordingId = options.recordingId;
    if (disposed || !recordingId || typeof fetch !== "function") return;

    request?.abort();
    const current = new AbortController();
    request = current;
    const mine = ++sequence;
    // Only the latest request for the current recording may change the chart.
    const latest = () =>
      !disposed && !current.signal.aborted && mine === sequence && recordingId === options.recordingId;

    try {
      const [viewersResult, timelineResult] = await Promise.allSettled([
        fetchViewersPayload(recordingId, current.signal),
        fetchTimeline(recordingId, { fetch, signal: current.signal }),
      ]);
      if (!latest()) return;

      let viewersUpdated = false;
      if (viewersResult.status === "fulfilled") {
        if (viewersResult.value) {
          viewers = viewersResult.value;
          viewersUpdated = true;
        }
      } else if (!current.signal.aborted) {
        console.warn("Stream Keepr: viewer samples could not be loaded.", viewersResult.reason);
      }

      let timelineUpdated = false;
      if (timelineResult.status === "fulfilled") {
        if (timelineResult.value) {
          timeline = timelineResult.value;
          timelineUpdated = true;
        }
      } else if (!current.signal.aborted) {
        console.warn("Stream Keepr: recording timeline could not be loaded.", timelineResult.reason);
      }

      if (viewersUpdated || timelineUpdated) render();
      if (viewersUpdated)
        publishViewers({ recordingId, durationSec: viewers.durationSec, samples: viewers.samples });
      if (timelineUpdated) publishTimeline(timeline);
    } finally {
      if (request === current) request = null;
    }
  }

  function stop() {
    clearInterval(timer);
    timer = 0;
    request?.abort();
    request = null;
  }

  /** Loads once per recording; a live recording also refetches every 60 s. */
  function start() {
    stop();
    if (disposed) return;
    if (isLiveState(options.state) || !viewers.loaded || viewers.recordingId !== options.recordingId)
      void load();
    if (isLiveState(options.state)) timer = setInterval(() => void load(), refreshMs);
  }

  function fraction(event) {
    const rect = el["viewer-chart"]?.getBoundingClientRect();
    if (!rect || !(rect.width > 0)) return 0;
    return Math.min(1, Math.max(0, (event.clientX - rect.left) / rect.width));
  }

  // Seeks go through .NET to the PlayerBridge. A drag sends at most one call at a time and
  // keeps only the latest position meanwhile, so the circuit is never flooded.
  async function sendSeek(seconds) {
    if (seekInFlight) {
      pendingSeek = seconds;
      return;
    }

    seekInFlight = true;
    try {
      await callDotNet(dotNet, "Seek", seconds);
    } catch (error) {
      console.debug("Stream Keepr: the chart seek was not delivered.", error);
    } finally {
      seekInFlight = false;
    }

    if (pendingSeek !== null && !disposed) {
      const next = pendingSeek;
      pendingSeek = null;
      await sendSeek(next);
    }
  }

  function seekToPointer(event) {
    if (!geometry) return;
    const wallSec = viewerChartTimeAt(geometry, fraction(event));
    void sendSeek(wallToMedia(timeline.pieces, wallSec));
  }

  const chart = el["viewer-chart"];
  const resizeObserver = typeof ResizeObserver === "function" && chart
    ? new ResizeObserver(() => {
      if (disposed || !geometry) return;
      const width = chart.getBoundingClientRect?.().width ?? 0;
      if (width > 0 && Math.abs(width - lastWidthPx) >= 1 && geometry.noMediaBands.length > 0) {
        render();
      }
    })
    : null;
  resizeObserver?.observe(chart);

  const hover = (event) => {
    hoverAt = fraction(event);
    showTip(hoverAt);
  };
  on(chart, "pointerdown", (event) => {
    if (event.button !== 0 || !geometry) return;
    dragging = true;
    // data-active shows the tooltip where there is no :hover (touch).
    chart.setAttribute("data-active", "");
    if (event.pointerId !== undefined) chart.setPointerCapture?.(event.pointerId);
    hover(event);
    seekToPointer(event);
  });
  on(chart, "pointermove", (event) => {
    if (!geometry) return;
    hover(event);
    if (dragging) seekToPointer(event);
  });
  const endDrag = () => {
    dragging = false;
    chart?.removeAttribute("data-active");
  };
  on(chart, "pointerup", endDrag);
  on(chart, "pointercancel", endDrag);
  on(chart, "pointerleave", () => {
    endDrag();
    hoverAt = null;
    hideTip();
  });

  // The player announces its position on the document; only this recording's moves the playhead.
  on(document, "sk:playhead", (event) => {
    const detail = event instanceof CustomEvent ? event.detail : null;
    if (!detail || detail.recordingId !== options.recordingId || !Number.isFinite(detail.time)) return;
    playheadAt = Math.max(0, detail.time);
    renderPlayhead();
  });

  function init(next) {
    options = next ?? {};
    render();
    start();
  }

  function update(next) {
    if (disposed) return;
    const previous = options;
    options = { ...options, ...next };

    if (previous.recordingId !== options.recordingId) {
      stop();
      viewers = NO_VIEWERS;
      timeline = EMPTY_TIMELINE;
      playheadAt = 0;
      hoverAt = null;
      render();
      start();
      return;
    }

    // A capture that has just finished needs one last fetch for its final samples and timeline;
    // a Reconnecting -> Recording transition also refreshes the timeline once the new part starts.
    const wasLive = isLiveState(previous.state);
    const reconnected = previous.state === "reconnecting" && options.state === "recording";
    if (wasLive !== isLiveState(options.state) || reconnected) {
      if (wasLive && !isLiveState(options.state)) viewers = { ...viewers, loaded: false };
      start();
    }
  }

  function dispose() {
    if (disposed) return;
    disposed = true;
    stop();
    resizeObserver?.disconnect();
    listeners.abort();
  }

  return { init, update, dispose };
}

const charts = new WeakMap();

export function init(root, dotNet, options) {
  if (!root) return;
  charts.get(root)?.dispose();
  const chart = createViewerChart(root, { dotNet });
  charts.set(root, chart);
  chart.init(options);
}

export function update(root, options) {
  charts.get(root)?.update(options);
}

export function dispose(root) {
  charts.get(root)?.dispose();
  charts.delete(root);
}
