// @vitest-environment node
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  FAILED_NOTICE,
  createChatTransport,
  messageKey,
} from "../../src/StreamKeepr/wwwroot/js/chat-transport.js";

// The transport is driven the way the pane drives it: a fake fetch, fake timers, no DOM.

const VIEW = {
  recordingId: "r1",
  state: "complete",
  hasChat: true,
  limit: 300,
  maxSyncOffsetSec: 30,
  syncOffsetSec: 0,
};
const LIVE = { ...VIEW, state: "recording" };

const row = (id, mt, extra = {}) => ({
  id, mt, at: 1_000 + mt, login: "alice", display: "Alice", text: `text ${id}`, ...extra,
});

// The state the fake server reports; `start` sets it from the recording it opens.
let serverState = "complete";

/** The payload for a request: the query's own range, unless `reply` overrides a field. */
function respond(url, reply = {}) {
  const params = url.searchParams;
  return {
    v: 1,
    recordingId: "r1",
    state: serverState,
    hasChat: true,
    fromSec: Number(params.get("fromSec") ?? 0),
    toSec: Number(params.get("toSec")),
    messages: [],
    gaps: [],
    hasMoreBefore: false,
    hasMoreAfter: false,
    ...reply,
  };
}

/** A fetch answered by `reply(url)`, with every request and its abort signal recorded. */
function fakeFetch(reply = () => ({})) {
  const calls = [];
  const fetch = vi.fn(async (url, { signal }) => {
    calls.push({ url, signal });
    const result = reply(url);
    if (result instanceof Error) throw result;
    return { ok: true, json: async () => respond(url, result) };
  });
  return { fetch, calls };
}

/** A fetch whose responses the test settles, one per request. */
function pendingFetch() {
  const calls = [];
  const fetch = vi.fn((url, { signal }) => new Promise((resolve) => {
    calls.push({
      url,
      signal,
      resolve: (reply = {}) => resolve({ ok: true, json: async () => respond(url, reply) }),
    });
  }));
  return { fetch, calls };
}

const query = (call) => Object.fromEntries(call.url.searchParams);
const isTail = (call) => call.url.searchParams.get("tail") === "true";

function setup({ fetch, ...options }) {
  const changes = [];
  const transport = createChatTransport({
    fetch,
    origin: "http://localhost",
    onChange: (change) => changes.push(change),
    ...options,
  });
  const types = () => changes.map((change) => change.type);
  return { transport, changes, types };
}

/** Opens the recording and lands the playhead at `time`, which requests the first tail. */
function start(transport, { view = VIEW, time = 10 } = {}) {
  serverState = view.state;
  transport.load(view);
  transport.setOpen(true);
  transport.playhead({ time, paused: false });
  transport.settle();
}

const flush = () => vi.advanceTimersByTimeAsync(0);
const tick = (ms) => vi.advanceTimersByTimeAsync(ms);

beforeEach(() => {
  vi.useFakeTimers();
  serverState = "complete";
  vi.spyOn(console, "debug").mockImplementation(() => {});
});

afterEach(() => {
  vi.useRealTimers();
});

