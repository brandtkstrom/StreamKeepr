// Recording player (player contract §§2–5, 13). VideoPlayer.razor renders the skeleton once;
// this module owns hls.js, every control, and all dynamic player DOM. hls.js is imported lazily
// from the vendored copy, only on recording pages, through an injectable loader for tests.

import { callDotNet } from "/js/circuit.js";
import {
  createStatsProbe,
  registerStatsSource,
  unregisterStatsSource,
} from "/js/stats.js";
import { createProgress } from "/js/player-progress.js";
import { readPlayerPrefs, writePlayerPrefs } from "/js/player-prefs.js";
import { playerAction } from "/js/player-keys.js";
import { formatTimecode } from "/js/timecode.js";
import { iconMarkup, setIcon } from "/js/island-icons.js";
import { isLiveState } from "/js/recording-state.js";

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
const SKIP_SECONDS = 10;
const SEEK_STEP_SECONDS = 5;
const VOLUME_STEP = 0.05;
const SPINNER_DELAY_MS = 500;
const IDLE_MS = 3000;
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
const FIRST_SEGMENT_MESSAGE = "Waiting for the first segment…";
const RECONNECTING_MESSAGE = "Reconnecting…";
// Below this much contiguous buffer the decoder is about to stall again.
const PLAYABLE_BUFFER_SEC = 0.5;
const LIVE_EDGE = Symbol("live edge");
const NATIVE_HLS = "application/vnd.apple.mpegurl";

const UNSUPPORTED_MESSAGE = "This browser can't play HLS video. Try a current version of Chrome, Edge, Firefox, or Safari.";
const FAILED_MESSAGE = "The video could not be played.";
const UNAVAILABLE_MESSAGE = "This recording is unavailable.";

// The player's own status chip: StatusChip's words, hooks and icons (Primitives/StatusChip.razor)
// drawn without MudBlazor, because the island owns this DOM. REC is the one filled chip.
const CHIPS = {
  recording: '<span class="sk-player-chip rec" data-status="rec"><span class="dot" data-status-dot aria-hidden="true"></span>Rec</span>',
  reconnecting:
    `<span class="sk-player-chip" data-status="reconnecting" data-status-icon="sync">${iconMarkup("Sync")}Reconnecting</span>`,
  partial:
    `<span class="sk-player-chip" data-status="partial" data-status-icon="warning">${iconMarkup("Warning")}Partial</span>`,
  saved: "",
};

/** The hooks VideoPlayer.razor must render (VideoPlayerTests checks the markup). */
export const HOOKS = [
  "video", "title", "streamer", "chapter", "chapter-title", "chip", "center", "spinner", "overlay", "overlay-message",
  "retry", "seek", "buffered", "played", "ticks", "knob", "hover-time", "play", "back",
  "forward", "mute", "volume", "volume-level", "current", "duration", "speed", "speed-menu",
  "stats", "chat", "edge", "live", "waiting", "pip", "theater", "fullscreen",
];

// Re-exported for the player's own callers and tests; /js/timecode.js holds it.
export { formatTimecode };

export async function defaultLoadHls() {
  const url = new URL("lib/hls.js/hls.mjs", document.baseURI).href;
  return (await import(/* @vite-ignore */ url)).default;
}

const clamp = (value, min, max) => Math.min(Math.max(value, min), max);
const percent = (ratio) => `${Math.round(clamp(ratio, 0, 1) * 100000) / 1000}%`;
const number = (value) => String(Math.round(value * 1000) / 1000);

function hasMediaSource() {
  return typeof window.MediaSource === "function" || typeof window.ManagedMediaSource === "function";
}

