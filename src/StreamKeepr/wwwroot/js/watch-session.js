// The watch session for the recording player (player contract §8): what a viewer's position is
// worth remembering, and when. The player reports what happens; this module decides when a position
// is saved through the circuit, cleared, reported as the end, or flushed over HTTP with keepalive, and owns the listeners
// that flush when the page is hidden. Nothing high-frequency crosses the circuit.

import { isLiveState } from "/js/recording-state.js";

export const SAVE_INTERVAL_MS = 15_000;
export const FLUSH_SKIP_MS = 2_000;
// Two positions closer than this are the same place: nothing new to tell the server.
const SAME_POSITION_SEC = 0.5;

// Mirrors ProgressEndpoint.Route (the source of truth): PUT /api/recordings/{id}/progress.
export function progressUrl(recordingId) {
  return new URL(`api/recordings/${encodeURIComponent(recordingId)}/progress`, document.baseURI).href;
}

/** Where {@link openPlan} sends a live capture that has no resume position. This is the protocol
 * value `player-engine.js` maps to its own live-edge seek target. */
export const LIVE_EDGE = "live-edge";

/** Where {@link openPlan} sends an open session that autoplay reached: its beginning, not the edge.
 * Explicit, because without a position the engine opens a live source at the edge. */
export const RECORDING_START = "recording-start";

/**
 * Where a recording opens and whether it plays. A resume position wins; without one a live
 * capture opens at the live edge and a finished recording at the start. Only a library selection
 * (an explicit `autoplay: true`) plays; the engine starts it once, after loadedmetadata has
 * applied the position, so playback never begins at 0 and then jumps. An open session reached by
 * a handover (#490) opens at its beginning, so the viewer misses none of the broadcast.
 *
 * @param {{ state: string, resumeSec?: number | null, autoplay?: boolean }} view
 * @param {{ handover?: boolean }} [how]
 * @returns {{ live: boolean, startAt: number | typeof LIVE_EDGE | typeof RECORDING_START | null, autoplay: boolean }}
 */
export function openPlan({ state, resumeSec, autoplay }, { handover = false } = {}) {
  const live = isLiveState(state);
  const resume = typeof resumeSec === "number" && Number.isFinite(resumeSec) && resumeSec > 0 ? resumeSec : null;
  return { live, startAt: resume ?? (live ? (handover ? RECORDING_START : LIVE_EDGE) : null), autoplay: autoplay === true };
}

/**
 * @param {object} options
 * @param {(recordingId: string, seconds: number) => unknown} options.save circuit save (SaveProgress)
 * @param {(recordingId: string) => unknown} options.clear circuit clear (ClearProgress)
 * @param {(recordingId: string, seconds: number) => unknown} options.reachedEnd circuit report (ReachedEnd)
 * @param {(url: string, init: RequestInit) => unknown} [options.fetch] keepalive transport
 * @param {() => number} [options.now]
 */
