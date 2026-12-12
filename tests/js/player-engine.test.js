import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  createPlayerEngine,
  HLS_CONFIG,
} from "../../src/StreamKeepr/wwwroot/js/player-engine.js";
import { LIVE_EDGE } from "../../src/StreamKeepr/wwwroot/js/watch-session.js";

/** Headless fake <video> backed by EventTarget — zero DOM chrome. */
function createFakeVideo() {
  const target = new EventTarget();
  const attrs = new Map();
  const state = {
    paused: true,
    ended: false,
    currentTime: 0,
    duration: NaN,
    readyState: 0,
    volume: 1,
    muted: false,
    playbackRate: 1,
    defaultPlaybackRate: 1,
    bufferedRanges: [],
    seekableEnd: NaN,
    canPlay: "",
    error: null,
    seeks: [],
    playCalls: 0,
    pauseCalls: 0,
    loadCalls: 0,
  };

  const video = Object.defineProperties(target, Object.getOwnPropertyDescriptors({
    get paused() { return state.paused; },
    get ended() { return state.ended; },
    get duration() { return state.duration; },
    get readyState() { return state.readyState; },
    get currentTime() { return state.currentTime; },
    set currentTime(value) {
      state.currentTime = value;
      state.seeks.push(value);
    },
    get volume() { return state.volume; },
    set volume(value) { state.volume = value; },
    get muted() { return state.muted; },
    set muted(value) { state.muted = value; },
    get playbackRate() { return state.playbackRate; },
    set playbackRate(value) { state.playbackRate = value; },
    get defaultPlaybackRate() { return state.defaultPlaybackRate; },
    set defaultPlaybackRate(value) { state.defaultPlaybackRate = value; },
    get error() { return state.error; },
    get seekable() {
      return Number.isFinite(state.seekableEnd)
        ? { length: 1, start: () => 0, end: () => state.seekableEnd }
        : { length: 0, start: () => 0, end: () => 0 };
    },
    get buffered() {
      return {
        length: state.bufferedRanges.length,
        start: (i) => state.bufferedRanges[i][0],
        end: (i) => state.bufferedRanges[i][1],
      };
    },
    canPlayType: (type) => (type === "application/vnd.apple.mpegurl" ? state.canPlay : ""),
    setAttribute: (name, value) => attrs.set(name, String(value)),
    getAttribute: (name) => attrs.get(name) ?? null,
    hasAttribute: (name) => attrs.has(name),
    removeAttribute: (name) => attrs.delete(name),
    play: () => {
      state.playCalls++;
      state.paused = false;
      state.ended = false;
      return Promise.resolve();
    },
    pause: () => {
      state.pauseCalls++;
      state.paused = true;
    },
    load: () => {
      state.loadCalls++;
      state.paused = true;
    },
  }));

  return { video, state, attrs };
}

function createFakeHlsClass({ supported = true } = {}) {
  const instances = [];
  class FakeHls {
    static isSupported() { return supported; }
    static Events = {
      ERROR: "hlsError",
      FRAG_LOADED: "hlsFragLoaded",
      LEVEL_LOADED: "hlsLevelLoaded",
    };
    static ErrorTypes = {
      NETWORK_ERROR: "networkError",
      MEDIA_ERROR: "mediaError",
    };

    constructor(config) {
      this.config = config;
      this.handlers = new Map();
      this.attachedMedia = null;
      this.sources = [];
      this.levels = [];
      this.liveSyncPosition = NaN;
      this.startLoadCalls = 0;
      this.recoverMediaErrorCalls = 0;
      this.swapAudioCodecCalls = 0;
      this.destroyed = false;
      instances.push(this);
    }

    on(event, handler) {
      if (!this.handlers.has(event)) this.handlers.set(event, []);
      this.handlers.get(event).push(handler);
    }

    emit(event, data) {
      for (const handler of this.handlers.get(event) ?? []) handler(event, data);
    }

    attachMedia(media) { this.attachedMedia = media; }
    loadSource(url) { this.sources.push(url); }
    startLoad() { this.startLoadCalls++; }
    recoverMediaError() { this.recoverMediaErrorCalls++; }
    swapAudioCodec() { this.swapAudioCodecCalls++; }
    destroy() { this.destroyed = true; }
  }
  return { FakeHls, instances };
}

