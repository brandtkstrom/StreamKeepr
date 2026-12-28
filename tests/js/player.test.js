import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  createPlayer,
  formatTimecode,
  HLS_CONFIG,
} from "../../src/StreamKeepr/Components/Features/Player/VideoPlayer.razor.js";
import { ICONS } from "../../src/StreamKeepr/wwwroot/js/island-icons.js";

// Mirrors the data-sk hooks VideoPlayer.razor renders (VideoPlayerTests guards the markup side).
const MARKUP = `
  <div class="sk-player" data-sk-player aria-busy="true" tabindex="0">
    <video data-sk="video"></video>
    <div class="sk-player-top"><div class="t"><b data-sk="title"></b><span class="meta"><span data-sk="streamer"></span><span class="chapter" data-sk="chapter" hidden><span data-sk="chapter-title"></span></span></span></div><span data-sk="chip"></span></div>
    <button data-sk="center" aria-label="Play"><svg data-icon="PlayArrow"></svg></button>
    <section data-sk="end-card" role="region" hidden>
      <p><span data-sk="end-heading"></span><span data-sk="end-count" hidden></span></p>
      <div data-sk="end-next" hidden></div>
      <a data-sk="end-play" hidden>Play now</a><button data-sk="end-cancel" hidden>Cancel</button>
      <button data-sk="end-replay">Replay</button><a data-sk="end-library" href="/" hidden>Back to library</a>
      <ul data-sk="end-suggestions" hidden></ul>
    </section>
    <p data-sk="end-status" role="status"></p>
    <div data-sk="spinner" hidden><span data-sk="spinner-text">Loading video</span><p data-sk="waiting" role="status" hidden>Waiting for the first segment…</p></div>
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
    <button data-sk="add-chapter" aria-label="Add chapter" aria-keyshortcuts="B" hidden></button>
    <button data-sk="stats" aria-label="Statistics" aria-pressed="false"><svg data-icon="QueryStats"></svg></button>
    <form data-sk="chapter-popover" hidden><p>Add chapter at <span data-sk="chapter-popover-time"></span></p><input type="text" data-sk="chapter-popover-input" maxlength="120"><p data-sk="chapter-popover-error" data-failed-message="Could not save the chapter. Try again." role="alert" hidden></p><button type="button" data-sk="chapter-popover-cancel">Cancel</button><button type="submit" data-sk="chapter-popover-save">Save</button></form>
    <button data-sk="autoplay" role="switch" aria-label="Autoplay" aria-checked="true"></button>
    <button data-sk="chat" aria-label="Chat" aria-pressed="false" aria-keyshortcuts="C" hidden><svg data-icon="Chat"></svg></button>
    <button data-sk="pip" aria-label="Picture in picture" hidden><svg data-icon="PictureInPictureAlt"></svg></button>
    <button data-sk="audio-only" aria-label="Audio only" aria-pressed="false" hidden><svg data-icon="Headphones"></svg></button>
    <button data-sk="theater" aria-label="Theater mode" aria-pressed="false"><svg data-icon="WidthWide"></svg></button>
    <button data-sk="fullscreen" aria-label="Full screen"><svg data-icon="Fullscreen"></svg></button>
  </div>`;

const hook = (name) => document.querySelector(`[data-sk="${name}"]`);

function fakeMedia(video) {
  const media = {
    paused: true,
    ended: false,
    currentTime: 0,
    duration: NaN,
    readyState: 0,
    ranges: [],
    seeks: [],
    canPlay: "",
    seekableEnd: NaN,
  };

  Object.defineProperties(video, {
    paused: { configurable: true, get: () => media.paused },
    ended: { configurable: true, get: () => media.ended },
    duration: { configurable: true, get: () => media.duration },
    readyState: { configurable: true, get: () => media.readyState },
    currentTime: {
      configurable: true,
      get: () => media.currentTime,
      set: (value) => {
        media.currentTime = value;
        media.seeks.push(value);
      },
    },
    seekable: {
      configurable: true,
      get: () => (Number.isFinite(media.seekableEnd)
        ? { length: 1, start: () => 0, end: () => media.seekableEnd }
        : { length: 0, start: () => 0, end: () => 0 }),
    },
    buffered: {
      configurable: true,
      get: () => ({
        length: media.ranges.length,
        start: (i) => media.ranges[i][0],
        end: (i) => media.ranges[i][1],
      }),
    },
  });
  video.volume = 1;
  video.muted = false;
  video.playbackRate = 1;
  video.play = vi.fn(() => {
    media.paused = false;
    video.dispatchEvent(new Event("play"));
    return Promise.resolve();
  });
  video.pause = vi.fn(() => {
    media.paused = true;
    video.dispatchEvent(new Event("pause"));
  });
  // The HTML media load algorithm resets `paused` (and `ended`) without firing a pause event.
  video.load = vi.fn(() => {
    media.paused = true;
    media.ended = false;
  });
  video.removeAttribute = vi.fn(HTMLElement.prototype.removeAttribute.bind(video));
  video.canPlayType = vi.fn(() => media.canPlay);

  media.metadata = (duration) => {
    media.duration = duration;
    media.readyState = 1;
    video.dispatchEvent(new Event("loadedmetadata"));
    video.dispatchEvent(new Event("durationchange"));
  };
  media.time = (seconds) => {
    media.currentTime = seconds;
    video.dispatchEvent(new Event("timeupdate"));
  };
  return media;
}

function fakeHlsClass() {
  const instances = [];

  class FakeHls {
    static Events = {
      MANIFEST_PARSED: "hlsManifestParsed",
      FRAG_LOADED: "hlsFragLoaded",
      LEVEL_LOADED: "hlsLevelLoaded",
      ERROR: "hlsError",
    };
    static ErrorTypes = {
      NETWORK_ERROR: "networkError",
      MEDIA_ERROR: "mediaError",
      OTHER_ERROR: "otherError",
    };
    static isSupported = vi.fn(() => true);

    constructor(config) {
      this.config = config;
      this.handlers = new Map();
      this.attachMedia = vi.fn();
      this.loadSource = vi.fn();
      this.startLoad = vi.fn();
      this.recoverMediaError = vi.fn();
      this.swapAudioCodec = vi.fn();
      this.destroy = vi.fn();
      this.levels = [{}];
      this.liveSyncPosition = null;
      instances.push(this);
    }

    on(event, handler) {
      this.handlers.set(event, handler);
    }

    off(event) {
      this.handlers.delete(event);
    }

    emit(event, data = {}) {
      this.handlers.get(event)?.(event, data);
    }
  }

  return { FakeHls, instances };
}

function view(overrides = {}) {
  return {
    recordingId: "r1",
    playlistUrl: "/media/ann/r1/index.m3u8",
    title: "Night chef special",
    streamerLogin: "ann",
    thumbnailUrl: null,
    state: "saved",
    durationSec: 120,
    resumeSec: null,
    autoplay: false,
    statsOpen: false,
    chapters: [
      { startSeconds: 0, title: "Intro", game: "Food" },
      { startSeconds: 60, title: "Main course", game: "Food" },
      { startSeconds: 500, title: "Out of range", game: "Food" },
    ],
    ...overrides,
  };
}

function memoryStorage(initial = {}) {
  const values = new Map(Object.entries(initial));
  return {
    getItem: (k) => (values.has(k) ? values.get(k) : null),
    setItem: (k, v) => values.set(k, String(v)),
    values,
  };
}

function pointer(target, type, clientX) {
  target.dispatchEvent(new MouseEvent(type, { bubbles: true, clientX, button: 0 }));
}

function key(target, name) {
  const event = new KeyboardEvent("keydown", { key: name, bubbles: true, cancelable: true });
  target.dispatchEvent(event);
  return event;
}