describe("chat transport: tail and window selection", () => {
  it("requests the newest tail at the playhead and publishes it", async () => {
    const { fetch, calls } = fakeFetch(() => ({ messages: [row("a", 5)], fromSec: 0, toSec: 10 }));
    const { transport, changes } = setup({ fetch });

    start(transport);
    await flush();

    expect(calls).toHaveLength(1);
    expect(query(calls[0])).toEqual({
      tail: "true", toSec: "10.000", limit: "300", syncOffsetSec: "0.000",
    });
    expect(changes.filter((c) => c.type === "synced")).toEqual([
      { type: "synced", added: 1, notice: "" },
    ]);
    const window = transport.snapshot();
    expect(window.messages.map((m) => m.id)).toEqual(["a"]);
    expect(window).toMatchObject({ loaded: true, loadedTo: 10, state: "complete", hasChat: true });
  });

  it("fetches nothing while closed, and one tail once opened", async () => {
    const { fetch, calls } = fakeFetch();
    const { transport } = setup({ fetch });

    transport.load(VIEW);
    transport.settle();
    transport.playhead({ time: 10, paused: false });
    await flush();
    expect(calls).toHaveLength(0);

    transport.setOpen(true);
    transport.settle();
    await flush();
    expect(calls.map(isTail)).toEqual([true]);
  });

  it("polls the live tail every 0.5 s while playing, and not while paused, hidden or closed", async () => {
    let hidden = false;
    const { fetch, calls } = fakeFetch();
    const { transport } = setup({ fetch, isHidden: () => hidden });
    start(transport, { view: LIVE });
    await flush();
    expect(calls).toHaveLength(1);

    await tick(500);
    expect(calls).toHaveLength(2);
    expect(calls.every(isTail)).toBe(true);
    expect(query(calls[1]).toSec).toBe("10.000");

    hidden = true;
    await tick(1000);
    expect(calls).toHaveLength(2);
    hidden = false;

    transport.playhead({ time: 10, paused: true });
    await tick(1000);
    expect(calls).toHaveLength(2);
    transport.playhead({ time: 10, paused: false });

    transport.setOpen(false);
    await tick(1000);
    expect(calls).toHaveLength(2);
  });

  it("does not poll a finished recording", async () => {
    const { fetch, calls } = fakeFetch();
    const { transport } = setup({ fetch });
    start(transport);
    await flush();

    await tick(2000);

    expect(calls).toHaveLength(1);
  });

  it("reads a complete recording ahead with a window query once the playhead nears its end", async () => {
    const { fetch, calls } = fakeFetch((url) => (isTail({ url }) ? { toSec: 100 } : {}));
    const { transport } = setup({ fetch });
    start(transport, { time: 50 });
    await flush();
    expect(calls).toHaveLength(1);

    // 50 + 30 s of lookahead is short of the loaded end at 100 s: nothing to read yet.
    transport.playhead({ time: 51, paused: false });
    await flush();
    expect(calls).toHaveLength(1);

    transport.playhead({ time: 75, paused: false });
    await flush();

    expect(calls).toHaveLength(2);
    expect(query(calls[1])).toEqual({
      fromSec: "95.000", toSec: "220.000", limit: "300", syncOffsetSec: "0.000",
    });
  });

  it("continues from the last row exactly when the limit cut a window short", async () => {
    const tail = { toSec: 100 };
    const cut = { messages: [row("a", 101), row("b", 102)], toSec: 195 };
    const { fetch, calls } = fakeFetch((url) => (isTail({ url }) ? tail : cut));
    const { transport } = setup({ fetch });
    start(transport, { view: { ...VIEW, limit: 2 }, time: 90 });
    await flush();

    transport.playhead({ time: 95, paused: false });
    await flush();
    transport.playhead({ time: 96, paused: false });
    await flush();

    expect(query(calls[1]).fromSec).toBe("95.000");
    // The cut window ended at its last row, 102 s; the next read starts there, with no overlap.
    expect(query(calls[2]).fromSec).toBe("102.000");
  });

  it("stops reading ahead once the recording's chat has ended", async () => {
    const { fetch, calls } = fakeFetch((url) => (isTail({ url }) ? { toSec: 100 } : { toSec: 110 }));
    const { transport } = setup({ fetch });
    start(transport, { time: 90 });
    await flush();

    transport.playhead({ time: 95, paused: false });
    await flush();
    expect(calls).toHaveLength(2);

    // The server clamped the window to the end of the recording (110 < the 215 s asked for).
    transport.playhead({ time: 96, paused: false });
    await flush();
    expect(calls).toHaveLength(2);
  });

  it("announces a forward move within the kept window as a seek, and a small one as playback", async () => {
    const { fetch } = fakeFetch(() => ({ toSec: 100 }));
    const { transport, changes } = setup({ fetch });
    start(transport, { time: 50 });
    await flush();
    changes.length = 0;

    transport.playhead({ time: 50.4, paused: false });
    transport.playhead({ time: 60, paused: false });

    expect(changes.filter((c) => c.type === "advanced")).toEqual([
      { type: "advanced", seek: false },
      { type: "advanced", seek: true },
    ]);
  });
});

