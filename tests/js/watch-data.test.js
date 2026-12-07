import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  createWatchDataStore,
  EMPTY_VIEWERS,
  fetchViewers,
  parseViewers,
  viewersUrl,
} from "/js/watch-data.js";

const timelineBody = (recordingId, state = "recording", wallDurationSec = 60) => ({
  v: 1,
  recordingId,
  state,
  mediaDurationSec: wallDurationSec,
  wallDurationSec,
  pieces: [{ wallStart: 0, mediaStart: 0, seconds: wallDurationSec }],
  mediaGaps: [],
});

const viewersBody = (recordingId, samples = [{ at: 0, count: 5 }], durationSec = 60) => ({
  v: 1,
  recordingId,
  durationSec,
  samples,
});

/**
 * A fake fetch answering /timeline and /viewers. Each call records its URL and signal; a handler
 * may return a body, 404, 500, or a promise (to hold the request open).
 */
function fakeFetch({
  timeline = (id) => timelineBody(id),
  viewers = (id) => viewersBody(id),
} = {}) {
  const calls = [];
  const fake = vi.fn(async (url, init) => {
    const [, id, resource] = /\/api\/recordings\/([^/]+)\/(timeline|viewers)$/.exec(url);
    calls.push({ url, resource, id: decodeURIComponent(id), signal: init?.signal, init });
    const body = await (resource === "timeline" ? timeline : viewers)(decodeURIComponent(id));
    if (body === 404) return { ok: false, status: 404, json: async () => ({}) };
    if (body === 500) return { ok: false, status: 500, json: async () => ({}) };
    return { ok: true, status: 200, json: async () => body };
  });
  fake.calls = calls;
  fake.count = (resource, id) =>
    calls.filter((call) => call.resource === resource && (id === undefined || call.id === id)).length;
  return fake;
}

/** A fetch whose responses resolve only when the test says so. */
function heldFetch() {
  const pending = [];
  const fake = fakeFetch({
    timeline: (id) => new Promise((resolve) => pending.push({ resource: "timeline", id, resolve })),
    viewers: (id) => new Promise((resolve) => pending.push({ resource: "viewers", id, resolve })),
  });
  fake.pending = pending;
  fake.answer = (resource, body) => {
    const index = pending.findIndex((entry) => entry.resource === resource);
    const [entry] = pending.splice(index, 1);
    entry.resolve(body ?? (resource === "timeline" ? timelineBody(entry.id) : viewersBody(entry.id)));
  };
  return fake;
}

async function flush() {
  for (let index = 0; index < 10; index++) await Promise.resolve();
}

