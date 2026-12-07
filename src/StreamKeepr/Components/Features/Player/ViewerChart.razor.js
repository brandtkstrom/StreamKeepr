import { callDotNet } from "/js/circuit.js";
import { formatCount } from "/js/stats.js";
import { formatTimecode } from "/js/timecode.js";
import { EMPTY_TIMELINE, formatMediaGapTooltip, wallToMedia } from "/js/recording-timeline.js";
import {
  drawViewerChart,
  estimateViewersAtMedia,
  formatMediaGapTableValue,
  formatViewerTip,
  placeViewerPlayhead,
  viewerChartBandAt,
  viewerChartGeometry,
  viewerChartLabel,
  viewerChartPointAt,
  viewerChartTimeAt,
  viewerSummary,
} from "/js/viewer-chart.js";
import { isLiveState } from "/js/recording-state.js";
import { createWatchDataStore, EMPTY_VIEWERS, watchData as pageWatchData } from "/js/watch-data.js";

// The Viewers panel's chart island (design system: Viewers; the chart itself is #211, wall clock
// and media gaps are ADR-0019). It holds an active watch-data subscription to the samples and
// recording timeline (loaded once, or every 60 s while live, shared with the player and read by
// the title-row chip and Statistics overlay), draws the tile and chart, and writes the panel
// header's hint.

// Mirrors the data-sk hooks ViewerChart.razor renders (ViewersPanelTests guards the markup).
const HOOKS = [
  "viewer-readout", "viewer-at", "viewer-count", "viewer-now-label", "viewer-now",
  "viewer-peak", "viewer-peak-at", "viewer-average",
  "viewer-chart", "viewer-svg", "tip-viewers", "table-viewers", "rows-viewers",
];

/** "peak 1,658 at 38:00": the panel header's collapsed summary. */
export function formatViewersPeak(samples) {
  if (!samples?.length) return "";
  const summary = viewerSummary(samples);
  return `peak ${formatCount(summary.peak)} at ${formatTimecode(summary.peakAt)}`;
}

/**
 * @param {Element} root
 * @param {{
 *   dotNet?: object | null,
 *   watchData?: ReturnType<typeof createWatchDataStore>,
 *   fetch?: typeof globalThis.fetch,
 *   refreshMs?: number,
 * }} [deps] Without `watchData`, the page's store; a custom `fetch` or `refreshMs` without it
 *   gets a store of its own, so a test never shares the page's.
 */
export function createViewerChart(root, { dotNet = null, watchData, fetch, refreshMs } = {}) {
  const ownStore = !watchData && (fetch !== undefined || refreshMs !== undefined);
  const store = watchData ?? (ownStore ? createWatchDataStore({ fetch, refreshMs }) : pageWatchData);
  const el = Object.fromEntries(HOOKS.map((name) => [name, root.querySelector(`[data-sk="${name}"]`)]));
  const hint = () => root.closest("[data-viewers-panel]")?.querySelector("[data-viewers-hint]") ?? null;
  const listeners = new AbortController();
  const on = (target, type, handler) =>
    target?.addEventListener(type, handler, { signal: listeners.signal });

  let options = {};
  let disposed = false;
  let viewers = EMPTY_VIEWERS;
  let timeline = EMPTY_TIMELINE;
  let geometry = null;
  let subscription = null;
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
    const { wallAt, count } = estimateViewersAtMedia(viewers, timeline, playheadAt);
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

  function onViewers(data) {
    if (disposed || data.recordingId !== options.recordingId) return;
    viewers = data;
    render();
  }

  function onTimeline(data) {
    if (disposed || data.recordingId !== options.recordingId) return;
    timeline = data;
    render();
  }

  function unsubscribe() {
    subscription?.dispose();
    subscription = null;
  }

  function subscribe() {
    unsubscribe();
    if (disposed || !options.recordingId) return;
    subscription = store.acquire(options.recordingId, {
      resources: ["viewers", "timeline"],
      live: isLiveState(options.state),
      onViewers,
      onTimeline,
    });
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
    subscribe();
  }

  function update(next) {
    if (disposed) return;
    const previous = options;
    options = { ...options, ...next };

    if (previous.recordingId !== options.recordingId) {
      unsubscribe();
      viewers = EMPTY_VIEWERS;
      timeline = EMPTY_TIMELINE;
      playheadAt = 0;
      hoverAt = null;
      render();
      subscribe();
      return;
    }

    // A capture that has just finished needs one last fetch for its final samples and timeline;
    // a Reconnecting -> Recording transition also refreshes them once the new part starts.
    const wasLive = isLiveState(previous.state);
    const nowLive = isLiveState(options.state);
    if (wasLive && !nowLive) subscription?.finish();
    else if (!wasLive && nowLive) subscription?.setLive(true);
    else if (previous.state === "reconnecting" && options.state === "recording") subscription?.refresh();
    if (wasLive !== nowLive) render(); // "Now"/"Last" and the live edge follow the state
  }

  function dispose() {
    if (disposed) return;
    disposed = true;
    unsubscribe();
    if (ownStore) store.reset();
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