describe("chat transport: fresh tails", () => {
  async function loadedAt(time, { view = VIEW, reply } = {}) {
    const served = fakeFetch(reply ?? (() => ({ fromSec: Math.max(0, time - 30) })));
    const harness = setup({ fetch: served.fetch });
    start(harness.transport, { view, time });
    await flush();
    served.calls.length = 0;
    harness.changes.length = 0;
    return { ...harness, ...served };
  }

  it("starts over with a fresh tail on a backward seek", async () => {
    const { transport, calls, types } = await loadedAt(100);

    transport.playhead({ time: 60, paused: false });
    await flush();

    expect(types()).toContain("reset");
    expect(calls.map(isTail)).toEqual([true]);
    expect(query(calls[0]).toSec).toBe("60.000");
  });

  it("starts over with a fresh tail on a seek far forward", async () => {
    const { transport, calls } = await loadedAt(100);

    transport.playhead({ time: 221, paused: false });
    await flush();

    expect(calls.map(isTail)).toEqual([true]);
    expect(query(calls[0]).toSec).toBe("221.000");
  });

  it("keeps the window for a forward seek that stays within it", async () => {
    const { transport, calls, types } = await loadedAt(100);

    transport.playhead({ time: 150, paused: false });
    await flush();

    expect(types()).not.toContain("reset");
    expect(calls.every((call) => !isTail(call))).toBe(true);
  });

  it("reads on past windows the limit cut short of a paused playhead", async () => {
    // A busy chat: ten messages a second, so a 300-row window holds 30 s. The player resumes
    // at 100 s, paused, after a tail at 0 loaded: no tick will ask for the rest.
    const all = Array.from({ length: 3_000 }, (_, i) => row(`m${i}`, i / 10));
    const { fetch, calls } = fakeFetch((url) => {
      const params = url.searchParams;
      const to = Number(params.get("toSec"));
      if (params.get("tail") === "true") return { messages: all.filter((m) => m.mt <= to).slice(-300) };
      const from = Number(params.get("fromSec"));
      return { messages: all.filter((m) => m.mt >= from && m.mt <= to).slice(0, 300) };
    });
    const { transport, changes, types } = setup({ fetch });
    start(transport, { time: 0 });
    await flush();
    changes.length = 0;

    transport.playhead({ time: 100, paused: true });
    await flush();

    expect(types()).not.toContain("reset");
    expect(transport.snapshot().messages.at(-1).mt).toBeGreaterThanOrEqual(100);
    // It stops once the chat reaches the playhead: no reading ahead while paused.
    const count = calls.length;
    await tick(5_000);
    expect(calls).toHaveLength(count);
  });

  it("starts over when the playhead has run past the loaded chat", async () => {
    // A live tail ends at the playhead; a playhead 120 s beyond it would exceed the window cap.
    const { transport, calls, types } = await loadedAt(100, { view: LIVE });

    transport.playhead({ time: 100.5, paused: false });
    transport.playhead({ time: 100.9, paused: false });
    expect(types()).not.toContain("reset");

    transport.playhead({ time: 130, paused: false });
    await tick(500);
    expect(calls.length).toBeGreaterThan(0);
  });

  it("refetches around the playhead with a changed sync offset, clamped to the limit", async () => {
    const { transport, calls } = await loadedAt(100);

    transport.setSyncOffset(1.5);
    await flush();
    transport.setSyncOffset(1.5);
    transport.setSyncOffset(45);
    await flush();

    expect(calls.map((call) => query(call).syncOffsetSec)).toEqual(["1.500", "30.000"]);
    expect(calls.every(isTail)).toBe(true);
  });

  it("takes the offset of a newly loaded recording and fetches its tail", async () => {
    const { transport, calls, types } = await loadedAt(100);

    const changed = transport.load({ ...VIEW, recordingId: "r2", syncOffsetSec: -4 });
    transport.settle();
    await flush();

    expect(changed).toBe(true);
    expect(types()).toContain("reset");
    expect(calls).toHaveLength(1);
    expect(calls[0].url.pathname).toBe("/api/recordings/r2/chat");
    expect(query(calls[0])).toMatchObject({ tail: "true", syncOffsetSec: "-4.000" });
  });

  it("opens another recording at the start, not at the previous recording's playhead", async () => {
    const { transport, calls } = await loadedAt(500);

    transport.load({ ...VIEW, recordingId: "r2" });
    transport.settle();
    await flush();

    expect(calls).toHaveLength(1);
    expect(query(calls[0]).toSec).toBe("0.000");
  });

  it("polls a live tail at once for a forward seek while paused", async () => {
    serverState = "recording";
    const { transport, calls, types } = await loadedAt(100, { view: LIVE });

    transport.playhead({ time: 100, paused: true });
    transport.playhead({ time: 160, paused: true });
    await flush();

    expect(types()).not.toContain("reset");
    expect(calls.map(isTail)).toEqual([true]);
    expect(query(calls[0]).toSec).toBe("160.000");
  });

  it("keeps the window when the same recording reloads", async () => {
    const { transport, calls, types } = await loadedAt(100);

    const changed = transport.load({ ...VIEW });
    transport.settle();
    await flush();

    expect(changed).toBe(false);
    expect(types()).not.toContain("reset");
    expect(calls).toHaveLength(0);
  });

  it("keeps what the endpoint reported when a lagging library summary reloads the recording", async () => {
    const { fetch, calls } = fakeFetch();
    const { transport } = setup({ fetch });
    start(transport, { view: { ...LIVE, state: "starting", hasChat: false } });
    serverState = "recording";
    await flush();
    expect(transport.snapshot()).toMatchObject({ state: "recording", hasChat: true });

    // The library catches up a step behind the endpoint: still starting, no chat yet.
    transport.load({ ...LIVE, state: "starting", hasChat: false });
    expect(transport.snapshot()).toMatchObject({ state: "recording", hasChat: true });
    await tick(500);
    expect(calls).toHaveLength(2);
    expect(isTail(calls[1])).toBe(true);

    // A final state from the library applies at once: polling stops.
    transport.load({ ...LIVE, state: "complete" });
    transport.settle();
    expect(transport.snapshot().state).toBe("complete");
    await tick(2000);
    expect(calls).toHaveLength(2);
  });

  it("takes the library's state for another recording, before its endpoint has answered", () => {
    const { fetch } = pendingFetch();
    const { transport } = setup({ fetch });
    start(transport, { view: LIVE });
    transport.load({ ...LIVE, recordingId: "r2", state: "starting", hasChat: false });
    expect(transport.snapshot()).toMatchObject({ state: "starting", hasChat: false });
    transport.load({ ...LIVE, recordingId: "r2", state: "recording", hasChat: true });
    expect(transport.snapshot()).toMatchObject({ state: "recording", hasChat: true });
  });
});