describe("VideoPlayer.razor.js", () => {
  let media;
  let hls;
  let loadHls;
  let player;

  beforeEach(() => {
    vi.useFakeTimers();
    document.body.innerHTML = MARKUP;
    media = fakeMedia(hook("video"));
    hook("seek").getBoundingClientRect = () => ({ left: 0, width: 100, top: 0, height: 20 });
    hls = fakeHlsClass();
    loadHls = vi.fn(async () => hls.FakeHls);
    vi.stubGlobal("MediaSource", function MediaSource() {});
  });

  afterEach(() => {
    player?.dispose();
    player = null;
    storage = null;
    vi.useRealTimers();
    vi.unstubAllGlobals();
    document.body.replaceChildren();
  });

  let dotNet;
  let fetch;
  let storage;
  const progressCalls = () => fetch.mock.calls.filter(([url]) => /\/progress$/.test(url));

  async function start(initial = view(), options = {}) {
    dotNet = { invokeMethodAsync: vi.fn(() => Promise.resolve()) };
    fetch = vi.fn((url) => {
      const timelineMatch = typeof url === "string" && url.match(/\/api\/recordings\/([^/]+)\/timeline$/);
      if (timelineMatch) {
        const recordingId = decodeURIComponent(timelineMatch[1]);
        return Promise.resolve({
          ok: true,
          status: 200,
          json: () => Promise.resolve({
            v: 1,
            recordingId,
            state: "complete",
            mediaDurationSec: 0,
            wallDurationSec: 0,
            pieces: [],
            mediaGaps: [],
          }),
        });
      }
      return Promise.resolve({ status: 204 });
    });
    storage ??= memoryStorage();
    player = createPlayer(document.querySelector("[data-sk-player]"), { loadHls, dotNet, fetch, storage, ...options });
    await player.load(initial);
    return player;
  }

  describe("end card and autoplay", () => {
    const offer = (id, title = `Title ${id}`) => ({
      id, title, streamer: "Ann", date: "Dec 28", thumbnailUrl: null, href: `/r/ann/${id}?autoplay=1`,
    });
    const next = (id) => ({ next: offer(id), suggestions: [] });
    const suggest = (...ids) => ({ next: null, suggestions: ids.map((id) => offer(id)) });
    const HOUR = 60 * 60 * 1000;
    let followed;
    let circuitUp;
    let router;

    beforeEach(() => {
      followed = [];
      circuitUp = true;
      // Stands in for Blazor's router: a document listener that takes over same-origin links.
      router = (event) => {
        const link = event.target.closest?.("a[href]");
        if (!link) return;
        event.preventDefault();
        followed.push(link.getAttribute("href"));
      };
      document.addEventListener("click", router);
    });

    afterEach(() => document.removeEventListener("click", router));

    async function open(overrides = {}, options = {}) {
      await start(view({ upNext: next("r2"), ...overrides }), { circuitUp: () => circuitUp, ...options });
      media.metadata(120);
    }

    function end() {
      media.currentTime = media.duration;
      media.ended = true;
      media.paused = true;
      hook("video").dispatchEvent(new Event("ended"));
    }

    const card = () => hook("end-card");
    const counting = () => card().hasAttribute("data-counting");
    const offered = () => [...hook("end-suggestions").querySelectorAll("a")].map((a) => a.dataset.recordingId);

    it("counts down for ten seconds and then follows the next recording's link", async () => {
      await open();
      expect(card().hidden).toBe(true);
      end();

      expect(card().hidden).toBe(false);
      expect(hook("end-next").textContent).toContain("Title r2");
      expect(hook("end-next").textContent).toContain("Dec 28");
      expect(hook("end-count").textContent).toBe("Starts in 10 s");
      expect(hook("center").hidden).toBe(true);
      vi.advanceTimersByTime(9_999);
      expect(followed).toEqual([]);
      vi.advanceTimersByTime(1);
      expect(followed).toEqual(["/r/ann/r2?autoplay=1"]);
      vi.advanceTimersByTime(60_000);
      expect(followed).toHaveLength(1);
    });

    it("announces the countdown once and never moves focus to the card", async () => {
      await open();
      hook("play").focus();
      end();
      const announced = hook("end-status").textContent;
      expect(announced).toBe("Up next: Title r2. Starts in 10 seconds.");
      vi.advanceTimersByTime(5_000);

      expect(hook("end-count").textContent).toBe("Starts in 5 s");
      expect(hook("end-status").textContent).toBe(announced);
      expect(document.activeElement).toBe(hook("play"));
    });

    it("plays now without waiting", async () => {
      await open();
      end();
      hook("end-play").click();
      vi.advanceTimersByTime(20_000);

      expect(followed).toEqual(["/r/ann/r2?autoplay=1"]);
    });

    it("cancels into a suggestion beside Replay, keeping keyboard focus on the card", async () => {
      await open();
      end();
      hook("end-cancel").focus();
      hook("end-cancel").click();
      vi.advanceTimersByTime(60_000);

      expect(followed).toEqual([]);
      expect(card().hidden).toBe(false);
      expect(hook("end-cancel").hidden).toBe(true);
      expect(hook("end-play").hidden).toBe(false);
      expect(hook("end-replay").hidden).toBe(false);
      expect(document.activeElement).toBe(hook("end-play"));
    });

    it("replays from the start and closes the card", async () => {
      await open();
      end();
      media.ended = false;
      hook("end-replay").click();
      hook("video").dispatchEvent(new Event("playing"));
      vi.advanceTimersByTime(60_000);

      expect(card().hidden).toBe(true);
      expect(followed).toEqual([]);
    });

    it.each([
      ["seeking", () => hook("video").dispatchEvent(new Event("seeking"))],
      ["opening the library", () => document.body.insertAdjacentHTML("beforeend", '<div data-drawer="expanded"></div>')],
      ["searching", () => {
        document.body.insertAdjacentHTML("beforeend", "<input data-search-input>");
        document.querySelector("[data-search-input]").focus();
      }],
      ["opening a dialog", () => document.body.insertAdjacentHTML("beforeend", '<div role="dialog"></div>')],
      ["turning autoplay off", () => hook("autoplay").click()],
    ])("stops the countdown on %s and leaves the card", async (_, act) => {
      await open();
      end();
      vi.advanceTimersByTime(3_000);
      act();
      vi.advanceTimersByTime(60_000);

      expect(counting()).toBe(false);
      expect(card().hidden).toBe(false);
      expect(followed).toEqual([]);
    });

    it("carries on when the viewer only moves the mouse or scrolls, or had the library open already", async () => {
      document.body.insertAdjacentHTML("beforeend", '<div data-drawer="expanded"></div>');
      await open();
      end();
      document.dispatchEvent(new Event("pointermove", { bubbles: true }));
      document.dispatchEvent(new Event("scroll"));
      document.dispatchEvent(new Event("wheel"));
      vi.advanceTimersByTime(10_000);

      expect(followed).toHaveLength(1);
    });

    it("shows the card without a countdown when autoplay is off, and remembers the choice", async () => {
      await open();
      expect(hook("autoplay").getAttribute("aria-checked")).toBe("true");
      hook("autoplay").click();
      hook("speed-menu").querySelector("button")?.click();

      expect(hook("autoplay").getAttribute("aria-checked")).toBe("false");
      expect(JSON.parse(storage.values.get("sk-player")).autoplay).toBe(false);
      end();
      vi.advanceTimersByTime(60_000);
      expect(card().hidden).toBe(false);
      expect(hook("end-play").hidden).toBe(false);
      expect(followed).toEqual([]);
    });

    it("waits once there has been no input for four hours, counted across recordings", async () => {
      await open();
      vi.advanceTimersByTime(3 * HOUR);
      await player.load(view({ recordingId: "r2", upNext: next("r3") }));
      media.metadata(120);
      vi.advanceTimersByTime(HOUR);
      end();

      expect(card().hidden).toBe(false);
      expect(counting()).toBe(false);
    });

    it.each(["pointerdown", "touchstart", "keydown"])("counts %s as input", async (type) => {
      await open();
      vi.advanceTimersByTime(3 * HOUR);
      document.body.dispatchEvent(type === "keydown"
        ? new KeyboardEvent(type, { key: "Shift", bubbles: true })
        : new Event(type, { bubbles: true }));
      vi.advanceTimersByTime(3 * HOUR);
      end();

      expect(counting()).toBe(true);
    });

    it("suggests recordings when there is no next one, and starts none of them", async () => {
      await open({ upNext: suggest("a", "b", "c") });
      end();
      vi.advanceTimersByTime(60_000);

      expect(offered()).toEqual(["a", "b", "c"]);
      expect(hook("end-play").hidden).toBe(true);
      expect(hook("end-library").hidden).toBe(true);
      expect(followed).toEqual([]);
      hook("end-suggestions").querySelector("a").click();
      expect(followed).toEqual(["/r/ann/a?autoplay=1"]);
    });

    it("says so and offers the library when everything has been seen", async () => {
      await open({ upNext: suggest() });
      end();

      expect(hook("end-heading").textContent).toBe("You\u2019ve seen everything");
      expect(hook("end-library").hidden).toBe(false);
    });

    it("puts a recording that arrives during the suggestions first, without a countdown", async () => {
      await open({ upNext: suggest("a", "b") });
      end();
      player.setUpNext("r1", next("live"));
      vi.advanceTimersByTime(60_000);

      expect(hook("end-next").textContent).toContain("Title live");
      expect(offered()).toEqual(["a", "b"]);
      expect(hook("end-status").textContent).toBe("Up next: Title live.");
      expect(followed).toEqual([]);
    });

    it("restarts the countdown when the next recording is replaced", async () => {
      await open();
      end();
      vi.advanceTimersByTime(8_000);
      player.setUpNext("r1", next("r3"));
      vi.advanceTimersByTime(9_000);
      expect(followed).toEqual([]);
      vi.advanceTimersByTime(1_000);

      expect(followed).toEqual(["/r/ann/r3?autoplay=1"]);
    });

    it("keeps counting when the same next recording is only redrawn, and stops when it goes", async () => {
      await open();
      end();
      vi.advanceTimersByTime(8_000);
      player.setUpNext("r1", { next: offer("r2", "Renamed"), suggestions: [] });
      expect(hook("end-next").textContent).toContain("Renamed");
      expect(hook("end-count").textContent).toBe("Starts in 2 s");
      player.setUpNext("r1", suggest("a"));
      vi.advanceTimersByTime(60_000);

      expect(followed).toEqual([]);
      expect(offered()).toEqual(["a"]);
    });

    it("ignores an answer that belongs to another recording", async () => {
      await open();
      end();
      player.setUpNext("other", next("r9"));

      expect(hook("end-next").textContent).toContain("Title r2");
    });

    it("starts nothing while the connection is down, and lets links load the page", async () => {
      await open();
      end();
      circuitUp = false;
      const pressed = vi.spyOn(hook("end-play"), "click");
      vi.advanceTimersByTime(60_000);
      expect(pressed).not.toHaveBeenCalled(); // following the link would load the page
      expect(followed).toEqual([]);
      expect(card().hidden).toBe(false);

      // The click never reaches the router, and its default (a page load) is left alone.
      const click = new MouseEvent("click", { bubbles: true, cancelable: true });
      hook("end-play").dispatchEvent(click);
      expect(followed).toEqual([]);
      expect(click.defaultPrevented).toBe(false);
    });

    it("keeps the handover when Play now has to load the page, and only for that load", async () => {
      await open({ audioOnlyUrl: "/media/ann/r1/audio/index.m3u8" });
      hook("audio-only").click();
      await vi.runAllTicks();
      media.metadata(120);
      circuitUp = false;
      end();
      hook("end-play").dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true }));

      // The next page: a new player whose first load is the recording up next.
      const opened = { recordingId: "r2", state: "recording", audioOnlyUrl: "/media/ann/r2/audio/index.m3u8" };
      player.dispose();
      await start(view(opened));
      expect(hook("audio-only").getAttribute("aria-pressed")).toBe("true");
      expect(openedAt()).toBe(0);

      // A reload of that page is an ordinary open.
      player.dispose();
      await start(view(opened));
      expect(hook("audio-only").getAttribute("aria-pressed")).toBe("false");
      expect(openedAt()).toBe(290);
    });

    it("leaves iPhone fullscreen so the card can be seen", async () => {
      await open();
      hook("video").webkitDisplayingFullscreen = true;
      hook("video").webkitExitFullscreen = vi.fn();
      end();

      expect(hook("video").webkitExitFullscreen).toHaveBeenCalledOnce();
    });

    async function handOver(overrides) {
      end();
      vi.advanceTimersByTime(10_000);
      await player.load(view({ recordingId: "r2", autoplay: true, playlistUrl: "/media/ann/r2/index.m3u8", ...overrides }));
      await vi.runAllTicks();
    }

    /** Where playback stands once the open live source is ready, with its edge at 290 s. */
    function openedAt() {
      hls.instances.at(-1).liveSyncPosition = 290;
      media.seekableEnd = 300;
      media.metadata(300);
      return media.currentTime;
    }

    it("opens a recording in progress at its beginning after a handover, not at the live edge", async () => {
      await open();
      await handOver({ state: "recording" });
      expect(openedAt()).toBe(0);
      expect(card().hidden).toBe(true);
    });

    it("resumes a recording in progress that has a position, and a plain selection opens it live", async () => {
      await open();
      await handOver({ state: "recording", resumeSec: 40 });
      expect(openedAt()).toBe(40);

      await player.load(view({ recordingId: "r3", state: "recording", autoplay: true }));
      await vi.runAllTicks();
      expect(openedAt()).toBe(290);
    });

    it("carries audio-only mode through a handover when the next recording offers it", async () => {
      await open({ audioOnlyUrl: "/media/ann/r1/audio/index.m3u8" });
      hook("audio-only").click();
      await vi.runAllTicks();
      media.metadata(120);
      await handOver({ audioOnlyUrl: "/media/ann/r2/audio/index.m3u8" });

      expect(hook("audio-only").getAttribute("aria-pressed")).toBe("true");
      expect(hls.instances.at(-1).loadSource).toHaveBeenCalledWith("/media/ann/r2/audio/index.m3u8");
    });

    it("plays the next recording as video when it has no audio-only rendition", async () => {
      await open({ audioOnlyUrl: "/media/ann/r1/audio/index.m3u8" });
      hook("audio-only").click();
      await vi.runAllTicks();
      media.metadata(120);
      await handOver({ audioOnlyUrl: null });

      expect(hook("audio-only").getAttribute("aria-pressed")).toBe("false");
      expect(hls.instances.at(-1).loadSource).toHaveBeenCalledWith("/media/ann/r2/index.m3u8");
    });

    it("stays paused with Play showing when the browser refuses playback", async () => {
      await open();
      hook("video").play.mockImplementation(() => Promise.reject(new DOMException("no", "NotAllowedError")));
      await handOver();
      media.metadata(120);
      await vi.runAllTicks();

      expect(media.paused).toBe(true);
      expect(hook("center").hidden).toBe(false);
    });

    it.each([[0, 1], [4 * HOUR, 0]])(
      "closes when the recording reopens; idle for %i ms it plays on %i time(s)", async (idle, plays) => {
        await open({ state: "saved" });
        end();
        vi.advanceTimersByTime(1_000);
        hook("end-cancel").click();
        vi.advanceTimersByTime(idle);
        hook("video").play.mockClear();

        player.update(view({ state: "recording", upNext: next("r2") }));
        await vi.runAllTicks();
        media.ended = false;
        media.metadata(180);

        expect(card().hidden).toBe(true);
        expect(media.currentTime).toBe(120);
        expect(hook("video").play).toHaveBeenCalledTimes(plays);
        expect(followed).toEqual([]);
      });
  });

  describe("engine and source", () => {
    it("lazily loads hls.js once with the contract config and does not autoplay without an intent", async () => {
      await start();

      expect(loadHls).toHaveBeenCalledOnce();
      const [instance] = hls.instances;
      expect(instance.config).toEqual({
        enableWorker: true,
        lowLatencyMode: false,
        backBufferLength: 90,
        liveSyncDurationCount: 1,
        liveMaxLatencyDurationCount: Infinity,
        maxLiveSyncPlaybackRate: 1,
        maxBufferLength: 60,
        playlistLoadPolicy: {
          default: {
            maxTimeToFirstByteMs: 30000,
            maxLoadTimeMs: 30000,
            timeoutRetry: { maxNumRetry: 2, retryDelayMs: 0, maxRetryDelayMs: 0 },
            errorRetry: { maxNumRetry: 2, retryDelayMs: 1000, maxRetryDelayMs: 8000 },
          },
        },
      });
      // Buffer ceilings, per-type load timeouts, and legacy retry keys stay at hls.js defaults.
      for (const key of [
        "maxMaxBufferLength", "maxBufferSize", "levelLoadingTimeOut",
        "manifestLoadingTimeOut", "fragLoadingTimeOut",
        "levelLoadingMaxRetry", "manifestLoadingMaxRetry", "fragLoadingMaxRetry",
      ]) {
        expect(HLS_CONFIG).not.toHaveProperty(key);
      }
      expect(HLS_CONFIG.liveSyncDurationCount).toBe(1);
      expect(instance.attachMedia).toHaveBeenCalledWith(hook("video"));
      expect(instance.loadSource).toHaveBeenCalledWith("/media/ann/r1/index.m3u8");
      expect(hook("video").play).not.toHaveBeenCalled();
      expect(hook("title").textContent).toBe("Night chef special");
      expect(hook("streamer").textContent).toBe("ann");
    });

    it("falls back to native HLS without importing hls.js", async () => {
      vi.unstubAllGlobals();
      media.canPlay = "maybe";

      await start();

      expect(loadHls).not.toHaveBeenCalled();
      expect(hook("video").getAttribute("src")).toBe("/media/ann/r1/index.m3u8");
      expect(hook("overlay").hidden).toBe(true);
    });

    it("explains an unsupported browser without offering Retry", async () => {
      vi.unstubAllGlobals();

      await start();

      expect(hook("overlay").hidden).toBe(false);
      expect(hook("overlay-message").textContent).toMatch(/can.t play/i);
      expect(hook("retry").hidden).toBe(true);
    });

    it("swaps the source for a new recording and releases the old engine", async () => {
      await start();
      const [first] = hls.instances;

      await player.load(view({ recordingId: "r2", playlistUrl: "/media/ann/r2/index.m3u8", title: "Second" }));

      expect(first.destroy).toHaveBeenCalledOnce();
      expect(hls.instances).toHaveLength(2);
      expect(hls.instances[1].loadSource).toHaveBeenCalledWith("/media/ann/r2/index.m3u8");
      expect(hook("title").textContent).toBe("Second");
      expect(loadHls).toHaveBeenCalledOnce();
    });

    it("names the recording it holds in the same task that resets the seek bar", async () => {
      await start();
      const root = document.querySelector("[data-sk-player]");
      media.metadata(120);
      expect(root.dataset.skRecording).toBe("r1");
      expect(hook("seek").getAttribute("aria-disabled")).toBe("false");
      // hls.js's destroy detaches the media: it drops src and calls load(), which resets
      // readyState synchronously (HTML media load algorithm).
      hls.instances[0].destroy.mockImplementation(() => {
        media.readyState = 0;
        media.duration = NaN;
      });

      // Not awaited: a reader that sees the new id must never see the old recording's
      // enabled seek bar, so a journey can wait for this recording's seek bar.
      const loading = player.load(view({ recordingId: "r2", playlistUrl: "/media/ann/r2/index.m3u8" }));

      expect(root.dataset.skRecording).toBe("r2");
      expect(hook("seek").getAttribute("aria-disabled")).toBe("true");
      await loading;
    });

    it("updates the same recording without resetting playback", async () => {
      await start();
      media.metadata(120);
      media.time(42);

      player.update(view({ title: "Renamed", state: "partial" }));

      expect(hook("title").textContent).toBe("Renamed");
      expect(hls.instances).toHaveLength(1);
      expect(hls.instances[0].destroy).not.toHaveBeenCalled();
      expect(media.seeks).toEqual([]);
      expect(hook("chip").textContent).toContain("Partial");
      // StatusChip's hooks and glyph (IslandIconTests pins the copy to StatusChip.razor).
      const chip = hook("chip").querySelector("[data-status]");
      expect(chip.dataset.status).toBe("partial");
      expect(chip.dataset.statusIcon).toBe("warning");
      expect(chip.querySelector("svg").dataset.icon).toBe("Warning");
    });

    it("starts finished recordings at their resume position", async () => {
      await start(view({ resumeSec: 30 }));
      media.metadata(120);

      expect(media.seeks).toEqual([30]);
    });

    it("answers a playhead request with where it is, before metadata and paused", async () => {
      await start(view({ resumeSec: 30 }));
      const playheads = [];
      document.addEventListener("sk:playhead", (event) => playheads.push(event.detail));

      document.dispatchEvent(new CustomEvent("sk:playhead-request"));
      expect(playheads).toEqual([expect.objectContaining({ recordingId: "r1", time: 30, paused: true })]);

      media.metadata(120);
      playheads.length = 0;
      document.dispatchEvent(new CustomEvent("sk:playhead-request"));
      expect(playheads).toEqual([expect.objectContaining({ recordingId: "r1", time: 30, paused: true })]);
    });

    it("releases the engine and its listeners on dispose", async () => {
      await start();
      const [instance] = hls.instances;

      player.dispose();
      player = null;
      hook("play").click();

      expect(instance.destroy).toHaveBeenCalledOnce();
      expect(hook("video").play).not.toHaveBeenCalled();
    });

    it("ignores a load that finishes after a newer one", async () => {
      let release;
      loadHls = vi.fn(() => new Promise((resolve) => (release = () => resolve(hls.FakeHls))));
      player = createPlayer(document.querySelector("[data-sk-player]"), { loadHls });

      const first = player.load(view());
      const second = player.load(view({ recordingId: "r2", playlistUrl: "/two.m3u8" }));
      release();
      await Promise.all([first, second]);

      expect(hls.instances.map((i) => i.loadSource.mock.calls[0][0])).toEqual(["/two.m3u8"]);
    });

    it("toggles the player-owned stats button and persists through .NET", async () => {
      const dotNet = { invokeMethodAsync: vi.fn(async () => {}) };
      const root = document.querySelector("[data-sk-player]");
      const announced = [];
      root.addEventListener("sk:stats-open", (event) => announced.push(event.detail.open));
      player = createPlayer(root, { loadHls, dotNet });
      await player.load(view());

      expect(hook("stats").getAttribute("aria-pressed")).toBe("false");

      hook("stats").click();
      expect(hook("stats").getAttribute("aria-pressed")).toBe("true");
      expect(dotNet.invokeMethodAsync).toHaveBeenCalledWith("SetStatsOpen", true);

      hook("stats").click();
      expect(hook("stats").getAttribute("aria-pressed")).toBe("false");
      expect(dotNet.invokeMethodAsync).toHaveBeenCalledWith("SetStatsOpen", false);
      expect(announced).toEqual([true, false]);

      document.dispatchEvent(new CustomEvent("sk:stats-state", {
        detail: { open: true },
        bubbles: true,
      }));
      expect(hook("stats").getAttribute("aria-pressed")).toBe("true");
      expect(dotNet.invokeMethodAsync).toHaveBeenCalledTimes(2);
    });
  });

  describe("controls", () => {
    it("swaps the inline Material Rounded glyphs with the play and mute state", async () => {
      await start();
      const glyph = (name) => hook(name).querySelector("svg");
      // The DOM re-serialises the copied markup, so compare against it parsed the same way.
      const parsed = (name) => {
        const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
        svg.innerHTML = ICONS[name];
        return svg.innerHTML;
      };

      hook("center").click();
      expect(glyph("play").dataset.icon).toBe("Pause");
      expect(glyph("play").innerHTML).toBe(parsed("Pause"));

      hook("play").click();
      expect(glyph("play").dataset.icon).toBe("PlayArrow");
      expect(glyph("play").innerHTML).toBe(parsed("PlayArrow"));

      hook("mute").click();
      expect(glyph("mute").dataset.icon).toBe("VolumeOff");
      expect(glyph("mute").innerHTML).toBe(parsed("VolumeOff"));
    });

    describe("chat toggle", () => {
      const announce = (detail) =>
        document.dispatchEvent(new CustomEvent("sk:chat", { detail }));

      it("stays hidden while the recording has no chat pane", async () => {
        await start();

        expect(hook("chat").hidden).toBe(true);
      });

      it("shows when a chat pane announces itself and mirrors its open state", async () => {
        await start();

        announce({ available: true, open: false });
        expect(hook("chat").hidden).toBe(false);
        expect(hook("chat").getAttribute("aria-pressed")).toBe("false");

        announce({ available: true, open: true });
        expect(hook("chat").getAttribute("aria-pressed")).toBe("true");

        announce({ available: false, open: false });
        expect(hook("chat").hidden).toBe(true);
      });

      it("picks up a chat pane already in the page when it loads", async () => {
        document.body.insertAdjacentHTML("beforeend", '<aside data-sk-chat data-open="true"></aside>');

        await start();

        expect(hook("chat").hidden).toBe(false);
        expect(hook("chat").getAttribute("aria-pressed")).toBe("true");
      });

      it("asks the chat pane to toggle, the same request as the C shortcut", async () => {
        await start();
        announce({ available: true, open: false });
        const requests = vi.fn();
        document.addEventListener("sk:chat-toggle", requests);

        hook("chat").click();

        expect(requests).toHaveBeenCalledOnce();
        document.removeEventListener("sk:chat-toggle", requests);
      });
    });

    it("plays and pauses from the control bar and the centre button", async () => {
      await start();

      hook("center").click();
      expect(hook("video").play).toHaveBeenCalledOnce();
      expect(hook("play").getAttribute("aria-label")).toBe("Pause");
      expect(hook("center").hidden).toBe(true);
      expect(document.activeElement).toBe(hook("play"));

      hook("play").click();
      expect(hook("video").pause).toHaveBeenCalledOnce();
      expect(hook("play").getAttribute("aria-label")).toBe("Play");
      expect(hook("center").hidden).toBe(false);
    });

    it("shows Play after switching away from a playing recording", async () => {
      await start();
      media.metadata(120);
      // hls.js attached a MediaSource URL; the old engine is torn down from it.
      hook("video").setAttribute("src", "blob:first");
      hook("center").click();
      expect(hook("play").getAttribute("aria-label")).toBe("Pause");
      expect(hook("center").hidden).toBe(true);

      await player.load(view({ recordingId: "r2", playlistUrl: "/media/ann/r2/index.m3u8" }));

      expect(hook("play").getAttribute("aria-label")).toBe("Play");
      expect(hook("play").querySelector("svg").dataset.icon).toBe("PlayArrow");
      expect(hook("center").hidden).toBe(false);
      expect(hook("center").querySelector("svg").dataset.icon).toBe("PlayArrow");
    });

    describe("selection autoplay", () => {
      it("autoplays a finished recording at its resume position", async () => {
        await start(view({ resumeSec: 42, autoplay: true }));

        media.metadata(600);

        expect(hook("video").currentTime).toBe(42);
        expect(hook("video").play).toHaveBeenCalledOnce();
        expect(hook("play").getAttribute("aria-label")).toBe("Pause");
        expect(hook("center").hidden).toBe(true);
      });

      it("autoplays a finished recording from the start without a resume position", async () => {
        await start(view({ autoplay: true }));

        media.metadata(120);

        expect(hook("video").currentTime).toBe(0);
        expect(hook("video").play).toHaveBeenCalledOnce();
        expect(hook("play").getAttribute("aria-label")).toBe("Pause");
      });

      it("autoplays a live capture at the live sync position, following", async () => {
        await start(view({ state: "recording", autoplay: true }));
        const [instance] = hls.instances;
        media.seekableEnd = 60;
        instance.liveSyncPosition = 48;

        media.metadata(60);

        expect(hook("video").currentTime).toBe(48);
        expect(hook("video").play).toHaveBeenCalledOnce();
        expect(hook("live").classList.contains("at-edge")).toBe(true);

        // Following the edge writes no progress, as before.
        media.seekableEnd = 90;
        instance.liveSyncPosition = 78;
        media.metadata(90);
        media.time(50);
        expect(hook("video").currentTime).toBe(78);
        vi.advanceTimersByTime(60_000);
        window.dispatchEvent(new Event("pagehide"));
        expect(dotNet.invokeMethodAsync).not.toHaveBeenCalled();
        expect(progressCalls()).toHaveLength(0);
      });

      it("leaves the paused UI when the browser rejects play", async () => {
        await start(view({ resumeSec: 42, autoplay: true }));
        hook("video").play.mockImplementationOnce(() =>
          Promise.reject(new DOMException("blocked", "NotAllowedError")));

        media.metadata(600);
        await Promise.resolve();

        expect(hook("video").currentTime).toBe(42);
        expect(hook("video").play).toHaveBeenCalledOnce();
        expect(hook("play").getAttribute("aria-label")).toBe("Play");
        expect(hook("play").querySelector("svg").dataset.icon).toBe("PlayArrow");
        expect(hook("center").hidden).toBe(false);
        expect(hook("center").getAttribute("aria-label")).toBe("Play");
        expect(hook("overlay").hidden).toBe(true);
      });

      it("shows Play when a selection after a playing recording is rejected", async () => {
        await start();
        media.metadata(120);
        hook("video").setAttribute("src", "blob:first");
        hook("center").click();
        expect(hook("play").getAttribute("aria-label")).toBe("Pause");
        hook("video").play.mockImplementationOnce(() =>
          Promise.reject(new DOMException("blocked", "NotAllowedError")));

        await player.load(view({
          recordingId: "r2",
          playlistUrl: "/media/ann/r2/index.m3u8",
          autoplay: true,
        }));
        media.metadata(120);
        await Promise.resolve();

        expect(hook("play").getAttribute("aria-label")).toBe("Play");
        expect(hook("play").querySelector("svg").dataset.icon).toBe("PlayArrow");
        expect(hook("center").hidden).toBe(false);
        expect(hook("center").querySelector("svg").dataset.icon).toBe("PlayArrow");
        expect(hook("overlay").hidden).toBe(true);
      });
    });

    describe("repeat selection", () => {
      it("starts a paused recording without reloading the source", async () => {
        await start();
        media.metadata(120);
        const instances = hls.instances.length;

        player.play();

        expect(hook("video").play).toHaveBeenCalledOnce();
        expect(hls.instances).toHaveLength(instances);
        expect(hook("play").getAttribute("aria-label")).toBe("Pause");
      });

      it("waits for metadata before playing", async () => {
        await start();

        player.play();
        expect(hook("video").play).not.toHaveBeenCalled();

        media.metadata(120);
        expect(hook("video").play).toHaveBeenCalledOnce();
      });

      it("replays an ended recording from the start", async () => {
        await start();
        media.metadata(120);
        media.ended = true;
        media.currentTime = 120;
        hook("video").dispatchEvent(new Event("ended"));

        player.play();

        expect(media.seeks).toContain(0);
        expect(hook("video").play).toHaveBeenCalled();
      });
    });

    it("shows replay when ended and restarts from zero", async () => {
      await start();
      media.metadata(120);
      media.ended = true;
      media.currentTime = 120;
      hook("video").dispatchEvent(new Event("ended"));

      expect(hook("center").querySelector("svg").dataset.icon).toBe("Replay");
      hook("center").click();

      expect(media.seeks).toContain(0);
      expect(hook("video").play).toHaveBeenCalled();
    });

    it("skips 10 seconds within bounds once metadata exists", async () => {
      await start();
      expect(hook("back").disabled).toBe(true);

      media.metadata(120);
      media.time(5);
      expect(hook("back").disabled).toBe(false);

      hook("back").click();
      expect(media.currentTime).toBe(0);
      media.currentTime = 115;
      hook("forward").click();
      expect(media.currentTime).toBe(120);
    });

    it("mutes and changes volume with the slider", async () => {
      await start();
      const slider = hook("volume");

      hook("mute").click();
      expect(hook("video").muted).toBe(true);
      expect(hook("mute").getAttribute("aria-label")).toBe("Unmute");

      // Lowering the volume keeps it muted; only raising it above 0 unmutes.
      key(slider, "ArrowLeft");
      expect(hook("video").volume).toBeCloseTo(0.95);
      expect(hook("video").muted).toBe(true);
      expect(slider.getAttribute("aria-valuenow")).toBe("95");
      key(slider, "ArrowRight");
      expect(hook("video").muted).toBe(false);

      for (let i = 0; i < 25; i++) key(slider, "ArrowLeft");
      expect(hook("video").volume).toBe(0);
      expect(slider.getAttribute("aria-valuenow")).toBe("0");

      key(slider, "ArrowRight");
      expect(hook("video").volume).toBeCloseTo(0.05);
      expect(hook("video").muted).toBe(false);
    });

    it("shows the current and total timecode", async () => {
      await start();
      media.metadata(3733);
      media.time(62);

      expect(hook("current").textContent).toBe("1:02");
      expect(hook("duration").textContent).toBe("1:02:13");
    });

    it("chooses a playback speed from the menu", async () => {
      await start();

      hook("speed").click();
      expect(hook("speed-menu").hidden).toBe(false);
      expect(hook("speed").getAttribute("aria-expanded")).toBe("true");

      hook("speed-menu").querySelector('[data-rate="1.5"]').click();

      expect(hook("video").playbackRate).toBe(1.5);
      expect(hook("speed").textContent).toBe("1.5×");
      expect(hook("speed-menu").hidden).toBe(true);
      expect(hook("speed-menu").querySelector('[data-rate="1.5"]').getAttribute("aria-checked")).toBe("true");
      expect(hook("speed-menu").querySelector('[data-rate="1"]').getAttribute("aria-checked")).toBe("false");
    });

    it("closes the speed menu with Escape and returns focus", async () => {
      await start();
      hook("speed").click();

      key(hook("speed-menu").querySelector('[data-rate="2"]'), "Escape");

      expect(hook("speed-menu").hidden).toBe(true);
      expect(document.activeElement).toBe(hook("speed"));
    });
  });

  describe("seek bar", () => {
    it("is a disabled slider until metadata, then exposes value semantics", async () => {
      await start();
      expect(hook("seek").getAttribute("aria-disabled")).toBe("true");

      media.metadata(3733);
      media.time(62);

      expect(hook("seek").getAttribute("aria-disabled")).toBe("false");
      expect(hook("seek").getAttribute("aria-valuemax")).toBe("3733");
      expect(hook("seek").getAttribute("aria-valuenow")).toBe("62");
      expect(hook("seek").getAttribute("aria-valuetext")).toBe("1:02 of 1:02:13");
    });

    it("previews while dragging and seeks once on release", async () => {
      await start();
      media.metadata(100);

      pointer(hook("seek"), "pointerdown", 20);
      pointer(hook("seek"), "pointermove", 40);
      pointer(hook("seek"), "pointermove", 60);
      expect(media.seeks).toEqual([]);
      expect(hook("played").style.width).toBe("60%");

      pointer(hook("seek"), "pointerup", 60);
      expect(media.seeks).toEqual([60]);
    });

    it("moves 5 seconds with the arrows and jumps with Home and End", async () => {
      await start();
      media.metadata(100);
      media.time(50);

      expect(key(hook("seek"), "ArrowRight").defaultPrevented).toBe(true);
      expect(media.currentTime).toBe(55);
      key(hook("seek"), "ArrowLeft");
      key(hook("seek"), "ArrowLeft");
      expect(media.currentTime).toBe(45);
      key(hook("seek"), "End");
      expect(media.currentTime).toBe(100);
      key(hook("seek"), "Home");
      expect(media.currentTime).toBe(0);
    });

    it("draws valid chapter ticks, names the current chapter, and previews one on hover", async () => {
      await start();
      media.metadata(120);

      const ticks = hook("ticks").querySelectorAll(".tick");
      expect([...ticks].map((t) => t.style.left)).toEqual(["50%"]);

      expect(hook("chapter").hidden).toBe(false);
      expect(hook("chapter-title").textContent).toBe("Intro");

      media.time(75);
      expect(hook("chapter-title").textContent).toBe("Main course");

      pointer(hook("seek"), "pointermove", 75);
      expect(hook("hover-time").querySelector(".time").textContent).toBe("1:30");
      expect(hook("hover-time").querySelector(".chapter").textContent).toBe("Main course");
      pointer(hook("seek"), "pointermove", 25);
      expect(hook("hover-time").querySelector(".time").textContent).toBe("0:30");
      expect(hook("hover-time").querySelector(".chapter").textContent).toBe("Intro");
    });

    it("keeps the hover tooltip inside the seek bar", async () => {
      await start();
      media.metadata(120);
      const tip = hook("hover-time");
      Object.defineProperty(tip, "offsetWidth", { configurable: true, value: 80 });

      pointer(hook("seek"), "pointermove", 0);
      expect(tip.style.left).toBe("40px");

      pointer(hook("seek"), "pointermove", 100);
      expect(tip.style.left).toBe("60px");

      // A tooltip wider than the bar (a narrow player with a chapter title) centers instead
      // of claiming a negative offset; the CSS max-width keeps its box within the bar.
      Object.defineProperty(tip, "offsetWidth", { configurable: true, value: 300 });
      pointer(hook("seek"), "pointermove", 0);
      expect(tip.style.left).toBe("50px");
      pointer(hook("seek"), "pointermove", 100);
      expect(tip.style.left).toBe("50px");
    });

    it("hides the chapter readout before the first chapter", async () => {
      await start(view({ chapters: [{ startSeconds: 60, title: "Main course", game: "Food" }] }));
      media.metadata(120);

      expect(hook("chapter").hidden).toBe(true);

      media.time(90);
      expect(hook("chapter").hidden).toBe(false);
      expect(hook("chapter-title").textContent).toBe("Main course");

      media.time(10);
      expect(hook("chapter").hidden).toBe(true);
      expect(hook("chapter-title").textContent).toBe("");
    });

    it("keeps the server's chapter order within one whole second", async () => {
      // The server merges by whole second, automatic before custom (#461); a fractional
      // automatic position must not move it after a custom chapter in the same second.
      await start(view({
        chapters: [
          { startSeconds: 30.7, title: "Automatic", game: "Food" },
          { startSeconds: 30, title: "Custom", game: "" },
        ],
      }));
      media.metadata(120);

      media.time(31);
      expect(hook("chapter-title").textContent).toBe("Custom");
    });

    describe("custom chapters (#462)", () => {
      const custom = (startSeconds, title) => ({ startSeconds, title, game: "", custom: true });
      const popover = () => hook("chapter-popover");
      const input = () => hook("chapter-popover-input");
      const addCalls = () => dotNet.invokeMethodAsync.mock.calls.filter(([name]) => name === "AddChapter");
      const submit = () => popover().dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));

      async function startAdmin(overrides = {}) {
        await start(view({ canAddChapter: true, ...overrides }));
        media.metadata(7200);
      }

      it("draws custom ticks in the accent style and never one at 0:00", async () => {
        await start(view({
          chapters: [
            custom(0, "Cold open"),
            custom(0.6, "Still 0:00"),
            { startSeconds: 30, title: "Main", game: "Food" },
            custom(60, "Boss fight"),
          ],
        }));
        media.metadata(120);

        const ticks = [...hook("ticks").querySelectorAll(".tick")];
        expect(ticks.map((t) => [t.style.left, t.hasAttribute("data-chapter-custom")]))
          .toEqual([["25%", false], ["50%", true]]);

        // The title strip and the tooltip show the custom title alone, with no badge.
        media.time(65);
        expect(hook("chapter-title").textContent).toBe("Boss fight");
        pointer(hook("seek"), "pointermove", 60);
        expect(hook("hover-time").querySelector(".chapter").textContent).toBe("Boss fight");
      });

      it("hides the button and ignores B unless the payload allows adding", async () => {
        await start();
        media.metadata(120);

        expect(hook("add-chapter").hidden).toBe(true);
        // B is left alone entirely, so the key keeps any default it has.
        expect(key(document.body, "b").defaultPrevented).toBe(false);
        expect(popover().hidden).toBe(true);

        player.setCanAddChapter(true);
        expect(hook("add-chapter").hidden).toBe(false);
        player.setCanAddChapter(false);
        expect(hook("add-chapter").hidden).toBe(true);
      });

      it("B and the button pause, capture the floored second, and prefill a selected title", async () => {
        await startAdmin();
        media.time(5025.8);
        hook("video").play();

        key(document.body, "b");

        expect(hook("video").pause).toHaveBeenCalledOnce();
        expect(popover().hidden).toBe(false);
        expect(popover().getAttribute("role")).toBe("dialog");
        expect(hook("chapter-popover-time").textContent).toBe("1:23:45");
        expect(input().value).toBe("Chapter at 1:23:45");
        expect(document.activeElement).toBe(input());
        expect([input().selectionStart, input().selectionEnd]).toEqual([0, input().value.length]);

        // While it is open the player shortcuts stand down, including B itself.
        expect(key(input(), "k").defaultPrevented).toBe(false);
        expect(key(document.body, "b").defaultPrevented).toBe(false);

        hook("chapter-popover-cancel").click();
        expect(popover().hidden).toBe(true);
        expect(popover().hasAttribute("role")).toBe(false);
        hook("add-chapter").click();
        expect(popover().hidden).toBe(false);
      });

      it("Esc cancels and resumes playback that was playing", async () => {
        await startAdmin();
        media.time(30);
        hook("video").play();
        hook("add-chapter").click();
        hook("video").play.mockClear();

        const escape = key(input(), "Escape");

        expect(escape.defaultPrevented).toBe(true);
        expect(popover().hidden).toBe(true);
        expect(hook("video").play).toHaveBeenCalledOnce();
        expect(addCalls()).toEqual([]);
      });

      it("signing out closes an open popover without resuming playback", async () => {
        await startAdmin();
        media.time(30);
        hook("video").play();
        hook("add-chapter").click();
        hook("video").play.mockClear();

        player.setCanAddChapter(false);

        expect(popover().hidden).toBe(true);
        expect(hook("video").play).not.toHaveBeenCalled();
      });

      it("a cancel stays paused when playback was already paused", async () => {
        await startAdmin();
        media.time(30);
        hook("add-chapter").click();

        hook("chapter-popover-cancel").click();

        expect(hook("video").play).not.toHaveBeenCalled();
        expect(hook("video").pause).not.toHaveBeenCalled();
      });

      it("Enter saves the trimmed-by-server title at the captured second and resumes", async () => {
        await startAdmin();
        media.time(83.9);
        hook("video").play();
        hook("add-chapter").click();
        media.time(90); // the captured second does not follow a later playhead
        input().value = "Boss fight";
        hook("video").play.mockClear();
        dotNet.invokeMethodAsync.mockImplementation(async () => null);

        submit();
        await vi.waitFor(() => expect(popover().hidden).toBe(true));

        expect(addCalls()).toEqual([["AddChapter", "r1", 83, "Boss fight"]]);
        expect(hook("video").play).toHaveBeenCalledOnce();
      });

      it("a failed save stays open with the error and the typed title", async () => {
        await startAdmin();
        media.time(10);
        hook("add-chapter").click();
        input().value = "   ";
        dotNet.invokeMethodAsync.mockImplementation(async (name) =>
          name === "AddChapter" ? "Enter a title of 1 to 120 characters." : undefined);

        submit();
        await vi.waitFor(() => expect(hook("chapter-popover-error").hidden).toBe(false));

        expect(popover().hidden).toBe(false);
        expect(hook("chapter-popover-error").textContent).toBe("Enter a title of 1 to 120 characters.");
        expect(input().getAttribute("aria-invalid")).toBe("true");
        expect(input().value).toBe("   ");
        expect(input().disabled).toBe(false);
      });

      it("an undelivered save shows the generic failure", async () => {
        await startAdmin();
        media.time(10);
        hook("add-chapter").click();
        dotNet.invokeMethodAsync.mockImplementation(async (name) => {
          if (name === "AddChapter") throw new Error("circuit down");
        });

        submit();
        await vi.waitFor(() => expect(hook("chapter-popover-error").hidden).toBe(false));

        expect(hook("chapter-popover-error").textContent).toBe("Could not save the chapter. Try again.");
        expect(input().value).toBe("Chapter at 0:10");
      });

      it("a saved chapter arrives as an update: ticks and title strip change without a reload", async () => {
        await startAdmin({ chapters: [] });
        media.time(100);
        const loads = loadHls.mock.calls.length;

        player.update(view({ canAddChapter: true, chapters: [custom(90, "Boss fight")] }));

        expect([...hook("ticks").querySelectorAll(".tick[data-chapter-custom]")]).toHaveLength(1);
        expect(hook("chapter-title").textContent).toBe("Boss fight");
        expect(loadHls.mock.calls.length).toBe(loads);
      });

      it("renders inside the player root so fullscreen keeps it", async () => {
        await startAdmin();
        hook("add-chapter").click();

        expect(document.querySelector("[data-sk-player]").contains(popover())).toBe(true);
      });

      it("a new recording closes an open popover without resuming", async () => {
        await startAdmin();
        media.time(30);
        hook("video").play();
        hook("add-chapter").click();
        hook("video").play.mockClear();

        await player.load(view({ recordingId: "r2", canAddChapter: true }));

        expect(popover().hidden).toBe(true);
        expect(hook("video").play).not.toHaveBeenCalled();
        expect(addCalls()).toEqual([]);
      });
    });

    it("shows the buffered range around the playhead", async () => {
      await start();
      media.metadata(100);
      media.ranges = [[0, 10], [40, 70]];
      media.time(50);
      hook("video").dispatchEvent(new Event("progress"));

      expect(hook("buffered").style.width).toBe("70%");
      expect(hook("played").style.width).toBe("50%");
    });
  });

  describe("errors", () => {
    const fatal = (type, details = "x") => ({ fatal: true, type, details });

    it("retries fatal network errors after 1, 2 and 4 seconds, then shows the alert", async () => {
      await start();
      const [instance] = hls.instances;
      const { NETWORK_ERROR } = hls.FakeHls.ErrorTypes;

      for (const delay of [1000, 2000, 4000]) {
        instance.emit("hlsError", fatal(NETWORK_ERROR));
        vi.advanceTimersByTime(delay - 1);
        const before = instance.startLoad.mock.calls.length;
        vi.advanceTimersByTime(1);
        expect(instance.startLoad.mock.calls.length).toBe(before + 1);
      }
      expect(hook("overlay").hidden).toBe(true);

      instance.emit("hlsError", fatal(NETWORK_ERROR));
      expect(hook("overlay").hidden).toBe(false);
      expect(hook("retry").hidden).toBe(false);
      expect(document.activeElement).toBe(hook("retry"));
    });

    it("requests the playlist again when it never loaded", async () => {
      await start();
      const [instance] = hls.instances;
      instance.levels = [];

      instance.emit("hlsError", fatal(hls.FakeHls.ErrorTypes.NETWORK_ERROR, "manifestLoadError"));
      vi.advanceTimersByTime(1000);

      expect(instance.startLoad).not.toHaveBeenCalled();
      expect(instance.loadSource).toHaveBeenCalledTimes(2);
    });

    it("a loaded fragment resets the attempt count", async () => {
      await start();
      const [instance] = hls.instances;
      const { NETWORK_ERROR } = hls.FakeHls.ErrorTypes;

      for (let round = 0; round < 3; round++) {
        instance.emit("hlsError", fatal(NETWORK_ERROR));
        instance.emit("hlsError", fatal(NETWORK_ERROR));
        vi.runOnlyPendingTimers();
        instance.emit("hlsFragLoaded");
      }

      expect(hook("overlay").hidden).toBe(true);
    });

    it("recovers media errors twice, then swaps the audio codec, then shows the alert", async () => {
      await start();
      const [instance] = hls.instances;
      const { MEDIA_ERROR } = hls.FakeHls.ErrorTypes;

      instance.emit("hlsError", fatal(MEDIA_ERROR));
      instance.emit("hlsError", fatal(MEDIA_ERROR));
      expect(instance.recoverMediaError).toHaveBeenCalledTimes(2);
      expect(instance.swapAudioCodec).not.toHaveBeenCalled();

      instance.emit("hlsError", fatal(MEDIA_ERROR));
      expect(instance.swapAudioCodec).toHaveBeenCalledOnce();
      expect(hook("overlay").hidden).toBe(true);

      instance.emit("hlsError", fatal(MEDIA_ERROR));
      expect(hook("overlay").hidden).toBe(false);
    });

    it("Retry before playback starts keeps the resume position", async () => {
      await start(view({ resumeSec: 30 }));
      hls.instances[0].emit("hlsError", fatal(hls.FakeHls.ErrorTypes.OTHER_ERROR));

      hook("retry").click();
      await vi.runAllTimersAsync();
      media.metadata(100);

      expect(media.seeks.at(-1)).toBe(30);
    });

    it("clears busy state and the pending spinner when the alert shows", async () => {
      await start();
      hls.instances[0].emit("hlsError", fatal(hls.FakeHls.ErrorTypes.OTHER_ERROR));
      vi.advanceTimersByTime(1000);

      expect(document.querySelector("[data-sk-player]").hasAttribute("aria-busy")).toBe(false);
      expect(hook("spinner").hidden).toBe(true);
    });

    it("a failed hls.js import is reported as a retryable failure and retried", async () => {
      const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
      loadHls = vi.fn().mockRejectedValueOnce(new Error("offline")).mockResolvedValue(hls.FakeHls);

      await start();
      expect(hook("overlay").hidden).toBe(false);
      expect(hook("retry").hidden).toBe(false);
      expect(warn).toHaveBeenCalled();

      hook("retry").click();
      await vi.runAllTimersAsync();

      expect(loadHls).toHaveBeenCalledTimes(2);
      expect(hls.instances).toHaveLength(1);
      expect(hook("overlay").hidden).toBe(true);
    });

    it("ignores non-fatal errors", async () => {
      await start();
      hls.instances[0].emit("hlsError", { fatal: false, type: "networkError" });

      expect(hook("overlay").hidden).toBe(true);
    });

    it("treats a buffer stall as a spinner only when the buffer is empty", async () => {
      await start();
      const [instance] = hls.instances;

      instance.emit("hlsError", { fatal: false, type: "mediaError", details: "bufferStalledError" });
      expect(hook("spinner").hidden).toBe(false);
      expect(hook("overlay").hidden).toBe(true);

      media.metadata(100);
      media.ranges = [[0, 10]];
      hook("video").dispatchEvent(new Event("canplay"));
      instance.emit("hlsError", { fatal: true, type: "mediaError", details: "bufferStalledError" });

      expect(hook("spinner").hidden).toBe(true);
      expect(hook("overlay").hidden).toBe(true);
    });

    it("Retry reloads at the last position and resets attempts", async () => {
      await start();
      media.metadata(100);
      media.time(37);
      const { OTHER_ERROR } = hls.FakeHls.ErrorTypes;
      hls.instances[0].emit("hlsError", fatal(OTHER_ERROR));
      expect(hook("overlay").hidden).toBe(false);

      hook("retry").click();
      await vi.runAllTimersAsync();

      expect(hls.instances).toHaveLength(2);
      expect(hls.instances[0].destroy).toHaveBeenCalled();
      expect(hook("overlay").hidden).toBe(true);
      media.metadata(100);
      expect(media.seeks.at(-1)).toBe(37);
    });

    it("shows the spinner while waiting and after 500 ms of loading", async () => {
      await start();
      expect(hook("spinner").hidden).toBe(true);
      vi.advanceTimersByTime(500);
      expect(hook("spinner").hidden).toBe(false);

      hook("video").dispatchEvent(new Event("canplay"));
      expect(hook("spinner").hidden).toBe(true);
      hook("video").dispatchEvent(new Event("waiting"));
      expect(hook("spinner").hidden).toBe(false);
    });
  });

  describe("progress", () => {
    const calls = (name) => dotNet.invokeMethodAsync.mock.calls.filter(([id]) => id === name);

    it("starts a finished recording at its resume position without playing", async () => {
      await start(view({ resumeSec: 42 }));
      media.metadata(600);

      expect(hook("video").currentTime).toBe(42);
      expect(hook("video").play).not.toHaveBeenCalled();
    });

    it("saves on pause and every 15 s while playing, tagged with the recording", async () => {
      await start();
      media.metadata(600);
      hook("center").click();
      media.time(30);
      vi.advanceTimersByTime(15_000);
      expect(calls("SaveProgress")).toEqual([["SaveProgress", "r1", 30]]);

      media.time(44);
      hook("play").click();
      expect(calls("SaveProgress").at(-1)).toEqual(["SaveProgress", "r1", 44]);
    });

    it("reports the end, and clears when replaying from the start", async () => {
      await start();
      media.metadata(600);
      media.ended = true;
      hook("video").dispatchEvent(new Event("ended"));
      expect(calls("ReachedEnd")).toEqual([["ReachedEnd", "r1", expect.any(Number)]]);
      expect(calls("ClearProgress")).toEqual([]);

      hook("center").click();
      expect(calls("ClearProgress")).toEqual([["ClearProgress", "r1"]]);
    });

    it("flushes with keepalive on page hide, hidden visibility, another recording, and dispose", async () => {
      await start();
      media.metadata(600);
      media.time(50);

      window.dispatchEvent(new Event("pagehide"));
      expect(progressCalls()).toHaveLength(1);
      expect(progressCalls()[0][1]).toMatchObject({ method: "PUT", keepalive: true });

      vi.advanceTimersByTime(2_000);
      Object.defineProperty(document, "visibilityState", { configurable: true, get: () => "hidden" });
      document.dispatchEvent(new Event("visibilitychange"));
      delete document.visibilityState;
      expect(progressCalls()).toHaveLength(2);

      vi.advanceTimersByTime(2_000);
      await player.load(view({ recordingId: "r2", playlistUrl: "/media/ann/r2/index.m3u8" }));
      expect(progressCalls()).toHaveLength(3);
      expect(progressCalls()[2][0]).toMatch(/\/api\/recordings\/r1\/progress$/);

      media.metadata(300);
      media.time(20);
      player.dispose();
      expect(progressCalls()).toHaveLength(4);
      expect(progressCalls()[3][0]).toMatch(/\/api\/recordings\/r2\/progress$/);
      player = null;
    });

    it("never saves while following the live edge, even after opening without playing", async () => {
      await start(view({ state: "recording" }));
      media.seekableEnd = 60;
      hls.instances[0].liveSyncPosition = 48;
      media.metadata(60);
      vi.advanceTimersByTime(60_000);
      window.dispatchEvent(new Event("pagehide"));
      hook("center").click();
      vi.advanceTimersByTime(60_000);
      window.dispatchEvent(new Event("pagehide"));

      expect(calls("SaveProgress")).toEqual([]);
      expect(progressCalls()).toHaveLength(0);
    });

    it("saves a live position once a pause or a seek back leaves the live edge", async () => {
      await start(view({ state: "recording" }));
      media.seekableEnd = 60;
      hls.instances[0].liveSyncPosition = 48;
      media.metadata(60);
      hook("center").click();

      // A pause right at the edge is inside the 30 s end margin and still saves.
      hook("play").click();
      expect(calls("SaveProgress").at(-1)).toEqual(["SaveProgress", "r1", 48]);

      hook("center").click();
      hook("seek").focus();
      key(hook("seek"), "Home");
      media.time(12);
      vi.advanceTimersByTime(15_000);
      expect(calls("SaveProgress").at(-1)).toEqual(["SaveProgress", "r1", 12]);
    });
  });

  describe("media session", () => {
    let session;

    class FakeMetadata {
      constructor(init) {
        Object.assign(this, init);
      }
    }

    beforeEach(() => {
      const handlers = new Map();
      session = {
        metadata: null,
        playbackState: "none",
        handlers,
        setActionHandler: vi.fn((action, handler) => {
          if (handler) handlers.set(action, handler);
          else handlers.delete(action);
        }),
        setPositionState: vi.fn(),
      };
    });

    const startWithSession = (initial = view()) =>
      start(initial, { mediaSession: session, MediaMetadata: FakeMetadata });
    const actionNames = () => [...session.handlers.keys()].sort();

    it("shows the recording with its streamer name and category", async () => {
      await startWithSession(view({ streamerName: "Ann", category: "Food & Drink", thumbnailUrl: "/t.jpg" }));
      expect(session.metadata).toEqual({
        title: "Night chef special",
        artist: "Ann",
        album: "Food & Drink",
        artwork: [{ src: "/t.jpg" }],
      });
    });

    it("falls back to the login when the view has no streamer name", async () => {
      await startWithSession();
      expect(session.metadata.artist).toBe("ann");
    });

    it("routes play and pause to the element", async () => {
      await startWithSession();
      media.metadata(120);
      session.handlers.get("play")();
      expect(hook("video").play).toHaveBeenCalled();
      session.handlers.get("pause")();
      expect(hook("video").pause).toHaveBeenCalled();
    });

    it("seeks through the viewer's seek path, so the playhead event follows", async () => {
      await startWithSession();
      media.metadata(120);
      const playheads = [];
      document.addEventListener("sk:playhead", (event) => playheads.push(event.detail.time));

      session.handlers.get("seekto")({ action: "seekto", seekTime: 42 });
      hook("video").dispatchEvent(new Event("seeked"));
      expect(media.currentTime).toBe(42);
      expect(playheads.at(-1)).toBe(42);

      session.handlers.get("seekforward")({ action: "seekforward" });
      expect(media.currentTime).toBe(52);
      session.handlers.get("seekbackward")({ action: "seekbackward", seekOffset: 30 });
      expect(media.currentTime).toBe(22);
    });

    it("passes fastSeek through to the element", async () => {
      await startWithSession();
      media.metadata(120);
      hook("video").fastSeek = vi.fn();
      session.handlers.get("seekto")({ action: "seekto", seekTime: 70, fastSeek: true });
      expect(hook("video").fastSeek).toHaveBeenCalledWith(70);
    });

    it("follows the element's play, pause and end", async () => {
      await startWithSession();
      media.metadata(120);
      hook("video").play();
      expect(session.playbackState).toBe("playing");
      hook("video").pause();
      expect(session.playbackState).toBe("paused");
      media.ended = true;
      hook("video").dispatchEvent(new Event("ended"));
      expect(session.playbackState).toBe("paused");
    });

    it("refreshes the position on seek, rate and duration changes but not on every timeupdate", async () => {
      await startWithSession();
      media.metadata(120);
      expect(session.setPositionState).toHaveBeenLastCalledWith({ duration: 120, position: 0, playbackRate: 1 });

      session.setPositionState.mockClear();
      media.time(5);
      expect(session.setPositionState).not.toHaveBeenCalled();

      media.currentTime = 30;
      hook("video").dispatchEvent(new Event("seeked"));
      expect(session.setPositionState).toHaveBeenLastCalledWith({ duration: 120, position: 30, playbackRate: 1 });

      hook("video").playbackRate = 2;
      hook("video").dispatchEvent(new Event("ratechange"));
      expect(session.setPositionState).toHaveBeenLastCalledWith({ duration: 120, position: 30, playbackRate: 2 });
    });

    it("offers no seek actions and no fixed duration while live", async () => {
      await startWithSession(view({ state: "recording", durationSec: 300 }));
      expect(actionNames()).toEqual(["pause", "play"]);
      session.setPositionState.mockClear();
      media.metadata(300);
      expect(session.setPositionState.mock.calls.every((args) => args.length === 0)).toBe(true);
    });

    it("adds the seek actions when the live recording finishes", async () => {
      await startWithSession(view({ state: "recording" }));
      player.update(view({ state: "saved" }));
      expect(actionNames()).toEqual(["pause", "play", "seekbackward", "seekforward", "seekto"]);
    });

    it("shows the scrubber as soon as the server says a live capture finished", async () => {
      await startWithSession(view({ state: "recording" }));
      media.metadata(300); // the duration settles while the view still says live
      expect(session.setPositionState).toHaveBeenLastCalledWith();

      player.update(view({ state: "saved" }));
      expect(session.setPositionState).toHaveBeenLastCalledWith({ duration: 300, position: 0, playbackRate: 1 });
    });

    it("never reports the previous recording's position for the next one", async () => {
      await startWithSession(view({ state: "recording" }));
      media.metadata(300);
      session.setPositionState.mockClear();
      await player.load(view({ recordingId: "r2", state: "saved" }));
      expect(session.setPositionState.mock.calls.every((args) => args.length === 0)).toBe(true);
    });

    it("replaces the metadata and drops the old position on a recording switch", async () => {
      await startWithSession();
      media.metadata(120);
      await player.load(view({ recordingId: "r2", title: "Speedrun", streamerName: "Bob" }));
      expect(session.metadata.title).toBe("Speedrun");
      expect(session.metadata.artist).toBe("Bob");
      expect(session.setPositionState).toHaveBeenCalledWith();
    });

    it("clears everything on dispose", async () => {
      await startWithSession();
      media.metadata(120);
      hook("video").play();
      player.dispose();
      player = null;
      expect(session.metadata).toBeNull();
      expect(session.playbackState).toBe("none");
      expect(session.handlers.size).toBe(0);
    });
  });

  describe("live captures", () => {
    // A growing capture: 60 s seekable, hls.js syncs one target duration behind the end.
    async function startLive(state = "recording", resumeSec = null) {
      await start(view({ state, resumeSec }));
      const [instance] = hls.instances;
      media.seekableEnd = 60;
      instance.liveSyncPosition = 48;
      instance.emit("hlsLevelLoaded", { details: { live: true, fragments: [{}] } });
      media.metadata(60);
      return instance;
    }

    const growTo = (instance, end) => {
      media.seekableEnd = end;
      instance.liveSyncPosition = end - 12;
      media.metadata(end);
    };

    it("opens at the live sync position without a resume position, and shows the edge", async () => {
      await startLive();

      expect(hook("video").currentTime).toBe(48);
      expect(hook("live").hidden).toBe(false);
      expect(hook("live").classList.contains("at-edge")).toBe(true);
      expect(hook("live").hasAttribute("data-at-edge")).toBe(true);
      expect(hook("live").getAttribute("aria-label")).toBe("Jump to live edge (at the live edge)");
      expect(hook("edge").hidden).toBe(false);
      expect(hook("edge").style.left).toBe("100%");
      expect(hook("video").play).not.toHaveBeenCalled();
    });

    it("opens at the resume position, paused and not following, when the viewer left the edge", async () => {
      const instance = await startLive("recording", 25);

      expect(hook("video").currentTime).toBe(25);
      expect(hook("video").play).not.toHaveBeenCalled();
      expect(hook("live").hidden).toBe(false);
      expect(hook("live").classList.contains("at-edge")).toBe(false);
      expect(hook("live").hasAttribute("data-at-edge")).toBe(false);
      expect(hook("live").getAttribute("aria-label")).toBe("Jump to live edge");

      // Playing from there stays put instead of jumping to the edge.
      hook("center").click();
      growTo(instance, 90);
      media.time(26);
      expect(hook("video").currentTime).toBe(26);
    });

    it("follows the sync position while playing and grows the duration", async () => {
      const instance = await startLive();
      hook("center").click();

      growTo(instance, 90);
      media.time(50);

      expect(hook("video").currentTime).toBe(78);
      expect(hook("duration").textContent).toBe("1:30");
    });

    it("stops following after a manual seek back or a pause, and Jump to live resumes it", async () => {
      const instance = await startLive();
      hook("center").click();

      hook("seek").focus();
      key(hook("seek"), "Home");
      growTo(instance, 90);
      media.time(1);
      expect(hook("video").currentTime).toBe(1);
      expect(hook("live").classList.contains("at-edge")).toBe(false);
      expect(hook("live").getAttribute("aria-label")).toBe("Jump to live edge");

      hook("live").click();
      expect(hook("video").currentTime).toBe(78);
      expect(hook("live").classList.contains("at-edge")).toBe(true);
      expect(hook("live").getAttribute("aria-label")).toBe("Jump to live edge (at the live edge)");

      hook("play").click();
      expect(hook("live").classList.contains("at-edge")).toBe(false);
      expect(hook("live").getAttribute("aria-label")).toBe("Jump to live edge");
    });

    it("snaps a seek to the true end back to the sync position and follows", async () => {
      const instance = await startLive();
      hook("seek").focus();
      key(hook("seek"), "Home");

      growTo(instance, 90);
      key(hook("seek"), "End");

      expect(hook("video").currentTime).toBe(78);
      expect(hook("live").classList.contains("at-edge")).toBe(true);
    });

    it("hands off to a finished recording on ENDLIST without a reload, keeping the position", async () => {
      const instance = await startLive();
      hook("center").click();
      media.time(50);

      media.duration = 200;
      instance.emit("hlsLevelLoaded", { details: { live: false, fragments: [{}] } });

      expect(hls.instances).toHaveLength(1);
      expect(instance.loadSource).toHaveBeenCalledOnce();
      expect(hook("live").hidden).toBe(true);
      expect(hook("edge").hidden).toBe(true);
      expect(hook("video").currentTime).toBe(50);

      // Progress begins once the capture is finished.
      vi.advanceTimersByTime(15_000);
      expect(dotNet.invokeMethodAsync).toHaveBeenCalledWith("SaveProgress", "r1", 50);
    });

    it("reloads the same playlist at the current position when a finished session reopens", async () => {
      await start(view({ state: "saved" }));
      media.metadata(120);
      hook("center").click();
      media.time(70);

      player.update(view({ state: "recording" }));
      await Promise.resolve();
      await Promise.resolve();

      expect(hls.instances).toHaveLength(2);
      expect(hls.instances[0].destroy).toHaveBeenCalled();
      expect(hls.instances[1].loadSource).toHaveBeenCalledWith("/media/ann/r1/index.m3u8");
      hook("video").play.mockClear();
      media.metadata(130);
      expect(hook("video").currentTime).toBe(70);
      expect(hook("video").play).toHaveBeenCalledOnce();
      expect(hook("live").hidden).toBe(false);
      expect(hook("chip").textContent).toContain("Rec");
    });

    it("waits quietly for the first segment and retries the manifest every 3 s", async () => {
      await start(view({ state: "recording" }));
      const [instance] = hls.instances;

      instance.emit("hlsError", { type: "networkError", details: "manifestLoadError", fatal: true });
      expect(hook("waiting").hidden).toBe(false);
      expect(hook("spinner").hidden).toBe(false);
      expect(hook("overlay").hidden).toBe(true);

      for (let i = 0; i < 5; i++) {
        vi.advanceTimersByTime(3_000);
        instance.emit("hlsError", { type: "networkError", details: "manifestLoadError", fatal: true });
      }
      expect(instance.loadSource).toHaveBeenCalledTimes(6);
      expect(hook("overlay").hidden).toBe(true);

      instance.emit("hlsFragLoaded", {});
      expect(hook("waiting").hidden).toBe(true);
    });

    it("shows the waiting state for an empty live playlist", async () => {
      await start(view({ state: "reconnecting" }));
      hls.instances[0].emit("hlsLevelLoaded", { details: { live: true, fragments: [] } });

      expect(hook("waiting").hidden).toBe(false);
      expect(hook("chip").textContent).toContain("Reconnecting");
      const chip = hook("chip").querySelector("[data-status]");
      expect(chip.dataset.status).toBe("reconnecting");
      expect(chip.dataset.statusIcon).toBe("sync");
      expect(chip.querySelector("svg").dataset.icon).toBe("Sync");
    });

    it("becomes an error only once the session is complete", async () => {
      await start(view({ state: "recording" }));
      hls.instances[0].emit("hlsError", { type: "networkError", details: "manifestLoadError", fatal: true });

      player.update(view({ state: "saved" }));

      expect(hook("waiting").hidden).toBe(true);
      expect(hook("overlay").hidden).toBe(false);
    });

    it("waits with the spinner and retries a first-load playlist timeout", async () => {
      await start(view({ state: "recording" }));
      const [instance] = hls.instances;

      instance.emit("hlsError", { type: "networkError", details: "levelLoadTimeOut", fatal: true });

      expect(hook("waiting").hidden).toBe(false);
      expect(hook("waiting").textContent).toBe("Waiting for the first segment…");
      expect(hook("spinner").hidden).toBe(false);
      expect(hook("overlay").hidden).toBe(true);

      vi.advanceTimersByTime(3_000);
      expect(instance.loadSource).toHaveBeenCalledTimes(2);
      expect(hook("overlay").hidden).toBe(true);
    });

    it("waits on a first-load playlist parse error", async () => {
      await start(view({ state: "recording" }));
      hls.instances[0].emit("hlsError", { type: "otherError", details: "levelParsingError", fatal: true });

      expect(hook("waiting").hidden).toBe(false);
      expect(hook("waiting").textContent).toBe("Waiting for the first segment…");
      expect(hook("spinner").hidden).toBe(false);
      expect(hook("overlay").hidden).toBe(true);
    });

    it("shows Reconnecting without a spinner while buffered media remains", async () => {
      const instance = await startLive();
      media.ranges = [[0, 60]];
      hook("video").dispatchEvent(new Event("canplay"));
      hook("center").click();
      expect(media.paused).toBe(false);

      instance.emit("hlsError", { type: "networkError", details: "levelLoadError", fatal: true });

      expect(hook("spinner").hidden).toBe(true);
      expect(hook("overlay").hidden).toBe(true);
      expect(media.paused).toBe(false);
      expect(hook("waiting").textContent).toBe("Reconnecting…");
      expect(hook("chip").textContent).toContain("Reconnecting");
    });

    it("shows the spinner and Reconnecting when a mid-stream playlist fails with an empty buffer", async () => {
      const instance = await startLive();
      hook("video").dispatchEvent(new Event("canplay"));

      instance.emit("hlsError", { type: "networkError", details: "levelLoadError", fatal: true });

      expect(hook("spinner").hidden).toBe(false);
      expect(hook("waiting").hidden).toBe(false);
      expect(hook("waiting").textContent).toBe("Reconnecting…");
      expect(hook("waiting").textContent).not.toContain("first segment");
      expect(hook("overlay").hidden).toBe(true);
    });

    it("clears reconnect once a fragment loads and restores the capture chip", async () => {
      const instance = await startLive();
      media.ranges = [[0, 60]];
      hook("video").dispatchEvent(new Event("canplay"));
      instance.emit("hlsError", { type: "networkError", details: "levelLoadError", fatal: true });
      expect(hook("chip").textContent).toContain("Reconnecting");

      instance.emit("hlsFragLoaded", {});

      expect(hook("waiting").hidden).toBe(true);
      expect(hook("chip").textContent).toContain("Rec");
    });

    it("clears reconnect after a live playlist loads with fragments", async () => {
      const instance = await startLive();
      media.ranges = [[0, 60]];
      hook("video").dispatchEvent(new Event("canplay"));
      instance.emit("hlsError", { type: "networkError", details: "levelLoadError", fatal: true });
      expect(hook("chip").textContent).toContain("Reconnecting");

      instance.emit("hlsLevelLoaded", { details: { live: true, fragments: [{}] } });

      expect(hook("waiting").hidden).toBe(true);
      expect(hook("chip").textContent).toContain("Rec");
    });

    it("reconnects on a mid-stream playlist timeout without the first-segment text", async () => {
      const instance = await startLive();
      hook("video").dispatchEvent(new Event("canplay"));

      instance.emit("hlsError", { type: "networkError", details: "levelLoadTimeOut", fatal: true });

      expect(hook("waiting").textContent).toBe("Reconnecting…");
      expect(hook("spinner").hidden).toBe(false);
      expect(hook("overlay").hidden).toBe(true);
    });

    it("treats half a second at the playhead as an empty buffer", async () => {
      const instance = await startLive();
      media.ranges = [[0, 48.5]];
      hook("video").dispatchEvent(new Event("canplay"));
      instance.emit("hlsError", { type: "networkError", details: "levelLoadError", fatal: true });
      expect(hook("spinner").hidden).toBe(false);

      media.ranges = [[0, 48.6]];
      hook("video").dispatchEvent(new Event("canplay"));
      instance.emit("hlsError", { type: "networkError", details: "levelLoadError", fatal: true });
      expect(hook("spinner").hidden).toBe(true);
    });

    it("does not mistake a mid-stream reconnect for a session that never produced a segment", async () => {
      const instance = await startLive();
      media.ranges = [[0, 60]];
      hook("video").dispatchEvent(new Event("canplay"));
      instance.emit("hlsError", { type: "networkError", details: "levelLoadError", fatal: true });

      player.update(view({ state: "saved" }));

      expect(hook("waiting").hidden).toBe(true);
      expect(hook("overlay").hidden).toBe(true);
      expect(hook("chip").textContent).not.toContain("Reconnecting");
    });

    it("spins on waiting only when the playhead has no buffered media", async () => {
      await startLive();
      media.ranges = [[0, 60]];
      hook("video").dispatchEvent(new Event("canplay"));

      hook("video").dispatchEvent(new Event("waiting"));
      expect(hook("spinner").hidden).toBe(true);

      media.ranges = [];
      hook("video").dispatchEvent(new Event("waiting"));
      expect(hook("spinner").hidden).toBe(false);
    });

    it("does not call a seek into an unbuffered region reconnecting", async () => {
      await startLive();
      media.ranges = [[0, 20], [50, 60]];

      player.seek(30);
      hook("video").dispatchEvent(new Event("waiting"));

      expect(hook("spinner").hidden).toBe(false);
      expect(hook("waiting").hidden).toBe(true);
      expect(hook("chip").textContent).toContain("Rec");
    });

    describe("rejoining the live edge", () => {
      const clears = () =>
        dotNet.invokeMethodAsync.mock.calls.filter(([name]) => name === "ClearProgress");

      it("does not clear when the recording simply opens at the live edge", async () => {
        await startLive();
        expect(clears()).toEqual([]);
      });

      it("clears once when Jump to live is pressed after leaving the edge", async () => {
        await startLive("recording", 25);
        hook("live").click();
        expect(clears()).toEqual([["ClearProgress", "r1"]]);

        // Staying at the edge does not keep clearing (another viewer's position survives).
        hook("live").click();
        hook("seek").focus();
        key(hook("seek"), "End");
        expect(clears()).toHaveLength(1);
      });

      it.each([
        ["End on the seek bar", () => key(hook("seek"), "End")],
        ["a seek to within 2 s of the sync position", () => player.seek(47)],
        ["a seek to the red tick", () => player.seek(59.5)],
      ])("clears on %s", async (_name, rejoin) => {
        await startLive("recording", 25);
        hook("seek").focus();
        rejoin();
        expect(clears()).toEqual([["ClearProgress", "r1"]]);
        expect(hook("live").classList.contains("at-edge")).toBe(true);
      });

      it("does not clear on a seek that stays behind the edge", async () => {
        await startLive("recording", 25);
        player.seek(40);
        expect(clears()).toEqual([]);
      });
    });

    it("retries behind the live edge at the last known position", async () => {
      const instance = await startLive();
      hook("seek").focus();
      key(hook("seek"), "Home");
      media.time(20);
      for (let attempt = 0; attempt < 4; attempt++) {
        instance.emit("hlsError", { type: "networkError", details: "fragLoadError", fatal: true });
        vi.advanceTimersByTime(4_000);
      }
      expect(hook("overlay").hidden).toBe(false);

      hook("retry").click();
      await Promise.resolve();
      await Promise.resolve();
      const next = hls.instances.at(-1);
      media.seekableEnd = 70;
      next.liveSyncPosition = 58;
      media.metadata(70);
      expect(hook("video").currentTime).toBe(20);
      expect(hook("live").classList.contains("at-edge")).toBe(false);
    });

    it("retries a failed live capture at the live edge", async () => {
      const instance = await startLive();
      for (let attempt = 0; attempt < 4; attempt++) {
        instance.emit("hlsError", { type: "networkError", details: "fragLoadError", fatal: true });
        vi.advanceTimersByTime(4_000);
      }
      expect(hook("overlay").hidden).toBe(false);

      hook("retry").click();
      await Promise.resolve();
      await Promise.resolve();
      const next = hls.instances.at(-1);
      media.seekableEnd = 70;
      next.liveSyncPosition = 58;
      media.metadata(70);
      expect(hook("video").currentTime).toBe(58);
    });
  });

  describe("chrome", () => {
    const root = () => document.querySelector("[data-sk-player]");
    const press = (k, target = document.body, init = {}) => {
      const event = new KeyboardEvent("keydown", { key: k, bubbles: true, cancelable: true, ...init });
      target.dispatchEvent(event);
      return event;
    };

    it("goes idle after 3 s of no input while playing, never while paused or with a menu open", async () => {
      await start();
      media.metadata(600);
      hook("center").click();
      hook("play").blur();

      vi.advanceTimersByTime(2_999);
      expect(root().classList.contains("idle")).toBe(false);
      expect(root().hasAttribute("data-idle")).toBe(false);
      vi.advanceTimersByTime(1);
      expect(root().classList.contains("idle")).toBe(true);
      expect(root().hasAttribute("data-idle")).toBe(true);

      root().dispatchEvent(new Event("pointermove"));
      expect(root().classList.contains("idle")).toBe(false);
      expect(root().hasAttribute("data-idle")).toBe(false);

      hook("speed").click();
      vi.advanceTimersByTime(5_000);
      expect(root().classList.contains("idle")).toBe(false);
      expect(root().hasAttribute("data-idle")).toBe(false);
      hook("speed").click();

      hook("play").click();
      vi.advanceTimersByTime(5_000);
      expect(root().classList.contains("idle")).toBe(false);
      expect(root().hasAttribute("data-idle")).toBe(false);
    });

    // Entering fullscreen with F focuses the container right after a keypress, so it matches
    // :focus-visible; in fullscreen focus cannot leave it, so it must not hold the overlays up.
    it("goes idle with keyboard focus on the player container itself, as after F enters fullscreen", async () => {
      await start();
      media.metadata(600);
      hook("center").click();
      root().focus();
      expect(document.activeElement).toBe(root());

      vi.advanceTimersByTime(3_000);
      expect(root().classList.contains("idle")).toBe(true);
      expect(root().hasAttribute("data-idle")).toBe(true);

      press("a", root());
      expect(root().hasAttribute("data-idle")).toBe(false);
      vi.advanceTimersByTime(3_000);
      expect(root().hasAttribute("data-idle")).toBe(true);
    });

    it("never idles with keyboard focus on a control inside the player", async () => {
      await start();
      media.metadata(600);
      hook("center").click();
      hook("seek").focus();

      vi.advanceTimersByTime(10_000);
      expect(root().classList.contains("idle")).toBe(false);
      expect(root().hasAttribute("data-idle")).toBe(false);
    });

    it("neither wakes nor idles while the pointer is on the Statistics card, which would otherwise move", async () => {
      await start();
      media.metadata(600);
      hook("center").click();
      hook("play").blur();
      const card = document.createElement("section");
      card.setAttribute("data-sk-stats", "");
      const spark = document.createElement("svg");
      card.append(spark);
      root().append(card);

      vi.advanceTimersByTime(3_000);
      expect(root().classList.contains("idle")).toBe(true);
      expect(root().hasAttribute("data-idle")).toBe(true);

      spark.dispatchEvent(new Event("pointermove", { bubbles: true }));
      expect(root().classList.contains("idle")).toBe(true);
      expect(root().hasAttribute("data-idle")).toBe(true);

      // Awake with the pointer on the card: the overlays stay up until it leaves.
      root().dispatchEvent(new Event("pointermove"));
      expect(root().classList.contains("idle")).toBe(false);
      expect(root().hasAttribute("data-idle")).toBe(false);
      spark.dispatchEvent(new MouseEvent("pointerover", { bubbles: true }));
      vi.advanceTimersByTime(10_000);
      expect(root().classList.contains("idle")).toBe(false);
      expect(root().hasAttribute("data-idle")).toBe(false);

      spark.dispatchEvent(new MouseEvent("pointerout", { bubbles: true, relatedTarget: root() }));
      root().dispatchEvent(new Event("pointermove"));
      vi.advanceTimersByTime(3_000);
      expect(root().classList.contains("idle")).toBe(true);
      expect(root().hasAttribute("data-idle")).toBe(true);
    });

    it("runs the global shortcuts and leaves typing alone", async () => {
      await start();
      media.metadata(600);
      media.time(100);

      press("k");
      expect(hook("video").play).toHaveBeenCalledOnce();
      press(" ");
      expect(hook("video").pause).toHaveBeenCalledOnce();

      press("l");
      expect(hook("video").currentTime).toBe(110);
      press("j");
      press("ArrowLeft");
      expect(hook("video").currentTime).toBe(95);

      press("m");
      expect(hook("video").muted).toBe(true);
      press("i");
      expect(hook("stats").getAttribute("aria-pressed")).toBe("true");
      press("t");
      expect(dotNet.invokeMethodAsync).toHaveBeenCalledWith("SetTheater", true);

      const input = document.createElement("input");
      document.body.append(input);
      expect(press("m", input).defaultPrevented).toBe(false);
      expect(hook("video").muted).toBe(true);
      expect(press("/").defaultPrevented).toBe(false);
    });

    it("restores volume, mute, and speed from sk-player and saves changes", async () => {
      storage = memoryStorage({ "sk-player": '{"v":1,"volume":0.3,"muted":true,"speed":1.5}' });
      await start();

      expect(hook("video").volume).toBe(0.3);
      expect(hook("video").muted).toBe(true);
      expect(hook("video").playbackRate).toBe(1.5);

      hook("speed").click();
      document.querySelector('[data-rate="2"]').click();
      hook("mute").click();
      key(hook("volume"), "ArrowUp");

      expect(JSON.parse(storage.values.get("sk-player")))
        .toEqual({ v: 1, volume: 0.35, muted: false, speed: 2, autoplay: true });

      // A new recording applies the saved preferences again.
      hook("video").playbackRate = 1;
      await player.load(view({ recordingId: "r2", playlistUrl: "/media/ann/r2/index.m3u8" }));
      expect(hook("video").playbackRate).toBe(2);
    });

    it("toggles theater through .NET and reflects the shared state", async () => {
      await start(view({ theater: true }));
      expect(hook("theater").getAttribute("aria-pressed")).toBe("true");

      hook("theater").click();
      expect(dotNet.invokeMethodAsync).toHaveBeenCalledWith("SetTheater", false);
      expect(hook("theater").getAttribute("aria-pressed")).toBe("false");

      player.setTheater(true);
      expect(hook("theater").getAttribute("aria-pressed")).toBe("true");
    });

    describe("audio-only mode", () => {
      const audioUrl = "/media/ann/r1/audio/index.m3u8";
      const sources = () => hls.instances.map((instance) => instance.loadSource.mock.calls[0]?.[0]);

      it("is not offered when the recording has no audio-only rendition", async () => {
        await start(view({ audioOnlyUrl: null }));

        expect(hook("audio-only").hidden).toBe(true);
        hook("audio-only").click();
        expect(hls.instances).toHaveLength(1);
      });

      it("switches to the rendition and back at the same position, keeping play state", async () => {
        await start(view({ audioOnlyUrl: audioUrl }));
        media.metadata(120);
        media.time(42);
        await hook("video").play();

        expect(hook("audio-only").hidden).toBe(false);
        hook("audio-only").click();
        await vi.runAllTicks();

        expect(hook("audio-only").getAttribute("aria-pressed")).toBe("true");
        expect(root().hasAttribute("data-sk-audio-only")).toBe(true);
        expect(sources()).toEqual(["/media/ann/r1/index.m3u8", audioUrl]);
        media.paused = true; // the detached element resets to paused
        media.metadata(120);
        expect(media.currentTime).toBe(42);
        expect(media.paused).toBe(false);

        media.time(50);
        hook("audio-only").click();
        await vi.runAllTicks();

        expect(hook("audio-only").getAttribute("aria-pressed")).toBe("false");
        expect(root().hasAttribute("data-sk-audio-only")).toBe(false);
        expect(sources()).toEqual(["/media/ann/r1/index.m3u8", audioUrl, "/media/ann/r1/index.m3u8"]);
        media.metadata(120);
        expect(media.currentTime).toBe(50);
      });

      it("is never remembered: the next recording opens with video", async () => {
        await start(view({ audioOnlyUrl: audioUrl }));
        hook("audio-only").click();
        await vi.runAllTicks();

        await player.load(view({
          recordingId: "r2",
          playlistUrl: "/media/ann/r2/index.m3u8",
          audioOnlyUrl: "/media/ann/r2/audio/index.m3u8",
        }));

        expect(hook("audio-only").getAttribute("aria-pressed")).toBe("false");
        expect(root().hasAttribute("data-sk-audio-only")).toBe(false);
        expect(sources().at(-1)).toBe("/media/ann/r2/index.m3u8");
      });

      it("is offered once a live recording publishes its rendition, and leaves it if withdrawn", async () => {
        await start(view({ state: "recording", audioOnlyUrl: null }));
        expect(hook("audio-only").hidden).toBe(true);

        player.update(view({ state: "recording", audioOnlyUrl: audioUrl }));
        expect(hook("audio-only").hidden).toBe(false);
        hook("audio-only").click();
        await vi.runAllTicks();
        expect(sources().at(-1)).toBe(audioUrl);

        player.update(view({ state: "recording", audioOnlyUrl: null }));
        await vi.runAllTicks();
        expect(hook("audio-only").hidden).toBe(true);
        expect(hook("audio-only").getAttribute("aria-pressed")).toBe("false");
        expect(sources().at(-1)).toBe("/media/ann/r1/index.m3u8");
      });
    });

    it("ignores theater when it is not available", async () => {
      await start(view({ theaterAvailable: false }));

      document.dispatchEvent(new KeyboardEvent("keydown", { key: "t", bubbles: true }));
      hook("theater").click();

      expect(dotNet.invokeMethodAsync).not.toHaveBeenCalledWith("SetTheater", expect.anything());
    });

    it("puts the player container in fullscreen and returns focus on exit", async () => {
      await start();
      let current = null;
      Object.defineProperty(document, "fullscreenElement", { configurable: true, get: () => current });
      root().requestFullscreen = vi.fn(async () => {
        current = root();
        document.dispatchEvent(new Event("fullscreenchange"));
      });
      document.exitFullscreen = vi.fn(async () => {
        current = null;
        document.dispatchEvent(new Event("fullscreenchange"));
      });

      hook("fullscreen").click();
      await Promise.resolve();
      expect(root().requestFullscreen).toHaveBeenCalledOnce();
      expect(document.activeElement).toBe(root());
      expect(hook("fullscreen").getAttribute("aria-label")).toBe("Exit full screen");

      press("f");
      await Promise.resolve();
      expect(document.exitFullscreen).toHaveBeenCalledOnce();
      expect(document.activeElement).toBe(hook("fullscreen"));
      delete document.fullscreenElement;
      delete document.exitFullscreen;
    });

    it("focuses the container after F re-enters fullscreen even when the exit and enter events coalesce", async () => {
      await start();
      let current = null;
      Object.defineProperty(document, "fullscreenElement", { configurable: true, get: () => current });
      // Chrome can dispatch an exit's fullscreenchange after a quick re-enter already happened, so
      // every event the player sees says it is fullscreen and no transition is observed.
      root().requestFullscreen = vi.fn(async () => {
        current = root();
        document.dispatchEvent(new Event("fullscreenchange"));
      });
      document.exitFullscreen = vi.fn(async () => {
        current = null;
      });

      press("f");
      await Promise.resolve();
      expect(document.activeElement).toBe(root());

      press("f"); // exit: its event is delayed
      await Promise.resolve();
      hook("fullscreen").blur();
      root().blur();
      press("f"); // re-enter before the exit's event
      await Promise.resolve();
      document.dispatchEvent(new Event("fullscreenchange")); // the late exit event

      expect(document.activeElement).toBe(root());
      delete document.fullscreenElement;
      delete document.exitFullscreen;
    });

    // Chrome settles the request's promise before it sends fullscreenchange. Each used to move
    // focus, so the second took it back from wherever the viewer had gone in between, and K
    // pressed there reached the fullscreen button, where it does nothing.
    it("moves focus once per fullscreen toggle when the event follows the promise", async () => {
      await start();
      let current = null;
      Object.defineProperty(document, "fullscreenElement", { configurable: true, get: () => current });
      root().requestFullscreen = vi.fn(async () => { current = root(); });
      document.exitFullscreen = vi.fn(async () => { current = null; });

      press("f");
      await Promise.resolve();
      expect(document.activeElement).toBe(root());
      hook("mute").focus();
      document.dispatchEvent(new Event("fullscreenchange"));
      expect(document.activeElement).toBe(hook("mute"));

      press("f");
      await Promise.resolve();
      expect(document.activeElement).toBe(hook("fullscreen"));
      hook("fullscreen").blur();
      document.dispatchEvent(new Event("fullscreenchange"));
      expect(document.activeElement).toBe(document.body);
      delete document.fullscreenElement;
      delete document.exitFullscreen;
    });

    describe("fullscreen with chat (ADR-0020)", () => {
      let current = null;

      beforeEach(() => {
        current = null;
        Object.defineProperty(document, "fullscreenElement", { configurable: true, get: () => current });
        document.exitFullscreen = vi.fn(async () => {
          current = null;
          document.dispatchEvent(new Event("fullscreenchange"));
        });
      });

      afterEach(() => {
        delete document.fullscreenElement;
        delete document.exitFullscreen;
      });

      /** Wraps the player in the watch row, as Home.razor renders it, with or without a chat pane. */
      function watchRow({ chat }) {
        const row = document.createElement("div");
        row.setAttribute("data-watch-top", "");
        const slot = document.createElement("div");
        slot.setAttribute("data-slot", "player");
        slot.append(root());
        row.append(slot);
        if (chat) {
          row.insertAdjacentHTML("beforeend",
            '<div data-watch-chat><aside data-sk-chat data-open="false"></aside></div>');
        }
        document.body.append(row);
        row.requestFullscreen = vi.fn(async () => {
          current = row;
          document.dispatchEvent(new Event("fullscreenchange"));
        });
        root().requestFullscreen = vi.fn(async () => {
          current = root();
          document.dispatchEvent(new Event("fullscreenchange"));
        });
        return row;
      }

      it("puts the watch row in fullscreen when it holds a chat pane, even a closed one", async () => {
        const row = watchRow({ chat: true });
        await start();

        hook("fullscreen").click();
        await Promise.resolve();
        expect(row.requestFullscreen).toHaveBeenCalledOnce();
        expect(root().requestFullscreen).not.toHaveBeenCalled();
        expect(document.activeElement).toBe(root());
        expect(hook("fullscreen").getAttribute("aria-label")).toBe("Exit full screen");
        expect(hook("pip").disabled).toBe(true);

        press("f");
        await Promise.resolve();
        expect(document.exitFullscreen).toHaveBeenCalledOnce();
        expect(document.activeElement).toBe(hook("fullscreen"));
        expect(hook("fullscreen").getAttribute("aria-label")).toBe("Full screen");
      });

      it("puts the player alone in fullscreen when the row has no chat pane", async () => {
        const row = watchRow({ chat: false });
        await start();

        hook("fullscreen").click();
        await Promise.resolve();
        expect(root().requestFullscreen).toHaveBeenCalledOnce();
        expect(row.requestFullscreen).not.toHaveBeenCalled();
      });

      it("hides the Chat button while the video fallback is fullscreen", async () => {
        await start();
        document.dispatchEvent(new CustomEvent("sk:chat", { detail: { available: true, open: true } }));
        expect(hook("chat").hidden).toBe(false);

        current = hook("video");
        document.dispatchEvent(new Event("fullscreenchange"));
        expect(hook("chat").hidden).toBe(true);
        // The pane can still announce itself meanwhile; the button stays hidden.
        document.dispatchEvent(new CustomEvent("sk:chat", { detail: { available: true, open: false } }));
        expect(hook("chat").hidden).toBe(true);

        current = null;
        document.dispatchEvent(new Event("fullscreenchange"));
        expect(hook("chat").hidden).toBe(false);
        expect(hook("chat").getAttribute("aria-pressed")).toBe("false");
      });

      it("puts the watch row in fullscreen from a narrow desktop window when the recording has chat", async () => {
        const prevInner = window.innerWidth;
        const prevScreen = Object.getOwnPropertyDescriptor(window, "screen");
        Object.defineProperty(window, "innerWidth", { configurable: true, value: 800 });
        Object.defineProperty(window, "screen", { configurable: true, value: { width: 1920 } });
        try {
          const row = watchRow({ chat: false });
          row.setAttribute("data-watch-has-chat", "");
          await start();

          hook("fullscreen").click();
          await Promise.resolve();
          expect(row.requestFullscreen).toHaveBeenCalledOnce();
          expect(root().requestFullscreen).not.toHaveBeenCalled();
        } finally {
          Object.defineProperty(window, "innerWidth", { configurable: true, value: prevInner });
          if (prevScreen) Object.defineProperty(window, "screen", prevScreen);
        }
      });

      it("keeps fullscreen on the player alone on phones even before the compact breakpoint removes the desktop chat slot", async () => {
        const prevInner = window.innerWidth;
        const prevScreen = Object.getOwnPropertyDescriptor(window, "screen");
        Object.defineProperty(window, "innerWidth", { configurable: true, value: 390 });
        Object.defineProperty(window, "screen", { configurable: true, value: { width: 390 } });
        try {
          const row = watchRow({ chat: true });
          row.setAttribute("data-watch-has-chat", "");
          await start();

          hook("fullscreen").click();
          await Promise.resolve();
          expect(root().requestFullscreen).toHaveBeenCalledOnce();
          expect(row.requestFullscreen).not.toHaveBeenCalled();
        } finally {
          Object.defineProperty(window, "innerWidth", { configurable: true, value: prevInner });
          if (prevScreen) Object.defineProperty(window, "screen", prevScreen);
        }
      });

      it("hides the Chat button when the player alone is fullscreen and chat mounts outside it", async () => {
        const row = watchRow({ chat: false });
        await start();

        hook("fullscreen").click();
        await Promise.resolve();
        expect(current).toBe(root());

        row.insertAdjacentHTML("beforeend",
          '<div data-watch-chat><aside data-sk-chat data-open="true"></aside></div>');
        document.dispatchEvent(new CustomEvent("sk:chat", { detail: { available: true, open: true } }));
        expect(hook("chat").hidden).toBe(true);

        current = null;
        document.dispatchEvent(new Event("fullscreenchange"));
        expect(hook("chat").hidden).toBe(false);
      });
    });

    it("shows picture-in-picture only when supported", async () => {
      await start();
      expect(hook("pip").hidden).toBe(true);
      player.dispose();

      Object.defineProperty(document, "pictureInPictureEnabled", { configurable: true, value: true });
      hook("video").requestPictureInPicture = vi.fn(async () => {});
      await start();
      expect(hook("pip").hidden).toBe(false);
      hook("pip").click();
      expect(hook("video").requestPictureInPicture).toHaveBeenCalledOnce();
      delete document.pictureInPictureEnabled;
    });
  });

  it("formats timecodes like Format.Timecode", () => {
    expect(formatTimecode(0)).toBe("0:00");
    expect(formatTimecode(59.9)).toBe("0:59");
    expect(formatTimecode(62)).toBe("1:02");
    expect(formatTimecode(3733)).toBe("1:02:13");
    expect(formatTimecode(-4)).toBe("0:00");
    expect(formatTimecode(NaN)).toBe("0:00");
  });
});
