import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { LIVE_EDGE, createWatchSession, openPlan, progressUrl } from "../../src/StreamKeepr/wwwroot/js/watch-session.js";

describe("watch-session.js", () => {
  let save;
  let clear;
  let reachedEnd;
  let fetch;
  let media;
  let progress;

  beforeEach(() => {
    vi.useFakeTimers();
    save = vi.fn();
    clear = vi.fn();
    reachedEnd = vi.fn();
    fetch = vi.fn(() => Promise.resolve({ status: 204 }));
    media = { position: 100, duration: 600, live: false, following: false };
    progress = createWatchSession({ save, clear, reachedEnd, fetch, now: () => Date.now() });
    progress.track({
      recordingId: "r 1",
      viewer: "1001",
      position: () => media.position,
      duration: () => media.duration,
      live: () => media.live,
      following: () => media.following,
    });
  });

  afterEach(() => {
    progress.dispose();
    vi.useRealTimers();
  });

  it("saves every 15 s while playing and once on pause", () => {
    progress.playing();
    vi.advanceTimersByTime(14_999);
    expect(save).not.toHaveBeenCalled();

    vi.advanceTimersByTime(1);
    expect(save).toHaveBeenLastCalledWith("r 1", 100);

    media.position = 130;
    vi.advanceTimersByTime(15_000);
    expect(save).toHaveBeenLastCalledWith("r 1", 130);

    media.position = 140;
    progress.paused();
    expect(save).toHaveBeenLastCalledWith("r 1", 140);
    vi.advanceTimersByTime(60_000);
    expect(save).toHaveBeenCalledTimes(3);
  });

  it("sends a position near the end and leaves the end rule to the server", () => {
    media.position = 571;
    progress.paused();

    expect(save).toHaveBeenCalledExactlyOnceWith("r 1", 571);
    expect(clear).not.toHaveBeenCalled();
  });

  it("does not send again a position the server already has", async () => {
    progress.playing();
    progress.paused();
    await vi.advanceTimersByTimeAsync(5_000);
    progress.paused();
    progress.flush();

    // Marked as seen by hand since: sending it again would bring the position back.
    expect(save).toHaveBeenCalledOnce();
    expect(fetch).not.toHaveBeenCalled();

    media.position = 110;
    progress.flush();
    expect(fetch).toHaveBeenCalledOnce();
  });

  it("does not flush the end it already reported, so a recording marked unseen stays unseen", async () => {
    media.position = 600;
    progress.ended();
    await vi.advanceTimersByTimeAsync(5_000);
    progress.flush();

    expect(reachedEnd).toHaveBeenCalledExactlyOnceWith("r 1", 600);
    expect(fetch).not.toHaveBeenCalled();
  });

  it("flushes at once a position whose save never reached the server", async () => {
    vi.spyOn(console, "debug").mockImplementation(() => {});
    save.mockRejectedValue(new Error("the circuit is down"));
    progress.paused();
    await vi.advanceTimersByTimeAsync(0);
    progress.flush();

    expect(fetch).toHaveBeenCalledOnce();
  });

  it("writes nothing while the duration is unknown, so a pause during loading keeps the stored position", () => {
    media.duration = NaN;
    progress.paused();
    progress.playing();
    vi.advanceTimersByTime(15_000);

    expect(save).not.toHaveBeenCalled();
    expect(clear).not.toHaveBeenCalled();
  });

  it("never writes while following the live edge", () => {
    media.live = true;
    media.following = true;
    progress.playing();
    vi.advanceTimersByTime(60_000);
    progress.paused();
    progress.flush();
    progress.restarted();

    expect(save).not.toHaveBeenCalled();
    expect(clear).not.toHaveBeenCalled();
    expect(fetch).not.toHaveBeenCalled();
  });

  it("saves a live position behind the edge without the end margin", () => {
    // The live edge sits inside the 30 s margin, so a live pause there must still save.
    media.live = true;
    media.position = 590;
    progress.paused();
    expect(save).toHaveBeenLastCalledWith("r 1", 590);
    expect(clear).not.toHaveBeenCalled();

    progress.playing();
    media.position = 595;
    vi.advanceTimersByTime(15_000);
    expect(save).toHaveBeenLastCalledWith("r 1", 595);

    vi.advanceTimersByTime(2_000);
    progress.flush();
    expect(JSON.parse(fetch.mock.calls[0][1].body)).toEqual({ positionSec: 595, viewer: "1001" });
  });

  it("starts writing once playback leaves the live edge, without a new play", () => {
    media.live = true;
    media.following = true;
    progress.playing();
    vi.advanceTimersByTime(15_000);
    expect(save).not.toHaveBeenCalled();

    media.following = false;
    media.position = 40;
    vi.advanceTimersByTime(15_000);
    expect(save).toHaveBeenCalledExactlyOnceWith("r 1", 40);
  });

  it("clears the resume position when playback rejoins the live edge", () => {
    media.live = true;
    media.following = true;
    progress.rejoinedLive();

    expect(clear).toHaveBeenCalledExactlyOnceWith("r 1");
    expect(save).not.toHaveBeenCalled();

    // A flush right after the clear would only re-send what is no longer stored.
    progress.flush();
    expect(fetch).not.toHaveBeenCalled();
  });

  it("reports the end apart from a replay, which only clears", () => {
    progress.ended();
    expect(reachedEnd).toHaveBeenCalledExactlyOnceWith("r 1", 100);
    expect(clear).not.toHaveBeenCalled();

    progress.restarted();
    expect(clear).toHaveBeenCalledExactlyOnceWith("r 1");
    expect(reachedEnd).toHaveBeenCalledOnce();
  });

  it("flushes over HTTP with keepalive and skips a flush within 2 s of a write", () => {
    progress.flush();

    expect(fetch).toHaveBeenCalledOnce();
    const [url, init] = fetch.mock.calls[0];
    expect(url).toBe(progressUrl("r 1"));
    expect(url).toMatch(/\/api\/recordings\/r%201\/progress$/);
    expect(init).toMatchObject({
      method: "PUT",
      keepalive: true,
      headers: { "Content-Type": "application/json" },
    });
    expect(JSON.parse(init.body)).toEqual({ positionSec: 100, viewer: "1001" });

    vi.advanceTimersByTime(1_999);
    progress.flush();
    expect(fetch).toHaveBeenCalledOnce();

    progress.paused();
    vi.advanceTimersByTime(1_000);
    progress.flush();
    expect(fetch).toHaveBeenCalledOnce();

    vi.advanceTimersByTime(1_000);
    progress.flush();
    expect(fetch).toHaveBeenCalledTimes(2);
  });

  it("does not flush once disposed or without a known duration", () => {
    media.duration = NaN;
    progress.flush();
    media.duration = 600;
    progress.dispose();
    progress.flush();

    expect(fetch).not.toHaveBeenCalled();
  });

  describe("page-hide wiring", () => {
    afterEach(() => {
      Reflect.deleteProperty(document, "visibilityState");
    });

    it("flushes when the page is unloaded", () => {
      window.dispatchEvent(new Event("pagehide"));

      expect(fetch).toHaveBeenCalledOnce();
      expect(fetch.mock.calls[0][0]).toMatch(/\/api\/recordings\/r%201\/progress$/);
    });

    it("flushes when the page becomes hidden", () => {
      Object.defineProperty(document, "visibilityState", { configurable: true, get: () => "hidden" });

      document.dispatchEvent(new Event("visibilitychange"));

      expect(fetch).toHaveBeenCalledOnce();
    });

    it("does not flush when the page becomes visible again", () => {
      Object.defineProperty(document, "visibilityState", { configurable: true, get: () => "visible" });

      document.dispatchEvent(new Event("visibilitychange"));

      expect(fetch).not.toHaveBeenCalled();
    });

    it("stops listening once disposed", () => {
      progress.dispose();
      // A session that tracks again after dispose must not resurrect: the listener was removed, so
      // the hide is no longer this session's business. Without the removal this flush fires, which
      // is the only way to observe a leaked listener once the source is gone.
      progress.track({
        recordingId: "r 1",
        position: () => media.position,
        duration: () => media.duration,
        live: () => media.live,
        following: () => media.following,
      });
      Object.defineProperty(document, "visibilityState", { configurable: true, get: () => "hidden" });

      window.dispatchEvent(new Event("pagehide"));
      document.dispatchEvent(new Event("visibilitychange"));

      expect(fetch).not.toHaveBeenCalled();
    });

    it("listens from construction, once per session", () => {
      const windowSpy = vi.spyOn(window, "addEventListener");
      const documentSpy = vi.spyOn(document, "addEventListener");
      const another = createWatchSession({ save, clear, reachedEnd, fetch, now: () => Date.now() });

      try {
        // A built session is a wired session: no caller has to remember the flush wiring.
        expect(windowSpy.mock.calls.filter(([type]) => type === "pagehide")).toHaveLength(1);
        expect(documentSpy.mock.calls.filter(([type]) => type === "visibilitychange")).toHaveLength(1);
      } finally {
        another.dispose();
        windowSpy.mockRestore();
        documentSpy.mockRestore();
      }
    });
  });

  it("keeps a throwing source callback from escaping the page-hide listener", () => {
    progress.track({
      recordingId: "r 1",
      position: () => {
        throw new Error("the player is gone");
      },
      duration: () => 600,
      live: () => false,
      following: () => false,
    });

    expect(() => progress.flush()).not.toThrow();
    expect(fetch).not.toHaveBeenCalled();
  });

  it("reports a rejected circuit save without an unhandled rejection", async () => {
    const debug = vi.spyOn(console, "debug").mockImplementation(() => {});
    save.mockRejectedValue(new Error("the circuit is gone"));

    try {
      progress.paused();
      await Promise.resolve();
      await Promise.resolve();

      expect(debug).toHaveBeenCalledWith(
        "Stream Keepr: watch position update failed.",
        expect.any(Error),
      );
    } finally {
      debug.mockRestore();
    }
  });
});

