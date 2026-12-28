import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  CUT_HIT_PX,
  CUT_MERGE_PX,
  adjacentMediaGapTime,
  findSeekCutNear,
  formatGapDurationWords,
  formatSeekGapsDescription,
  mergeSeekCuts,
  visibleSeekGaps,
} from "/js/seek-gaps.js";
import { createPlayer } from "../../src/StreamKeepr/Components/Features/Player/VideoPlayer.razor.js";
import { createViewerChart } from "../../src/StreamKeepr/Components/Features/Player/ViewerChart.razor.js";
import { createWatchDataStore, watchData as pageWatchData } from "../../src/StreamKeepr/wwwroot/js/watch-data.js";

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
      <button role="menuitemradio" data-rate="1" aria-checked="true"><svg data-icon="Check"></svg></button>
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
    <button data-sk="chat" aria-label="Chat" aria-pressed="false" hidden><svg data-icon="Chat"></svg></button>
    <button data-sk="pip" aria-label="Picture in picture" hidden><svg data-icon="PictureInPictureAlt"></svg></button>
    <button data-sk="theater" aria-label="Theater mode" aria-pressed="false"><svg data-icon="WidthWide"></svg></button>
    <button data-sk="fullscreen" aria-label="Full screen"><svg data-icon="Fullscreen"></svg></button>
  </div>`;

const hook = (name) => document.querySelector(`[data-sk="${name}"]`);

function createFakeEngine() {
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

  const engine = {
    load: vi.fn(async (opts) => {
      state = { ...state, live: opts.live, busy: false, error: null, waiting: null };
      callbacks.onState({ ...state });
    }),
    setLive: vi.fn((live) => {
      state = { ...state, live };
    }),
    play: vi.fn(),
    pause: vi.fn(),
    togglePlay: vi.fn(),
    seek: vi.fn(),
    userSeek: vi.fn((time) => {
      state = { ...state, time };
      callbacks.onTime({
        time: state.time,
        duration: state.duration,
        rawDuration: state.rawDuration,
        bufferedEnd: state.bufferedEnd,
        seekableEnd: state.seekableEnd,
        hasMetadata: state.hasMetadata,
        metadataChanged: false,
        dispatchPlayhead: false,
        forcePlayhead: false,
      });
    }),
    seekBy: vi.fn(),
    goLive: vi.fn(),
    retry: vi.fn(),
    setVolume: vi.fn(() => ({ volume: 1, muted: false, speed: 1 })),
    toggleMute: vi.fn(() => ({ volume: 1, muted: true, speed: 1 })),
    setRate: vi.fn(() => ({ volume: 1, muted: false, speed: 1 })),
    applyPrefs: vi.fn(),
    getState: () => ({ ...state }),
    dispose: vi.fn(),
  };

  return {
    createEngine: vi.fn((_video, cbs) => {
      callbacks = cbs;
      return engine;
    }),
    engine,
    pushMetadata(duration, time = 0) {
      state = { ...state, duration, rawDuration: duration, time, hasMetadata: true };
      callbacks.onTime({
        time: state.time,
        duration: state.duration,
        rawDuration: state.rawDuration,
        bufferedEnd: state.bufferedEnd,
        seekableEnd: state.seekableEnd,
        hasMetadata: true,
        metadataChanged: true,
        dispatchPlayhead: false,
        forcePlayhead: false,
      });
    },
    pushState(patch) {
      state = { ...state, ...patch };
      callbacks.onState({ ...state });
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
    durationSec: 1000,
    resumeSec: null,
    autoplay: false,
    chapters: [],
    statsOpen: false,
    theater: false,
    theaterAvailable: true,
    ...overrides,
  };
}

function timelineResponse(recordingId, mediaGaps, extra = {}) {
  return {
    ok: true,
    status: 200,
    json: () => Promise.resolve({
      v: 1,
      recordingId,
      state: "complete",
      mediaDurationSec: 1000,
      wallDurationSec: 1600,
      pieces: [],
      mediaGaps,
      ...extra,
    }),
  };
}

describe("seek-gaps.js pure helpers", () => {
  it("excludes gaps at 0 or at/beyond the media end", () => {
    const gaps = [
      { kind: "unrecorded", wallStart: 0, mediaAt: 0, seconds: 60 },
      { kind: "unrecorded", wallStart: 300, mediaAt: 200, seconds: 60 },
      { kind: "ad", wallStart: 700, mediaAt: 500, seconds: 90 },
      { kind: "unrecorded", wallStart: 1200, mediaAt: 1000, seconds: 30 },
    ];
    expect(visibleSeekGaps(gaps, 1000).map((g) => g.mediaAt)).toEqual([200, 500]);
  });

  it("merges cuts closer than 6 px and keeps separated cuts distinct", () => {
    expect(CUT_MERGE_PX).toBe(6);
    const gaps = [
      { kind: "unrecorded", wallStart: 100, mediaAt: 100, seconds: 120 },
      { kind: "ad", wallStart: 225, mediaAt: 105, seconds: 90 },
      { kind: "ad", wallStart: 800, mediaAt: 500, seconds: 60 },
    ];

    // At 1000 px width: x = 100, 105 (5 px apart < 6 px -> merged), 500 (separate)
    const narrow = mergeSeekCuts(gaps, 1000, 1000);
    expect(narrow).toHaveLength(2);
    expect(narrow[0].gaps).toHaveLength(2);
    expect(narrow[0].kind).toBe("mixed");
    expect(narrow[0].totalSeconds).toBe(210);
    expect(narrow[1].gaps).toHaveLength(1);
    expect(narrow[1].kind).toBe("ad");

    // At 2000 px width: x = 200, 210 (10 px apart >= 6 px -> unmerged)
    const wide = mergeSeekCuts(gaps, 1000, 2000);
    expect(wide).toHaveLength(3);
  });

  it("finds a cut within ±4 px and ignores pointers outside ±4 px", () => {
    expect(CUT_HIT_PX).toBe(4);
    const cuts = mergeSeekCuts(
      [{ kind: "ad", wallStart: 500, mediaAt: 500, seconds: 90 }],
      1000,
      1000,
    );
    expect(findSeekCutNear(cuts, 0.504, 1000)?.kind).toBe("ad");
    expect(findSeekCutNear(cuts, 0.496, 1000)?.kind).toBe("ad");
    expect(findSeekCutNear(cuts, 0.505, 1000)).toBeNull();
    expect(findSeekCutNear(cuts, 0.495, 1000)).toBeNull();
  });

  it("navigates every unmerged gap with adjacentMediaGapTime and returns null at ends", () => {
    const gaps = [
      { kind: "unrecorded", wallStart: 100, mediaAt: 100, seconds: 60 },
      { kind: "ad", wallStart: 162, mediaAt: 102, seconds: 90 },
      { kind: "unrecorded", wallStart: 500, mediaAt: 400, seconds: 120 },
    ];

    expect(adjacentMediaGapTime(gaps, 0, 1000, 1)).toBe(100);
    expect(adjacentMediaGapTime(gaps, 100, 1000, 1)).toBe(102);
    expect(adjacentMediaGapTime(gaps, 102, 1000, 1)).toBe(400);
    expect(adjacentMediaGapTime(gaps, 400, 1000, 1)).toBeNull();

    expect(adjacentMediaGapTime(gaps, 500, 1000, -1)).toBe(400);
    expect(adjacentMediaGapTime(gaps, 400, 1000, -1)).toBe(102);
    expect(adjacentMediaGapTime(gaps, 102, 1000, -1)).toBe(100);
    expect(adjacentMediaGapTime(gaps, 100, 1000, -1)).toBeNull();
  });

  it("formats aria-describedby summary for unmerged unrecorded and ad-break gaps", () => {
    expect(formatGapDurationWords(600)).toBe("10 minutes");
    expect(formatGapDurationWords(90)).toBe("1 minute 30 seconds");
    expect(formatGapDurationWords(45)).toBe("45 seconds");

    const text = formatSeekGapsDescription(
      [
        { kind: "unrecorded", wallStart: 3733, mediaAt: 3733, seconds: 600 },
        { kind: "ad", wallStart: 4500, mediaAt: 4000, seconds: 90 },
      ],
      5000,
    );
    expect(text).toBe(
      "2 media gaps: 1:02:13, not recorded for 10 minutes; 1:06:40, ad break for 1 minute 30 seconds",
    );
    expect(formatSeekGapsDescription([], 5000)).toBe("");
  });
});

/** Lets a timeline request run to completion (fetch, body, publish) before the next step. */
async function settle() {
  for (let index = 0; index < 10; index++) await Promise.resolve();
}

describe("VideoPlayer seek bar media gaps", () => {
  let resizeCallback = null;
  let disconnectSpy = null;
  let seekWidth = 1000;

  beforeEach(() => {
    document.body.innerHTML = MARKUP;
    vi.useFakeTimers();
    seekWidth = 1000;
    resizeCallback = null;
    disconnectSpy = vi.fn();

    vi.stubGlobal(
      "ResizeObserver",
      class {
        constructor(cb) {
          resizeCallback = cb;
        }
        observe() {}
        disconnect() {
          disconnectSpy();
        }
      },
    );

    vi.spyOn(hook("seek"), "getBoundingClientRect").mockImplementation(() => ({
      left: 0,
      top: 0,
      right: seekWidth,
      bottom: 28,
      width: seekWidth,
      height: 28,
    }));
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("renders cuts, shows unrecorded and ad-break tooltips within ±4 px, and never snaps seeks", async () => {
    const gaps = [
      { kind: "unrecorded", wallStart: 200, mediaAt: 200, seconds: 632 },
      { kind: "ad", wallStart: 1200, mediaAt: 600, seconds: 90 },
    ];
    const fetchMock = vi.fn().mockResolvedValue(timelineResponse("rec-1", gaps));
    const fake = createFakeEngine();
    const player = createPlayer(document.querySelector("[data-sk-player]"), {
      createEngine: fake.createEngine,
      fetch: fetchMock,
    });

    await player.load(makeView());
    fake.pushMetadata(1000, 0);
    await Promise.resolve();
    await Promise.resolve();

    const cuts = [...document.querySelectorAll("[data-sk-cuts] .cut")];
    expect(cuts).toHaveLength(2);
    expect(cuts[0].dataset.gapKind).toBe("unrecorded");
    expect(cuts[1].dataset.gapKind).toBe("ad");

    const gapTip = hook("hover-time").querySelector(".media-gap");
    // Hover within ±4 px of the unrecorded cut (x = 200)
    hook("seek").dispatchEvent(new MouseEvent("pointermove", { clientX: 203 }));
    expect(gapTip.hidden).toBe(false);
    expect(gapTip.textContent).toBe("Not recorded · 10:32");

    // Hover away from any cut
    hook("seek").dispatchEvent(new MouseEvent("pointermove", { clientX: 350 }));
    expect(gapTip.hidden).toBe(true);
    expect(gapTip.textContent).toBe("");

    // Hover within ±4 px of the ad-break cut (x = 600)
    hook("seek").dispatchEvent(new MouseEvent("pointermove", { clientX: 597 }));
    expect(gapTip.hidden).toBe(false);
    expect(gapTip.textContent).toBe("Ad break · 1:30");

    // Seeking near a cut does not snap to the cut's mediaAt
    hook("seek").dispatchEvent(new MouseEvent("pointerdown", { clientX: 597, button: 0 }));
    hook("seek").dispatchEvent(new MouseEvent("pointerup", { clientX: 597, button: 0 }));
    expect(fake.engine.userSeek).toHaveBeenCalledWith(597);

    player.dispose();
  });

  it("merges cuts closer than 6 px, recomputes on resize, and formats merged ad/mixed tooltips", async () => {
    const gaps = [
      { kind: "ad", wallStart: 200, mediaAt: 200, seconds: 90 },
      { kind: "ad", wallStart: 294, mediaAt: 204, seconds: 90 },
      { kind: "unrecorded", wallStart: 700, mediaAt: 600, seconds: 120 },
      { kind: "ad", wallStart: 823, mediaAt: 603, seconds: 60 },
      { kind: "unrecorded", wallStart: 885, mediaAt: 605, seconds: 72 },
    ];
    const fetchMock = vi.fn().mockResolvedValue(timelineResponse("rec-1", gaps));
    const fake = createFakeEngine();
    const player = createPlayer(document.querySelector("[data-sk-player]"), {
      createEngine: fake.createEngine,
      fetch: fetchMock,
    });

    await player.load(makeView());
    fake.pushMetadata(1000, 0);
    await Promise.resolve();
    await Promise.resolve();

    // At width 1000 px: (200, 204) -> 4 px apart -> merged into 1 ad-breaks cut;
    // (600, 603, 605) -> 3 px & 2 px apart -> merged into 1 media-gaps cut.
    let cuts = [...document.querySelectorAll("[data-sk-cuts] .cut")];
    expect(cuts).toHaveLength(2);
    expect(cuts[0].dataset.gapKind).toBe("ad");
    expect(cuts[0].dataset.gapCount).toBe("2");
    expect(cuts[1].dataset.gapKind).toBe("mixed");
    expect(cuts[1].dataset.gapCount).toBe("3");

    const gapTip = hook("hover-time").querySelector(".media-gap");
    hook("seek").dispatchEvent(new MouseEvent("pointermove", { clientX: 202 }));
    expect(gapTip.textContent).toBe("2 ad breaks · 3:00");

    hook("seek").dispatchEvent(new MouseEvent("pointermove", { clientX: 602 }));
    expect(gapTip.textContent).toBe("3 media gaps · 4:12");

    // Resize to 4000 px: all cuts are now >= 8 px apart -> unmerged (5 cuts)
    seekWidth = 4000;
    resizeCallback?.();
    cuts = [...document.querySelectorAll("[data-sk-cuts] .cut")];
    expect(cuts).toHaveLength(5);

    player.dispose();
    expect(disconnectSpy).toHaveBeenCalled();
  });

  it("populates unmerged aria-describedby without changing aria-valuetext and jumps every gap with Shift+Arrow", async () => {
    const gaps = [
      { kind: "unrecorded", wallStart: 200, mediaAt: 200, seconds: 600 },
      { kind: "ad", wallStart: 803, mediaAt: 203, seconds: 90 },
    ];
    const fetchMock = vi.fn().mockResolvedValue(timelineResponse("rec-1", gaps));
    const fake = createFakeEngine();
    const player = createPlayer(document.querySelector("[data-sk-player]"), {
      createEngine: fake.createEngine,
      fetch: fetchMock,
    });

    await player.load(makeView());
    fake.pushMetadata(1000, 0);
    await Promise.resolve();
    await Promise.resolve();

    // Even though the 2 cuts merge visually at 1000 px, aria-describedby lists both unmerged.
    const descId = hook("seek").getAttribute("aria-describedby");
    expect(descId).toBeTruthy();
    expect(document.getElementById(descId)?.textContent).toBe(
      "2 media gaps: 3:20, not recorded for 10 minutes; 3:23, ad break for 1 minute 30 seconds",
    );
    expect(hook("seek").getAttribute("aria-valuetext")).toBe("0:00 of 16:40");

    // Shift+ArrowRight visits every unmerged gap and does nothing past the last.
    hook("seek").dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowRight", shiftKey: true, bubbles: true }));
    expect(fake.engine.userSeek).toHaveBeenLastCalledWith(200);

    hook("seek").dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowRight", shiftKey: true, bubbles: true }));
    expect(fake.engine.userSeek).toHaveBeenLastCalledWith(203);

    fake.engine.userSeek.mockClear();
    hook("seek").dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowRight", shiftKey: true, bubbles: true }));
    expect(fake.engine.userSeek).not.toHaveBeenCalled();

    // Shift+ArrowLeft steps back to the first gap and does nothing before it.
    hook("seek").dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowLeft", shiftKey: true, bubbles: true }));
    expect(fake.engine.userSeek).toHaveBeenLastCalledWith(200);

    fake.engine.userSeek.mockClear();
    hook("seek").dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowLeft", shiftKey: true, bubbles: true }));
    expect(fake.engine.userSeek).not.toHaveBeenCalled();

    player.dispose();
  });

  it("refetches timeline every 60 s while live, on Reconnecting -> Recording, once on finish, and handles 404/errors", async () => {
    const warnSpy = vi.spyOn(console, "warn").mockImplementation(() => {});
    let callCount = 0;
    const fetchMock = vi.fn(() => {
      callCount += 1;
      if (callCount === 3) return Promise.resolve({ ok: false, status: 500 });
      return Promise.resolve(
        timelineResponse("rec-live", [{ kind: "unrecorded", wallStart: 100, mediaAt: 100, seconds: 60 }]),
      );
    });

    const fake = createFakeEngine();
    const player = createPlayer(document.querySelector("[data-sk-player]"), {
      createEngine: fake.createEngine,
      fetch: fetchMock,
    });

    // 1. Initial load while recording
    await player.load(makeView({ recordingId: "rec-live", state: "recording" }));
    fake.pushMetadata(1000, 0);
    await settle();
    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(document.querySelectorAll("[data-sk-cuts] .cut")).toHaveLength(1);

    // 2. 60 s live refresh
    vi.advanceTimersByTime(60_000);
    await settle();
    expect(fetchMock).toHaveBeenCalledTimes(2);

    // 3. Reconnecting -> Recording triggers immediate refetch (500 keeps existing cuts + logs warning)
    player.update(makeView({ recordingId: "rec-live", state: "reconnecting" }));
    expect(fetchMock).toHaveBeenCalledTimes(2);
    player.update(makeView({ recordingId: "rec-live", state: "recording" }));
    await settle();
    expect(fetchMock).toHaveBeenCalledTimes(3);
    expect(warnSpy).toHaveBeenCalled();
    expect(document.querySelectorAll("[data-sk-cuts] .cut")).toHaveLength(1);

    // 4. Capture finishes -> stops 60 s timer and fetches once more
    player.update(makeView({ recordingId: "rec-live", state: "saved" }));
    await settle();
    expect(fetchMock).toHaveBeenCalledTimes(4);

    vi.advanceTimersByTime(120_000);
    expect(fetchMock).toHaveBeenCalledTimes(4);

    // 5. 404 on a new recording means no gaps and no aria-describedby
    fetchMock.mockResolvedValueOnce({ ok: false, status: 404 });
    await player.load(makeView({ recordingId: "rec-404", state: "saved" }));
    fake.pushMetadata(1000, 0);
    await settle();
    expect(document.querySelectorAll("[data-sk-cuts] .cut")).toHaveLength(0);
    expect(hook("seek").hasAttribute("aria-describedby")).toBe(false);

    player.dispose();
  });

  describe("with the Viewers chart on the same watch-data store", () => {
    const CHART_MARKUP = `
      <section data-viewers-panel><span data-viewers-hint></span>
        <div data-sk-viewers>
          <div data-sk="viewer-chart"><svg data-sk="viewer-svg"></svg><span data-sk="tip-viewers"></span></div>
          <table><tbody data-sk="rows-viewers"></tbody></table>
        </div>
      </section>`;

    /** Answers /timeline with `timelineState` and /viewers with one sample; counts each. */
    function islandFetch() {
      const fake = vi.fn(async (url) => {
        const recordingId = decodeURIComponent(/\/recordings\/([^/]+)\//.exec(url)[1]);
        if (url.endsWith("/timeline"))
          return timelineResponse(recordingId, [], { state: fake.timelineState });
        return {
          ok: true,
          status: 200,
          json: async () => ({ v: 1, recordingId, durationSec: 60, samples: [{ at: 0, count: 5 }] }),
        };
      });
      fake.timelineState = "recording";
      fake.count = (resource) => fake.mock.calls.filter(([url]) => url.endsWith(`/${resource}`)).length;
      return fake;
    }

    function mount({ chart = true, state = "recording" } = {}) {
      document.body.insertAdjacentHTML("beforeend", CHART_MARKUP);
      const fetch = islandFetch();
      const watchData = createWatchDataStore({ fetch });
      const fake = createFakeEngine();
      const player = createPlayer(document.querySelector("[data-sk-player]"), {
        createEngine: fake.createEngine,
        fetch: vi.fn(),
        watchData,
      });
      const viewerChart = chart
        ? createViewerChart(document.querySelector("[data-sk-viewers]"), { watchData })
        : null;
      return {
        fetch,
        fake,
        player,
        viewerChart,
        watchData,
        async start() {
          await player.load(makeView({ recordingId: "rec-live", state }));
          viewerChart?.init({ recordingId: "rec-live", state });
          await settle();
        },
        dispose() {
          viewerChart?.dispose();
          player.dispose();
          watchData.reset();
        },
      };
    }

    it("fetches /timeline and /viewers once each on load and once each per live tick", async () => {
      const page = mount();
      await page.start();
      expect(page.fetch.count("timeline")).toBe(1);
      expect(page.fetch.count("viewers")).toBe(1);

      vi.advanceTimersByTime(60_000);
      await settle();
      expect(page.fetch.count("timeline")).toBe(2);
      expect(page.fetch.count("viewers")).toBe(2);
      page.dispose();
    });

    it("fetches only /timeline for the player alone", async () => {
      const page = mount({ chart: false });
      await page.start();
      vi.advanceTimersByTime(60_000);
      await settle();

      expect(page.fetch.count("timeline")).toBe(2);
      expect(page.fetch.count("viewers")).toBe(0);
      page.dispose();
    });

    it("fetches the final timeline and samples once across the engine, player and chart finish triggers", async () => {
      const page = mount();
      await page.start();
      page.fetch.timelineState = "complete";

      page.fake.pushState({ live: false }); // ENDLIST, before the circuit says so
      await settle();
      page.player.update(makeView({ recordingId: "rec-live", state: "saved" }));
      page.viewerChart.update({ state: "saved" });
      await settle();

      expect(page.fetch.count("timeline")).toBe(2);
      expect(page.fetch.count("viewers")).toBe(2);
      vi.advanceTimersByTime(180_000);
      await settle();
      expect(page.fetch.count("timeline")).toBe(2);
      expect(page.fetch.count("viewers")).toBe(2);
      page.dispose();
    });

    it("fetches the timeline again when the engine's early finish fetch still read recording", async () => {
      const page = mount({ chart: false });
      await page.start();

      page.fake.pushState({ live: false });
      await settle();
      expect(page.fetch.count("timeline")).toBe(2);

      page.fetch.timelineState = "complete";
      page.player.update(makeView({ recordingId: "rec-live", state: "saved" }));
      await settle();
      expect(page.fetch.count("timeline")).toBe(3);
      page.dispose();
    });
  });

  it("gives a player with its own fetch a store of its own, never the page's", async () => {
    const fetchMock = vi.fn().mockResolvedValue(timelineResponse("rec-own", []));
    const player = createPlayer(document.querySelector("[data-sk-player]"), {
      createEngine: createFakeEngine().createEngine,
      fetch: fetchMock,
    });
    await player.load(makeView({ recordingId: "rec-own", state: "saved" }));
    await settle();

    expect(fetchMock).toHaveBeenCalledOnce();
    expect(pageWatchData.snapshot("rec-own", "timeline")).toBeNull();
    player.dispose();
  });
});