describe("watch-data.js", () => {
  let store;

  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    store?.reset();
    store = null;
    vi.useRealTimers();
  });

  describe("viewers payload", () => {
    it("builds the URL, keeps well-formed samples and reports loaded", () => {
      expect(viewersUrl("a b")).toBe("/api/recordings/a%20b/viewers");
      expect(parseViewers({
        recordingId: "r1",
        durationSec: 90,
        samples: [{ at: 0, count: 3 }, { at: "x", count: 1 }, null, { at: 60, count: 4 }],
      }, "r1")).toEqual({
        recordingId: "r1",
        durationSec: 90,
        samples: [{ at: 0, count: 3 }, { at: 60, count: 4 }],
        loaded: true,
      });
      expect(EMPTY_VIEWERS.loaded).toBe(false);
    });

    it("fetches without caching, treats 404 as no samples, throws on other failures and ignores another recording", async () => {
      const fetch = fakeFetch({ viewers: () => 404 });
      expect(await fetchViewers("r1", { fetch })).toEqual({
        recordingId: "r1", durationSec: 0, samples: [], loaded: true,
      });
      expect(fetch.calls[0].init).toMatchObject({ cache: "no-store", headers: { Accept: "application/json" } });

      await expect(fetchViewers("r1", { fetch: fakeFetch({ viewers: () => 500 }) })).rejects.toThrow("HTTP 500");
      expect(await fetchViewers("r1", { fetch: fakeFetch({ viewers: () => viewersBody("r2") }) })).toBeNull();
    });
  });

  describe("active subscriptions", () => {
    it("fetches only the resources a subscriber acquires", async () => {
      const fetch = fakeFetch();
      store = createWatchDataStore({ fetch });
      const onTimeline = vi.fn();

      store.acquire("r1", { resources: ["timeline"], live: false, onTimeline });
      await flush();

      expect(fetch.count("timeline")).toBe(1);
      expect(fetch.count("viewers")).toBe(0);
      expect(onTimeline).toHaveBeenCalledOnce();
      expect(onTimeline.mock.calls[0][0]).toMatchObject({ recordingId: "r1", loaded: true });
    });

    it("shares one request and one live timer between subscribers of the same resource", async () => {
      const fetch = fakeFetch();
      store = createWatchDataStore({ fetch, refreshMs: 60_000 });

      store.acquire("r1", { resources: ["timeline"], live: true, onTimeline: () => {} });
      store.acquire("r1", { resources: ["timeline", "viewers"], live: true, onTimeline: () => {}, onViewers: () => {} });
      await flush();
      expect(fetch.count("timeline")).toBe(1);
      expect(fetch.count("viewers")).toBe(1);

      vi.advanceTimersByTime(60_000);
      await flush();
      expect(fetch.count("timeline")).toBe(2);
      expect(fetch.count("viewers")).toBe(2);
    });

    it("hands a later subscriber the cached snapshot at once without another request", async () => {
      const fetch = fakeFetch();
      store = createWatchDataStore({ fetch });
      store.acquire("r1", { resources: ["timeline"], live: false, onTimeline: () => {} });
      await flush();

      const onTimeline = vi.fn();
      store.acquire("r1", { resources: ["timeline"], live: false, onTimeline });

      expect(onTimeline).toHaveBeenCalledOnce();
      expect(onTimeline.mock.calls[0][0].recordingId).toBe("r1");
      await flush();
      expect(fetch.count("timeline")).toBe(1);
    });

    it("lets a later subscriber retry a resource whose first load failed", async () => {
      const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
      let respond = () => 500;
      const fetch = fakeFetch({ timeline: (id) => respond(id) });
      store = createWatchDataStore({ fetch });
      store.acquire("r1", { resources: ["timeline"], live: false });
      await flush();
      expect(warn).toHaveBeenCalledOnce();

      respond = (id) => timelineBody(id);
      const onTimeline = vi.fn();
      store.acquire("r1", { resources: ["timeline"], live: false, onTimeline });
      await flush();

      expect(fetch.count("timeline")).toBe(2);
      expect(onTimeline).toHaveBeenCalledOnce();
    });

    it("keeps polling while any subscriber is live, and stops when none is", async () => {
      const fetch = fakeFetch();
      store = createWatchDataStore({ fetch, refreshMs: 1_000 });
      const a = store.acquire("r1", { resources: ["timeline"], live: true });
      store.acquire("r1", { resources: ["timeline"], live: false });
      await flush();

      vi.advanceTimersByTime(1_000);
      await flush();
      expect(fetch.count("timeline")).toBe(2);

      a.setLive(false);
      vi.advanceTimersByTime(5_000);
      await flush();
      expect(fetch.count("timeline")).toBe(2);

      a.setLive(true);
      vi.advanceTimersByTime(1_000);
      await flush();
      expect(fetch.count("timeline")).toBe(3);
    });

    it("keeps the timer and snapshot for the rest when one subscriber leaves", async () => {
      const fetch = fakeFetch();
      store = createWatchDataStore({ fetch, refreshMs: 1_000 });
      const a = store.acquire("r1", { resources: ["timeline"], live: true });
      store.acquire("r1", { resources: ["timeline"], live: true });
      await flush();

      a.dispose();
      expect(store.snapshot("r1", "timeline")?.loaded).toBe(true);
      vi.advanceTimersByTime(1_000);
      await flush();
      expect(fetch.count("timeline")).toBe(2);
    });

    it("aborts the request, clears the timer and evicts the entry when the last subscriber leaves", async () => {
      const fetch = heldFetch();
      store = createWatchDataStore({ fetch, refreshMs: 1_000 });
      const a = store.acquire("r1", { resources: ["timeline", "viewers"], live: true });

      a.dispose();
      expect(fetch.calls.every((call) => call.signal.aborted)).toBe(true);
      expect(store.snapshot("r1", "timeline")).toBeNull();
      vi.advanceTimersByTime(5_000);
      expect(fetch.calls).toHaveLength(2);

      // A disposed subscription is inert.
      a.refresh();
      a.finish();
      a.dispose();
      expect(fetch.calls).toHaveLength(2);
    });

    it("keeps recordings apart: moving one island to r2 never aborts r1 while another island watches it", async () => {
      const fetch = heldFetch();
      store = createWatchDataStore({ fetch });
      const player = store.acquire("r1", { resources: ["timeline"], live: false });
      const chart = store.acquire("r1", { resources: ["timeline", "viewers"], live: false });

      // The player moves first; the chart's own update arrives later in the same render.
      player.dispose();
      const playerR2 = store.acquire("r2", { resources: ["timeline"], live: false });
      expect(fetch.calls.filter((call) => call.id === "r1").some((call) => call.signal.aborted)).toBe(false);

      chart.dispose();
      expect(fetch.calls.filter((call) => call.id === "r1").every((call) => call.signal.aborted)).toBe(true);
      expect(fetch.calls.filter((call) => call.id === "r2").some((call) => call.signal.aborted)).toBe(false);
      playerR2.dispose();
    });

    it("joins an in-flight request on refresh instead of restarting it", async () => {
      const fetch = heldFetch();
      store = createWatchDataStore({ fetch });
      const a = store.acquire("r1", { resources: ["timeline", "viewers"], live: true });
      const b = store.acquire("r1", { resources: ["timeline"], live: true });

      a.refresh();
      b.refresh();
      vi.advanceTimersByTime(60_000); // the live tick joins too
      expect(fetch.count("timeline")).toBe(1);
      expect(fetch.count("viewers")).toBe(1);
      expect(fetch.calls.some((call) => call.signal.aborted)).toBe(false);

      fetch.answer("timeline");
      fetch.answer("viewers");
      await flush();
      a.refresh();
      expect(fetch.count("timeline")).toBe(2);
    });

    it("loads each resource on its own: a failing /viewers does not hold back /timeline", async () => {
      const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
      const fetch = fakeFetch({ viewers: () => 500 });
      store = createWatchDataStore({ fetch });
      const onTimeline = vi.fn();
      const onViewers = vi.fn();
      store.acquire("r1", { resources: ["timeline", "viewers"], live: false, onTimeline, onViewers });
      await flush();

      expect(onTimeline).toHaveBeenCalledOnce();
      expect(onViewers).not.toHaveBeenCalled();
      expect(warn).toHaveBeenCalledOnce();
    });

    it("treats 404 as an empty loaded payload, keeps the last snapshot on failure and ignores another recording's body", async () => {
      const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
      let respond = () => timelineBody("r1");
      const fetch = fakeFetch({ timeline: (id) => respond(id) });
      store = createWatchDataStore({ fetch });
      const onTimeline = vi.fn();
      const sub = store.acquire("r1", { resources: ["timeline"], live: true, onTimeline });
      await flush();
      const first = store.snapshot("r1", "timeline");

      respond = () => 500;
      sub.refresh();
      await flush();
      expect(store.snapshot("r1", "timeline")).toBe(first);
      expect(warn).toHaveBeenCalledOnce();

      respond = () => timelineBody("other");
      sub.refresh();
      await flush();
      expect(store.snapshot("r1", "timeline")).toBe(first);
      expect(onTimeline).toHaveBeenCalledOnce();

      respond = () => 404;
      sub.refresh();
      await flush();
      expect(store.snapshot("r1", "timeline")).toMatchObject({ recordingId: "r1", pieces: [], loaded: true });
    });
  });

  describe("capture finish", () => {
    it("fetches the final timeline once across triggers once it reads complete", async () => {
      let state = "complete";
      const fetch = fakeFetch({ timeline: (id) => timelineBody(id, state) });
      store = createWatchDataStore({ fetch, refreshMs: 1_000 });
      const player = store.acquire("r1", { resources: ["timeline"], live: true });
      const chart = store.acquire("r1", { resources: ["timeline", "viewers"], live: true });
      await flush();
      expect(fetch.count("timeline")).toBe(1);

      player.finish(); // the engine's ENDLIST
      await flush();
      player.finish(); // VideoPlayer.update
      chart.finish(); // ViewerChart.update
      await flush();

      expect(fetch.count("timeline")).toBe(2);
      expect(fetch.count("viewers")).toBe(2);
      vi.advanceTimersByTime(10_000);
      await flush();
      expect(fetch.count("timeline")).toBe(2);
      expect(state).toBe("complete");
    });

    it("fetches the timeline again when an earlier finish fetch still read recording", async () => {
      let state = "recording";
      const fetch = fakeFetch({ timeline: (id) => timelineBody(id, state) });
      store = createWatchDataStore({ fetch });
      const player = store.acquire("r1", { resources: ["timeline"], live: true });
      await flush();

      player.finish(); // the engine saw ENDLIST before the server finalized
      await flush();
      expect(fetch.count("timeline")).toBe(2);

      state = "complete";
      player.finish(); // the circuit's update
      await flush();
      expect(fetch.count("timeline")).toBe(3);

      player.finish();
      await flush();
      expect(fetch.count("timeline")).toBe(3);
    });

    it("joins an in-flight request on finish", async () => {
      const fetch = heldFetch();
      store = createWatchDataStore({ fetch });
      const a = store.acquire("r1", { resources: ["timeline", "viewers"], live: true });
      a.finish();
      expect(fetch.count("timeline")).toBe(1);
      expect(fetch.count("viewers")).toBe(1);
    });

    it("fetches /viewers once per live -> non-live transition, and again after the session reopens", async () => {
      const fetch = fakeFetch({ timeline: (id) => timelineBody(id, "complete") });
      store = createWatchDataStore({ fetch });
      const chart = store.acquire("r1", { resources: ["viewers"], live: true });
      const other = store.acquire("r1", { resources: ["viewers"], live: true });
      await flush();
      expect(fetch.count("viewers")).toBe(1);

      chart.finish();
      await flush();
      other.finish();
      await flush();
      expect(fetch.count("viewers")).toBe(2);

      chart.setLive(true); // reopened
      await flush();
      chart.finish();
      await flush();
      expect(fetch.count("viewers")).toBe(3);
    });

    it("lets the next finish trigger retry a final /viewers fetch that failed", async () => {
      const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
      let respond = (id) => viewersBody(id);
      const fetch = fakeFetch({ viewers: (id) => respond(id) });
      store = createWatchDataStore({ fetch });
      const chart = store.acquire("r1", { resources: ["viewers"], live: true });
      const other = store.acquire("r1", { resources: ["viewers"], live: true });
      await flush();

      respond = () => 500;
      chart.finish();
      await flush();
      expect(warn).toHaveBeenCalledOnce();

      respond = (id) => viewersBody(id);
      other.finish();
      await flush();
      chart.finish();
      await flush();
      expect(fetch.count("viewers")).toBe(3);
    });

    it("refetches the finished timeline after the session reopens and finishes again", async () => {
      const fetch = fakeFetch({ timeline: (id) => timelineBody(id, "complete") });
      store = createWatchDataStore({ fetch });
      const player = store.acquire("r1", { resources: ["timeline"], live: true });
      await flush();
      player.finish();
      await flush();
      expect(fetch.count("timeline")).toBe(2);

      player.setLive(true);
      player.finish();
      await flush();
      expect(fetch.count("timeline")).toBe(3);
    });
  });

  describe("passive observers", () => {
    it("read the cached snapshots and follow later publishes without fetching", async () => {
      const fetch = fakeFetch();
      store = createWatchDataStore({ fetch });
      const onChange = vi.fn();
      const observer = store.observe("r1", onChange);
      expect(observer.timeline).toBeNull();
      expect(observer.viewers).toBeNull();
      await flush();
      expect(fetch).not.toHaveBeenCalled();

      const chart = store.acquire("r1", { resources: ["timeline", "viewers"], live: false });
      await flush();
      expect(onChange).toHaveBeenCalledTimes(2);
      expect(observer.timeline?.recordingId).toBe("r1");
      expect(observer.viewers?.samples).toEqual([{ at: 0, count: 5 }]);

      // The observer keeps what it saw after the entry is evicted.
      chart.dispose();
      expect(observer.viewers?.samples).toEqual([{ at: 0, count: 5 }]);

      const late = store.observe("r1", () => {});
      expect(late.viewers).toBeNull();

      observer.dispose();
      const again = store.acquire("r1", { resources: ["viewers"], live: false });
      await flush();
      expect(onChange).toHaveBeenCalledTimes(2);
      again.dispose();
    });

    it("start with the snapshot already loaded and ignore other recordings", async () => {
      const fetch = fakeFetch();
      store = createWatchDataStore({ fetch });
      store.acquire("r1", { resources: ["viewers"], live: false });
      store.acquire("r2", { resources: ["viewers"], live: false });
      await flush();

      const onChange = vi.fn();
      const observer = store.observe("r1", onChange);
      expect(observer.viewers?.recordingId).toBe("r1");
      expect(onChange).not.toHaveBeenCalled();
    });
  });

  it("reset aborts everything and forgets every snapshot", async () => {
    const fetch = heldFetch();
    store = createWatchDataStore({ fetch, refreshMs: 1_000 });
    store.acquire("r1", { resources: ["timeline", "viewers"], live: true });
    store.reset();
    expect(fetch.calls.every((call) => call.signal.aborted)).toBe(true);
    vi.advanceTimersByTime(5_000);
    expect(fetch.calls).toHaveLength(2);
    expect(store.snapshot("r1", "viewers")).toBeNull();
  });
});