describe("chat transport: one main request", () => {
  it("keeps one request in flight until it answers", async () => {
    const { fetch, calls } = pendingFetch();
    const { transport } = setup({ fetch });
    start(transport, { view: LIVE });

    // Ticks, resumes and small playhead moves while it loads add no second request.
    transport.playhead({ time: 10.2, paused: false });
    transport.resume();
    transport.wake();
    await tick(2000);

    expect(calls).toHaveLength(1);
  });

  it("replaces the request in flight on a seek and ignores its late answer", async () => {
    const { fetch, calls } = pendingFetch();
    const { transport, changes } = setup({ fetch });
    start(transport);

    transport.playhead({ time: 90, paused: false });
    expect(calls).toHaveLength(2);
    expect(calls[0].signal.aborted).toBe(true);
    expect(query(calls[1]).toSec).toBe("90.000");

    calls[0].resolve({ messages: [row("stale", 5)] });
    await flush();
    expect(changes.filter((c) => c.type === "synced")).toHaveLength(0);

    calls[1].resolve({ messages: [row("fresh", 85)] });
    await flush();
    expect(transport.snapshot().messages.map((m) => m.id)).toEqual(["fresh"]);
  });

  it("replaces the request in flight on a sync offset change", async () => {
    const { fetch, calls } = pendingFetch();
    const { transport } = setup({ fetch });
    start(transport);

    transport.setSyncOffset(2);

    expect(calls[0].signal.aborted).toBe(true);
    expect(query(calls[1]).syncOffsetSec).toBe("2.000");
  });

  it("replaces the request in flight when another recording loads", async () => {
    const { fetch, calls } = pendingFetch();
    const { transport } = setup({ fetch });
    start(transport);

    transport.load({ ...VIEW, recordingId: "r2" });
    transport.settle();

    expect(calls[0].signal.aborted).toBe(true);
    expect(calls[1].url.pathname).toBe("/api/recordings/r2/chat");
  });

  it("drops an answer to a request for a window that was reset while the pane was closed", async () => {
    const { fetch, calls } = pendingFetch();
    const { transport, changes } = setup({ fetch });
    start(transport);

    transport.setOpen(false);
    transport.setSyncOffset(3);
    expect(calls[0].signal.aborted).toBe(true);
    calls[0].resolve({ messages: [row("old-offset", 5)] });
    await flush();

    expect(changes.filter((c) => c.type === "synced")).toHaveLength(0);
    expect(transport.snapshot().messages).toEqual([]);
    expect(transport.snapshot().loading).toBe(false);
  });

  it("reports the request's start and end so the pane can mark the log busy", async () => {
    const { fetch, calls } = pendingFetch();
    const { transport, changes } = setup({ fetch });
    start(transport);
    expect(changes.filter((c) => c.type === "loading")).toEqual([{ type: "loading", loading: true }]);

    calls[0].resolve();
    await flush();

    expect(changes.filter((c) => c.type === "loading").at(-1)).toEqual({
      type: "loading", loading: false,
    });
    expect(transport.snapshot().loading).toBe(false);
  });
});

