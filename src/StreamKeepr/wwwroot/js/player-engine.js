// Headless playback engine for the recording player (player contract §§3, 4, 8, 13).
// Owns hls.js and native HLS lifecycle, retries/recovery, live-edge following, live<->VOD
// transitions, buffering/spinner timing, and all playback mutations on <video>.
// VideoPlayer.razor.js owns the DOM chrome, preferences persistence, .NET bridge, and sk:* events.

import { LIVE_EDGE, RECORDING_START } from "/js/watch-session.js";

// Defaults plus the contract's overrides. The stitched playlist targets 12 s segments, so one
// target duration behind the end is the live edge.
export const HLS_CONFIG = Object.freeze({
  enableWorker: true,
  lowLatencyMode: false,
  backBufferLength: 90,
  liveSyncDurationCount: 1,
  liveMaxLatencyDurationCount: Infinity,
  maxLiveSyncPlaybackRate: 1,
  maxBufferLength: 60,
  // hls.js replaces default load policies instead of deep-merging them, so the retry fields
  // must repeat the defaults (2/0/0 and 2/1000/8000) to keep them.
  playlistLoadPolicy: {
    default: {
      maxTimeToFirstByteMs: 30000,
      maxLoadTimeMs: 30000,
      timeoutRetry: { maxNumRetry: 2, retryDelayMs: 0, maxRetryDelayMs: 0 },
      errorRetry: { maxNumRetry: 2, retryDelayMs: 1000, maxRetryDelayMs: 8000 },
    },
  },
});

const NETWORK_RETRY_MS = [1000, 2000, 4000];
const MAX_MEDIA_RECOVERIES = 3; // recover, recover, then swap the audio codec
const SPINNER_DELAY_MS = 500;
// Following keeps the playhead within this much of the live sync position (contract §4).
const LIVE_SLACK_SEC = 2;
const WAITING_RETRY_MS = 3000;
// hls.js error details that mean a live capture's playlist could not be loaded. These are a
// waiting state, never the error overlay: first load shows the first-segment state; once a
// playlist with segments has loaded they show a reconnect state while the buffer drains.
const WAITING_DETAILS = new Set([
  "manifestLoadError", "manifestParsingError", "levelLoadError", "levelEmptyError",
  "levelLoadTimeOut", "levelParsingError",
]);
// Below this much contiguous buffer the decoder is about to stall again.
const PLAYABLE_BUFFER_SEC = 0.5;
// Where a live open lands. Mapped from the session's LIVE_EDGE sentinel in `load`, so the
// protocol value has one representation and the engine owns its own seek target.
const LIVE_EDGE_SEEK = Symbol("live edge");
const NATIVE_HLS = "application/vnd.apple.mpegurl";

/** The seek target for an open plan's `startAt`: the live edge, a resume position, or the start. */
function openAt(startAt) {
  if (startAt === LIVE_EDGE) return LIVE_EDGE_SEEK;
  if (startAt === RECORDING_START) return 0;
  return Number.isFinite(startAt) && startAt > 0 ? startAt : null;
}

export async function defaultLoadHls() {
  const url = new URL("lib/hls.js/hls.mjs", document.baseURI).href;
  return (await import(/* @vite-ignore */ url)).default;
}

function defaultHasMediaSource() {
  return typeof window.MediaSource === "function" || typeof window.ManagedMediaSource === "function";
}

const clamp = (value, min, max) => Math.min(Math.max(value, min), max);

/**
 * @param {HTMLVideoElement} video
 * @param {object} [options]
 * @param {() => Promise<any>} [options.loadHls]
 * @param {() => boolean} [options.hasMediaSource]
 * @param {(state: object) => void} [options.onState]
 * @param {(metrics: object) => void} [options.onTime]
 * @param {(event: "playing" | "paused" | "ended" | "rejoinedLive" | "restarted") => void} [options.onProgress]
 * @param {(hls: any, Hls: any) => void} [options.onHlsAttach]
 * @param {() => void} [options.onNative]
 * @param {() => void} [options.onDetach]
 * @param {(error: MediaError | null) => void} [options.onNativeError]
 */
