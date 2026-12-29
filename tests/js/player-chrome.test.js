import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createPlayer } from "../../src/StreamKeepr/Components/Features/Player/VideoPlayer.razor.js";

const MARKUP = `
  <div class="sk-player" data-sk-player aria-busy="true" tabindex="0">
    <video data-sk="video"></video>
    <div class="sk-player-top"><div class="t"><b data-sk="title"></b><span class="meta"><span data-sk="streamer"></span><span class="chapter" data-sk="chapter" hidden><span data-sk="chapter-title"></span></span></span></div><span data-sk="chip"></span></div>
    <button data-sk="center" aria-label="Play"><svg data-icon="PlayArrow"></svg></button>
    <div data-sk="spinner" hidden><span data-sk="spinner-text">Loading video</span><p data-sk="waiting" role="status" hidden></p></div>
    <div data-sk="overlay" role="alert" hidden><p data-sk="overlay-message"></p><button data-sk="retry">Retry</button><a href="/">Back</a></div>
    <div class="sk-seek" data-sk="seek" role="slider" tabindex="0" aria-disabled="true">
      <div class="track"><div data-sk="buffered"></div><div data-sk="played"></div></div>
      <div data-sk="ticks"></div><div data-sk="knob"></div><span data-sk="edge" hidden></span><span data-sk="hover-time"></span>
    </div>
    <button data-sk="play" aria-label="Play"><svg data-icon="PlayArrow"></svg></button>
    <button data-sk="back" disabled></button>
    <button data-sk="forward" disabled></button>
    <button data-sk="mute" aria-label="Mute"><svg data-icon="VolumeUp"></svg></button>
    <div data-sk="volume" role="slider" tabindex="0" aria-valuenow="100"><i data-sk="volume-level"></i></div>
    <span data-sk="current"></span><span data-sk="duration"></span>
    <button data-sk="live" aria-label="Jump to live edge" hidden><span class="lbl-long">Jump to live</span><span class="lbl-short">Live</span></button>
    <button data-sk="speed" aria-expanded="false">1×</button>
    <div data-sk="speed-menu" role="menu" hidden>
      <button role="menuitemradio" data-rate="0.5" aria-checked="false"></button>
      <button role="menuitemradio" data-rate="1" aria-checked="true"><svg data-icon="Check"></svg></button>
      <button role="menuitemradio" data-rate="1.5" aria-checked="false"></button>
      <button role="menuitemradio" data-rate="2" aria-checked="false"></button>
    </div>
    <button data-sk="stats" aria-label="Statistics" aria-pressed="false"><svg data-icon="QueryStats"></svg></button>
    <section data-sk="end-card" role="region" hidden>
      <p><span data-sk="end-heading"></span><span data-sk="end-count" hidden></span></p>
      <div data-sk="end-next" hidden></div>
      <a data-sk="end-play" hidden>Play now</a><button data-sk="end-cancel" hidden>Cancel</button>
      <button data-sk="end-replay">Replay</button><a data-sk="end-library" href="/" hidden>Back to library</a>
      <ul data-sk="end-suggestions" hidden></ul>
    </section>
    <p data-sk="end-status" role="status"></p>
    <button data-sk="autoplay" role="switch" aria-label="Autoplay" aria-checked="true"></button>
    <button data-sk="chat" aria-label="Chat" aria-pressed="false" aria-keyshortcuts="C" hidden><svg data-icon="Chat"></svg></button>
    <button data-sk="pip" aria-label="Picture in picture" hidden><svg data-icon="PictureInPictureAlt"></svg></button>
    <button data-sk="theater" aria-label="Theater mode" aria-pressed="false"><svg data-icon="WidthWide"></svg></button>
    <button data-sk="fullscreen" aria-label="Full screen"><svg data-icon="Fullscreen"></svg></button>
  </div>`;

const hook = (name) => document.querySelector(`[data-sk="${name}"]`);