export function createWatchSession({
  save,
  clear,
  reachedEnd,
  fetch = globalThis.fetch,
  now = () => Date.now(),
}) {
  let source = null; // { recordingId, viewer, position(), duration(), live(), following() }
  let lastWrite = -Infinity;
  // The last position the server is known to have for this recording. Sending it again could undo
  // what the viewer did since: a flush from the end would re-mark a recording marked unseen.
  let delivered = null;
  let timer = 0;
  let listeners = null; // AbortController while listening
  let disposed = false;

  // At the live edge there is nothing to remember: the next open starts there anyway.
  const eligible = () => source && !(source.live() && source.following());

  function decide() {
    const position = source.position();
    const duration = source.duration();
    // Unknown duration (still loading, or a pause fired while switching recordings): skip.
    // Clearing here would wipe a stored resume position the viewer never moved past.
    if (!Number.isFinite(position) || !Number.isFinite(duration) || duration <= 0) return null;
    // Being near the end is the server's call (ViewingStore.EndMargin): it marks the recording seen.
    return Math.max(0, position);
  }

  function write() {
    if (!eligible()) return;
    const position = decide();
    if (position === null || isDelivered(position)) return;
    const recordingId = source.recordingId;
    send(() => save(recordingId, position), position);
  }

  const isDelivered = (position) => delivered !== null && Math.abs(position - delivered) < SAME_POSITION_SEC;

  // A circuit call during teardown rejects (the circuit is gone, which is exactly when the page is
  // being hidden). The next save covers it, so it is worth a debug line, not an unhandled rejection.
  // `position` is what the server will hold once the call lands, or null for none.
  function send(call, position = null) {
    const target = source;
    lastWrite = now();
    delivered = null;
    const failed = (error) => {
      // Nothing reached the server, so the flush must not treat this write as recent.
      if (source === target) lastWrite = -Infinity;
      console.debug("Stream Keepr: watch position update failed.", error);
    };
    try {
      Promise.resolve(call()).then(() => {
        if (source === target) delivered = position;
      }, failed);
    } catch (error) {
      failed(error);
    }
  }

  function stopTimer() {
    clearInterval(timer);
    timer = 0;
  }

  function onVisibilityChange() {
    if (document.visibilityState === "hidden") session.flush();
  }

  // Listening starts with the session, not with a caller remembering to ask: a session that is
  // built but never wired is the failure this module exists to remove.
  function listen() {
    if (typeof window?.addEventListener !== "function") {
      console.debug("Stream Keepr: no window to attach the watch session to.");
      return;
    }

    listeners = new AbortController();
    const { signal } = listeners;
    window.addEventListener("pagehide", () => session.flush(), { signal });
    document.addEventListener("visibilitychange", onVisibilityChange, { signal });
  }

  const session = {
    /** Starts tracking a recording; the previous one should be flushed first. */
    track(next) {
      stopTimer();
      source = next;
      lastWrite = -Infinity;
      delivered = null;
    },

    /** Runs the cadence while playing; each tick writes only when eligible, so a seek off the
     *  live edge starts saving without a new play. */
    playing() {
      if (!source || timer) return;
      timer = setInterval(write, SAVE_INTERVAL_MS);
    },

    paused() {
      stopTimer();
      write();
    },

    ended() {
      stopTimer();
      if (!source) return;
      const recordingId = source.recordingId;
      const position = source.position();
      send(() => reachedEnd(recordingId, position), position);
    },

    /**
     * The viewer returned to the live edge: the next open starts there anyway, so the stored
     * position goes. Called once per return, not while staying at the edge, so a position
     * saved from another tab or device meanwhile survives until the viewer next returns.
     */
    rejoinedLive() {
      if (!source) return;
      const recordingId = source.recordingId;
      send(() => clear(recordingId));
    },

    /** Replay from the start drops the stored position. */
    restarted() {
      if (!eligible()) return;
      const recordingId = source.recordingId;
      send(() => clear(recordingId));
    },

    /**
     * Keepalive flush for page hide, route change, and dispose. The server applies the
     * clamp and the end rule (none while live), so a position near the end marks it seen there,
     * and drops the write when the request's sign-in is not the viewer the page was opened as.
     */
    flush() {
      if (!eligible() || now() - lastWrite < FLUSH_SKIP_MS || typeof fetch !== "function") return;
      try {
        // The source is the player's own state, read on the unload path: a throwing callback here
        // would escape into a page-hide listener, where nothing can catch it.
        const position = source.position();
        const duration = source.duration();
        if (!Number.isFinite(position) || !Number.isFinite(duration) || duration <= 0) return;
        if (isDelivered(position)) return;
        // Stamped before the attempt on purpose: a page that hides repeatedly must not re-send, and
        // a lost flush is covered by the next save (the server applies the same clamp and end rule).
        lastWrite = now();
        const sent = fetch(progressUrl(source.recordingId), {
          method: "PUT",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ positionSec: Math.max(0, position), viewer: source.viewer }),
          keepalive: true,
        });
        // A deleted recording answers 404 and the page may be going away; the next save
        // covers a lost flush, so a failure is only worth a debug line.
        sent?.catch?.((error) => console.debug("Stream Keepr: progress flush failed.", error));
      } catch (error) {
        // fetch can throw synchronously while the page unloads.
        console.debug("Stream Keepr: progress flush failed.", error);
      }
    },

    dispose() {
      if (disposed) return;
      stopTimer();
      listeners?.abort();
      listeners = null;
      source = null;
      disposed = true;
    },
  };

  listen();
  return session;
}
