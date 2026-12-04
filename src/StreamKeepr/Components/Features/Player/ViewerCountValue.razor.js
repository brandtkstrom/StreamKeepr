import { formatCount } from "/js/stats.js";
import { formatTimecode } from "/js/timecode.js";
import { mediaToWall, subscribeTimeline, timelineFor } from "/js/recording-timeline.js";
import { viewerCountEstimateAt } from "/js/viewer-chart.js";
import { subscribeViewers, viewersFor } from "/js/viewer-store.js";

// The title-row viewer chip's readout. The Viewers chart remains the only fetch owner; this
// module reads the samples and timeline it publishes and follows the player's playhead (mapped
// media→wall via pieces). It never calls .NET on a playhead move, so the details block does not
// re-render while the video plays.

// Mirrors the data-sk hooks ViewerCountValue.razor renders (its bUnit test guards the markup).
const HOOKS = [
  "viewer-count-value", "viewer-count-at", "viewer-estimate-mark", "viewer-estimate-text",
];

export function createViewerCount(root) {
  const el = Object.fromEntries(HOOKS.map((name) => [name, root.querySelector(`[data-sk="${name}"]`)]));
  const listeners = new AbortController();
  const on = (target, type, handler) =>
    target?.addEventListener(type, handler, { signal: listeners.signal });

  let options = {};
  let samples = [];
  let pieces = [];
  let playheadAt = 0;
  let disposed = false;

  function setText(node, text) {
    if (node && node.textContent !== text) node.textContent = text;
  }

  function render() {
    if (disposed) return;
    const has = samples.length > 0;
    const wallAt = mediaToWall(pieces, playheadAt);
    const estimate = has ? viewerCountEstimateAt(samples, wallAt) : null;
    const estimated = Boolean(estimate?.estimated);

    setText(el["viewer-estimate-mark"], estimated ? "~" : "");
    setText(el["viewer-count-value"], formatCount(estimate?.count ?? null));
    setText(el["viewer-count-at"], estimate ? formatTimecode(wallAt) : "");
    setText(el["viewer-estimate-text"], estimated ? "estimated" : "");
    root.setAttribute("data-estimated", estimated ? "true" : "false");
  }

  function apply(data) {
    if (disposed || !data || data.recordingId !== options.recordingId) return;
    samples = Array.isArray(data.samples) ? data.samples : [];
    render();
  }

  function applyTimeline(data) {
    if (disposed || !data || data.recordingId !== options.recordingId) return;
    pieces = Array.isArray(data.pieces) ? data.pieces : [];
    render();
  }

  function loadPublished() {
    const publishedTimeline = timelineFor(options.recordingId);
    pieces = Array.isArray(publishedTimeline?.pieces) ? publishedTimeline.pieces : [];
    const published = viewersFor(options.recordingId);
    if (published) apply(published);
    else render();
  }

  const unsubscribe = subscribeViewers(apply);
  const unsubscribeTimeline = subscribeTimeline(applyTimeline);

  on(document, "sk:playhead", (event) => {
    const detail = event instanceof CustomEvent ? event.detail : null;
    if (!detail || detail.recordingId !== options.recordingId || !Number.isFinite(detail.time)) return;
    playheadAt = Math.max(0, detail.time);
    render();
  });

  function init(next) {
    options = next ?? {};
    samples = [];
    pieces = [];
    playheadAt = 0;
    loadPublished();
  }

  function update(next) {
    if (disposed) return;
    const previous = options;
    options = { ...options, ...next };
    if (previous.recordingId !== options.recordingId) {
      samples = [];
      pieces = [];
      playheadAt = 0;
      loadPublished();
    }
  }

  function dispose() {
    if (disposed) return;
    disposed = true;
    unsubscribe();
    unsubscribeTimeline();
    listeners.abort();
  }

  return { init, update, dispose };
}

const counts = new WeakMap();

export function init(root, options) {
  if (!root) return;
  counts.get(root)?.dispose();
  const count = createViewerCount(root);
  counts.set(root, count);
  count.init(options);
}

export function update(root, options) {
  counts.get(root)?.update(options);
}

export function dispose(root) {
  counts.get(root)?.dispose();
  counts.delete(root);
}