describe("chat transport: retry", () => {
  it("backs off 1 s, doubling to 30 s, and starts over after a success", async () => {
    let failing = true;
    const { fetch, calls } = fakeFetch(() => (failing ? new Error("down") : {}));
    const { transport, changes } = setup({ fetch });
    start(transport);
    await flush();
    expect(changes).toContainEqual({ type: "failed", notice: FAILED_NOTICE });
    expect(FAILED_NOTICE).toBe("Chat could not be loaded.");

    // The pane's playhead events are what retry the load; the same time is not a seek.
    const attempt = async (wait, time = 10) => {
      const before = calls.length;
      await tick(wait - 1);
      transport.playhead({ time, paused: false });
      await flush();
      expect(calls.length).toBe(before);
      await tick(1);
      transport.playhead({ time, paused: false });
      await flush();
      expect(calls.length).toBe(before + 1);
    };

    for (const wait of [1000, 2000, 4000, 8000, 16000, 30_000, 30_000]) await attempt(wait);

    failing = false;
    await tick(30_000);
    transport.playhead({ time: 10, paused: false });
    await flush();
    expect(changes.filter((c) => c.type === "synced")).toHaveLength(1);

    // The success cleared the backoff: the next failure waits 1 s again.
    failing = true;
    transport.playhead({ time: 300, paused: false });
    await flush();
    await attempt(1000, 300);
  });

  it("treats a non-OK response as a failure", async () => {
    const fetch = vi.fn(async () => ({ ok: false, status: 503, json: async () => ({}) }));
    const { transport, types } = setup({ fetch });

    start(transport);
    await flush();

    expect(types()).toContain("failed");
    expect(transport.snapshot().loaded).toBe(false);
  });

  it("does not report an abort as a failure", async () => {
    const { fetch } = pendingFetch();
    const { transport, types } = setup({ fetch });
    start(transport);

    transport.dispose();
    await flush();

    expect(types()).not.toContain("failed");
  });
});

