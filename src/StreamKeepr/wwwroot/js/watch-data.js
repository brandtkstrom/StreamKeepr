// The watch page's one owner of GET /api/recordings/{id}/timeline and /viewers (ADR-0019 keeps
// them two endpoints; player-contract §§5, 10). Islands that need the data fetched (VideoPlayer:
// timeline; ViewerChart: timeline and viewers) acquire an active subscription; islands that only
// read it (ViewerCountValue, StatsPanel) observe passively and never cause a request.
//
// Per recording and per resource the store keeps one snapshot, at most one request in flight and
// one refresh timer, which runs while any active subscriber says the recording is live. The first
// active subscriber starts the load; later ones get the cached snapshot and share the request and
// timer; the last one to leave aborts the request, stops the timer and evicts the entry, so memory
// stays bounded to the recordings being watched. Entries are keyed by recording id, so islands
// moving between recordings one after another during a Blazor render never abort each other.

import { fetchTimeline, TIMELINE_REFRESH_MS } from "/js/recording-timeline.js";

/** The live refresh cadence for both resources. */
export const WATCH_DATA_REFRESH_MS = TIMELINE_REFRESH_MS;

export const EMPTY_VIEWERS = Object.freeze({
  recordingId: null,
  durationSec: 0,
  samples: Object.freeze([]),
  loaded: false,
});

export function viewersUrl(recordingId) {
  return `/api/recordings/${encodeURIComponent(recordingId)}/viewers`;
}

/**
 * Validates a `/api/recordings/{id}/viewers` body: keeps well-formed samples only (the endpoint
 * already orders them oldest first).
 * @param {unknown} body
 * @param {string} recordingId
 */
export function parseViewers(body, recordingId) {
  const list = Array.isArray(body?.samples) ? body.samples : [];
  return {
    recordingId,
    durationSec: Number.isFinite(body?.durationSec) ? body.durationSec : 0,
    samples: list
      .filter((sample) => Number.isFinite(sample?.at) && Number.isFinite(sample?.count))
      .map((sample) => ({ at: sample.at, count: sample.count })),
    loaded: true,
  };
}

/**
 * Fetches `/api/recordings/{id}/viewers`. A 404 is a recording without samples; other non-2xx
 * responses throw; a body for another recording returns `null` so the caller ignores it.
 * @param {string} recordingId
 * @param {{ fetch?: typeof globalThis.fetch, signal?: AbortSignal }} [options]
 */
export async function fetchViewers(recordingId, { fetch = globalThis.fetch?.bind(globalThis), signal } = {}) {
  if (!recordingId || typeof fetch !== "function") return null;

  const response = await fetch(viewersUrl(recordingId), {
    signal,
    cache: "no-store",
    headers: { Accept: "application/json" },
  });

  if (response.status === 404) return parseViewers({ recordingId, samples: [] }, recordingId);
  if (!response.ok) throw new Error(`Viewer samples returned HTTP ${response.status}.`);

  const body = await response.json();
  if (body?.recordingId !== recordingId) return null;
  return parseViewers(body, recordingId);
}

// Per resource: its fetch, its name in a warning, its subscriber callback, and whether a response
// loaded after a capture finish is final, so later finish triggers have nothing left to fetch.
// /timeline says so itself (`state: "complete"`); /viewers has no state to tell a final answer
// from an early one, so any successful load after the finish is final (one fetch per finish).
const RESOURCES = Object.freeze({
  timeline: {
    load: fetchTimeline,
    label: "recording timeline",
    callback: "onTimeline",
    isFinal: (data) => data.state === "complete",
  },
  viewers: {
    load: fetchViewers,
    label: "viewer samples",
    callback: "onViewers",
    isFinal: () => true,
  },
});

/**
 * @typedef {"timeline" | "viewers"} WatchResource
 * @typedef {{
 *   setLive(live: boolean): void,
 *   refresh(): void,
 *   finish(): void,
 *   dispose(): void,
 * }} WatchSubscription
 * @typedef {{ readonly timeline: object | null, readonly viewers: object | null, dispose(): void }} WatchObserver
 */