function createFakeEngineHarness() {
  let callbacks = null;
  let state = {
    live: false,
    following: false,
    hadPlaylist: false,
    reconnecting: false,
    hasMetadata: false,
    paused: true,
    ended: false,
    native: false,
    busy: false,
    spinning: false,
    waiting: null,
    error: null,
    time: 0,
    duration: NaN,
    rawDuration: 0,
    bufferedEnd: 0,
    seekableEnd: NaN,
    volume: 1,
    muted: false,
    rate: 1,
  };

  const calls = [];

  const engine = {
    load: vi.fn(async (opts) => {
      calls.push(["load", opts]);
      state = { ...state, live: opts.live, busy: true, error: null, waiting: null };
      callbacks.onState({ ...state });
    }),
    setLive: vi.fn((live) => calls.push(["setLive", live])),
    play: vi.fn(() => calls.push(["play"])),
    pause: vi.fn(() => calls.push(["pause"])),
    togglePlay: vi.fn(() => calls.push(["togglePlay"])),
    seek: vi.fn((time) => calls.push(["seek", time])),
    userSeek: vi.fn((time) => calls.push(["userSeek", time])),
    seekBy: vi.fn((delta) => calls.push(["seekBy", delta])),
    goLive: vi.fn((byViewer) => calls.push(["goLive", byViewer])),
    retry: vi.fn(() => calls.push(["retry"])),
    setVolume: vi.fn((v) => {
      calls.push(["setVolume", v]);
      const clamped = Math.min(Math.max(Math.round(v * 100) / 100, 0), 1);
      state = { ...state, volume: clamped, muted: clamped > state.volume && clamped > 0 ? false : state.muted };
      callbacks.onState({ ...state });
      return { volume: state.volume, muted: state.muted, speed: state.rate };
    }),
    toggleMute: vi.fn(() => {
      calls.push(["toggleMute"]);
      state = { ...state, muted: !state.muted };
      callbacks.onState({ ...state });
      return { volume: state.volume, muted: state.muted, speed: state.rate };
    }),
    setRate: vi.fn((rate) => {
      calls.push(["setRate", rate]);
      state = { ...state, rate };
      callbacks.onState({ ...state });
      return { volume: state.volume, muted: state.muted, speed: state.rate };
    }),
    applyPrefs: vi.fn((prefs) => {
      calls.push(["applyPrefs", prefs]);
      state = { ...state, volume: prefs.volume, muted: prefs.muted, rate: prefs.speed };
      callbacks.onState({ ...state });
    }),
    getState: () => ({ ...state }),
    dispose: vi.fn(() => calls.push(["dispose"])),
  };

  const createEngine = vi.fn((_video, cbs) => {
    callbacks = cbs;
    return engine;
  });

  return {
    createEngine,
    engine,
    calls,
    pushState(patch) {
      state = { ...state, ...patch };
      callbacks.onState({ ...state });
    },
    pushTime(patch) {
      state = {
        ...state,
        time: patch.time ?? state.time,
        duration: patch.duration ?? state.duration,
        rawDuration: patch.rawDuration ?? state.rawDuration,
        bufferedEnd: patch.bufferedEnd ?? state.bufferedEnd,
        seekableEnd: patch.seekableEnd ?? state.seekableEnd,
        hasMetadata: patch.hasMetadata ?? state.hasMetadata,
      };
      callbacks.onTime({
        time: state.time,
        duration: state.duration,
        rawDuration: state.rawDuration,
        bufferedEnd: state.bufferedEnd,
        seekableEnd: state.seekableEnd,
        hasMetadata: state.hasMetadata,
        metadataChanged: Boolean(patch.metadataChanged),
        dispatchPlayhead: Boolean(patch.dispatchPlayhead),
        forcePlayhead: Boolean(patch.forcePlayhead),
      });
    },
    pushProgress(event) {
      callbacks.onProgress(event);
    },
  };
}