describe("chat transport: backfill", () => {
  const BACKFILL_VIEW = { ...VIEW, state: "complete" };

  function backfillSetup({ older = () => ({ hasMoreBefore: true }), ...options } = {}) {
    const served = fakeFetch((url) => (isTail({ url })
      ? { fromSec: 3000, toSec: 3010, hasMoreBefore: true, messages: [row("tail", 3005)] }
      : older(url)));
    const harness = setup({ fetch: served.fetch, ...options });
    return { ...harness, ...served };
  }

  it("fills older chat in 120 s chunks from the tail's oldest row, newest chunk first", async () => {
    const { transport, calls, changes } = backfillSetup({
      older: (url) => (url.searchParams.get("fromSec") === "2760.000"
        ? { hasMoreBefore: false, messages: [row("old", 2800)] }
        : { hasMoreBefore: true }),
    });

    start(transport, { view: BACKFILL_VIEW, time: 3010 });
    await flush();
    await flush();
    await flush();

    const windows = calls.filter((call) => !isTail(call));
    expect(windows.map((call) => [query(call).fromSec, query(call).toSec])).toEqual([
      ["2880.000", "3000.000"],
      ["2760.000", "2880.000"],
    ]);
    expect(changes.filter((c) => c.type === "backfilled")).toHaveLength(2);
    expect(transport.snapshot().messages.map((m) => m.id)).toEqual(["old", "tail"]);
    expect(transport.snapshot().windowFrom).toBe(2760);
  });

  it("stops 30 minutes back from the tail's oldest row", async () => {
    const { transport, calls } = backfillSetup();

    start(transport, { view: BACKFILL_VIEW, time: 3010 });
    for (let i = 0; i < 30; i++) await flush();

    const windows = calls.filter((call) => !isTail(call));
    expect(windows).toHaveLength(15);
    expect(query(windows.at(-1)).fromSec).toBe("1200.000");
  });

  it("stops when the chat or recording starts", async () => {
    const { transport, calls } = backfillSetup({
      older: () => ({ hasMoreBefore: false }),
    });

    start(transport, { view: BACKFILL_VIEW, time: 3010 });
    for (let i = 0; i < 5; i++) await flush();

    expect(calls.filter((call) => !isTail(call))).toHaveLength(1);
  });

  it("stops once the pane's log is full", async () => {
    let full = false;
    const { transport, calls, changes } = backfillSetup({ logFull: () => full });
    changes.push = (change) => {
      if (change.type === "backfilled") full = true;
      return Array.prototype.push.call(changes, change);
    };

    start(transport, { view: BACKFILL_VIEW, time: 3010 });
    for (let i = 0; i < 6; i++) await flush();

    expect(calls.filter((call) => !isTail(call))).toHaveLength(1);
  });

  it("does not start when the log is already full", async () => {
    const { transport, calls } = backfillSetup({ logFull: () => true });

    start(transport, { view: BACKFILL_VIEW, time: 3010 });
    for (let i = 0; i < 4; i++) await flush();

    expect(calls.filter((call) => !isTail(call))).toHaveLength(0);
  });

  it("stops without merging a chunk that hit the limit", async () => {
    const { transport, calls, changes } = backfillSetup({
      older: () => ({ hasMoreBefore: true, messages: [row("a", 2900), row("b", 2901)] }),
    });

    start(transport, { view: { ...BACKFILL_VIEW, limit: 2 }, time: 3010 });
    for (let i = 0; i < 6; i++) await flush();

    expect(calls.filter((call) => !isTail(call))).toHaveLength(1);
    expect(changes.filter((c) => c.type === "backfilled")).toHaveLength(0);
    expect(transport.snapshot().messages.map((m) => m.id)).toEqual(["tail"]);
  });

  it("ends quietly after a failed chunk", async () => {
    const { transport, calls, types } = backfillSetup({ older: () => new Error("down") });

    start(transport, { view: BACKFILL_VIEW, time: 3010 });
    for (let i = 0; i < 5; i++) await flush();

    expect(calls.filter((call) => !isTail(call))).toHaveLength(1);
    expect(types()).not.toContain("failed");
  });

  it("does not backfill from a tail that starts at the beginning", async () => {
    const { fetch, calls } = fakeFetch(() => ({ fromSec: 0, hasMoreBefore: true }));
    const { transport } = setup({ fetch });

    start(transport);
    for (let i = 0; i < 3; i++) await flush();

    expect(calls).toHaveLength(1);
  });

  it("runs on its own request, which a poll does not abort, while a seek does", async () => {
    const backfillCalls = [];
    const mainCalls = [];
    const fetch = vi.fn((url, { signal }) => new Promise((resolve) => {
      const call = {
        url, signal,
        resolve: (reply = {}) => resolve({ ok: true, json: async () => respond(url, reply) }),
      };
      (isTail(call) ? mainCalls : backfillCalls).push(call);
    }));
    const { transport } = setup({ fetch });
    start(transport, { view: { ...LIVE }, time: 3010 });
    mainCalls[0].resolve({ fromSec: 3000, toSec: 3010, hasMoreBefore: true });
    await flush();
    expect(backfillCalls).toHaveLength(1);

    await tick(500);
    expect(mainCalls).toHaveLength(2);
    expect(backfillCalls[0].signal.aborted).toBe(false);
    expect(mainCalls[0].signal.aborted).toBe(false);

    transport.playhead({ time: 500, paused: false });
    expect(backfillCalls[0].signal.aborted).toBe(true);
  });
});