/**
 * @param {{ fetch?: typeof globalThis.fetch, refreshMs?: number }} [options]
 *   `fetch` defaults to the page's fetch, looked up per request; `refreshMs` is the live cadence.
 */
export function createWatchDataStore({
  fetch = (...args) => globalThis.fetch(...args),
  refreshMs = WATCH_DATA_REFRESH_MS,
} = {}) {
  /** @type {Map<string, Map<WatchResource, ReturnType<typeof createSlot>>>} */
  const entries = new Map();
  /** @type {Map<string, Set<{ timeline: object | null, viewers: object | null, onChange: Function }>>} */
  const observers = new Map();

  function createSlot(recordingId, resource) {
    return {
      recordingId,
      resource,
      subscribers: new Set(),
      snapshot: null,
      request: null, // the AbortController of the request in flight
      timer: 0,
      // Capture finish: `finishing` from a finish trigger until the session is live again;
      // `settled` once further finish triggers have nothing left to fetch.
      finishing: false,
      settled: false,
    };
  }

  function slotFor(recordingId, resource) {
    let entry = entries.get(recordingId);
    if (!entry) {
      entry = new Map();
      entries.set(recordingId, entry);
    }
    let slot = entry.get(resource);
    if (!slot) {
      slot = createSlot(recordingId, resource);
      entry.set(resource, slot);
    }
    return slot;
  }

  function publish(slot, data) {
    slot.snapshot = data;
    const { callback } = RESOURCES[slot.resource];
    for (const subscriber of [...slot.subscribers]) subscriber.handlers[callback]?.(data);
    for (const observer of [...(observers.get(slot.recordingId) ?? [])]) {
      observer[slot.resource] = data;
      observer.onChange(slot.resource, data);
    }
  }

  /** Starts a request unless one is in flight for this slot, which the caller then joins. */
  function load(slot) {
    if (slot.request || typeof fetch !== "function") return;
    const controller = new AbortController();
    slot.request = controller;
    const { load: fetchResource, label, isFinal } = RESOURCES[slot.resource];

    void (async () => {
      try {
        const data = await fetchResource(slot.recordingId, { fetch, signal: controller.signal });
        if (controller.signal.aborted || !data) return;
        if (slot.finishing && isFinal(data)) slot.settled = true;
        publish(slot, data);
      } catch (error) {
        if (controller.signal.aborted) return;
        // Keep what is shown; the next refresh or trigger tries again.
        console.warn(`Stream Keepr: ${label} could not be loaded.`, error);
      } finally {
        if (slot.request === controller) slot.request = null;
      }
    })();
  }

  function syncTimer(slot) {
    const live = [...slot.subscribers].some((subscriber) => subscriber.live);
    if (live && !slot.timer) slot.timer = setInterval(() => load(slot), refreshMs);
    else if (!live && slot.timer) {
      clearInterval(slot.timer);
      slot.timer = 0;
    }
  }

  function reopen(slot) {
    slot.finishing = false;
    slot.settled = false;
  }

  function finishSlot(slot) {
    if (slot.settled) return;
    slot.finishing = true;
    load(slot);
  }

  function evict(slot) {
    clearInterval(slot.timer);
    slot.timer = 0;
    slot.request?.abort();
    slot.request = null;
    const entry = entries.get(slot.recordingId);
    entry?.delete(slot.resource);
    if (entry?.size === 0) entries.delete(slot.recordingId);
  }

  /**
   * An active subscription: the first one for a resource loads it; while it says live, the
   * resource refreshes every `refreshMs`. Handlers get the cached snapshot at once when one is
   * loaded, then every later publish.
   * @param {string} recordingId
   * @param {{
   *   resources: WatchResource[],
   *   live?: boolean,
   *   onTimeline?: (data: object) => void,
   *   onViewers?: (data: object) => void,
   * }} options
   * @returns {WatchSubscription}
   */
  function acquire(recordingId, { resources, live = false, onTimeline, onViewers }) {
    if (!recordingId) throw new Error("watch-data: acquire needs a recording id.");
    const subscriber = { live: Boolean(live), handlers: { onTimeline, onViewers } };
    const slots = [...new Set(resources)].map((resource) => {
      if (!RESOURCES[resource]) throw new Error(`watch-data: unknown resource "${resource}".`);
      return slotFor(recordingId, resource);
    });
    let disposed = false;

    for (const slot of slots) {
      slot.subscribers.add(subscriber);
      if (subscriber.live) reopen(slot);
      syncTimer(slot);
      // Nothing cached yet: load it, joining the first subscriber's request when one is in
      // flight, or retrying when that one failed.
      if (!slot.snapshot) load(slot);
      else subscriber.handlers[RESOURCES[slot.resource].callback]?.(slot.snapshot);
    }

    return {
      /** The recording is (or is no longer) live for this subscriber; live again reopens it. */
      setLive(next) {
        if (disposed) return;
        const wasLive = subscriber.live;
        subscriber.live = Boolean(next);
        for (const slot of slots) {
          if (!wasLive && subscriber.live) reopen(slot);
          syncTimer(slot);
        }
      },
      /** Reconnecting -> Recording: refresh now (joining a request already in flight). */
      refresh() {
        if (disposed) return;
        for (const slot of slots) load(slot);
      },
      /** The capture finished: stop this subscriber's polling and fetch the final data once. */
      finish() {
        if (disposed) return;
        subscriber.live = false;
        for (const slot of slots) {
          syncTimer(slot);
          finishSlot(slot);
        }
      },
      dispose() {
        if (disposed) return;
        disposed = true;
        for (const slot of slots) {
          slot.subscribers.delete(subscriber);
          if (slot.subscribers.size === 0) evict(slot);
          else syncTimer(slot);
        }
      },
    };
  }

  /**
   * A passive observer: reads the cached snapshots and follows later publishes for one
   * recording, without fetching or holding a timer. It keeps the last snapshots it saw.
   * @param {string} recordingId
   * @param {(resource: WatchResource, data: object) => void} onChange
   * @returns {WatchObserver}
   */
  function observe(recordingId, onChange) {
    const observer = {
      timeline: snapshot(recordingId, "timeline"),
      viewers: snapshot(recordingId, "viewers"),
      onChange,
    };
    let forRecording = observers.get(recordingId);
    if (!forRecording) {
      forRecording = new Set();
      observers.set(recordingId, forRecording);
    }
    forRecording.add(observer);

    return {
      get timeline() {
        return observer.timeline;
      },
      get viewers() {
        return observer.viewers;
      },
      dispose() {
        const current = observers.get(recordingId);
        current?.delete(observer);
        if (current?.size === 0) observers.delete(recordingId);
      },
    };
  }

  /** The cached snapshot of one resource, or null when no active subscriber holds it. */
  function snapshot(recordingId, resource) {
    return entries.get(recordingId)?.get(resource)?.snapshot ?? null;
  }

  /** Aborts every request, stops every timer and forgets every snapshot and observer. */
  function reset() {
    for (const entry of [...entries.values()]) {
      for (const slot of [...entry.values()]) evict(slot);
    }
    entries.clear();
    observers.clear();
  }

  return { acquire, observe, snapshot, reset };
}

/** The page's store: every island on the watch page shares it unless a test injects another. */
export const watchData = createWatchDataStore();

/**
 * The store an island uses: the one it was given; else, when it was given its own `fetch` or
 * `refreshMs` (a test), an isolated store it owns and must `reset()` on dispose; else the page's.
 * @param {{ watchData?: ReturnType<typeof createWatchDataStore>, fetch?: typeof globalThis.fetch, refreshMs?: number }} deps
 */
export function resolveWatchData({ watchData: given, fetch, refreshMs }) {
  if (given) return { store: given, owned: false };
  if (fetch !== undefined || refreshMs !== undefined)
    return { store: createWatchDataStore({ fetch, refreshMs }), owned: true };
  return { store: watchData, owned: false };
}
