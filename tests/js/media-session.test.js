import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  APP_ICON_ARTWORK,
  MEDIA_SESSION_ACTIONS,
  createMediaSession,
} from "../../src/StreamKeepr/wwwroot/js/media-session.js";

/** A stand-in for navigator.mediaSession that records what the player registered. */
function fakeSession({ unsupported = [] } = {}) {
  const handlers = new Map();
  return {
    metadata: null,
    playbackState: "none",
    positions: [],
    handlers,
    setActionHandler: vi.fn((action, handler) => {
      if (unsupported.includes(action)) throw new TypeError(`${action} is not supported`);
      if (handler) handlers.set(action, handler);
      else handlers.delete(action);
    }),
    setPositionState: vi.fn(function (state) {
      this.positions.push(state);
    }),
  };
}

class FakeMetadata {
  constructor(init) {
    Object.assign(this, init);
  }
}

const recording = (overrides = {}) => ({
  id: "r1",
  title: "Night chef special",
  streamerName: "Ann",
  category: "Food & Drink",
  thumbnailUrl: "/media/ann/r1/thumb.jpg",
  ...overrides,
});

describe("media-session.js", () => {
  let session;
  let actions;
  let ms;

  beforeEach(() => {
    session = fakeSession();
    actions = { play: vi.fn(), pause: vi.fn(), seekTo: vi.fn(), seekBy: vi.fn() };
    ms = createMediaSession(session, { Metadata: FakeMetadata, actions, skipSeconds: 10 });
  });

  describe("without Media Session support", () => {
    it("is a no-op that never throws", () => {
      const none = createMediaSession(undefined, { Metadata: FakeMetadata, actions });
      expect(() => {
        none.setRecording(recording(), { live: false });
        none.setPlayback({ paused: false, ended: false });
        none.setPosition({ duration: 120, time: 3, rate: 1 });
        none.dispose();
      }).not.toThrow();
    });

    it("is a no-op when MediaMetadata is missing", () => {
      const partial = createMediaSession(session, { Metadata: undefined, actions });
      partial.setRecording(recording(), { live: false });
      expect(session.metadata).toBeNull();
      expect(session.setActionHandler).not.toHaveBeenCalled();
    });
  });

  describe("metadata", () => {
    it("names the recording, streamer and category with the thumbnail as artwork", () => {
      ms.setRecording(recording(), { live: false });
      expect(session.metadata).toBeInstanceOf(FakeMetadata);
      expect(session.metadata).toEqual({
        title: "Night chef special",
        artist: "Ann",
        album: "Food & Drink",
        artwork: [{ src: "/media/ann/r1/thumb.jpg" }],
      });
    });

    it("leaves the album out without a category and falls back to the app icon", () => {
      ms.setRecording(recording({ category: null, thumbnailUrl: null }), { live: false });
      expect(session.metadata).toEqual({
        title: "Night chef special",
        artist: "Ann",
        artwork: APP_ICON_ARTWORK,
      });
      expect(session.metadata).not.toHaveProperty("album");
    });

    it("falls back to the app icons from the web manifest, relative to the base URL", () => {
      expect(APP_ICON_ARTWORK.map((a) => a.src)).toEqual(["icon-192.png", "icon-512.png"]);
    });

    it("retries with the app icon when the thumbnail is not a valid artwork URL", () => {
      class Strict extends FakeMetadata {
        constructor(init) {
          if (init.artwork.some((a) => a.src.startsWith("bad:"))) throw new TypeError("bad artwork");
          super(init);
        }
      }
      ms = createMediaSession(session, { Metadata: Strict, actions });
      expect(() => ms.setRecording(recording({ thumbnailUrl: "bad://x" }), { live: false })).not.toThrow();
      expect(session.metadata.artwork).toBe(APP_ICON_ARTWORK);
    });

    it("still offers the controls when the metadata cannot be built at all", () => {
      class Broken {
        constructor() {
          throw new TypeError("nope");
        }
      }
      ms = createMediaSession(session, { Metadata: Broken, actions });
      expect(() => ms.setRecording(recording(), { live: false })).not.toThrow();
      expect(session.metadata).toBeNull();
      expect(session.handlers.has("play")).toBe(true);
      ms.setPlayback({ paused: false, ended: false });
      expect(session.playbackState).toBe("playing");
    });

    it("replaces the metadata when the recording changes", () => {
      ms.setRecording(recording(), { live: false });
      ms.setRecording(recording({ id: "r2", title: "Speedrun", streamerName: "Bob", category: "Celeste" }), { live: false });
      expect(session.metadata.title).toBe("Speedrun");
      expect(session.metadata.artist).toBe("Bob");
      expect(session.metadata.album).toBe("Celeste");
    });

    it("follows a title or category change on the same recording", () => {
      ms.setRecording(recording(), { live: true });
      ms.setRecording(recording({ title: "Dessert round", category: "Baking" }), { live: true });
      expect(session.metadata.title).toBe("Dessert round");
      expect(session.metadata.album).toBe("Baking");
    });

    it("keeps the same metadata object when nothing it shows changed", () => {
      ms.setRecording(recording(), { live: false });
      const first = session.metadata;
      ms.setRecording(recording(), { live: false });
      expect(session.metadata).toBe(first);
    });
  });

  describe("actions", () => {
    it("routes play and pause to the player", () => {
      ms.setRecording(recording(), { live: false });
      session.handlers.get("play")();
      session.handlers.get("pause")();
      expect(actions.play).toHaveBeenCalledTimes(1);
      expect(actions.pause).toHaveBeenCalledTimes(1);
    });

    it("jumps by the OS seek offset, or the skip step without one, on a finished recording", () => {
      ms.setRecording(recording(), { live: false });
      session.handlers.get("seekbackward")({ action: "seekbackward" });
      session.handlers.get("seekforward")({ action: "seekforward" });
      session.handlers.get("seekbackward")({ action: "seekbackward", seekOffset: 15 });
      session.handlers.get("seekforward")({ action: "seekforward", seekOffset: 30 });
      expect(actions.seekBy.mock.calls).toEqual([[-10], [10], [-15], [30]]);
    });

    it("ignores a non-positive or non-finite seek offset", () => {
      ms.setRecording(recording(), { live: false });
      session.handlers.get("seekforward")({ action: "seekforward", seekOffset: 0 });
      session.handlers.get("seekbackward")({ action: "seekbackward", seekOffset: Number.NaN });
      expect(actions.seekBy.mock.calls).toEqual([[10], [-10]]);
    });

    it("scrubs to the requested time, passing fastSeek through", () => {
      ms.setRecording(recording(), { live: false });
      session.handlers.get("seekto")({ action: "seekto", seekTime: 42, fastSeek: true });
      session.handlers.get("seekto")({ action: "seekto", seekTime: 50 });
      session.handlers.get("seekto")({ action: "seekto" });
      expect(actions.seekTo.mock.calls).toEqual([[42, true], [50, false]]);
    });

    it("offers only play and pause while live", () => {
      ms.setRecording(recording(), { live: true });
      expect([...session.handlers.keys()].sort()).toEqual(["pause", "play"]);
    });

    it("drops the seek actions when an update reports the recording live again", () => {
      ms.setRecording(recording(), { live: false });
      ms.setRecording(recording(), { live: true });
      expect([...session.handlers.keys()].sort()).toEqual(["pause", "play"]);
    });

    it("adds and drops the seek actions as the recording leaves and re-enters live", () => {
      ms.setRecording(recording(), { live: true });
      ms.setRecording(recording(), { live: false });
      expect([...session.handlers.keys()].sort()).toEqual(["pause", "play", "seekbackward", "seekforward", "seekto"]);
      ms.setRecording(recording(), { live: true });
      expect([...session.handlers.keys()].sort()).toEqual(["pause", "play"]);
    });

    it("skips actions the browser does not support without failing the rest", () => {
      session = fakeSession({ unsupported: ["seekto"] });
      ms = createMediaSession(session, { Metadata: FakeMetadata, actions, skipSeconds: 10 });
      ms.setRecording(recording(), { live: false });
      expect([...session.handlers.keys()].sort()).toEqual(["pause", "play", "seekbackward", "seekforward"]);
    });

    it("lists every action it manages", () => {
      expect([...MEDIA_SESSION_ACTIONS].sort()).toEqual(["pause", "play", "seekbackward", "seekforward", "seekto"]);
    });
  });

  describe("playback state", () => {
    it("follows playing, paused and ended", () => {
      ms.setRecording(recording(), { live: false });
      ms.setPlayback({ paused: false, ended: false });
      expect(session.playbackState).toBe("playing");
      ms.setPlayback({ paused: true, ended: false });
      expect(session.playbackState).toBe("paused");
      ms.setPlayback({ paused: false, ended: true });
      expect(session.playbackState).toBe("paused");
    });

    it("stays none until a recording is set", () => {
      ms.setPlayback({ paused: false, ended: false });
      expect(session.playbackState).toBe("none");
    });
  });

  describe("position state", () => {
    it("reports duration, position and rate for a finished recording", () => {
      ms.setRecording(recording(), { live: false });
      ms.setPosition({ duration: 120, time: 30, rate: 1.5 });
      expect(session.positions.at(-1)).toEqual({ duration: 120, position: 30, playbackRate: 1.5 });
    });

    it("clamps the position into the duration", () => {
      ms.setRecording(recording(), { live: false });
      ms.setPosition({ duration: 120, time: 121, rate: 1 });
      ms.setPosition({ duration: 120, time: -1, rate: 1 });
      expect(session.positions.map((p) => p.position)).toEqual([120, 0]);
    });

    it("clears the position while live instead of showing a fixed duration", () => {
      ms.setRecording(recording(), { live: true });
      ms.setPosition({ duration: 300, time: 290, rate: 1 });
      expect(session.setPositionState).toHaveBeenLastCalledWith();
      expect(session.positions.at(-1)).toBeUndefined();
    });

    it("clears the position when the duration is unknown or not finite", () => {
      ms.setRecording(recording(), { live: false });
      ms.setPosition({ duration: Number.NaN, time: 0, rate: 1 });
      ms.setPosition({ duration: Number.POSITIVE_INFINITY, time: 0, rate: 1 });
      ms.setPosition({ duration: 0, time: 0, rate: 1 });
      expect(session.setPositionState.mock.calls).toEqual([[], [], []]);
    });

    it("treats a zero or missing rate as normal speed", () => {
      ms.setRecording(recording(), { live: false });
      ms.setPosition({ duration: 120, time: 5, rate: 0 });
      expect(session.positions.at(-1).playbackRate).toBe(1);
    });

    it("swallows a setPositionState rejection", () => {
      ms.setRecording(recording(), { live: false });
      session.setPositionState.mockImplementation(() => {
        throw new TypeError("invalid");
      });
      expect(() => ms.setPosition({ duration: 120, time: 5, rate: 1 })).not.toThrow();
    });

    it("does nothing before a recording is set", () => {
      ms.setPosition({ duration: 120, time: 5, rate: 1 });
      expect(session.setPositionState).not.toHaveBeenCalled();
    });

    it("drops the previous recording's position on a switch", () => {
      ms.setRecording(recording(), { live: false });
      ms.setPosition({ duration: 120, time: 30, rate: 1 });
      ms.setRecording(recording({ id: "r2" }), { live: false });
      expect(session.setPositionState).toHaveBeenLastCalledWith();
    });

    it("keeps the position on an update of the same finished recording", () => {
      ms.setRecording(recording(), { live: false });
      ms.setPosition({ duration: 120, time: 30, rate: 1 });
      ms.setRecording(recording({ title: "Renamed" }), { live: false });
      expect(session.setPositionState).toHaveBeenLastCalledWith({ duration: 120, position: 30, playbackRate: 1 });
    });
  });

  describe("dispose", () => {
    it("clears metadata, handlers, playback and position state", () => {
      ms.setRecording(recording(), { live: false });
      ms.setPlayback({ paused: false, ended: false });
      ms.dispose();
      expect(session.metadata).toBeNull();
      expect(session.playbackState).toBe("none");
      expect(session.handlers.size).toBe(0);
      expect(session.setPositionState).toHaveBeenLastCalledWith();
    });

    it("ignores calls after dispose", () => {
      ms.dispose();
      ms.setRecording(recording(), { live: false });
      ms.setPlayback({ paused: false, ended: false });
      expect(session.metadata).toBeNull();
      expect(session.playbackState).toBe("none");
      expect(session.handlers.size).toBe(0);
    });
  });
});