describe("chat transport: merge and reconcile", () => {
  it("lets a tail response remove the rows it omits within its range and keeps older scrollback", async () => {
    let served = {
      fromSec: 20, toSec: 60, messages: [row("old", 30), row("a", 55), row("b", 58)],
    };
    const { fetch } = fakeFetch(() => served);
    const { transport } = setup({ fetch });
    start(transport, { view: LIVE, time: 60 });
    await flush();
    expect(transport.snapshot().messages.map((m) => m.id)).toEqual(["old", "a", "b"]);

    // b was deleted. The tail now covers 50 s onwards, so `old` at 30 s is scrollback.
    served = { fromSec: 50, toSec: 60, messages: [row("a", 55)] };
    await tick(500);

    expect(transport.snapshot().messages.map((m) => m.id)).toEqual(["old", "a"]);
  });

  it("does not reconcile a window read, which only adds", async () => {
    let served = { fromSec: 0, toSec: 60, messages: [row("a", 10), row("b", 20)] };
    const { fetch } = fakeFetch((url) => (isTail({ url }) ? served : { messages: [row("c", 70)] }));
    const { transport } = setup({ fetch });
    start(transport, { time: 50 });
    await flush();

    transport.playhead({ time: 55, paused: false });
    await flush();

    expect(transport.snapshot().messages.map((m) => m.id)).toEqual(["a", "b"]);
    transport.playhead({ time: 75, paused: false });
    await flush();
    expect(transport.snapshot().messages.map((m) => m.id)).toEqual(["a", "b", "c"]);
  });

  it("dedupes by message id and counts only new rows", async () => {
    const { fetch } = fakeFetch(() => ({ messages: [row("a", 5), row("a", 5, { text: "edited" })] }));
    const { transport, changes } = setup({ fetch });
    start(transport, { view: LIVE });
    await flush();
    await tick(500);

    const synced = changes.filter((c) => c.type === "synced");
    expect(synced.map((c) => c.added)).toEqual([1, 0]);
    expect(transport.snapshot().messages).toHaveLength(1);
    // The later copy of an id replaces the earlier one.
    expect(transport.snapshot().messages[0].text).toBe("edited");
  });

  it("keys a message with no id by its time, chatter and text", () => {
    expect(messageKey({ id: "x", at: 1, login: "a", text: "t" })).toBe("x");
    expect(messageKey({ id: "", at: 1, login: "a", text: "t" })).toBe("1-a-t");
  });

  it("orders rows by media time, then id, and shows only those the playhead has reached", async () => {
    const { fetch } = fakeFetch(() => ({
      messages: [row("c", 8), row("b", 5), row("a", 5), row("later", 11)],
    }));
    const { transport } = setup({ fetch });
    start(transport, { time: 10 });
    await flush();

    expect(transport.snapshot().messages.map((m) => m.id)).toEqual(["a", "b", "c"]);

    // Half a second of lead: a row at 11 s is not shown at 10.4 s, and is at 10.5 s.
    transport.playhead({ time: 10.4, paused: false });
    expect(transport.snapshot().messages.map((m) => m.id)).toEqual(["a", "b", "c"]);
    transport.playhead({ time: 10.5, paused: false });
    expect(transport.snapshot().messages.map((m) => m.id)).toEqual(["a", "b", "c", "later"]);
  });

  it("merges gaps without duplicates, sorted, and shows one once the playhead reaches it", async () => {
    const gapA = { from: 30, to: 40, seconds: 10 };
    const gapB = { from: 5, to: 8, seconds: 3 };
    const { fetch } = fakeFetch(() => ({ gaps: [gapA, gapB] }));
    const { transport } = setup({ fetch });
    start(transport, { view: LIVE, time: 10 });
    await flush();
    await tick(500);

    expect(transport.snapshot().gaps).toEqual([gapB]);

    transport.playhead({ time: 29.6, paused: false });
    expect(transport.snapshot().gaps).toEqual([gapB, gapA]);
  });

  it("keeps the newest 1000 rows and raises the loaded range's start past the rows it dropped", async () => {
    const rows = Array.from({ length: 1100 }, (_, i) => row(`m${i}`, i));
    const { fetch } = fakeFetch(() => ({ fromSec: 0, toSec: 2000, messages: rows }));
    const { transport } = setup({ fetch });
    start(transport, { view: { ...VIEW, limit: 5000 }, time: 2000 });
    await flush();

    const window = transport.snapshot();

    expect(window.messages).toHaveLength(1000);
    expect(window.messages[0].id).toBe("m100");
    expect(window.windowFrom).toBe(100);
  });
});

