// Recording player chrome and Blazor host (player contract §§2–5, 13). VideoPlayer.razor renders
// the skeleton once; this module owns every control, all dynamic player DOM, preferences
// persistence, .NET callbacks, and sk:* events. Playback, hls.js/native lifecycle, retries,
// live-edge following, and buffering policy live in /js/player-engine.js.

import { callDotNet, circuitIsUp } from "/js/circuit.js";
import {
  createStatsProbe,
  registerStatsSource,
  unregisterStatsSource,
} from "/js/stats.js";
import {
  createPlayerEngine,
  defaultLoadHls,
  HLS_CONFIG,
} from "/js/player-engine.js";
import { createWatchSession, openPlan } from "/js/watch-session.js";
import { readPlayerPrefs, writePlayerPrefs } from "/js/player-prefs.js";
import { createEndCard, END_CARD_HOOKS } from "/js/end-card.js";
import { playerAction } from "/js/player-keys.js";
import { formatTimecode } from "/js/timecode.js";
import { createIcon, setIcon } from "/js/island-icons.js";
import { register } from "/js/islands.js";
import { isLiveState } from "/js/recording-state.js";
import { createMediaSession } from "/js/media-session.js";
import { EMPTY_TIMELINE, formatMediaGapTooltip } from "/js/recording-timeline.js";
import { resolveWatchData } from "/js/watch-data.js";
import {
  adjacentMediaGapTime,
  findSeekCutNear,
  formatSeekGapsDescription,
  mergeSeekCuts,
} from "/js/seek-gaps.js";

const SKIP_SECONDS = 10;
const SEEK_STEP_SECONDS = 5;
const VOLUME_STEP = 0.05;
const IDLE_MS = 3000;
// Autoplay waits for the viewer once there has been no input for this long (#490).
export const AUTOPLAY_INPUT_LIMIT_MS = 4 * 60 * 60 * 1000;
// What counts as doing something else: an open dialog or menu, and typing in the library search.
const ELSEWHERE = "dialog[open], [role='dialog'], [role='menu']:not([hidden]), [data-search-input]:focus";
const LIBRARY_OPEN = '[data-drawer="expanded"], [data-drawer-modal-open]';
let seekGapsIdCounter = 0;

const WAITING_MESSAGES = {
  "first-segment": "Waiting for the first segment…",
  reconnecting: "Reconnecting…",
};

const ERROR_MESSAGES = {
  unsupported: "This browser can't play HLS video. Try a current version of Chrome, Edge, Firefox, or Safari.",
  failed: "The video could not be played.",
  unavailable: "This recording is unavailable.",
};

// The player's own status chip: StatusChip's words, hooks and icons (Primitives/StatusChip.razor)
// drawn without MudBlazor, because the island owns this DOM. REC is the one filled chip.
const CHIPS = {
  recording: { status: "rec", text: "Rec" },
  reconnecting: { status: "reconnecting", text: "Reconnecting", icon: ["sync", "Sync"] },
  partial: { status: "partial", text: "Partial", icon: ["warning", "Warning"] },
};

function buildChip(doc, { status, text, icon }) {
  const chip = doc.createElement("span");
  chip.className = "sk-player-chip";
  chip.dataset.status = status;
  if (icon) {
    chip.dataset.statusIcon = icon[0];
    chip.append(createIcon(doc, icon[1]));
  } else {
    chip.classList.add("rec");
    const dot = doc.createElement("span");
    dot.className = "dot";
    dot.dataset.statusDot = "";
    dot.setAttribute("aria-hidden", "true");
    chip.append(dot);
  }
  chip.append(text);
  return chip;
}

/** The hooks VideoPlayer.razor must render (VideoPlayerTests checks the markup). */
export const HOOKS = [
  "video", "title", "streamer", "chapter", "chapter-title", "chip", "center", "spinner", "overlay", "overlay-message",
  "retry", "seek", "buffered", "played", "ticks", "knob", "hover-time", "play", "back",
  "forward", "mute", "volume", "volume-level", "current", "duration", "speed", "speed-menu",
  "stats", "chat", "edge", "live", "waiting", "pip", "audio-only", "theater", "fullscreen",
  "add-chapter", "chapter-popover", "chapter-popover-time", "chapter-popover-input",
  "chapter-popover-error", "chapter-popover-cancel", "chapter-popover-save",
  "autoplay", ...END_CARD_HOOKS,
];

// Re-exported for the player's own callers and tests.
export { defaultLoadHls, formatTimecode, HLS_CONFIG };

// A handover that had to load the page (the circuit was down): the note tells the next page's
// player how it was opened. This tab only, and read once.
const HANDOVER_KEY = "sk-handover";

function leaveHandover(note) {
  try {
    sessionStorage.setItem(HANDOVER_KEY, JSON.stringify(note));
  } catch (error) {
    console.debug("Stream Keepr: the handover could not be kept across the page load.", error);
  }
}

function takeHandover() {
  try {
    const note = JSON.parse(sessionStorage.getItem(HANDOVER_KEY));
    sessionStorage.removeItem(HANDOVER_KEY);
    return typeof note?.recordingId === "string" ? note : null;
  } catch (error) {
    console.debug("Stream Keepr: no usable handover from the previous page.", error);
    return null;
  }
}