describe("openPlan", () => {
  it("opens a live capture without a stored position at the live edge", () => {
    expect(openPlan({ state: "recording", resumeSec: null })).toEqual({ live: true, startAt: LIVE_EDGE, autoplay: false });
    expect(openPlan({ state: "reconnecting", resumeSec: 0 }).startAt).toBe(LIVE_EDGE);
  });

  it("opens a live capture with a stored position there, not at the edge", () => {
    expect(openPlan({ state: "recording", resumeSec: 120 })).toEqual({ live: true, startAt: 120, autoplay: false });
  });

  it("opens a finished recording at its stored position, or at the start without one", () => {
    expect(openPlan({ state: "saved", resumeSec: 42 })).toEqual({ live: false, startAt: 42, autoplay: false });
    expect(openPlan({ state: "saved", resumeSec: null }).startAt).toBeNull();
    expect(openPlan({ state: "saved" }).startAt).toBeNull();
  });

  it("ignores a stored position that is not a positive number", () => {
    for (const resumeSec of [0, -5, Number.NaN, Infinity, "30", undefined]) {
      expect(openPlan({ state: "saved", resumeSec }).startAt).toBeNull();
    }
  });

  it("plays only for an explicit library selection", () => {
    expect(openPlan({ state: "saved", resumeSec: 42, autoplay: true }).autoplay).toBe(true);
    expect(openPlan({ state: "saved", resumeSec: 42, autoplay: "yes" }).autoplay).toBe(false);
    expect(openPlan({ state: "recording", autoplay: undefined }).autoplay).toBe(false);
  });
});