describe("player-engine.js", () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("attaches hls.js with HLS_CONFIG and notifies stats hooks", async () => {
    const { video } = createFakeVideo();
    const { FakeHls, instances } = createFakeHlsClass();
    const onHlsAttach = vi.fn();
    const onDetach = vi.fn();
    const engine = createPlayerEngine(video, {
      loadHls: async () => FakeHls,
      hasMediaSource: () => true,
      onHlsAttach,
      onDetach,
    });

    await engine.load({ playlistUrl: "/media/rec-1/index.m3u8", live: false });

    expect(instances).toHaveLength(1);
    expect(instances[0].config).toEqual(HLS_CONFIG);
    expect(instances[0].attachedMedia).toBe(video);
    expect(instances[0].sources).toEqual(["/media/rec-1/index.m3u8"]);
    expect(onHlsAttach).toHaveBeenCalledWith(instances[0], FakeHls);

    engine.dispose();
    expect(instances[0].destroyed).toBe(true);
    expect(onDetach).toHaveBeenCalled();
  });

  it("opens at the start when the plan's startAt is not a resume position", async () => {
    // The session validates the resume position, but the engine is its own boundary: a zero, a
    // negative, or a non-number opens at the start rather than being queued as a seek. The open
    // is applied before metadata, so an unguarded negative shows up in the emitted time here —
    // after `loadedmetadata` the clamp to zero would hide it.
    for (const startAt of [0, -5, NaN, "60"]) {
      const { video, state } = createFakeVideo();
      const times = [];
      const engine = createPlayerEngine(video, {
        loadHls: async () => createFakeHlsClass().FakeHls,
        hasMediaSource: () => true,
        onTime: (metrics) => times.push(metrics.time),
      });

      await engine.load({ playlistUrl: "/media/rec-1/index.m3u8", live: false, startAt });

      // The first frame is announced at load; an unguarded negative reaches the UI here, where
      // the post-metadata clamp to zero would hide it.
      expect(times[0]).toBe(0);

      state.duration = 300;
      video.dispatchEvent(new Event("loadedmetadata"));
      expect(state.currentTime).toBe(0);
      engine.dispose();
    }
  });

  it("falls back to native HLS and finishes live when duration becomes finite", async () => {
    const { video, state, attrs } = createFakeVideo();
    state.canPlay = "maybe";
    const onNative = vi.fn();
    const onNativeError = vi.fn();
    const progressEvents = [];
    const engine = createPlayerEngine(video, {
      loadHls: async () => { throw new Error("should not load hls"); },
      hasMediaSource: () => false,
      onNative,
      onNativeError,
      onProgress: (e) => progressEvents.push(e),
    });

    await engine.load({ playlistUrl: "/media/live-1/index.m3u8", live: true, startAt: LIVE_EDGE });

    expect(onNative).toHaveBeenCalledTimes(1);
    expect(attrs.get("src")).toBe("/media/live-1/index.m3u8");
    expect(engine.getState().native).toBe(true);
    expect(engine.getState().live).toBe(true);

    // Native HLS signals ENDLIST via finite duration.
    state.paused = false;
    state.duration = 120;
    video.dispatchEvent(new Event("durationchange"));
    expect(engine.getState().live).toBe(false);
    expect(progressEvents).toContain("playing");

    // Native error surfaces failed overlay and notifies stats.
    state.error = { code: 2 };
    video.dispatchEvent(new Event("error"));
    expect(onNativeError).toHaveBeenCalledWith(state.error);
    expect(engine.getState().error).toEqual({ kind: "failed", canRetry: true });

    engine.dispose();
    expect(attrs.has("src")).toBe(false);
  });

  it("reports unsupported when neither hls.js nor native HLS is available", async () => {
    const { video } = createFakeVideo();
    const engine = createPlayerEngine(video, {
      hasMediaSource: () => false,
    });

    await engine.load({ playlistUrl: "/media/rec-1/index.m3u8", live: false });

    expect(engine.getState().error).toEqual({ kind: "unsupported", canRetry: false });
    expect(engine.getState().busy).toBe(false);
    expect(engine.getState().spinning).toBe(false);
    engine.dispose();
  });

  it("recovers from a failed loadHls import on retry", async () => {
    const { video } = createFakeVideo();
    const { FakeHls, instances } = createFakeHlsClass();
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    const loadHls = vi.fn()
      .mockRejectedValueOnce(new Error("offline"))
      .mockResolvedValueOnce(FakeHls);
    const engine = createPlayerEngine(video, {
      loadHls,
      hasMediaSource: () => true,
    });

    await engine.load({ playlistUrl: "/media/rec-1/index.m3u8", live: false });
    expect(engine.getState().error).toEqual({ kind: "failed", canRetry: true });
    expect(warn).toHaveBeenCalled();

    engine.retry();
    await vi.runAllTicks();
    expect(loadHls).toHaveBeenCalledTimes(2);
    expect(instances).toHaveLength(1);
    expect(engine.getState().error).toBeNull();
    engine.dispose();
  });

  it("retries fatal network errors with backoff and surfaces failed after 3 attempts", async () => {
    const { video } = createFakeVideo();
    const { FakeHls, instances } = createFakeHlsClass();
    const engine = createPlayerEngine(video, {
      loadHls: async () => FakeHls,
      hasMediaSource: () => true,
    });

    await engine.load({ playlistUrl: "/media/rec-1/index.m3u8", live: false });
    const hls = instances[0];
    const fatalNet = { fatal: true, type: FakeHls.ErrorTypes.NETWORK_ERROR, details: "manifestLoadError" };

    // Attempt 1 (1000ms): no levels yet -> loadSource
    hls.emit(FakeHls.Events.ERROR, fatalNet);
    expect(engine.getState().spinning).toBe(true);
    expect(engine.getState().error).toBeNull();
    vi.advanceTimersByTime(1000);
    expect(hls.sources).toHaveLength(2);

    // Attempt 2 (2000ms): levels exist -> startLoad
    hls.levels = [{}];
    hls.emit(FakeHls.Events.ERROR, fatalNet);
    vi.advanceTimersByTime(2000);
    expect(hls.startLoadCalls).toBe(1);

    // Attempt 3 (4000ms)
    hls.emit(FakeHls.Events.ERROR, fatalNet);
    vi.advanceTimersByTime(4000);
    expect(hls.startLoadCalls).toBe(2);

    // Attempt 4 -> fatal overlay
    hls.emit(FakeHls.Events.ERROR, fatalNet);
    expect(engine.getState().error).toEqual({ kind: "failed", canRetry: true });
    engine.dispose();
  });

  it("recovers media errors twice, swaps audio codec on third, then fails", async () => {
    const { video } = createFakeVideo();
    const { FakeHls, instances } = createFakeHlsClass();
    const engine = createPlayerEngine(video, {
      loadHls: async () => FakeHls,
      hasMediaSource: () => true,
    });

    await engine.load({ playlistUrl: "/media/rec-1/index.m3u8", live: false });
    const hls = instances[0];
    const fatalMedia = { fatal: true, type: FakeHls.ErrorTypes.MEDIA_ERROR, details: "bufferAppendError" };

    hls.emit(FakeHls.Events.ERROR, fatalMedia);
    hls.emit(FakeHls.Events.ERROR, fatalMedia);
    expect(hls.recoverMediaErrorCalls).toBe(2);
    expect(hls.swapAudioCodecCalls).toBe(0);

    hls.emit(FakeHls.Events.ERROR, fatalMedia);
    expect(hls.recoverMediaErrorCalls).toBe(3);
    expect(hls.swapAudioCodecCalls).toBe(1);

    hls.emit(FakeHls.Events.ERROR, fatalMedia);
    expect(engine.getState().error).toEqual({ kind: "failed", canRetry: true });
    engine.dispose();
  });

  it("handles live first-segment wait, mid-stream reconnect, and unavailable capture", async () => {
    const { video, state } = createFakeVideo();
    const { FakeHls, instances } = createFakeHlsClass();
    const engine = createPlayerEngine(video, {
      loadHls: async () => FakeHls,
      hasMediaSource: () => true,
    });

    await engine.load({ playlistUrl: "/media/live-1/index.m3u8", live: true, startAt: LIVE_EDGE });
    const hls = instances[0];

    // Empty live playlist before first segment -> first-segment waiting
    hls.emit(FakeHls.Events.LEVEL_LOADED, { details: { live: true, fragments: [] } });
    expect(engine.getState().waiting).toBe("first-segment");
    expect(engine.getState().spinning).toBe(true);
    expect(engine.getState().reconnecting).toBe(false);

    // If the live capture ends before any playlist ever had segments -> unavailable
    engine.setLive(false);
    expect(engine.getState().waiting).toBeNull();
    expect(engine.getState().error).toEqual({ kind: "unavailable", canRetry: true });
    expect(engine.getState().live).toBe(false);

    // Load another live session that receives fragments, then hits a fatal manifest error
    await engine.load({ playlistUrl: "/media/live-2/index.m3u8", live: true, startAt: LIVE_EDGE });
    const hls2 = instances[1];
    hls2.emit(FakeHls.Events.LEVEL_LOADED, { details: { live: true, fragments: [{}] } });
    expect(engine.getState().hadPlaylist).toBe(true);
    expect(engine.getState().waiting).toBeNull();

    // With playable buffer ahead, reconnecting does NOT spin.
    state.currentTime = 10;
    state.bufferedRanges = [[0, 20]];
    hls2.emit(FakeHls.Events.ERROR, {
      fatal: true,
      type: FakeHls.ErrorTypes.NETWORK_ERROR,
      details: "levelLoadError",
    });
    expect(engine.getState().waiting).toBe("reconnecting");
    expect(engine.getState().reconnecting).toBe(true);
    expect(engine.getState().spinning).toBe(false);
    expect(engine.getState().error).toBeNull();

    // Retries loadSource quietly after 3 s.
    vi.advanceTimersByTime(3000);
    expect(hls2.sources).toHaveLength(2);

    // Recovers on FRAG_LOADED.
    hls2.emit(FakeHls.Events.FRAG_LOADED);
    expect(engine.getState().waiting).toBeNull();
    expect(engine.getState().reconnecting).toBe(false);
    engine.dispose();
  });

  it("tracks live edge, following, rejoinedLive, and VOD<->live transitions", async () => {
    const { video, state } = createFakeVideo();
    const { FakeHls, instances } = createFakeHlsClass();
    const progressEvents = [];
    const engine = createPlayerEngine(video, {
      loadHls: async () => FakeHls,
      hasMediaSource: () => true,
      onProgress: (e) => progressEvents.push(e),
    });

    await engine.load({ playlistUrl: "/media/live-1/index.m3u8", live: true, startAt: LIVE_EDGE });
    const hls = instances[0];
    hls.liveSyncPosition = 88;
    state.duration = 100;
    state.seekableEnd = 100;
    state.readyState = 1;
    video.dispatchEvent(new Event("loadedmetadata"));

    // Opening at live edge sets following without calling rejoinedLive.
    expect(engine.getState().following).toBe(true);
    expect(state.currentTime).toBe(88);
    expect(progressEvents).not.toContain("rejoinedLive");

    // Falling >2 s behind while playing snaps forward to sync.
    state.paused = false;
    state.currentTime = 80;
    video.dispatchEvent(new Event("timeupdate"));
    expect(state.currentTime).toBe(88);

    // Seeking behind live edge turns following off.
    engine.userSeek(40);
    expect(engine.getState().following).toBe(false);
    expect(state.currentTime).toBe(40);

    // Returning to live edge calls rejoinedLive once.
    engine.goLive(true);
    expect(engine.getState().following).toBe(true);
    expect(state.currentTime).toBe(88);
    expect(progressEvents.filter((e) => e === "rejoinedLive")).toHaveLength(1);

    // Pause leaves live edge and emits paused.
    state.paused = true;
    video.dispatchEvent(new Event("pause"));
    expect(engine.getState().following).toBe(false);
    expect(progressEvents).toContain("paused");

    // ENDLIST transitions live -> VOD.
    hls.emit(FakeHls.Events.LEVEL_LOADED, { details: { live: false } });
    expect(engine.getState().live).toBe(false);

    // VOD -> live reloads at current position preserving play state.
    state.paused = false;
    state.currentTime = 50;
    engine.setLive(true);
    await vi.runAllTicks();
    expect(engine.getState().live).toBe(true);
    expect(instances).toHaveLength(2);

    engine.dispose();
  });

  it("opens a reload paused at the resume position without calling play", async () => {
    // The circuit-expiry fallback (#441): a reloaded /r/{id} carries no autoplay intent.
    const { video, state } = createFakeVideo();
    const { FakeHls } = createFakeHlsClass();
    const engine = createPlayerEngine(video, {
      loadHls: async () => FakeHls,
      hasMediaSource: () => true,
    });

    await engine.load({ playlistUrl: "/media/rec-1/index.m3u8", live: false, startAt: 60 });
    state.duration = 100;
    state.readyState = 1;
    video.dispatchEvent(new Event("loadedmetadata"));

    expect(state.currentTime).toBe(60);
    expect(state.playCalls).toBe(0);

    engine.dispose();
  });

  it("switches the source at the same position, keeping play state (audio-only mode)", async () => {
    const { video, state } = createFakeVideo();
    const { FakeHls, instances } = createFakeHlsClass();
    const engine = createPlayerEngine(video, {
      loadHls: async () => FakeHls,
      hasMediaSource: () => true,
    });

    await engine.load({ playlistUrl: "/media/ann/r1/index.m3u8", live: false });
    state.duration = 100;
    state.readyState = 1;
    video.dispatchEvent(new Event("loadedmetadata"));
    state.paused = false;
    state.currentTime = 42;

    await engine.switchSource("/media/ann/r1/audio/index.m3u8");

    expect(instances).toHaveLength(2);
    expect(instances[0].destroyed).toBe(true);
    expect(instances[1].sources).toEqual(["/media/ann/r1/audio/index.m3u8"]);
    state.paused = true; // the detached element resets to paused
    const playsBefore = state.playCalls;
    video.dispatchEvent(new Event("loadedmetadata"));
    expect(state.currentTime).toBe(42);
    expect(state.playCalls).toBe(playsBefore + 1);

    // A retry reloads the playlist now playing, not the one the recording opened with.
    engine.retry();
    await vi.runAllTicks();
    expect(instances[2].sources).toEqual(["/media/ann/r1/audio/index.m3u8"]);

    engine.dispose();
  });

  it("switches the source paused when paused, and is a no-op for the current source", async () => {
    const { video, state } = createFakeVideo();
    const { FakeHls, instances } = createFakeHlsClass();
    const engine = createPlayerEngine(video, {
      loadHls: async () => FakeHls,
      hasMediaSource: () => true,
    });

    await engine.load({ playlistUrl: "/media/ann/r1/index.m3u8", live: false });
    state.duration = 100;
    state.readyState = 1;
    video.dispatchEvent(new Event("loadedmetadata"));
    state.currentTime = 30;

    await engine.switchSource("/media/ann/r1/index.m3u8");
    expect(instances).toHaveLength(1);

    await engine.switchSource("/media/ann/r1/audio/index.m3u8");
    video.dispatchEvent(new Event("loadedmetadata"));
    expect(state.currentTime).toBe(30);
    expect(state.playCalls).toBe(0);

    engine.dispose();
  });

  it("switches a live source back to the live edge while following", async () => {
    const { video, state } = createFakeVideo();
    const { FakeHls, instances } = createFakeHlsClass();
    const progressEvents = [];
    const engine = createPlayerEngine(video, {
      loadHls: async () => FakeHls,
      hasMediaSource: () => true,
      onProgress: (e) => progressEvents.push(e),
    });

    await engine.load({ playlistUrl: "/media/ann/r1/index.m3u8", live: true, startAt: LIVE_EDGE });
    instances[0].liveSyncPosition = 88;
    state.duration = 100;
    state.seekableEnd = 100;
    state.readyState = 1;
    video.dispatchEvent(new Event("loadedmetadata"));
    expect(engine.getState().following).toBe(true);

    await engine.switchSource("/media/ann/r1/audio/index.m3u8");
    instances[1].liveSyncPosition = 90;
    video.dispatchEvent(new Event("loadedmetadata"));

    expect(engine.getState().live).toBe(true);
    expect(engine.getState().following).toBe(true);
    expect(state.currentTime).toBe(90);
    expect(progressEvents).not.toContain("rejoinedLive");

    engine.dispose();
  });

  it("handles resume clamping, autoplay, queued seek, replay, and media prefs", async () => {
    const { video, state } = createFakeVideo();
    const { FakeHls } = createFakeHlsClass();
    const progressEvents = [];
    const engine = createPlayerEngine(video, {
      loadHls: async () => FakeHls,
      hasMediaSource: () => true,
      onProgress: (e) => progressEvents.push(e),
    });

    engine.applyPrefs({ volume: 0.4, muted: true, speed: 1.5 });
    expect(state.volume).toBe(0.4);
    expect(state.muted).toBe(true);
    expect(state.playbackRate).toBe(1.5);
    expect(state.defaultPlaybackRate).toBe(1.5);

    // Raising volume above 0 unmutes.
    const nextPrefs = engine.setVolume(0.6);
    expect(nextPrefs).toEqual({ volume: 0.6, muted: false, speed: 1.5 });

    await engine.load({
      playlistUrl: "/media/rec-1/index.m3u8",
      live: false,
      startAt: 100,
      autoplay: true,
    });
    // Queue a seek before metadata arrives -> overrides resume.
    engine.seek(42);
    state.duration = 100;
    state.readyState = 1;
    video.dispatchEvent(new Event("loadedmetadata"));

    expect(state.currentTime).toBe(42);
    expect(state.playCalls).toBe(1);

    // Replay from ended seeks to 0 and emits restarted.
    state.ended = true;
    state.paused = true;
    engine.togglePlay();
    expect(state.currentTime).toBe(0);
    expect(progressEvents).toContain("restarted");
    expect(state.playCalls).toBe(2);

    engine.dispose();
  });

  it("debounces the loading spinner by 500 ms and clears it on ready events", async () => {
    const { video } = createFakeVideo();
    const { FakeHls } = createFakeHlsClass();
    const engine = createPlayerEngine(video, {
      loadHls: async () => FakeHls,
      hasMediaSource: () => true,
    });

    await engine.load({ playlistUrl: "/media/rec-1/index.m3u8", live: false });
    expect(engine.getState().spinning).toBe(false);
    expect(engine.getState().busy).toBe(true);

    vi.advanceTimersByTime(500);
    expect(engine.getState().spinning).toBe(true);

    video.dispatchEvent(new Event("canplay"));
    expect(engine.getState().spinning).toBe(false);
    expect(engine.getState().busy).toBe(false);
    engine.dispose();
  });
});