describe("chat transport: state the pane reflects", () => {
  it("publishes the state and chat flag the server reports", async () => {
    const { fetch } = fakeFetch(() => ({ state: "recording", hasChat: true }));
    const { transport } = setup({ fetch });
    start(transport, { view: { ...VIEW, state: "reconnecting", hasChat: false } });
    expect(transport.snapshot()).toMatchObject({ state: "reconnecting", hasChat: false });

    await flush();

    expect(transport.snapshot()).toMatchObject({ state: "recording", hasChat: true });
  });

  it("does not take a starting timeline as proof that chat loaded", async () => {
    const { fetch } = fakeFetch(() => ({
      state: "starting", hasChat: false, fromSec: 0, toSec: 10, messages: [],
    }));
    const { transport } = setup({ fetch });
    start(transport, { view: LIVE });
    await flush();

    expect(transport.snapshot().loadedTo).toBe(0);
    expect(transport.snapshot().state).toBe("starting");
  });

  it("stops its timer and aborts its requests on dispose", async () => {
    const { fetch, calls } = pendingFetch();
    const { transport } = setup({ fetch });
    start(transport, { view: LIVE });

    transport.dispose();
    await tick(2000);

    expect(calls[0].signal.aborted).toBe(true);
    expect(calls).toHaveLength(1);
    expect(vi.getTimerCount()).toBe(0);
  });
});
