import { formatCount } from "/js/stats.js";
import { formatTimecode } from "/js/timecode.js";
import { estimateViewersAtMedia } from "/js/viewer-chart.js";
import { watchData as pageWatchData } from "/js/watch-data.js";

// The title-row viewer chip's readout. It observes the watch-data store passively: the Viewers
// chart's subscription fetches the samples and timeline, and this module only reads them and
// follows the player's playhead (mapped media→wall via pieces). It never fetches, and never calls
// .NET on a playhead move, so the details block does not re-render while the video plays.

// Mirrors the data-sk hooks ViewerCountValue.razor renders (its bUnit test guards the markup).
const HOOKS = [
  "viewer-count-value", "viewer-count-at", "viewer-estimate-mark", "viewer-estimate-text",
];

export function createViewerCount(root, { watchData = pageWatchData } = {}) {
  const el = Object.fromEntries(HOOKS.map((name) => [name, root.querySelector(`[data-sk="${name}"]`)]));
  const listeners = new AbortController();
  const on = (target, type, handler) =>
    target?.addEventListener(type, handler, { signal: listeners.signal });

  let options = {};
  let observer = null;
  let playheadAt = 0;
  let disposed = false;

  function setText(node, text) {
    if (node && node.textContent !== text) node.textContent = text;
  }

  function render() {
    if (disposed) return;
    const estimate = estimateViewersAtMedia(observer?.viewers, observer?.timeline, playheadAt);
    const has = estimate.count !== null;
    const estimated = has && estimate.estimated;

    setText(el["viewer-estimate-mark"], estimated ? "~" : "");
    setText(el["viewer-count-value"], formatCount(estimate.count));
    setText(el["viewer-count-at"], has ? formatTimecode(estimate.wallAt) : "");
    setText(el["viewer-estimate-text"], estimated ? "estimated" : "");
    root.setAttribute("data-estimated", estimated ? "true" : "false");
  }

  function observe(recordingId) {
    observer?.dispose();
    observer = recordingId ? watchData.observe(recordingId, render) : null;
    playheadAt = 0;
    render();
  }

  on(document, "sk:playhead", (event) => {
    const detail = event instanceof CustomEvent ? event.detail : null;
    if (!detail || detail.recordingId !== options.recordingId || !Number.isFinite(detail.time)) return;
    playheadAt = Math.max(0, detail.time);
    render();
  });

  function init(next) {
    options = next ?? {};
    observe(options.recordingId);
  }

  function update(next) {
    if (disposed) return;
    const previous = options;
    options = { ...options, ...next };
    if (previous.recordingId !== options.recordingId) observe(options.recordingId);
  }

  function dispose() {
    if (disposed) return;
    disposed = true;
    observer?.dispose();
    observer = null;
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
