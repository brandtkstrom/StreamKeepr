// Lock-screen and media-notification controls through the Media Session API
// (https://w3c.github.io/mediasession/; docs/research/background-playback-on-lock.md §4).
// The player owns playback; this module only mirrors the current recording into the OS
// controls and routes their actions back to the player. Without Media Session support
// every method is a no-op.

/** The actions this module registers; dispose clears exactly these, live drops the seeks. */
export const MEDIA_SESSION_ACTIONS = Object.freeze(["play", "pause", "seekbackward", "seekforward", "seekto"]);

const SEEK_ACTIONS = new Set(["seekbackward", "seekforward", "seekto"]);

/**
 * The fallback artwork when a recording has no thumbnail: the PNG icons of
 * wwwroot/manifest.webmanifest (the source of truth; keep these in step). Relative like the
 * manifest's, since MediaMetadata resolves artwork against the document base URL.
 */
export const APP_ICON_ARTWORK = Object.freeze([
  Object.freeze({ src: "icon-192.png", sizes: "192x192", type: "image/png" }),
  Object.freeze({ src: "icon-512.png", sizes: "512x512", type: "image/png" }),
]);

const NOOP = Object.freeze({
  setRecording() {},
  setPlayback() {},
  setPosition() {},
  dispose() {},
});

/**
 * @param {MediaSession | undefined} session navigator.mediaSession, or undefined when unsupported.
 * @param {{
 *   Metadata?: typeof MediaMetadata,
 *   actions: {
 *     play(): void,
 *     pause(): void,
 *     seekTo(time: number, fast: boolean): void,
 *     seekBy(seconds: number): void,
 *   },
 *   skipSeconds?: number,
 * }} options `skipSeconds` is the jump used when the OS does not send a seekOffset.
 */
export function createMediaSession(
  session,
  { Metadata = globalThis.MediaMetadata, actions, skipSeconds = 10 } = {},
) {
  if (!session || typeof Metadata !== "function" || typeof session.setActionHandler !== "function") {
    return NOOP;
  }

  let current = null; // { id, key } of the recording shown, or null before the first
  let live = false;
  let disposed = false;

  const offset = (details) =>
    Number.isFinite(details?.seekOffset) && details.seekOffset > 0 ? details.seekOffset : skipSeconds;

  const handlers = {
    play: () => actions.play(),
    pause: () => actions.pause(),
    seekbackward: (details) => actions.seekBy(-offset(details)),
    seekforward: (details) => actions.seekBy(offset(details)),
    seekto: (details) => {
      if (!Number.isFinite(details?.seekTime)) return;
      actions.seekTo(details.seekTime, details.fastSeek === true);
    },
  };

  function setHandler(action, handler) {
    try {
      session.setActionHandler(action, handler);
    } catch {
      // The spec throws TypeError for an action this browser does not support. That action
      // is simply not offered; the remaining actions still register.
    }
  }

  function registerActions() {
    for (const action of MEDIA_SESSION_ACTIONS) {
      const offered = !(live && SEEK_ACTIONS.has(action));
      setHandler(action, offered ? handlers[action] : null);
    }
  }

  // setPositionState throws TypeError on input it rejects; a lock-screen scrubber is never
  // worth an exception inside the player's media event handlers.
  function setPositionState(...args) {
    try {
      session.setPositionState?.(...args);
    } catch {
      // Leave the previous position in place.
    }
  }

  const clearPosition = () => setPositionState();

  /** MediaMetadata throws TypeError for an artwork src it cannot parse; retry with the app icon. */
  function buildMetadata(init) {
    for (const artwork of [init.artwork, APP_ICON_ARTWORK]) {
      try {
        return new Metadata({ ...init, artwork });
      } catch {
        // Try the next artwork, then give up on metadata; the controls still work without it.
      }
    }
    return null;
  }

  return {
    /**
     * Show a recording and offer the actions that fit it. Called on load and on every update:
     * a new id drops the previous recording's position, and unchanged metadata is not
     * reassigned (that would refetch the artwork).
     */
    setRecording({ id, title, streamerName, category, thumbnailUrl }, { live: isLive }) {
      if (disposed) return;
      const switched = current !== null && current.id !== id;
      const init = {
        title: title ?? "",
        artist: streamerName ?? "",
        artwork: thumbnailUrl ? [{ src: thumbnailUrl }] : APP_ICON_ARTWORK,
      };
      if (category) init.album = category;
      const key = JSON.stringify(init);
      if (current?.key !== key) session.metadata = buildMetadata(init);
      const wasLive = live;
      live = Boolean(isLive);
      if (current === null || live !== wasLive) registerActions();
      current = { id, key };
      if (switched || live) clearPosition();
    },

    setPlayback({ paused, ended }) {
      if (disposed || current === null) return;
      session.playbackState = paused || ended ? "paused" : "playing";
    },

    /**
     * Report where playback is so the OS can draw and extrapolate its scrubber. Live
     * recordings and unknown durations clear it: their length is still growing.
     */
    setPosition({ duration, time, rate }) {
      if (disposed || current === null || typeof session.setPositionState !== "function") return;
      if (live || !Number.isFinite(duration) || duration <= 0) {
        clearPosition();
        return;
      }
      setPositionState({
        duration,
        position: Math.min(Math.max(Number.isFinite(time) ? time : 0, 0), duration),
        playbackRate: rate > 0 ? rate : 1,
      });
    },

    dispose() {
      if (disposed) return;
      disposed = true;
      if (current === null) return;
      for (const action of MEDIA_SESSION_ACTIONS) setHandler(action, null);
      session.metadata = null;
      session.playbackState = "none";
      clearPosition();
    },
  };
}