function makeView(overrides = {}) {
  return {
    recordingId: "rec-1",
    playlistUrl: "/media/rec-1/index.m3u8",
    title: "Test Stream",
    streamerLogin: "alice",
    state: "saved",
    durationSec: 120,
    resumeSec: null,
    autoplay: false,
    chapters: [
      { startSeconds: 0, title: "Intro" },
      { startSeconds: 60, title: "Main Event" },
    ],
    statsOpen: false,
    theater: false,
    theaterAvailable: true,
    ...overrides,
  };
}

describe("player chrome (with fake engine, no hls.js)", () => {
  beforeEach(() => {
    document.body.innerHTML = MARKUP;
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
    document.body.innerHTML = "";
  });

  it("renders status chip, spinner, waiting banner, and error overlay from engine state", async () => {
    const root = document.querySelector("[data-sk-player]");
    const fake = createFakeEngineHarness();
    const player = createPlayer(root, { createEngine: fake.createEngine, fetch: vi.fn().mockResolvedValue({ ok: true }) });

    await player.load(makeView({ state: "recording" }));
    expect(root.getAttribute("aria-busy")).toBe("true");
    expect(hook("chip").querySelector("[data-status='rec']")).not.toBeNull();

    // Waiting for first segment
    fake.pushState({ spinning: true, waiting: "first-segment" });
    expect(hook("spinner").hidden).toBe(false);
    expect(hook("waiting").hidden).toBe(false);
    expect(hook("waiting").textContent).toContain("Waiting for the first segment");

    // Reconnecting overrides chip to reconnecting without showing overlay
    fake.pushState({ reconnecting: true, waiting: "reconnecting", spinning: false });
    expect(hook("chip").querySelector("[data-status='reconnecting']")).not.toBeNull();
    expect(hook("waiting").textContent).toContain("Reconnecting");
    expect(hook("spinner").hidden).toBe(true);
    expect(hook("overlay").hidden).toBe(true);

    // Unsupported error hides retry button and focuses back link
    fake.pushState({ busy: false, waiting: null, error: { kind: "unsupported", canRetry: false } });
    expect(hook("overlay").hidden).toBe(false);
    expect(hook("retry").hidden).toBe(true);
    expect(hook("overlay-message").textContent).toContain("can't play HLS");

    // Retryable error shows retry button and forwards click to engine.retry()
    fake.pushState({ error: null });
    fake.pushState({ error: { kind: "failed", canRetry: true } });
    expect(hook("retry").hidden).toBe(false);
    expect(document.activeElement).toBe(hook("retry"));
    hook("retry").click();
    expect(fake.engine.retry).toHaveBeenCalledTimes(1);

    player.dispose();
  });

  it("renders seek bar, chapters, live edge, and sk:playhead from engine time updates", async () => {
    const root = document.querySelector("[data-sk-player]");
    const fake = createFakeEngineHarness();
    const playheads = [];
    root.addEventListener("sk:playhead", (e) => playheads.push(e.detail));
    const player = createPlayer(root, { createEngine: fake.createEngine, fetch: vi.fn().mockResolvedValue({ ok: true }) });

    await player.load(makeView({ state: "recording" }));
    fake.pushState({ live: true, following: true, paused: false });
    fake.pushTime({
      time: 75,
      duration: 120,
      rawDuration: 120,
      bufferedEnd: 90,
      seekableEnd: 120,
      hasMetadata: true,
      metadataChanged: true,
      dispatchPlayhead: true,
      forcePlayhead: true,
    });

    expect(hook("seek").getAttribute("aria-disabled")).toBe("false");
    expect(hook("back").disabled).toBe(false);
    expect(hook("forward").disabled).toBe(false);
    expect(hook("current").textContent).toBe("1:15");
    expect(hook("duration").textContent).toBe("2:00");
    expect(hook("chapter").hidden).toBe(false);
    expect(hook("chapter-title").textContent).toBe("Main Event");
    expect(hook("ticks").querySelectorAll(".tick")).toHaveLength(1);
    expect(hook("live").hidden).toBe(false);
    expect(hook("live").classList.contains("at-edge")).toBe(true);
    expect(hook("edge").hidden).toBe(false);
    expect(playheads).toHaveLength(1);
    expect(playheads[0]).toEqual({
      recordingId: "rec-1",
      time: 75,
      duration: 120,
      paused: false,
      rate: 1,
      live: true,
    });

    player.dispose();
  });

  it("forwards control clicks, seek keyboard, volume/speed controls, and persists prefs", async () => {
    const root = document.querySelector("[data-sk-player]");
    const fake = createFakeEngineHarness();
    const storageData = new Map();
    const storage = {
      getItem: (k) => storageData.get(k) ?? null,
      setItem: (k, v) => storageData.set(k, v),
    };
    const player = createPlayer(root, { createEngine: fake.createEngine, fetch: vi.fn().mockResolvedValue({ ok: true }), storage });

    await player.load(makeView());
    fake.pushTime({ time: 30, duration: 120, rawDuration: 120, hasMetadata: true });

    hook("play").click();
    expect(fake.engine.togglePlay).toHaveBeenCalledTimes(1);

    hook("back").click();
    hook("forward").click();
    expect(fake.engine.seekBy).toHaveBeenNthCalledWith(1, -10);
    expect(fake.engine.seekBy).toHaveBeenNthCalledWith(2, 10);

    hook("live").click();
    expect(fake.engine.goLive).toHaveBeenCalledWith(true);

    // Seek slider keyboard forwards userSeek
    hook("seek").dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowRight", bubbles: true }));
    expect(fake.engine.userSeek).toHaveBeenCalledWith(35);

    // Speed menu selection calls setRate and persists prefs
    hook("speed").click();
    expect(hook("speed-menu").hidden).toBe(false);
    hook("speed-menu").querySelector("[data-rate='1.5']").click();
    expect(fake.engine.setRate).toHaveBeenCalledWith(1.5);
    expect(hook("speed-menu").hidden).toBe(true);
    expect(JSON.parse(storageData.get("sk-player")).speed).toBe(1.5);

    // Mute toggle calls toggleMute and persists prefs
    hook("mute").click();
    expect(fake.engine.toggleMute).toHaveBeenCalledTimes(1);
    expect(JSON.parse(storageData.get("sk-player")).muted).toBe(true);

    // Public API delegates to engine
    player.seek(55);
    player.play();
    player.update(makeView({ state: "recording" }));
    expect(fake.engine.seek).toHaveBeenCalledWith(55);
    expect(fake.engine.play).toHaveBeenCalledTimes(1);
    expect(fake.engine.setLive).toHaveBeenCalledWith(true, { resume: false });

    player.dispose();
    expect(fake.engine.dispose).toHaveBeenCalledTimes(1);
  });

  it("bridges progress hooks to .NET and manages idle timer on play/pause transitions", async () => {
    const root = document.querySelector("[data-sk-player]");
    const fake = createFakeEngineHarness();
    const dotNet = { invokeMethodAsync: vi.fn().mockResolvedValue(undefined) };
    const player = createPlayer(root, { createEngine: fake.createEngine, fetch: vi.fn().mockResolvedValue({ ok: true }), dotNet });

    await player.load(makeView());
    fake.pushTime({ time: 45, duration: 120, rawDuration: 120, hasMetadata: true });

    // Transitioning paused -> playing wakes and starts the 3s idle timer
    fake.pushState({ paused: false, ended: false });
    expect(root.hasAttribute("data-idle")).toBe(false);
    vi.advanceTimersByTime(3000);
    expect(root.hasAttribute("data-idle")).toBe(true);

    // Pausing clears idle immediately and progress hook saves position
    fake.pushState({ paused: true });
    expect(root.hasAttribute("data-idle")).toBe(false);
    fake.pushProgress("paused");
    expect(dotNet.invokeMethodAsync).toHaveBeenCalledWith("SaveProgress", "rec-1", 45);

    // The end is its own report, not a cleared position
    fake.pushProgress("ended");
    expect(dotNet.invokeMethodAsync).toHaveBeenCalledWith("ReachedEnd", "rec-1", expect.any(Number));

    player.dispose();
  });
});