export function createPlayerEngine(
  video,
  {
    loadHls = defaultLoadHls,
    hasMediaSource = defaultHasMediaSource,
    onState = () => {},
    onTime = () => {},
    onProgress = () => {},
    onHlsAttach = () => {},
    onNative = () => {},
    onDetach = () => {},
    onNativeError = () => {},
  } = {},
) {
  const listeners = new AbortController();
  const on = (target, type, handler) =>
    target?.addEventListener(type, handler, { signal: listeners.signal });

  let playlistUrl = null;
  let hls = null;
  let hlsClass = null; // imported once per engine, on the first load that needs it
  let generation = 0;
  let disposed = false;
  let native = false;
  let pendingSeek = null; // a position to apply once metadata is known
  let lastKnownTime = 0;
  let networkAttempts = 0;
  let mediaAttempts = 0;
  let retryTimer = 0;
  let spinnerTimer = 0;
  let waitingTimer = 0;
  let live = false; // Recording/Reconnecting until the playlist reports ENDLIST
  let following = false; // live only: keep the playhead at the sync position
  let waiting = null; // null | "first-segment" | "reconnecting"
  let hadPlaylist = false; // a live playlist with fragments has loaded since the source started
  let networkUnhealthy = false; // a live playlist refresh failed and has not recovered
  let playWhenReady = false; // a selection or a VOD->live reload plays once metadata is ready
  let busy = false;
  let spinning = false;
  let error = null; // null | { kind: "failed" | "unavailable" | "unsupported", canRetry: boolean }

  // ----- media metrics -----

  function seekableEnd() {
    const ranges = video.seekable;
    return ranges?.length ? ranges.end(ranges.length - 1) : NaN;
  }

  /** Seconds of contiguous buffered media ahead of the playhead; 0 when it is not buffered. */
  function bufferedAhead() {
    const ranges = video.buffered;
    const time = video.currentTime;
    for (let i = 0; i < (ranges?.length ?? 0); i++) {
      if (ranges.start(i) <= time && ranges.end(i) >= time) return ranges.end(i) - time;
    }
    return 0;
  }

  function bufferedEnd() {
    const ranges = video.buffered;
    let end = 0;
    for (let i = 0; i < (ranges?.length ?? 0); i++) {
      if (ranges.start(i) <= video.currentTime + 0.5 && ranges.end(i) >= video.currentTime) {
        end = ranges.end(i);
      }
    }
    return end;
  }

  const hasPlayableBuffer = () => bufferedAhead() > PLAYABLE_BUFFER_SEC;

  // The timeline length: the media duration, or the seekable end while native HLS reports a
  // live stream as Infinity.
  function duration() {
    if (Number.isFinite(video.duration) && video.duration > 0) return video.duration;
    const end = seekableEnd();
    return Number.isFinite(end) && end > 0 ? end : NaN;
  }

  const rawDuration = () => (Number.isFinite(video.duration) ? video.duration : 0);
  const hasMetadata = () => video.readyState >= 1 && Number.isFinite(duration());

  /** hls.js's live sync position (one target duration behind the end), or end - 1 before it has one. */
  function liveSync() {
    const sync = hls?.liveSyncPosition;
    if (Number.isFinite(sync)) return sync;
    const end = seekableEnd();
    return Number.isFinite(end) ? Math.max(0, end - 1) : NaN;
  }

  function snapshot() {
    return {
      live,
      following,
      hadPlaylist,
      reconnecting: hadPlaylist && networkUnhealthy,
      hasMetadata: hasMetadata(),
      paused: Boolean(video.paused),
      ended: Boolean(video.ended),
      native,
      busy,
      spinning,
      waiting,
      error,
      time: video.currentTime,
      duration: duration(),
      rawDuration: rawDuration(),
      bufferedEnd: bufferedEnd(),
      seekableEnd: seekableEnd(),
      volume: video.volume,
      muted: Boolean(video.muted),
      rate: video.playbackRate || 1,
    };
  }

  function emitState() {
    onState(snapshot());
  }

  function emitTime({
    time = video.currentTime,
    buffered = bufferedEnd(),
    metadataChanged = false,
    dispatchPlayhead = false,
    forcePlayhead = false,
  } = {}) {
    onTime({
      time,
      duration: duration(),
      rawDuration: rawDuration(),
      bufferedEnd: buffered,
      seekableEnd: seekableEnd(),
      hasMetadata: hasMetadata(),
      metadataChanged,
      dispatchPlayhead,
      forcePlayhead,
    });
  }

  // ----- status / waiting / error helpers -----

  function showError(kind, canRetry) {
    clearTimeout(spinnerTimer);
    spinning = false;
    busy = false;
    error = { kind, canRetry };
    emitState();
  }

  function setWaiting(kind, spin) {
    waiting = kind;
    if (spin) {
      clearTimeout(spinnerTimer);
      spinning = true;
    }
  }

  /** First load: no playlist with segments has arrived yet. */
  function enterWaiting() {
    if (hadPlaylist) return;
    setWaiting("first-segment", true);
  }

  /** A live playlist refresh failed after an earlier playlist with segments loaded. */
  function enterReconnecting() {
    if (!hadPlaylist) {
      enterWaiting();
      return;
    }
    const spin = !hasPlayableBuffer();
    setWaiting("reconnecting", spin);
    // Buffered media keeps playing: the capture chip carries the reconnect status.
    if (!spin) {
      clearTimeout(spinnerTimer);
      spinning = false;
    }
  }

  function leaveWaiting() {
    clearTimeout(waitingTimer);
    waitingTimer = 0;
    if (!waiting) return;
    waiting = null;
  }

  /** ENDLIST (or the circuit's finished state): the capture is now an ordinary recording. */
  function becameFinished() {
    if (!live) return;
    live = false;
    following = false;
    networkUnhealthy = false;
    emitState();
    emitTime({ metadataChanged: true });
    if (!video.paused && !video.ended) onProgress("playing");
  }

  // ----- seeking and live edge -----

  /**
   * `fast` trades precision for speed (the OS scrubber's fastSeek): the element's fastSeek where
   * it exists, otherwise an exact seek.
   */
  function seekTo(time, fast = false) {
    const total = duration();
    if (!Number.isFinite(total)) return;
    const target = clamp(time, 0, total);
    if (fast && typeof video.fastSeek === "function") video.fastSeek(target);
    else video.currentTime = target;
    emitTime();
  }

  /**
   * Sets following. A viewer's return to the live edge (not the player opening there) drops
   * the resume position, once per return.
   */
  function setFollowing(next, byViewer) {
    if (next && !following && byViewer) onProgress("rejoinedLive");
    following = next;
  }

  /** A seek the viewer asked for; while live it also decides whether to keep following. */
  function userSeek(time, fast = false) {
    if (!Number.isFinite(time)) return;
    if (live) {
      const end = seekableEnd();
      const sync = liveSync();
      if (Number.isFinite(end) && time >= end - LIVE_SLACK_SEC) {
        // The true end would stall at the last segment; the sync position starts buffered.
        time = Number.isFinite(sync) ? sync : time;
        setFollowing(true, true);
      } else {
        setFollowing(Number.isFinite(sync) && time >= sync - LIVE_SLACK_SEC, true);
      }
    }
    seekTo(time, fast);
    emitState();
  }

  function goLive(byViewer = false) {
    if (!live) return;
    const sync = liveSync();
    setFollowing(true, byViewer);
    if (Number.isFinite(sync)) seekTo(sync);
    emitState();
  }

  // ----- hls / native lifecycle -----

  function teardown() {
    clearTimeout(retryTimer);
    clearTimeout(spinnerTimer);
    leaveWaiting();
    retryTimer = 0;
    onDetach();
    hls?.destroy();
    hls = null;
    if (native || video.hasAttribute("src")) {
      video.removeAttribute("src");
      video.load?.();
    }
    native = false;
    // Tearing the engine down resets the element to paused without a pause event (via
    // hls.destroy or the load above), so notify chrome from the reset element rather
    // than from the previous recording's playback.
    emitState();
  }

  function resetState() {
    error = null;
    spinning = false;
    busy = true;
    lastKnownTime = 0;
    following = false;
    networkAttempts = 0;
    mediaAttempts = 0;
    hadPlaylist = false;
    networkUnhealthy = false;
  }

  function onHlsError(Hls, data) {
    // A playback stall is not a failure: spin only when nothing can play, and never overlay.
    if (data?.details === "bufferStalledError") {
      if (!hasPlayableBuffer()) {
        spinning = true;
        emitState();
      }
      return;
    }

    // A live playlist refresh failure is waiting, not failing: keep buffered playback going
    // and retry the manifest quietly every 3 s with no limit (contract §13).
    if (live && WAITING_DETAILS.has(data?.details)) {
      networkUnhealthy = true;
      if (hadPlaylist) enterReconnecting();
      else enterWaiting();
      emitState();
      if (data.fatal) {
        clearTimeout(waitingTimer);
        waitingTimer = setTimeout(() => {
          if (hls && live) hls.loadSource(playlistUrl);
        }, WAITING_RETRY_MS);
      }
      return;
    }

    if (!data?.fatal) return;

    if (data.type === Hls.ErrorTypes.NETWORK_ERROR && networkAttempts < NETWORK_RETRY_MS.length) {
      const delay = NETWORK_RETRY_MS[networkAttempts++];
      spinning = true;
      emitState();
      clearTimeout(retryTimer);
      // startLoad() resumes loading once a playlist exists; a manifest that never loaded has
      // to be requested again.
      retryTimer = setTimeout(() => {
        if (!hls) return;
        if (hls.levels?.length) hls.startLoad();
        else hls.loadSource(playlistUrl);
      }, delay);
      return;
    }

    if (data.type === Hls.ErrorTypes.MEDIA_ERROR && mediaAttempts < MAX_MEDIA_RECOVERIES) {
      mediaAttempts++;
      if (mediaAttempts === MAX_MEDIA_RECOVERIES) hls?.swapAudioCodec();
      hls?.recoverMediaError();
      return;
    }

    showError("failed", true);
  }

  async function attach(source, token) {
    let Hls = null;
    if (hasMediaSource()) {
      hlsClass ??= loadHls();
      try {
        Hls = await hlsClass;
      } catch (err) {
        // A failed import (offline, blocked) is retryable: forget it so Retry imports again.
        hlsClass = null;
        if (token !== generation || disposed) return;
        console.warn("Stream Keepr: hls.js could not be loaded.", err);
        showError("failed", true);
        return;
      }
    }
    if (token !== generation || disposed) return;

    if (Hls?.isSupported?.()) {
      hls = new Hls({ ...HLS_CONFIG });
      onHlsAttach(hls, Hls);
      hls.on(Hls.Events.ERROR, (_event, data) => onHlsError(Hls, data));
      hls.on(Hls.Events.FRAG_LOADED, () => {
        networkAttempts = 0;
        mediaAttempts = 0;
        networkUnhealthy = false;
        leaveWaiting();
        emitState();
      });
      hls.on(Hls.Events.LEVEL_LOADED, (_event, data) => {
        const details = data?.details;
        if (!details) return;
        if (details.live === false) {
          if (hadPlaylist) leaveWaiting();
          becameFinished();
        } else if (live && details.fragments?.length) {
          hadPlaylist = true;
          networkUnhealthy = false;
          leaveWaiting();
          emitState();
        } else if (live && !hadPlaylist) {
          // An empty playlist before the first segment is the first-load wait, not a failure.
          enterWaiting();
          emitState();
        }
        emitTime();
      });
      hls.attachMedia(video);
      hls.loadSource(source);
      return;
    }

    if (video.canPlayType?.(NATIVE_HLS)) {
      native = true;
      onNative();
      video.setAttribute("src", source);
      emitState();
      return;
    }

    showError("unsupported", false);
  }

  async function start(position) {
    const token = ++generation;
    teardown();
    resetState();
    pendingSeek = position;
    const at = typeof position === "number" ? position : 0;
    lastKnownTime = at;
    emitState();
    emitTime({ time: at, buffered: 0 });
    spinnerTimer = setTimeout(() => {
      spinning = true;
      emitState();
    }, SPINNER_DELAY_MS);
    await attach(playlistUrl, token);
  }

  // ----- media element events -----

  on(video, "loadedmetadata", () => {
    if (pendingSeek === LIVE_EDGE_SEEK) {
      goLive();
    } else if (pendingSeek != null && Number.isFinite(duration())) {
      // Resume lands at least a second before the end so playback has something to play.
      seekTo(Math.min(pendingSeek, duration() - 1));
    }
    pendingSeek = null;
    if (playWhenReady) {
      playWhenReady = false;
      void video.play()?.catch?.(() => {});
    }
    emitState();
    emitTime({ metadataChanged: true, dispatchPlayhead: true, forcePlayhead: true });
  });

  on(video, "durationchange", () => {
    // Native HLS has no LEVEL_LOADED: a finite duration is its ENDLIST.
    if (native && live && Number.isFinite(video.duration)) becameFinished();
    emitState();
    emitTime({ metadataChanged: true, dispatchPlayhead: true, forcePlayhead: true });
  });

  on(video, "timeupdate", () => {
    if (live && following && !video.paused) {
      const sync = liveSync();
      if (Number.isFinite(sync) && sync - video.currentTime > LIVE_SLACK_SEC) seekTo(sync);
    }
    lastKnownTime = video.currentTime;
    emitTime({ dispatchPlayhead: true });
  });

  on(video, "progress", () => emitTime());

  on(video, "play", () => {
    emitState();
    onProgress("playing");
    emitTime({ dispatchPlayhead: true, forcePlayhead: true });
  });

  on(video, "pause", () => {
    // A pause leaves the live edge; Jump to live or a seek to it follows again.
    if (live && following) following = false;
    emitState();
    emitTime({ dispatchPlayhead: true, forcePlayhead: true });
    // A pause that ends playback is followed by "ended", which clears instead.
    if (!video.ended) onProgress("paused");
  });

  on(video, "ended", () => {
    emitState();
    onProgress("ended");
    emitTime({ dispatchPlayhead: true, forcePlayhead: true });
  });

  on(video, "volumechange", () => emitState());

  on(video, "ratechange", () => {
    emitState();
    emitTime({ dispatchPlayhead: true, forcePlayhead: true });
  });

  on(video, "waiting", () => {
    // A seek or a gap can stop playback with media still buffered; only spin when it cannot
    // continue without data.
    if (!hasMetadata() || !hasPlayableBuffer()) {
      spinning = true;
      emitState();
    }
  });

  for (const ready of ["canplay", "playing", "loadeddata"]) {
    on(video, ready, () => {
      clearTimeout(spinnerTimer);
      spinning = false;
      busy = false;
      emitState();
    });
  }

  on(video, "seeked", () => {
    clearTimeout(spinnerTimer);
    spinning = false;
    busy = false;
    emitState();
    emitTime({ dispatchPlayhead: true, forcePlayhead: true });
  });

  on(video, "error", () => {
    onNativeError(video.error);
    if (native) showError("failed", true);
  });

  // ----- public API -----

  return {
    /**
     * Opens a playlist where the watch session decided (`openPlan` in watch-session.js): `startAt`
     * is a resume position in seconds, {@link LIVE_EDGE}, {@link RECORDING_START}, or null for the start. Anything else —
     * zero, a negative, a non-number — opens at the start: the engine validates its own boundary
     * instead of trusting a caller to have done it. `autoplay` plays once, after loadedmetadata.
     */
    async load({ playlistUrl: nextUrl, live: isLive, startAt = null, autoplay = false }) {
      if (disposed) return;
      playlistUrl = nextUrl;
      live = Boolean(isLive);
      playWhenReady = autoplay === true;
      await start(openAt(startAt));
    },

    /**
     * Plays the same recording from another playlist (audio-only mode, ADR-0023): the renditions
     * share timestamps, so the new source opens where the viewer is, or at the live edge while
     * following, and keeps play/pause. A switch to the current source does nothing.
     */
    async switchSource(nextUrl) {
      if (disposed || !playlistUrl || !nextUrl || nextUrl === playlistUrl) return;
      const at = live && following
        ? LIVE_EDGE_SEEK
        : hasMetadata() ? video.currentTime : (pendingSeek ?? lastKnownTime);
      playlistUrl = nextUrl;
      playWhenReady = playWhenReady || (!video.paused && !video.ended);
      await start(at);
    },

    /** `resume` plays a session that reopened after the viewer had reached its end. */
    setLive(nowLive, { resume = false } = {}) {
      if (disposed || !playlistUrl) return;
      const nextLive = Boolean(nowLive);
      if (nextLive && !live) {
        // VOD->live: a finished session reopened. Reload the same playlist where the viewer
        // is, keeping play/pause; Jump to live is theirs to press.
        live = true;
        playWhenReady = resume || (!video.paused && !video.ended);
        void start(video.currentTime);
      } else if (!nextLive && live) {
        networkUnhealthy = false;
        if (waiting && !hadPlaylist) {
          // The capture finished without ever producing a segment.
          leaveWaiting();
          showError("unavailable", true);
        } else {
          // A mid-stream reconnect is not a session that never produced a segment.
          leaveWaiting();
        }
        becameFinished();
      }
    },

    play() {
      if (disposed || !playlistUrl) return;
      if (video.ended) {
        seekTo(0);
        onProgress("restarted");
      }
      if (!hasMetadata()) {
        playWhenReady = true;
        return;
      }
      if (video.paused) void video.play()?.catch?.(() => {});
      emitState();
    },

    pause() {
      if (disposed || !playlistUrl) return;
      video.pause();
      emitState();
    },

    togglePlay() {
      if (disposed || !playlistUrl) return;
      if (video.ended) {
        seekTo(0);
        onProgress("restarted");
      }
      if (video.paused || video.ended) void video.play()?.catch?.(() => {});
      else video.pause();
      emitState();
    },

    /** `fast`: see seekTo. A seek queued before metadata is always exact. */
    seek(time, { fast = false } = {}) {
      if (disposed || !Number.isFinite(time)) return;
      if (!Number.isFinite(duration())) {
        // Metadata is not loaded yet; loadedmetadata seeks to the queued position.
        pendingSeek = Math.max(0, time);
        return;
      }
      userSeek(time, fast);
    },

    userSeek(time) {
      if (disposed) return;
      userSeek(time);
    },

    seekBy(seconds) {
      if (disposed || !hasMetadata()) return;
      userSeek(clamp(video.currentTime + seconds, 0, duration()));
    },

    goLive(byViewer = false) {
      if (disposed) return;
      goLive(byViewer);
    },

    retry() {
      if (disposed || !playlistUrl) return;
      // Retry returns the viewer to where they were: the live edge only if they were following.
      void start(live && following ? LIVE_EDGE_SEEK : lastKnownTime);
    },

    setVolume(value) {
      const before = video.volume;
      video.volume = clamp(Math.round(value * 100) / 100, 0, 1);
      // Raising the volume above 0 unmutes; lowering it leaves mute alone.
      if (video.volume > before && video.volume > 0) video.muted = false;
      emitState();
      return { volume: video.volume, muted: Boolean(video.muted), speed: video.playbackRate || 1 };
    },

    toggleMute() {
      video.muted = !video.muted;
      emitState();
      return { volume: video.volume, muted: Boolean(video.muted), speed: video.playbackRate || 1 };
    },

    setRate(rate) {
      video.defaultPlaybackRate = rate;
      video.playbackRate = rate;
      emitState();
      return { volume: video.volume, muted: Boolean(video.muted), speed: video.playbackRate || 1 };
    },

    applyPrefs({ volume, muted, speed }) {
      video.volume = volume;
      video.muted = muted;
      // A new source resets playbackRate to defaultPlaybackRate, so set both.
      video.defaultPlaybackRate = speed;
      video.playbackRate = speed;
      emitState();
    },

    getState: snapshot,

    dispose() {
      if (disposed) return;
      disposed = true;
      generation++;
      teardown();
      listeners.abort();
      playlistUrl = null;
    },
  };
}