export function createPlayer(
  root,
  { loadHls = defaultLoadHls, dotNet = null, fetch = globalThis.fetch, storage } = {},
) {
  const doc = root.ownerDocument;
  const el = Object.fromEntries(HOOKS.map((name) => [name, root.querySelector(`[data-sk="${name}"]`)]));
  const video = el.video;
  // Built once: the seek tooltip changes text and visibility on every pointer move, never its
  // children, so a scrub does not allocate DOM.
  const hoverTimeLabel = document.createElement("span");
  hoverTimeLabel.className = "time";
  const hoverChapterLabel = document.createElement("span");
  hoverChapterLabel.className = "chapter";
  hoverChapterLabel.hidden = true;
  el["hover-time"].replaceChildren(hoverTimeLabel, hoverChapterLabel);
  const listeners = new AbortController();
  const on = (target, type, handler) =>
    target?.addEventListener(type, handler, { signal: listeners.signal });

  let view = null;
  let hls = null;
  let generation = 0;
  let disposed = false;
  let native = false;
  let startAt = null;
  let lastKnownTime = 0;
  let networkAttempts = 0;
  let mediaAttempts = 0;
  let retryTimer = 0;
  let spinnerTimer = 0;
  let dragging = false;
  let chapters = [];
  let hlsClass = null; // imported once per player, on the first load that needs it
  let live = false; // Recording/Reconnecting until the playlist reports ENDLIST
  let following = false; // live only: keep the playhead at the sync position
  let waiting = false; // live only: a first-load wait or mid-stream reconnect is active
  let waitingTimer = 0;
  let hadPlaylist = false; // a live playlist with fragments has loaded since the source started
  let networkUnhealthy = false; // a live playlist refresh failed and has not recovered
  let chipState = null; // the state currently drawn in the chip
  let chapterShown = null; // the chapter title currently drawn in the title strip
  let playWhenReady = false; // a selection or a VOD→live reload plays once metadata is ready
  let prefs = readPlayerPrefs(storage); // read once; applied on every load
  let theater = false;
  let theaterAvailable = true;
  let idleTimer = 0;
  let pointerOnStats = false;
  let wasFullscreen = false;
  let lastPlayheadAt = 0;
  const stats = createStatsProbe({ video });
  const progress = createProgress({
    save: (recordingId, seconds) => invokeDotNet("SaveProgress", recordingId, seconds),
    clear: (recordingId) => invokeDotNet("ClearProgress", recordingId),
    fetch,
  });

  // ----- helpers -----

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

  const hasPlayableBuffer = () => bufferedAhead() > PLAYABLE_BUFFER_SEC;

  // The timeline length: the media duration, or the seekable end while native HLS reports a
  // live stream as Infinity.
  function duration() {
    if (Number.isFinite(video.duration) && video.duration > 0) return video.duration;
    const end = seekableEnd();
    return Number.isFinite(end) && end > 0 ? end : NaN;
  }
  const hasMetadata = () => video.readyState >= 1 && Number.isFinite(duration());

  /** hls.js's live sync position (one target duration behind the end), or end − 1 before it has one. */
  function liveSync() {
    const sync = hls?.liveSyncPosition;
    if (Number.isFinite(sync)) return sync;
    const end = seekableEnd();
    return Number.isFinite(end) ? Math.max(0, end - 1) : NaN;
  }

  function setSpinner(visible) {
    if (el.spinner) el.spinner.hidden = !visible;
  }

  function setBusy(busy) {
    if (busy) root.setAttribute("aria-busy", "true");
    else root.removeAttribute("aria-busy");
  }

  function showOverlay(message, canRetry) {
    clearTimeout(spinnerTimer);
    setSpinner(false);
    setBusy(false);
    el["overlay-message"].textContent = message;
    el.retry.hidden = !canRetry;
    el.overlay.hidden = false;
    (canRetry ? el.retry : el.overlay.querySelector("a"))?.focus();
  }

  function hideOverlay() {
    el.overlay.hidden = true;
  }

  function validChapters(list, total) {
    if (!Array.isArray(list)) return [];
    return list
      .filter((c) => c && Number.isFinite(c.startSeconds) && c.startSeconds >= 0)
      .filter((c) => !Number.isFinite(total) || c.startSeconds < total)
      .sort((a, b) => a.startSeconds - b.startSeconds);
  }

  function chapterAt(time) {
    let found = null;
    for (const chapter of chapters) {
      if (chapter.startSeconds <= time) found = chapter;
      else break;
    }
    return found;
  }

  /** A chapter's visible title, or "" when it has none; shared by the strip and the tooltip. */
  function chapterTitle(chapter) {
    return typeof chapter?.title === "string" ? chapter.title.trim() : "";
  }

  /**
   * The current chapter in the title strip. It is supplementary context for the playhead, not a
   * live region; the chapter list and the seek tooltip remain the detailed views.
   */
  function renderChapter(time = video.currentTime) {
    if (!el.chapter) return;
    const text = chapterTitle(chapterAt(time));
    if (!text) {
      if (chapterShown === null) return;
      chapterShown = null;
      el["chapter-title"].textContent = "";
      el.chapter.hidden = true;
      return;
    }
    if (text === chapterShown) return;
    chapterShown = text;
    el["chapter-title"].textContent = text;
    el.chapter.hidden = false;
  }

  function renderTicks() {
    const total = duration();
    chapters = validChapters(view?.chapters, total);
    el.ticks.replaceChildren();
    if (!Number.isFinite(total)) return;
    for (const chapter of chapters) {
      if (chapter.startSeconds <= 0) continue;
      const tick = document.createElement("span");
      tick.className = "tick";
      tick.style.left = percent(chapter.startSeconds / total);
      el.ticks.append(tick);
    }
  }

  function renderPosition(time = video.currentTime) {
    const total = duration();
    const ready = hasMetadata();
    const ratio = ready ? time / total : 0;

    el.played.style.width = percent(ratio);
    el.knob.style.left = percent(ratio);
    el.current.textContent = formatTimecode(time);
    el.duration.textContent = formatTimecode(ready ? total : view?.durationSec);

    el.seek.setAttribute("aria-disabled", ready ? "false" : "true");
    el.seek.setAttribute("aria-valuemax", number(ready ? total : 0));
    el.seek.setAttribute("aria-valuenow", number(ready ? clamp(time, 0, total) : 0));
    el.seek.setAttribute(
      "aria-valuetext",
      `${formatTimecode(time)} of ${formatTimecode(ready ? total : view?.durationSec)}`,
    );
    el.back.disabled = !ready;
    el.forward.disabled = !ready;
    renderChapter(time);
  }

  function renderBuffered() {
    const total = duration();
    const ranges = video.buffered;
    let end = 0;
    for (let i = 0; i < (ranges?.length ?? 0); i++) {
      if (ranges.start(i) <= video.currentTime + 0.5 && ranges.end(i) >= video.currentTime) {
        end = ranges.end(i);
      }
    }
    el.buffered.style.width = Number.isFinite(total) ? percent(end / total) : "0%";
  }

  function renderLive() {
    if (el.live) {
      el.live.hidden = !live;
      el.live.classList.toggle("at-edge", live && following);
      el.live.toggleAttribute("data-at-edge", live && following);
      el.live.setAttribute(
        "aria-label",
        live && following ? "Jump to live edge (at the live edge)" : "Jump to live edge",
      );
    }
    if (el.edge) {
      const end = seekableEnd();
      const total = duration();
      el.edge.hidden = !live || !Number.isFinite(end) || !Number.isFinite(total);
      if (!el.edge.hidden) el.edge.style.left = percent(end / total);
    }
  }

  function showWaiting(message, spin) {
    waiting = true;
    el.waiting.textContent = message;
    el.waiting.hidden = false;
    if (spin) {
      clearTimeout(spinnerTimer);
      setSpinner(true);
    }
  }

  /** First load: no playlist with segments has arrived yet. */
  function enterWaiting() {
    if (hadPlaylist) return;
    showWaiting(FIRST_SEGMENT_MESSAGE, true);
  }

  /** A live playlist refresh failed after an earlier playlist with segments loaded. */
  function enterReconnecting() {
    if (!hadPlaylist) {
      enterWaiting();
      return;
    }
    const spin = !hasPlayableBuffer();
    showWaiting(RECONNECTING_MESSAGE, spin);
    // Buffered media keeps playing: the capture chip carries the reconnect status.
    if (!spin) {
      clearTimeout(spinnerTimer);
      setSpinner(false);
    }
  }

  function leaveWaiting() {
    clearTimeout(waitingTimer);
    waitingTimer = 0;
    if (!waiting) return;
    waiting = false;
    el.waiting.hidden = true;
  }

  /** The state chip, showing the viewer's reconnect status while a live playlist is unhealthy. */
  function renderChip() {
    if (!view) return;
    const state = hadPlaylist && networkUnhealthy ? "reconnecting" : view.state;
    // Reconnection is cleared on every fragment and playlist load; only redraw real changes so
    // the capture chip's pulse is not restarted every few seconds.
    if (state === chipState) return;
    chipState = state;
    el.chip.innerHTML = CHIPS[state] ?? "";
  }

  /** ENDLIST (or the circuit's finished state): the capture is now an ordinary recording. */
  function becameFinished() {
    if (!live) return;
    live = false;
    following = false;
    networkUnhealthy = false;
    renderLive();
    renderChip();
    renderTicks();
    renderPosition();
    if (!video.paused && !video.ended) progress.playing();
  }

  function renderPlayState() {
    const playing = !video.paused && !video.ended;
    el.play.setAttribute("aria-label", playing ? "Pause" : "Play");
    setIcon(el.play, playing ? "Pause" : "PlayArrow");
    el.center.hidden = playing;
    el.center.setAttribute("aria-label", video.ended ? "Replay" : "Play");
    setIcon(el.center, video.ended ? "Replay" : "PlayArrow");
  }

  function renderVolume() {
    const level = video.muted ? 0 : video.volume;
    const value = Math.round(video.volume * 100);
    el["volume-level"].style.width = percent(level);
    el.volume.setAttribute("aria-valuenow", String(value));
    el.volume.setAttribute("aria-valuetext", video.muted ? `${value}%, muted` : `${value}%`);
    const silent = video.muted || video.volume === 0;
    el.mute.setAttribute("aria-label", video.muted ? "Unmute" : "Mute");
    setIcon(el.mute, silent ? "VolumeOff" : "VolumeUp");
  }

  function renderSpeed() {
    const rate = video.playbackRate || 1;
    el.speed.textContent = `${rate}×`;
    el.speed.setAttribute("aria-label", `Playback speed: ${rate}×`);
    for (const item of el["speed-menu"].querySelectorAll("[data-rate]")) {
      const checked = Number(item.dataset.rate) === rate;
      // Every item carries the Check glyph; CSS shows it only on the checked one.
      item.setAttribute("aria-checked", checked ? "true" : "false");
    }
  }

  function renderView() {
    el.title.textContent = view.title ?? "";
    el.streamer.textContent = view.streamerLogin ?? "";
    renderChip();
    video.setAttribute("aria-label", view.title ?? "Recording");
    if (view.thumbnailUrl) video.setAttribute("poster", view.thumbnailUrl);
    else video.removeAttribute("poster");
    renderTicks();
  }

  function seekTo(time) {
    const total = duration();
    if (!Number.isFinite(total)) return;
    video.currentTime = clamp(time, 0, total);
    renderPosition();
  }

  /**
   * Sets following. A viewer's return to the live edge (not the player opening there) drops
   * the resume position, once per return.
   */
  function setFollowing(next, byViewer) {
    if (next && !following && byViewer) progress.rejoinedLive();
    following = next;
  }

  /** A seek the viewer asked for; while live it also decides whether to keep following. */
  function userSeek(time) {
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
    seekTo(time);
    renderLive();
  }

  function goLive(byViewer = false) {
    if (!live) return;
    const sync = liveSync();
    setFollowing(true, byViewer);
    if (Number.isFinite(sync)) seekTo(sync);
    renderLive();
  }

  function setVolume(value) {
    const before = video.volume;
    video.volume = clamp(Math.round(value * 100) / 100, 0, 1);
    // Raising the volume above 0 unmutes; lowering it leaves mute alone.
    if (video.volume > before && video.volume > 0) video.muted = false;
    renderVolume();
    savePrefs();
  }

  // ----- preferences, theater, fullscreen, picture-in-picture -----

  function applyPrefs() {
    video.volume = prefs.volume;
    video.muted = prefs.muted;
    // A new source resets playbackRate to defaultPlaybackRate, so set both.
    video.defaultPlaybackRate = prefs.speed;
    video.playbackRate = prefs.speed;
  }

  function savePrefs() {
    prefs = { volume: video.volume, muted: video.muted, speed: video.playbackRate || 1 };
    writePlayerPrefs(prefs, storage);
  }

  function toggleMute() {
    video.muted = !video.muted;
    renderVolume();
    savePrefs();
  }

  function setRate(rate) {
    video.defaultPlaybackRate = rate;
    video.playbackRate = rate;
    renderSpeed();
    savePrefs();
  }

  function renderTheater() {
    if (!el.theater) return;
    el.theater.setAttribute("aria-pressed", theater ? "true" : "false");
  }

  function toggleTheater() {
    if (!theaterAvailable) return;
    // UiPreferences is the source of truth; SetTheater persists it and Changed comes back
    // through setTheater. The button reflects the request at once.
    theater = !theater;
    renderTheater();
    void invokeDotNet("SetTheater", theater);
  }

  const fullscreenElement = () => doc.fullscreenElement ?? doc.webkitFullscreenElement ?? null;

  async function toggleFullscreen() {
    try {
      if (fullscreenElement()) {
        await (doc.exitFullscreen?.() ?? doc.webkitExitFullscreen?.());
      } else if (typeof root.requestFullscreen === "function") {
        // The container keeps the custom controls.
        await root.requestFullscreen();
      } else if (typeof video.requestFullscreen === "function") {
        await video.requestFullscreen();
      } else {
        video.webkitEnterFullscreen?.(); // iOS Safari: native controls
      }
    } catch (error) {
      console.debug("Stream Keepr: fullscreen was refused.", error);
    }
  }

  function renderFullscreen() {
    const active = fullscreenElement() !== null;
    const ours = fullscreenElement() === root;
    if (el.fullscreen) {
      el.fullscreen.setAttribute("aria-label", ours ? "Exit full screen" : "Full screen");
      setIcon(el.fullscreen, ours ? "FullscreenExit" : "Fullscreen");
    }
    if (el.pip) el.pip.disabled = active;
    if (ours && !wasFullscreen) root.focus();
    else if (!ours && wasFullscreen) el.fullscreen?.focus();
    wasFullscreen = ours;
  }

  const pipSupported = () =>
    doc.pictureInPictureEnabled === true && typeof video.requestPictureInPicture === "function";

  async function togglePip() {
    try {
      if (doc.pictureInPictureElement) await doc.exitPictureInPicture();
      else await video.requestPictureInPicture();
    } catch (error) {
      console.debug("Stream Keepr: picture-in-picture was refused.", error);
    }
  }

  function renderPip() {
    if (!el.pip) return;
    el.pip.hidden = !pipSupported();
    const inPip = doc.pictureInPictureElement === video;
    el.pip.setAttribute("aria-label", inPip ? "Exit picture in picture" : "Picture in picture");
    // Material Rounded has no "picture in picture off"; the docked-window glyph marks leaving.
    setIcon(el.pip, inPip ? "PictureInPicture" : "PictureInPictureAlt");
  }

  // ----- idle -----

  function keyboardFocusInside() {
    const active = doc.activeElement;
    if (!active || active === doc.body || !root.contains(active)) return false;
    try {
      return active.matches(":focus-visible");
    } catch {
      return true; // no :focus-visible support: treat any focus as keyboard focus
    }
  }

  function canIdle() {
    return Boolean(view) && !video.paused && !video.ended && el["speed-menu"].hidden
      && !keyboardFocusInside() && !pointerOnStats;
  }

  /** Idle hides the overlays; data-idle mirrors the class as a test and automation hook. */
  function setIdle(idle) {
    root.classList.toggle("idle", idle);
    root.toggleAttribute("data-idle", idle);
  }

  /** Reveals the overlays and restarts the 3 s idle timer. */
  function wake() {
    setIdle(false);
    clearTimeout(idleTimer);
    idleTimer = setTimeout(() => {
      if (canIdle()) setIdle(true);
    }, IDLE_MS);
  }

  function setStatsPressed(open) {
    if (el.stats)
      el.stats.setAttribute("aria-pressed", open ? "true" : "false");
  }

  function toggleStats() {
    if (!view || !el.stats) return;
    // The panel switch announces its state through sk:stats-state, which keeps this
    // button current; read the DOM so the click always toggles the shared state.
    const open = el.stats.getAttribute("aria-pressed") !== "true";
    setStatsPressed(open);
    // Let the panel apply the same state immediately; SetStatsOpen persists it.
    root.dispatchEvent(new CustomEvent("sk:stats-open", {
      detail: { open },
      bubbles: true,
    }));
    void invokeDotNet("SetStatsOpen", open);
  }

  // ----- chat toggle -----
  // The chat pane is a separate island beside the player. It announces itself and its open
  // state with sk:chat; the button asks it to toggle with sk:chat-toggle, the same request
  // the C shortcut makes, so the pane stays the one owner of its state and persistence.

  function renderChat({ available, open }) {
    if (!el.chat) return;
    el.chat.hidden = !available;
    el.chat.setAttribute("aria-pressed", available && open ? "true" : "false");
  }

  function chatPaneInPage() {
    const pane = doc.querySelector("[data-sk-chat]");
    return { available: pane !== null, open: pane?.dataset.open === "true" };
  }

  async function invokeDotNet(identifier, ...args) {
    if (!dotNet?.invokeMethodAsync) return;
    try {
      await callDotNet(dotNet, identifier, ...args);
    } catch (error) {
      // A closed circuit cannot persist the preference; the player control still works.
      console.debug(`Stream Keepr: ${identifier} was not delivered.`, error);
    }
  }

  // ----- engine -----

  function teardownEngine() {
    clearTimeout(retryTimer);
    clearTimeout(spinnerTimer);
    leaveWaiting();
    retryTimer = 0;
    stats.detachEngine();
    hls?.destroy();
    hls = null;
    if (native || video.hasAttribute("src")) {
      video.removeAttribute("src");
      video.load?.();
    }
    native = false;
    // Tearing the engine down resets the element to paused without a pause event (via
    // hls.destroy or the load above), so redraw the controls from the reset element rather
    // than from the previous recording's playback.
    renderPlayState();
  }

  function resetUi() {
    hideOverlay();
    setSpinner(false);
    setBusy(true);
    closeSpeedMenu(false);
    dragging = false;
    el.seek.classList.remove("drag");
    lastKnownTime = 0;
    following = false;
    networkAttempts = 0;
    mediaAttempts = 0;
    hadPlaylist = false;
    networkUnhealthy = false;
    el.buffered.style.width = "0%";
  }

  function onHlsError(Hls, data) {
    // A playback stall is not a failure: spin only when nothing can play, and never overlay.
    if (data?.details === "bufferStalledError") {
      if (!hasPlayableBuffer()) setSpinner(true);
      return;
    }

    // A live playlist refresh failure is waiting, not failing: keep buffered playback going
    // and retry the manifest quietly every 3 s with no limit (contract §13).
    if (live && WAITING_DETAILS.has(data?.details)) {
      networkUnhealthy = true;
      renderChip();
      if (hadPlaylist) enterReconnecting();
      else enterWaiting();
      if (data.fatal) {
        clearTimeout(waitingTimer);
        waitingTimer = setTimeout(() => {
          if (hls && live) hls.loadSource(view.playlistUrl);
        }, WAITING_RETRY_MS);
      }
      return;
    }

    if (!data?.fatal) return;

    if (data.type === Hls.ErrorTypes.NETWORK_ERROR && networkAttempts < NETWORK_RETRY_MS.length) {
      const delay = NETWORK_RETRY_MS[networkAttempts++];
      setSpinner(true);
      clearTimeout(retryTimer);
      // startLoad() resumes loading once a playlist exists; a manifest that never loaded has
      // to be requested again.
      retryTimer = setTimeout(() => {
        if (!hls) return;
        if (hls.levels?.length) hls.startLoad();
        else hls.loadSource(view.playlistUrl);
      }, delay);
      return;
    }

    if (data.type === Hls.ErrorTypes.MEDIA_ERROR && mediaAttempts < MAX_MEDIA_RECOVERIES) {
      mediaAttempts++;
      if (mediaAttempts === MAX_MEDIA_RECOVERIES) hls?.swapAudioCodec();
      hls?.recoverMediaError();
      return;
    }

    showOverlay(FAILED_MESSAGE, true);
  }

  async function attach(source, token) {
    let Hls = null;
    if (hasMediaSource()) {
      hlsClass ??= loadHls();
      try {
        Hls = await hlsClass;
      } catch (error) {
        // A failed import (offline, blocked) is retryable: forget it so Retry imports again.
        hlsClass = null;
        if (token !== generation || disposed) return;
        console.warn("Stream Keepr: hls.js could not be loaded.", error);
        showOverlay(FAILED_MESSAGE, true);
        return;
      }
    }
    if (token !== generation || disposed) return;

    if (Hls?.isSupported?.()) {
      hls = new Hls({ ...HLS_CONFIG });
      stats.attachHls(hls, Hls);
      hls.on(Hls.Events.ERROR, (_event, data) => onHlsError(Hls, data));
      hls.on(Hls.Events.FRAG_LOADED, () => {
        networkAttempts = 0;
        mediaAttempts = 0;
        networkUnhealthy = false;
        leaveWaiting();
        renderChip();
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
          renderChip();
        } else if (live && !hadPlaylist) {
          // An empty playlist before the first segment is the first-load wait, not a failure.
          enterWaiting();
        }
        renderLive();
      });
      hls.attachMedia(video);
      hls.loadSource(source);
      return;
    }

    if (video.canPlayType?.(NATIVE_HLS)) {
      native = true;
      stats.setNative(true);
      video.setAttribute("src", source);
      return;
    }

    setBusy(false);
    showOverlay(UNSUPPORTED_MESSAGE, false);
  }

  async function start(position) {
    const token = ++generation;
    teardownEngine();
    resetUi();
    startAt = position;
    const at = typeof position === "number" ? position : 0;
    lastKnownTime = at;
    renderPosition(at);
    renderLive();
    spinnerTimer = setTimeout(() => setSpinner(true), SPINNER_DELAY_MS);
    await attach(view.playlistUrl, token);
  }

  // ----- speed menu -----

  function speedItems() {
    return [...el["speed-menu"].querySelectorAll("[data-rate]")];
  }

  function openSpeedMenu() {
    setIdle(false);
    el["speed-menu"].hidden = false;
    el.speed.setAttribute("aria-expanded", "true");
    const items = speedItems();
    (items.find((i) => i.getAttribute("aria-checked") === "true") ?? items[0])?.focus();
  }

  function closeSpeedMenu(returnFocus) {
    if (el["speed-menu"].hidden) return;
    el["speed-menu"].hidden = true;
    el.speed.setAttribute("aria-expanded", "false");
    if (returnFocus) el.speed.focus();
  }

  // ----- events -----

  on(video, "loadedmetadata", () => {
    if (startAt === LIVE_EDGE) {
      goLive();
    } else if (startAt != null && Number.isFinite(duration())) {
      // Resume lands at least a second before the end so playback has something to play.
      seekTo(Math.min(startAt, duration() - 1));
    }
    startAt = null;
    if (playWhenReady) {
      playWhenReady = false;
      void video.play()?.catch?.(() => {});
    }
    renderTicks();
    renderPosition();
    renderLive();
    dispatchPlayhead(true);
  });
  on(video, "durationchange", () => {
    // Native HLS has no LEVEL_LOADED: a finite duration is its ENDLIST.
    if (native && live && Number.isFinite(video.duration)) becameFinished();
    renderTicks();
    renderPosition();
    renderLive();
    dispatchPlayhead(true);
  });
  on(video, "timeupdate", () => {
    if (live && following && !video.paused) {
      const sync = liveSync();
      if (Number.isFinite(sync) && sync - video.currentTime > LIVE_SLACK_SEC) seekTo(sync);
    }
    if (!dragging) renderPosition();
    lastKnownTime = video.currentTime;
    renderBuffered();
    dispatchPlayhead();
  });
  on(video, "seeked", () => dispatchPlayhead(true));
  on(video, "ratechange", () => dispatchPlayhead(true));
  on(video, "progress", renderBuffered);
  on(video, "play", () => {
    renderPlayState();
    wake();
    progress.playing();
    dispatchPlayhead(true);
  });
  on(video, "pause", () => {
    dispatchPlayhead(true);
    renderPlayState();
    setIdle(false); // never idle while paused
    // A pause leaves the live edge; Jump to live or a seek to it follows again.
    if (live && following) {
      following = false;
      renderLive();
    }
    // A pause that ends playback is followed by "ended", which clears instead.
    if (!video.ended) progress.paused();
  });
  on(video, "ended", () => {
    renderPlayState();
    progress.ended();
    dispatchPlayhead(true);
  });
  on(window, "pagehide", () => progress.flush());
  on(document, "visibilitychange", () => {
    if (document.visibilityState === "hidden") progress.flush();
  });
  on(video, "volumechange", renderVolume);
  on(video, "ratechange", renderSpeed);
  on(video, "waiting", () => {
    // A seek or a gap can stop playback with media still buffered; only spin when it cannot
    // continue without data.
    if (!hasMetadata() || !hasPlayableBuffer()) setSpinner(true);
  });
  for (const ready of ["canplay", "playing", "seeked", "loadeddata"]) {
    on(video, ready, () => {
      clearTimeout(spinnerTimer);
      setSpinner(false);
      setBusy(false);
    });
  }
  on(video, "error", () => {
    stats.onNativeError(video.error);
    if (native) showOverlay(FAILED_MESSAGE, true);
  });

  function togglePlay() {
    if (!view) return;
    if (video.ended) {
      seekTo(0);
      progress.restarted();
    }
    if (video.paused || video.ended) void video.play()?.catch?.(() => {});
    else video.pause();
    renderPlayState();
  }

  // Mouse/pen clicks on the frame toggle playback; touch taps only reveal the
  // controls (contract §6). Controls have their own listeners, so they never
  // bubble into this handler.
  let lastPointerType = "mouse";
  on(video, "pointerdown", (event) => {
    lastPointerType = event.pointerType || "mouse";
  });
  on(video, "click", (event) => {
    const pointerType = event.pointerType || lastPointerType;
    if (pointerType === "touch") return;
    togglePlay();
  });

  on(el.play, "click", togglePlay);
  on(el.center, "click", () => {
    togglePlay();
    el.play.focus();
  });
  on(el.back, "click", () => seekBy(-SKIP_SECONDS));
  on(el.forward, "click", () => seekBy(SKIP_SECONDS));
  on(el.live, "click", () => goLive(true));
  on(el.mute, "click", toggleMute);
  on(el.theater, "click", toggleTheater);
  on(el.fullscreen, "click", () => void toggleFullscreen());
  on(el.pip, "click", () => void togglePip());
  on(doc, "fullscreenchange", renderFullscreen);
  on(doc, "webkitfullscreenchange", renderFullscreen);
  on(video, "enterpictureinpicture", renderPip);
  on(video, "leavepictureinpicture", renderPip);

  for (const type of ["pointerdown", "keydown", "focusin"]) on(root, type, wake);
  // The Statistics card moves when the overlays show or hide, so neither happens while the
  // pointer is on it: moving over it does not wake them, and they do not go idle meanwhile.
  // Otherwise the card would slide out from under the pointer and drop a sparkline's tooltip.
  const inStats = (node) => node instanceof Element && node.closest("[data-sk-stats]") !== null;
  on(root, "pointermove", (event) => {
    if (!inStats(event.target)) wake();
  });
  on(root, "pointerover", (event) => {
    pointerOnStats = inStats(event.target);
  });
  on(root, "pointerout", (event) => {
    if (!inStats(event.relatedTarget)) pointerOnStats = false;
  });

  // Global shortcuts while a recording is open; the decision lives in player-keys.js.
  on(doc, "keydown", (event) => {
    if (!view) return;
    if (event.target instanceof Element && event.target.closest("[data-sk-chat], [data-chat-prefs]")) return;
    const action = playerAction(event, doc);
    if (!action) return;
    event.preventDefault();
    runAction(action);
    wake();
  });

  function seekBy(seconds) {
    if (!hasMetadata()) return;
    userSeek(clamp(video.currentTime + seconds, 0, duration()));
  }

  function dispatchPlayhead(force = false) {
    if (!view) return;
    const now = performance.now();
    if (!force && now - lastPlayheadAt < 250) return;
    lastPlayheadAt = now;
    root.dispatchEvent(new CustomEvent("sk:playhead", {
      detail: {
        recordingId: view.recordingId,
        time: video.currentTime,
        duration: Number.isFinite(video.duration) ? video.duration : 0,
        paused: video.paused,
        rate: video.playbackRate,
        live,
      },
      bubbles: true,
    }));
  }

  function runAction(action) {
    switch (action) {
      case "toggle-play": togglePlay(); break;
      case "back-10": seekBy(-SKIP_SECONDS); break;
      case "forward-10": seekBy(SKIP_SECONDS); break;
      case "back-5": seekBy(-SEEK_STEP_SECONDS); break;
      case "forward-5": seekBy(SEEK_STEP_SECONDS); break;
      case "mute": toggleMute(); break;
      case "fullscreen": void toggleFullscreen(); break;
      case "theater": toggleTheater(); break;
      case "stats": toggleStats(); break;
    }
  }
  on(el.retry, "click", () => {
    if (!view) return;
    // Retry returns the viewer to where they were: the live edge only if they were following.
    void start(live && following ? LIVE_EDGE : lastKnownTime);
  });
  on(el.stats, "click", toggleStats);
  on(document, "sk:stats-state", (event) => {
    const next = event instanceof CustomEvent ? event.detail?.open : undefined;
    if (typeof next === "boolean") setStatsPressed(next);
  });
  on(el.chat, "click", () => doc.dispatchEvent(new CustomEvent("sk:chat-toggle")));
  on(doc, "sk:chat", (event) => {
    const detail = event instanceof CustomEvent ? event.detail : null;
    if (detail) renderChat({ available: detail.available === true, open: detail.open === true });
  });
  renderChat(chatPaneInPage());

  on(el.volume, "keydown", (event) => {
    const steps = { ArrowRight: 1, ArrowUp: 1, ArrowLeft: -1, ArrowDown: -1 };
    if (event.key in steps) setVolume(video.volume + steps[event.key] * VOLUME_STEP);
    else if (event.key === "Home") setVolume(0);
    else if (event.key === "End") setVolume(1);
    else return;
    event.preventDefault();
    event.stopPropagation();
  });
  on(el.volume, "pointerdown", (event) => {
    const rect = el.volume.getBoundingClientRect();
    if (rect.width > 0) setVolume((event.clientX - rect.left) / rect.width);
  });

  on(el.speed, "click", () => {
    if (el["speed-menu"].hidden) openSpeedMenu();
    else closeSpeedMenu(true);
  });
  on(el["speed-menu"], "click", (event) => {
    const item = event.target instanceof Element ? event.target.closest("[data-rate]") : null;
    if (!item) return;
    setRate(Number(item.dataset.rate));
    closeSpeedMenu(true);
  });
  on(el["speed-menu"], "keydown", (event) => {
    const items = speedItems();
    const index = items.indexOf(document.activeElement);
    if (event.key === "Escape" || event.key === "Tab") {
      if (event.key === "Escape") event.preventDefault();
      closeSpeedMenu(event.key === "Escape");
    } else if (event.key === "ArrowDown") {
      event.preventDefault();
      items[(index + 1) % items.length]?.focus();
    } else if (event.key === "ArrowUp") {
      event.preventDefault();
      items[(index - 1 + items.length) % items.length]?.focus();
    } else {
      return;
    }
    event.stopPropagation();
  });
  on(document, "pointerdown", (event) => {
    if (el["speed-menu"].hidden) return;
    if (event.target instanceof Node && (el["speed-menu"].contains(event.target) || el.speed.contains(event.target))) return;
    closeSpeedMenu(false);
  });

  function ratioAt(event) {
    const rect = el.seek.getBoundingClientRect();
    return rect.width > 0 ? clamp((event.clientX - rect.left) / rect.width, 0, 1) : 0;
  }

  function hoverAt(ratio) {
    const total = duration();
    if (!Number.isFinite(total)) return;
    const time = ratio * total;
    const label = chapterTitle(chapterAt(time));
    hoverTimeLabel.textContent = formatTimecode(time);
    hoverChapterLabel.textContent = label;
    hoverChapterLabel.hidden = !label;
    // The chapter title makes the tooltip wider than the timecode alone; keep it inside the
    // seek bar so a chapter at either end is not clipped by the player frame.
    const width = el.seek.getBoundingClientRect().width;
    // CSS also caps the tooltip at the seek width; the min keeps the math sane if it does not.
    const half = Math.min(el["hover-time"].offsetWidth, width) / 2;
    el["hover-time"].style.left = `${clamp(ratio * width, half, Math.max(half, width - half))}px`;
  }

  function preview(ratio) {
    const time = ratio * duration();
    el.played.style.width = percent(ratio);
    el.knob.style.left = percent(ratio);
    el.current.textContent = formatTimecode(time);
    renderChapter(time);
  }

  on(el.seek, "pointerdown", (event) => {
    if (!hasMetadata() || event.button > 0) return;
    dragging = true;
    el.seek.classList.add("drag");
    el.seek.setPointerCapture?.(event.pointerId);
    preview(ratioAt(event));
  });
  on(el.seek, "pointermove", (event) => {
    const ratio = ratioAt(event);
    hoverAt(ratio);
    if (dragging) preview(ratio);
  });
  const endDrag = (event, commit) => {
    if (!dragging) return;
    dragging = false;
    el.seek.classList.remove("drag");
    if (commit) userSeek(ratioAt(event) * duration());
    else renderPosition();
  };
  on(el.seek, "pointerup", (event) => endDrag(event, true));
  on(el.seek, "pointercancel", (event) => endDrag(event, false));

  on(el.seek, "keydown", (event) => {
    if (!hasMetadata()) return;
    const total = duration();
    if (event.key === "ArrowRight") userSeek(Math.min(video.currentTime + SEEK_STEP_SECONDS, total));
    else if (event.key === "ArrowLeft") userSeek(Math.max(video.currentTime - SEEK_STEP_SECONDS, 0));
    else if (event.key === "Home") userSeek(0);
    else if (event.key === "End") userSeek(total);
    else return;
    // The player's global shortcuts yield to the slider.
    event.preventDefault();
    event.stopPropagation();
  });

  // ----- public API -----

  return {
    async load(next) {
      if (disposed || !next) return;
      // Route change: the previous recording's position goes out before its engine is torn down.
      if (view && view.recordingId !== next.recordingId) progress.flush();
      view = next;
      // The player is reused across recordings, so its seek bar stays enabled until start()
      // resets it below. Naming the recording in this same task means a reader that sees the
      // new id also sees the reset (E2E waits on this; docs/testing-contract.md).
      root.dataset.skRecording = next.recordingId ?? "";
      live = isLiveState(next.state);
      progress.track({
        recordingId: next.recordingId,
        position: () => video.currentTime,
        duration,
        live: () => live,
        following: () => following,
      });
      stats.setView(next);
      stats.reset();
      setStatsPressed(Boolean(next.statsOpen));
      theater = Boolean(next.theater);
      theaterAvailable = next.theaterAvailable !== false;
      renderTheater();
      renderPip();
      renderFullscreen();
      applyPrefs();
      renderView();
      renderSpeed();
      renderVolume();
      // Open at the resume position when there is one; a live capture without one opens at
      // the live edge, a finished recording at the start. A library selection also starts
      // playing once, after loadedmetadata has applied that position.
      playWhenReady = next.autoplay === true;
      const resume = Number.isFinite(view.resumeSec) && view.resumeSec > 0 ? view.resumeSec : null;
      await start(resume ?? (live ? LIVE_EDGE : null));
    },

    update(next) {
      if (disposed || !next || !view || next.recordingId !== view.recordingId) return;
      // Same recording: refresh what it shows, never the source or the position.
      view = { ...next, resumeSec: view.resumeSec };
      theaterAvailable = next.theaterAvailable !== false;
      stats.setView(view);
      renderView();
      renderPosition();

      const nowLive = isLiveState(next.state);
      if (nowLive && !live) {
        // VOD→live: a finished session reopened. Reload the same playlist where the viewer
        // is, keeping play/pause; Jump to live is theirs to press.
        live = true;
        playWhenReady = !video.paused && !video.ended;
        void start(video.currentTime);
      } else if (!nowLive && live) {
        networkUnhealthy = false;
        if (waiting && !hadPlaylist) {
          // The capture finished without ever producing a segment.
          leaveWaiting();
          showOverlay(UNAVAILABLE_MESSAGE, true);
        } else {
          // A mid-stream reconnect is not a session that never produced a segment.
          leaveWaiting();
        }
        becameFinished();
      }
    },

    /** UiPreferences.Changed: the shell's theater state, from either control. */
    setTheater(open) {
      if (disposed) return;
      theater = Boolean(open);
      renderTheater();
    },

    /** Below Breakpoint.Md theater does not exist; the button and T are inert. */
    setTheaterAvailable(available) {
      theaterAvailable = Boolean(available);
    },

    seek(time) {
      if (disposed || !Number.isFinite(time)) return;
      if (!Number.isFinite(duration())) {
        // Metadata is not loaded yet; loadedmetadata seeks to the queued position.
        startAt = Math.max(0, time);
        return;
      }
      userSeek(time);
    },

    /**
     * A repeated library selection: ensure playback starts without reloading the source. An
     * ended recording replays from 0; otherwise it continues from the current position. A
     * rejected play leaves the paused UI in place.
     */
    play() {
      if (disposed || !view) return;
      if (video.ended) {
        seekTo(0);
        progress.restarted();
      }
      if (!hasMetadata()) {
        playWhenReady = true;
        return;
      }
      if (video.paused) void video.play()?.catch?.(() => {});
      renderPlayState();
    },

    dispose() {
      if (disposed) return;
      progress.flush();
      progress.dispose();
      clearTimeout(idleTimer);
      disposed = true;
      generation++;
      teardownEngine();
      stats.dispose();
      listeners.abort();
      view = null;
    },
    stats,
  };
}

// ----- Blazor entry points (one player per root) -----

const players = new WeakMap();

export async function init(root, self, view) {
  if (!root) return;
  players.get(root)?.dispose();
  unregisterStatsSource(root);
  const player = createPlayer(root, { dotNet: self });
  players.set(root, player);
  registerStatsSource(root, player.stats);
  await player.load(view);
}

export async function load(root, view) {
  await players.get(root)?.load(view);
}

export function update(root, view) {
  players.get(root)?.update(view);
}

export function setTheater(root, open) {
  players.get(root)?.setTheater(open);
}

export function setTheaterAvailable(root, available) {
  players.get(root)?.setTheaterAvailable(available);
}

export function seek(root, seconds) {
  players.get(root)?.seek(seconds);
}

export function play(root) {
  players.get(root)?.play();
}

export function dispose(root) {
  unregisterStatsSource(root);
  players.get(root)?.dispose();
  players.delete(root);
}