describe("player-engine.js fast seek", () => {
  async function loadedEngine(video, state) {
    const { FakeHls } = createFakeHlsClass();
    const engine = createPlayerEngine(video, { loadHls: async () => FakeHls });
    await engine.load({ playlistUrl: "/media/rec-1/index.m3u8", live: false });
    state.duration = 100;
    state.readyState = 1;
    video.dispatchEvent(new Event("loadedmetadata"));
    return engine;
  }

  it("uses the element's fastSeek for a fast seek where it exists", async () => {
    const { video, state } = createFakeVideo();
    video.fastSeek = vi.fn((time) => { state.currentTime = time; });
    const engine = await loadedEngine(video, state);
    const seeksBefore = state.seeks.length;

    engine.seek(150, { fast: true });

    expect(video.fastSeek).toHaveBeenCalledWith(100);
    expect(state.seeks.length).toBe(seeksBefore);
    engine.dispose();
  });

  it("sets currentTime for a precise seek, or when fastSeek is missing", async () => {
    const { video, state } = createFakeVideo();
    const engine = await loadedEngine(video, state);

    engine.seek(30, { fast: true });
    expect(state.currentTime).toBe(30);

    video.fastSeek = vi.fn();
    engine.seek(40);
    expect(state.currentTime).toBe(40);
    expect(video.fastSeek).not.toHaveBeenCalled();
    engine.dispose();
  });
});