const clamp = (value, min, max) => Math.min(Math.max(value, min), max);
const percent = (ratio) => `${Math.round(clamp(ratio, 0, 1) * 100000) / 1000}%`;
const number = (value) => String(Math.round(value * 1000) / 1000);

export function createPlayer(
  root,
  {
    loadHls = defaultLoadHls,
    createEngine = createPlayerEngine,
    dotNet = null,
    fetch: customFetch,
    storage,
    // The recording timeline's store. Without one, the page's; a custom fetch or refresh
    // interval without one gets a store of its own, so a test never shares the page's.
    watchData,
    timelineRefreshMs,
    mediaSession: osSession = globalThis.navigator?.mediaSession,
    MediaMetadata = globalThis.MediaMetadata,
    circuitUp = circuitIsUp,
  } = {},
) {
  // Progress saves use the page's fetch unless one is given; the timeline goes through the store.
  const fetch = customFetch ?? globalThis.fetch;
  const { store: timelineStore, owned: ownWatchData } = resolveWatchData({
    watchData,
    fetch: customFetch,
    refreshMs: timelineRefreshMs,
  });
  const doc = root.ownerDocument;
  const el = Object.fromEntries(HOOKS.map((name) => [name, root.querySelector(`[data-sk="${name}"]`)]));
  const video = el.video;
  // Built once: the seek tooltip changes text and visibility on every pointer move, never its
  // children, so a scrub does not allocate DOM.
  const hoverTimeLabel = doc.createElement("span");
  hoverTimeLabel.className = "time";
  const hoverChapterLabel = doc.createElement("span");
  hoverChapterLabel.className = "chapter";
  hoverChapterLabel.hidden = true;
  const hoverGapLabel = doc.createElement("span");
  hoverGapLabel.className = "media-gap";
  hoverGapLabel.hidden = true;
  el["hover-time"].replaceChildren(hoverTimeLabel, hoverChapterLabel, hoverGapLabel);

  const cutsEl = doc.createElement("div");
  cutsEl.className = "cuts";
  cutsEl.setAttribute("data-sk-cuts", "");
  cutsEl.setAttribute("aria-hidden", "true");
  const trackEl = el.seek.querySelector(".track");
  if (trackEl) trackEl.after(cutsEl);
  else el.seek.append(cutsEl);

  const gapsDescEl = doc.createElement("span");
  gapsDescEl.className = "sk-visually-hidden";
  gapsDescEl.setAttribute("data-sk-gaps-desc", "");
  gapsDescEl.id = `sk-seek-gaps-${++seekGapsIdCounter}`;
  (el.seek.parentElement ?? root).append(gapsDescEl);

  const listeners = new AbortController();
  const on = (target, type, handler) =>
    target?.addEventListener(type, handler, { signal: listeners.signal });

  let view = null;
  let disposed = false;
  let dragging = false;
  let chapters = [];
  let timeline = EMPTY_TIMELINE;
  let seekCuts = [];
  let timelineSubscription = null;
  let lastHoverRatio = null;
  let chipState = null; // the state currently drawn in the chip
  let chapterShown = null; // the chapter title currently drawn in the title strip
  let prefs = readPlayerPrefs(storage); // read once; applied on every load
  let theater = false;
  let theaterAvailable = true;
  let audioOnly = false; // audio-only mode (ADR-0023): kept only through a handover
  let handoverTo = null; // the recording the end card is opening, until it loads
  let lastInput = Date.now(); // opening the page was the viewer's doing; kept across recordings
  let libraryWasOpen = false;
  let idleTimer = 0;
  let pointerOnStats = false;
  let wasFullscreen = false;
  let lastPlayheadAt = 0;

  const stats = createStatsProbe({ video });
  const session = createWatchSession({
    // Not invokeDotNet: the session has to know when a position did not reach the server.
    save: (recordingId, seconds) => report("SaveProgress", recordingId, seconds),
    clear: (recordingId) => report("ClearProgress", recordingId),
    reachedEnd: (recordingId, seconds) => report("ReachedEnd", recordingId, seconds),
    fetch,
  });

  const engine = createEngine(video, {
    loadHls,
    onState: applyEngineState,
    onTime: applyEngineTime,
    // An explicit map, so the session's own verbs (flush, dispose, track) are not reachable by an
    // engine event name, and a name the engine spells differently is a visible mistake.
    onProgress: (event) => sessionEvents[event]?.(),
    onHlsAttach: (hls, Hls) => stats.attachHls(hls, Hls),
    onNative: () => stats.setNative(true),
    onDetach: () => stats.detachEngine(),
    onNativeError: (err) => stats.onNativeError(err),
  });

  let state = engine.getState();

  /** Player events the watch session reacts to, by the name the engine reports them under. */
  const sessionEvents = {
    playing: () => {
      endCard.close();
      session.playing();
    },
    paused: () => session.paused(),
    ended: () => {
      session.ended();
      showEndCard();
    },
    rejoinedLive: () => session.rejoinedLive(),
    restarted: () => session.restarted(),
  };

  // Lock-screen and notification controls (#440). Seeks take the viewer's own engine path so
  // the playhead, progress and chat follow exactly as for an in-player seek.
  const mediaSession = createMediaSession(osSession, {
    Metadata: MediaMetadata,
    skipSeconds: SKIP_SECONDS,
    actions: {
      play: () => lockScreen(() => engine.play()),
      pause: () => lockScreen(() => engine.pause()),
      seekTo: (time, fast) => lockScreen(() => engine.seek(time, { fast })),
      seekBy: (seconds) => lockScreen(() => engine.seekBy(seconds)),
    },
  });

  function lockScreen(action) {
    if (!view) return;
    noteInput();
    action();
  }

  // ----- end card and autoplay (#490) -----

  const endCard = createEndCard(el, {
    connected: circuitUp,
    interrupted: () => {
      // The library may have been open all along; only opening it is doing something else.
      const libraryOpen = doc.querySelector(LIBRARY_OPEN) !== null;
      const opened = libraryOpen && !libraryWasOpen;
      libraryWasOpen = libraryOpen;
      return opened || doc.querySelector(ELSEWHERE) !== null;
    },
    onHandover: (recordingId, { pageLoad }) => {
      if (pageLoad) leaveHandover({ recordingId, audioOnly });
      else handoverTo = recordingId;
    },
    onReplay: () => {
      engine.play();
      el.play.focus();
    },
    onToggle: () => renderPlayState(),
  });

  function noteInput() {
    lastInput = Date.now();
  }

  const recentInput = () => Date.now() - lastInput < AUTOPLAY_INPUT_LIMIT_MS;

  function showEndCard() {
    // iPhone plays fullscreen in its own player, which would hide the card and its Cancel.
    if (video.webkitDisplayingFullscreen) video.webkitExitFullscreen?.();
    libraryWasOpen = doc.querySelector(LIBRARY_OPEN) !== null;
    endCard.show({ countdown: prefs.autoplay && recentInput() });
  }

  function renderAutoplay() {
    el.autoplay.setAttribute("aria-checked", prefs.autoplay ? "true" : "false");
  }

  function toggleAutoplay() {
    prefs = { ...prefs, autoplay: !prefs.autoplay };
    writePlayerPrefs(prefs, storage);
    renderAutoplay();
    if (!prefs.autoplay) endCard.stop();
  }

  function syncMediaSession() {
    mediaSession.setRecording(
      {
        id: view.recordingId,
        title: view.title,
        // VideoPlayer.razor already falls back to the login; this covers payloads without the field.
        streamerName: view.streamerName || view.streamerLogin,
        category: view.category,
        thumbnailUrl: view.thumbnailUrl,
      },
      { live: isLiveState(view.state) },
    );
  }

  // ----- chrome rendering -----

  function setSpinner(visible) {
    if (el.spinner) el.spinner.hidden = !visible;
  }

  function setBusy(busy) {
    if (busy) root.setAttribute("aria-busy", "true");
    else root.removeAttribute("aria-busy");
  }

  function renderOverlay() {
    if (!state.error) {
      el.overlay.hidden = true;
      return;
    }
    const { kind, canRetry } = state.error;
    el["overlay-message"].textContent = ERROR_MESSAGES[kind] ?? ERROR_MESSAGES.failed;
    el.retry.hidden = !canRetry;
    const wasHidden = el.overlay.hidden;
    el.overlay.hidden = false;
    if (wasHidden) (canRetry ? el.retry : el.overlay.querySelector("a"))?.focus();
  }

  function renderWaiting() {
    if (!state.waiting) {
      el.waiting.hidden = true;
      return;
    }
    el.waiting.textContent = WAITING_MESSAGES[state.waiting] ?? "";
    el.waiting.hidden = false;
  }

  function validChapters(list, total) {
    if (!Array.isArray(list)) return [];
    return list
      .filter((c) => c && Number.isFinite(c.startSeconds) && c.startSeconds >= 0)
      .filter((c) => !Number.isFinite(total) || c.startSeconds < total)
      .sort((a, b) => chapterSecond(a) - chapterSecond(b));
  }

  // The server orders chapters by whole second, automatic before custom within one second
  // (#461); the stable sort keeps that order, and lookups use the same whole seconds.
  function chapterSecond(chapter) {
    return Math.floor(chapter.startSeconds);
  }

  function chapterAt(time) {
    let found = null;
    for (const chapter of chapters) {
      if (chapterSecond(chapter) <= time) found = chapter;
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
  function renderChapter(time = state.time) {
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
    const total = state.duration;
    chapters = validChapters(view?.chapters, total);
    el.ticks.replaceChildren();
    if (!Number.isFinite(total)) return;
    for (const chapter of chapters) {
      // Whole seconds, like every other chapter lookup: a chapter inside 0:00 gets no tick.
      if (chapterSecond(chapter) <= 0) continue;
      const tick = doc.createElement("span");
      // Custom chapters (#462) draw in the accent colour; the title strip and tooltip stay plain.
      tick.className = chapter.custom === true ? "tick custom" : "tick";
      if (chapter.custom === true) tick.dataset.chapterCustom = "";
      tick.style.left = percent(chapter.startSeconds / total);
      el.ticks.append(tick);
    }
  }

  function renderCuts() {
    const total = state.duration;
    const width = el.seek.getBoundingClientRect().width;
    seekCuts = mergeSeekCuts(timeline.mediaGaps, total, width);
    cutsEl.replaceChildren();
    for (const cut of seekCuts) {
      const node = doc.createElement("span");
      node.className = "cut";
      node.dataset.gapKind = cut.kind;
      node.dataset.gapCount = String(cut.gaps.length);
      node.dataset.mediaAt = number(cut.mediaAt);
      node.style.left = percent(cut.ratio);
      cutsEl.append(node);
    }

    const description = formatSeekGapsDescription(timeline.mediaGaps, total);
    gapsDescEl.textContent = description;
    if (description) el.seek.setAttribute("aria-describedby", gapsDescEl.id);
    else el.seek.removeAttribute("aria-describedby");

    if (lastHoverRatio !== null) hoverAt(lastHoverRatio);
  }

  function stopTimeline() {
    timelineSubscription?.dispose();
    timelineSubscription = null;
  }

  /** Holds the timeline for the current recording: loaded now, refreshed while live. */
  function startTimeline(live) {
    stopTimeline();
    const recordingId = view?.recordingId;
    if (disposed || !recordingId) return;
    timelineSubscription = timelineStore.acquire(recordingId, {
      resources: ["timeline"],
      live,
      onTimeline: (data) => {
        if (disposed || data.recordingId !== view?.recordingId) return;
        timeline = data;
        renderCuts();
      },
    });
  }

  function renderPosition(time = state.time) {
    const total = state.duration;
    const ready = state.hasMetadata;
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

  function renderBuffered(end = state.bufferedEnd, total = state.duration) {
    el.buffered.style.width = Number.isFinite(total) ? percent(end / total) : "0%";
  }

  function renderLive() {
    if (el.live) {
      el.live.hidden = !state.live;
      el.live.classList.toggle("at-edge", state.live && state.following);
      el.live.toggleAttribute("data-at-edge", state.live && state.following);
      el.live.setAttribute(
        "aria-label",
        state.live && state.following ? "Jump to live edge (at the live edge)" : "Jump to live edge",
      );
    }
    if (el.edge) {
      const end = state.seekableEnd;
      const total = state.duration;
      el.edge.hidden = !state.live || !Number.isFinite(end) || !Number.isFinite(total);
      if (!el.edge.hidden) el.edge.style.left = percent(end / total);
    }
  }

  /** The state chip, showing the viewer's reconnect status while a live playlist is unhealthy. */
  function renderChip() {
    if (!view) return;
    const nextChip = state.reconnecting ? "reconnecting" : view.state;
    // Reconnection is cleared on every fragment and playlist load; only redraw real changes so
    // the capture chip's pulse is not restarted every few seconds.
    if (nextChip === chipState) return;
    chipState = nextChip;
    el.chip.replaceChildren(...(CHIPS[nextChip] ? [buildChip(doc, CHIPS[nextChip])] : []));
  }

  function renderPlayState() {
    const playing = !state.paused && !state.ended;
    el.play.setAttribute("aria-label", playing ? "Pause" : "Play");
    setIcon(el.play, playing ? "Pause" : "PlayArrow");
    // The card has its own Replay.
    el.center.hidden = playing || endCard.isOpen();
    el.center.setAttribute("aria-label", state.ended ? "Replay" : "Play");
    setIcon(el.center, state.ended ? "Replay" : "PlayArrow");
  }

  function renderVolume() {
    const level = state.muted ? 0 : state.volume;
    const value = Math.round(state.volume * 100);
    el["volume-level"].style.width = percent(level);
    el.volume.setAttribute("aria-valuenow", String(value));
    el.volume.setAttribute("aria-valuetext", state.muted ? `${value}%, muted` : `${value}%`);
    const silent = state.muted || state.volume === 0;
    el.mute.setAttribute("aria-label", state.muted ? "Unmute" : "Mute");
    setIcon(el.mute, silent ? "VolumeOff" : "VolumeUp");
  }

  function renderSpeed() {
    const rate = state.rate || 1;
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
    // A paused playhead gets no timeupdate, so a renamed or new chapter shows here at once.
    renderChapter();
    syncMediaSession();
  }

  function applyEngineState(next) {
    const wasPaused = state.paused;
    const wasLive = state.live;
    state = next;
    setBusy(state.busy);
    setSpinner(state.spinning);
    renderWaiting();
    renderOverlay();
    renderChip();
    renderLive();
    renderPlayState();
    renderVolume();
    renderSpeed();
    mediaSession.setPlayback(state);
    // The engine sees a finish (ENDLIST) even while the circuit is down: fetch the final timeline.
    if (wasLive && !state.live && isLiveState(view?.state)) timelineSubscription?.finish();
    if (wasPaused && !state.paused && !state.ended) wake();
    else if (state.paused) setIdle(false); // never idle while paused
  }

  function applyEngineTime(metrics) {
    state = {
      ...state,
      time: metrics.time,
      duration: metrics.duration,
      rawDuration: metrics.rawDuration,
      bufferedEnd: metrics.bufferedEnd,
      seekableEnd: metrics.seekableEnd,
      hasMetadata: metrics.hasMetadata,
    };
    if (metrics.metadataChanged) {
      renderTicks();
      renderCuts();
    }
    if (!dragging) renderPosition(metrics.time);
    renderBuffered(metrics.bufferedEnd, metrics.duration);
    renderLive();
    if (metrics.dispatchPlayhead) dispatchPlayhead(Boolean(metrics.forcePlayhead));
    // Forced on seek, rate, duration, play, pause and end; between those the OS extrapolates.
    if (metrics.forcePlayhead) mediaSession.setPosition(state);
  }

  function resetChromeForStart() {
    closeSpeedMenu(false);
    dragging = false;
    el.seek.classList.remove("drag");
  }

  // ----- preferences, theater, fullscreen, picture-in-picture -----

  function setVolume(value) {
    prefs = { ...prefs, ...engine.setVolume(value) };
    writePlayerPrefs(prefs, storage);
  }

  function toggleMute() {
    prefs = { ...prefs, ...engine.toggleMute() };
    writePlayerPrefs(prefs, storage);
  }

  function setRate(rate) {
    prefs = { ...prefs, ...engine.setRate(rate) };
    writePlayerPrefs(prefs, storage);
  }

  function renderAudioOnly() {
    if (el["audio-only"]) {
      el["audio-only"].hidden = !view?.audioOnlyUrl;
      el["audio-only"].setAttribute("aria-pressed", audioOnly ? "true" : "false");
    }
    root.toggleAttribute("data-sk-audio-only", audioOnly);
  }

  /** Plays the open recording's sound alone, or its media again, from where the viewer is. */
  function setAudioOnly(next) {
    const target = next ? view?.audioOnlyUrl : view?.playlistUrl;
    if (!target || next === audioOnly) return;
    audioOnly = next;
    renderAudioOnly();
    void engine.switchSource(target);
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
  const DESKTOP_MIN_WIDTH = 960;

  function fullscreenAtDesktopWidth() {
    const win = doc.defaultView ?? window;
    return Math.max(win.innerWidth ?? 0, win.screen?.width ?? 0) >= DESKTOP_MIN_WIDTH;
  }

  /**
   * What container fullscreen covers (ADR-0020): at Md and up, the watch row when the recording
   * has chat, so an open chat stays beside the video even if fullscreen started from a narrower
   * desktop window; otherwise the player. Phones and recordings without chat keep the player
   * alone, including before MudBreakpointProvider removes the desktop chat slot.
   */
  function fullscreenRoot() {
    const row = root.closest("[data-watch-top]");
    const hasChat = Boolean(
      row?.hasAttribute("data-watch-has-chat") || row?.querySelector("[data-watch-chat] [data-sk-chat]"),
    );
    return row && hasChat && fullscreenAtDesktopWidth() ? row : root;
  }

  /** Whether one of the player's containers (the player or its watch row) is fullscreen. */
  function containerFullscreen() {
    const current = fullscreenElement();
    return current !== null && (current === root || current.contains(root));
  }

  async function toggleFullscreen() {
    try {
      const target = fullscreenRoot();
      // Rendered once our own toggle settles, not only on fullscreenchange: Chrome can deliver a
      // quick exit's event after the re-enter, so the event alone would show no change. Whichever
      // comes first moves focus; the other sees no change and leaves it where the viewer put it.
      if (fullscreenElement()) {
        await (doc.exitFullscreen?.() ?? doc.webkitExitFullscreen?.());
        if (!disposed) renderFullscreen();
      } else if (typeof target.requestFullscreen === "function") {
        // A container keeps the custom controls.
        await target.requestFullscreen();
        if (!disposed) renderFullscreen();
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
    const ours = containerFullscreen();
    if (el.fullscreen) {
      el.fullscreen.setAttribute("aria-label", ours ? "Exit full screen" : "Full screen");
      setIcon(el.fullscreen, ours ? "FullscreenExit" : "Fullscreen");
    }
    if (el.pip) el.pip.disabled = active;
    if (ours && !wasFullscreen) root.focus();
    else if (!ours && wasFullscreen) el.fullscreen?.focus();
    wasFullscreen = ours;
    // The native video fallback cannot show the chat pane, so its button hides meanwhile.
    renderChat(chatState);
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

  /**
   * True when a control inside the player has keyboard focus. The container itself does not
   * count: F focuses it on entering fullscreen, where focus cannot leave it (contract §6).
   */
  function keyboardFocusOnControl() {
    const active = doc.activeElement;
    if (!active || active === root || !root.contains(active)) return false;
    try {
      return active.matches(":focus-visible");
    } catch {
      return true; // no :focus-visible support: treat any focus as keyboard focus
    }
  }

  function canIdle() {
    return Boolean(view) && !state.paused && !state.ended && el["speed-menu"].hidden
      && !keyboardFocusOnControl() && !pointerOnStats;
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

  let chatState = { available: false, open: false };

  function renderChat({ available, open }) {
    chatState = { available, open };
    if (!el.chat) return;
    const current = fullscreenElement();
    const hiddenByFullscreen = current !== null && !current.querySelector("[data-watch-chat] [data-sk-chat]");
    el.chat.hidden = !available || hiddenByFullscreen;
    el.chat.setAttribute("aria-pressed", available && open ? "true" : "false");
  }

  function chatPaneInPage() {
    const pane = doc.querySelector("[data-sk-chat]");
    return { available: pane !== null, open: pane?.dataset.open === "true" };
  }

  /** A call whose failure the caller handles; without a circuit it was not delivered. */
  function report(identifier, ...args) {
    if (!dotNet?.invokeMethodAsync) return Promise.reject(new Error(`${identifier}: no circuit reference.`));
    return callDotNet(dotNet, identifier, ...args);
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

  // Hiding or unloading the page is a session concern, so watch-session.js owns that wiring.

  function togglePlay() {
    if (!view) return;
    engine.togglePlay();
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
  on(el.back, "click", () => engine.seekBy(-SKIP_SECONDS));
  on(el.forward, "click", () => engine.seekBy(SKIP_SECONDS));
  on(el.live, "click", () => engine.goLive(true));
  on(el.mute, "click", toggleMute);
  on(el.theater, "click", toggleTheater);
  on(el["audio-only"], "click", () => setAudioOnly(!audioOnly));
  on(el.fullscreen, "click", () => void toggleFullscreen());
  on(el.autoplay, "click", toggleAutoplay);
  on(video, "seeking", () => endCard.stop());
  for (const type of ["pointerdown", "touchstart", "keydown"])
    doc.addEventListener(type, noteInput, { signal: listeners.signal, capture: true, passive: true });
  renderAutoplay();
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
    // B belongs to signed-in admins only; for anyone else it is not a player key at all.
    if (!action || (action === "add-chapter" && !canAddChapter)) return;
    event.preventDefault();
    runAction(action);
    wake();
  });

  // A playhead listener that starts late (the chat pane remounting while paused) asks for the
  // current position instead of waiting for the next play, seek or tick.
  on(doc, "sk:playhead-request", () => dispatchPlayhead(true));

  function dispatchPlayhead(force = false) {
    if (!view) return;
    const now = performance.now();
    if (!force && now - lastPlayheadAt < 250) return;
    lastPlayheadAt = now;
    root.dispatchEvent(new CustomEvent("sk:playhead", {
      detail: {
        recordingId: view.recordingId,
        time: state.time,
        duration: state.rawDuration,
        paused: state.paused,
        rate: state.rate,
        live: state.live,
      },
      bubbles: true,
    }));
  }

  function runAction(action) {
    switch (action) {
      case "toggle-play": togglePlay(); break;
      case "back-10": engine.seekBy(-SKIP_SECONDS); break;
      case "forward-10": engine.seekBy(SKIP_SECONDS); break;
      case "back-5": engine.seekBy(-SEEK_STEP_SECONDS); break;
      case "forward-5": engine.seekBy(SEEK_STEP_SECONDS); break;
      case "mute": toggleMute(); break;
      case "fullscreen": void toggleFullscreen(); break;
      case "theater": toggleTheater(); break;
      case "stats": toggleStats(); break;
      case "add-chapter": openChapterPopover(); break;
    }
  }

  // ----- add chapter (#462) -----
  // Signed-in admins open a popover inside the player at the floored playhead. Opening pauses
  // a playing video; saving or cancelling resumes it. The server answers AddChapter with null
  // or the inline error, and the saved chapter returns through update() like any library change.

  let canAddChapter = false;
  let chapterDraft = null; // { recordingId, second, resume, returnFocus } while open
  let chapterSaving = false;

  function renderAddChapter() {
    if (el["add-chapter"]) el["add-chapter"].hidden = !canAddChapter;
    // Losing the right to add (sign-out) is not the viewer cancelling: playback stays paused.
    if (!canAddChapter) closeChapterPopover({ resume: false });
  }

  function setCanAddChapter(allowed) {
    canAddChapter = allowed === true;
    renderAddChapter();
  }

  function renderChapterError(message) {
    const error = el["chapter-popover-error"];
    const input = el["chapter-popover-input"];
    if (!error || !input) return;
    error.textContent = message ?? "";
    error.hidden = !message;
    input.setAttribute("aria-invalid", message ? "true" : "false");
  }

  function setChapterSaving(saving) {
    chapterSaving = saving;
    for (const name of ["chapter-popover-input", "chapter-popover-cancel", "chapter-popover-save"])
      if (el[name]) el[name].disabled = saving;
  }

  function openChapterPopover() {
    const popover = el["chapter-popover"];
    const input = el["chapter-popover-input"];
    const timeLabel = el["chapter-popover-time"];
    if (!view || !canAddChapter || chapterDraft || !popover || !input || !timeLabel) return;
    const time = engine.getState().time;
    if (!Number.isFinite(time) || time < 0) return;

    const second = Math.floor(time);
    const resume = !engine.getState().paused;
    if (resume) engine.pause();
    chapterDraft = { recordingId: view.recordingId, second, resume, returnFocus: doc.activeElement };
    const timecode = formatTimecode(second);
    timeLabel.textContent = timecode;
    input.value = `Chapter at ${timecode}`;
    renderChapterError(null);
    setChapterSaving(false);
    // role=dialog only while open: player-keys treats any dialog in the page as an open overlay.
    popover.setAttribute("role", "dialog");
    popover.hidden = false;
    input.focus();
    input.select();
  }

  /** Closes the popover; a cancel or save resumes playback, a recording change does not. */
  function closeChapterPopover({ resume = true } = {}) {
    const draft = chapterDraft;
    if (!draft) return;
    chapterDraft = null;
    setChapterSaving(false);
    const popover = el["chapter-popover"];
    const hadFocus = popover.contains(doc.activeElement);
    popover.hidden = true;
    popover.removeAttribute("role");
    renderChapterError(null);
    if (hadFocus) {
      const back = draft.returnFocus;
      const target = back instanceof HTMLElement && back.isConnected && !back.hidden && root.contains(back) ? back : root;
      target.focus({ preventScroll: true });
    }
    if (resume && draft.resume && view) engine.play();
  }

  async function saveChapter() {
    const draft = chapterDraft;
    if (!draft || chapterSaving) return;
    const failed = el["chapter-popover-error"]?.dataset.failedMessage ?? "";
    setChapterSaving(true);
    let error;
    try {
      error = dotNet?.invokeMethodAsync
        ? await callDotNet(dotNet, "AddChapter", draft.recordingId, draft.second, el["chapter-popover-input"].value)
        : failed;
    } catch (failure) {
      console.debug("Stream Keepr: AddChapter was not delivered.", failure);
      error = failed;
    }
    // Closed or replaced while the save was in flight: nothing left to update.
    if (chapterDraft !== draft) return;
    setChapterSaving(false);
    if (error) {
      renderChapterError(error);
      el["chapter-popover-input"].focus();
      return;
    }
    closeChapterPopover();
  }

  on(el["add-chapter"], "click", openChapterPopover);
  on(el["chapter-popover"], "submit", (event) => {
    event.preventDefault();
    void saveChapter();
  });
  on(el["chapter-popover-cancel"], "click", () => closeChapterPopover());
  on(el["chapter-popover"], "keydown", (event) => {
    if (event.key !== "Escape") return;
    // Esc belongs to the popover here, not to the page's Esc handling.
    event.preventDefault();
    event.stopPropagation();
    if (!chapterSaving) closeChapterPopover();
  });

  on(el.retry, "click", () => {
    if (!view) return;
    resetChromeForStart();
    engine.retry();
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
    if (event.key in steps) setVolume(state.volume + steps[event.key] * VOLUME_STEP);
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
    lastHoverRatio = ratio;
    const total = state.duration;
    if (!Number.isFinite(total)) return;
    const time = ratio * total;
    const label = chapterTitle(chapterAt(time));
    // The chapter title or media-gap line makes the tooltip wider than the timecode alone; keep it
    // inside the seek bar so tooltips at either end are not clipped by the player frame.
    const width = el.seek.getBoundingClientRect().width;
    const cut = findSeekCutNear(seekCuts, ratio, width);
    const gapLabel = cut ? formatMediaGapTooltip(cut.gaps) : "";
    hoverTimeLabel.textContent = formatTimecode(time);
    hoverChapterLabel.textContent = label;
    hoverChapterLabel.hidden = !label;
    hoverGapLabel.textContent = gapLabel;
    hoverGapLabel.hidden = !gapLabel;
    // CSS also caps the tooltip at the seek width; the min keeps the math sane if it does not.
    const half = Math.min(el["hover-time"].offsetWidth, width) / 2;
    el["hover-time"].style.left = `${clamp(ratio * width, half, Math.max(half, width - half))}px`;
  }

  function preview(ratio) {
    const time = ratio * state.duration;
    el.played.style.width = percent(ratio);
    el.knob.style.left = percent(ratio);
    el.current.textContent = formatTimecode(time);
    renderChapter(time);
  }

  let seekResizeObserver = null;
  if (typeof ResizeObserver === "function") {
    seekResizeObserver = new ResizeObserver(() => renderCuts());
    seekResizeObserver.observe(el.seek);
  } else {
    on(window, "resize", () => renderCuts());
  }

  on(el.seek, "pointerdown", (event) => {
    if (!state.hasMetadata || event.button > 0) return;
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
  on(el.seek, "pointerleave", () => {
    lastHoverRatio = null;
  });
  const endDrag = (event, commit) => {
    if (!dragging) return;
    dragging = false;
    el.seek.classList.remove("drag");
    if (commit) engine.userSeek(ratioAt(event) * state.duration);
    else renderPosition();
  };
  on(el.seek, "pointerup", (event) => endDrag(event, true));
  on(el.seek, "pointercancel", (event) => endDrag(event, false));

  on(el.seek, "keydown", (event) => {
    if (!state.hasMetadata) return;
    const total = state.duration;
    if (event.shiftKey && !event.ctrlKey && !event.metaKey && !event.altKey) {
      if (event.key === "ArrowRight" || event.key === "ArrowLeft") {
        const target = adjacentMediaGapTime(
          timeline.mediaGaps,
          state.time,
          total,
          event.key === "ArrowRight" ? 1 : -1,
        );
        if (target !== null) engine.userSeek(target);
        event.preventDefault();
        event.stopPropagation();
      }
      return;
    }
    if (event.ctrlKey || event.metaKey || event.altKey) return;
    if (event.key === "ArrowRight") engine.userSeek(Math.min(state.time + SEEK_STEP_SECONDS, total));
    else if (event.key === "ArrowLeft") engine.userSeek(Math.max(state.time - SEEK_STEP_SECONDS, 0));
    else if (event.key === "Home") engine.userSeek(0);
    else if (event.key === "End") engine.userSeek(total);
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
      if (view && view.recordingId !== next.recordingId) session.flush();
      const note = takeHandover();
      if (!view && note?.recordingId === next.recordingId) {
        handoverTo = note.recordingId;
        audioOnly = note.audioOnly === true;
      }
      const handover = handoverTo !== null && handoverTo === next.recordingId;
      handoverTo = null;
      endCard.close();
      endCard.setUpNext(next.upNext);
      view = next;
      // The player is reused across recordings, so its seek bar stays enabled until start()
      // resets it below. Naming the recording in this same task means a reader that sees the
      // new id also sees the reset (E2E waits on this; docs/testing-contract.md).
      root.dataset.skRecording = next.recordingId ?? "";
      resetChromeForStart();
      timeline = EMPTY_TIMELINE;
      seekCuts = [];
      lastHoverRatio = null;
      renderCuts();
      session.track({
        recordingId: next.recordingId,
        viewer: next.viewer,
        position: () => engine.getState().time,
        duration: () => engine.getState().duration,
        live: () => engine.getState().live,
        following: () => engine.getState().following,
      });
      stats.setView(next);
      stats.reset();
      closeChapterPopover({ resume: false });
      setCanAddChapter(next.canAddChapter);
      setStatsPressed(Boolean(next.statsOpen));
      theater = Boolean(next.theater);
      theaterAvailable = next.theaterAvailable !== false;
      audioOnly = handover && audioOnly && Boolean(next.audioOnlyUrl);
      renderAudioOnly();
      renderTheater();
      renderPip();
      renderFullscreen();
      engine.applyPrefs(prefs);
      renderView();
      // One plan for both consumers: the timeline needs the same liveness the open decision does.
      const plan = openPlan(next, { handover });
      startTimeline(plan.live);
      await engine.load({ playlistUrl: audioOnly ? next.audioOnlyUrl : next.playlistUrl, ...plan });
    },

    update(next) {
      if (disposed || !next || !view || next.recordingId !== view.recordingId) return;
      const prevState = view.state;
      const wasLive = isLiveState(prevState);
      const nowLive = isLiveState(next.state);
      // Same recording: refresh what it shows, never the source or the position.
      view = { ...next, resumeSec: view.resumeSec };
      theaterAvailable = next.theaterAvailable !== false;
      // A live recording offers audio-only mode once its rendition is published; if the offer is
      // withdrawn while the viewer is using it, playback returns to video.
      if (audioOnly && !next.audioOnlyUrl) setAudioOnly(false);
      renderAudioOnly();
      setCanAddChapter(next.canAddChapter);
      stats.setView(view);
      renderView();
      renderPosition();
      // A finish can settle the duration while the view still said live, which cleared the OS
      // scrubber; now that the server agrees, report it. Same recording, so the state is ours.
      mediaSession.setPosition(state);
      // There is more to watch: the card goes and playback carries on, if anyone is there.
      const reopened = nowLive && !state.live && endCard.isOpen();
      if (reopened) endCard.close();
      else endCard.setUpNext(next.upNext);
      engine.setLive(nowLive, { resume: reopened && recentInput() });
      if (reopened) endCard.setUpNext(next.upNext);
      if (prevState === "reconnecting" && next.state === "recording") {
        timelineSubscription?.refresh();
      } else if (wasLive && !nowLive) {
        timelineSubscription?.finish();
      } else if (!wasLive && nowLive) {
        timelineSubscription?.setLive(true);
      }
    },

    /** What follows the open recording changed, though the recording itself did not. */
    setUpNext(recordingId, upNext) {
      if (disposed || view?.recordingId !== recordingId) return;
      endCard.setUpNext(upNext);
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

    /** The signed-in state changed: show or hide Add chapter (and B) without a reload. */
    setCanAddChapter(allowed) {
      if (disposed) return;
      setCanAddChapter(allowed);
    },

    seek(time) {
      if (disposed || !Number.isFinite(time)) return;
      engine.seek(time);
    },

    /**
     * A repeated library selection: ensure playback starts without reloading the source. An
     * ended recording replays from 0; otherwise it continues from the current position. A
     * rejected play leaves the paused UI in place.
     */
    play() {
      if (disposed || !view) return;
      engine.play();
    },

    dispose() {
      if (disposed) return;
      session.flush();
      session.dispose();
      stopTimeline();
      if (ownWatchData) timelineStore.reset();
      seekResizeObserver?.disconnect();
      clearTimeout(idleTimer);
      endCard.dispose();
      disposed = true;
      mediaSession.dispose();
      engine.dispose();
      stats.dispose();
      listeners.abort();
      view = null;
    },
    stats,
  };
}

// ----- Blazor entry point (one player per root; the registry owns the instance) -----

register(
  "player",
  async (root, self, view) => {
    const player = createPlayer(root, { dotNet: self });
    registerStatsSource(root, player.stats);
    await player.load(view);
    return player;
  },
  (root) => unregisterStatsSource(root),
);
