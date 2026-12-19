// Chat replay transport: which chat window is loaded, and how it is fetched and kept current.
// ChatPane.razor.js owns the DOM and feeds this module the playhead, open state and sync offset;
// the module owns the fetch, abort and single-flight rules, retry and backoff, tail
// reconciliation, merge and dedupe, backfill, and the loaded range, and publishes what changed
// through `onChange`. It never touches the DOM: the pane is the only DOM owner. The pane's
// behaviour contract is docs/frontend-foundation-contract.md; the endpoint's is
// docs/backend-ui-contract.md §3b.
import { isLiveState } from "/js/recording-state.js";

const POLL_MS = 500;
// After a failed fetch, wait before the next attempt; the wait doubles up to the cap.
const RETRY_MIN_MS = 1000;
const RETRY_MAX_MS = 30_000;
const WINDOW_AFTER_SEC = 120;
// Each continuation re-reads this much before what is loaded; ids dedupe the overlap.
const OVERLAP_SEC = 5;
// A complete recording fetches its next window when the playhead gets this close to its end.
const LOOKAHEAD_SEC = 30;
// Scrollback kept. Older rows drop off the top so a 12-hour live session does not grow the DOM
// forever. Not the fetch limit; the server's limits arrive in the load payload.
const MAX_ROWS = 1000;
// A fresh tail starts at the playhead, so after it loads older chat is fetched in chunks until
// the log overflows, the chat starts, or it has reached this far back from the tail's oldest row.
const BACKFILL_CHUNK_SEC = 120;
const BACKFILL_MAX_SEC = 1800;
// A playhead move larger than this between events is a seek, not playback.
const SEEK_SEC = 2;
// A message is visible once the playhead is within this of it.
const VISIBLE_AHEAD_SEC = 0.5;
// Recording states that never change again; nothing more is polled for them.
const FINAL_STATES = new Set(["complete", "unavailable"]);

export const FAILED_NOTICE = "Chat could not be loaded.";

const clamp = (value, min, max) => Math.min(Math.max(value, min), max);

/** The chatter a message belongs to, as the endpoint filters on it; null without a login. */
function userFilterOf(message) {
  const login = String(message.login ?? "");
  const userId = message.uid ? String(message.uid) : null;
  if (!userId && !login) return null;
  return {
    userId,
    login: userId ? null : login,
    display: String(message.display || message.login || userId),
  };
}

/** The one identity rule for a chatter filter: its user ID, else its login; "" for no filter. */
export function userFilterKey(filter) {
  if (!filter) return "";
  return filter.userId ? `id:${filter.userId}` : `login:${filter.login}`;
}

/** The stable identity of a message across fetches. */
export function messageKey(message) {
  return message.id || `${message.at}-${message.login}-${message.text}`;
}

/**
 * Creates the transport for one chat pane.
 *
 * Options: `fetch` (injected, as the pane's own); `origin` for the endpoint URL; `isHidden()`
 * (a hidden tab does not poll); `logFull()` (the pane's log has filled, which ends a backfill);
 * `onChange(change)` receives, in order:
 *   `{ type: "reset" }`                        the window was dropped; the log starts over;
 *   `{ type: "loading", loading }`             the main request started or ended;
 *   `{ type: "synced", added, notice }`        a main response merged; `added` rows are new;
 *   `{ type: "backfilled" }`                   a backfill chunk merged older rows;
 *   `{ type: "advanced", seek }`               the playhead moved within the kept window;
 *   `{ type: "failed", notice }`               the main request failed and will retry.
 * `snapshot()` reads the window itself.
 */
export function createChatTransport({
  fetch: fetchImpl = globalThis.fetch?.bind(globalThis),
  origin = globalThis.location?.origin,
  isHidden = () => false,
  logFull = () => false,
  onChange = () => {},
} = {}) {
  let disposed = false;
  let open = false;
  // What the endpoint is asked about: the recording, its limits, and the state it last reported.
  let recordingId = null;
  let limit = 0;
  let maxSyncOffsetSec = 0;
  let state = "";
  let hasChat = false;
  // Whether the endpoint has reported this recording's state and chat yet.
  let reported = false;
  let syncOffset = 0;
  // The chatter the log is narrowed to: `{ userId, login, display }`, where `userId` is null for
  // a message that carries none (the server then matches the login). Null shows everyone.
  let userFilter = null;

  let currentTime = 0;
  let paused = true;
  let loaded = false;
  // Media time through which every message has been fetched. Continuations start here.
  let loadedTo = 0;
  // loadedTo is the last row of a window the limit cut short; continue from it exactly, since
  // re-reading an overlap could refill the limit with rows already loaded in a busy chat.
  let loadedToIsRow = false;
  // A complete recording's window reached the end of its chat; nothing more to fetch.
  let endReached = false;
  // The loaded range last requested, raised as old rows are dropped. A playhead before
  // windowFrom, or past windowTo while the first load is in flight, needs a fresh fetch.
  let windowFrom = 0;
  let windowTo = 0;
  // The playhead the in-flight fresh fetch was for; a larger move while it loads is a seek.
  let requestedPlayhead = 0;
  let loading = false;
  let retryAt = 0;
  let retryDelay = RETRY_MIN_MS;
  let controller = null;
  let pollTimer = 0;
  // The backfill in progress, if any. It has its own request so polls never abort it.
  let backfill = null;
  let messages = new Map();
  let gaps = [];

  const emit = (change) => onChange(change);
  const liveState = () => isLiveState(state);
  const pollable = () => recordingId !== null && !FINAL_STATES.has(state);

  /** An offset within the endpoint's limit; anything else is 0. */
  function validOffset(value) {
    const number = Number(value);
    return Number.isFinite(number) ? clamp(number, -maxSyncOffsetSec, maxSyncOffsetSec) : 0;
  }

  function chatUrl() {
    return new URL(`/api/recordings/${encodeURIComponent(recordingId)}/chat`, origin);
  }

  async function requestChat(from, to, signal, tail = false) {
    const url = chatUrl();
    if (tail) {
      url.searchParams.set("tail", "true");
      url.searchParams.set("toSec", to.toFixed(3));
    } else {
      url.searchParams.set("fromSec", from.toFixed(3));
      url.searchParams.set("toSec", to.toFixed(3));
    }
    url.searchParams.set("limit", String(limit));
    url.searchParams.set("syncOffsetSec", syncOffset.toFixed(3));
    if (userFilter) {
      if (userFilter.userId) url.searchParams.set("userId", userFilter.userId);
      else url.searchParams.set("login", userFilter.login);
    }
    const response = await fetchImpl(url, { signal });
    if (!response.ok) throw new Error(`chat ${response.status}`);
    return response.json();
  }

  /** Adds messages and gaps to the window; returns how many messages are new. */
  function mergeChat(received, newGaps) {
    let added = 0;
    for (const message of received) {
      const key = messageKey(message);
      if (!messages.has(key)) added++;
      messages.set(key, message);
    }
    for (const gap of newGaps || []) {
      if (!gaps.some((item) => item.from === gap.from && item.to === gap.to)) gaps.push(gap);
    }
    gaps.sort((a, b) => a.from - b.from);
    return added;
  }

  /**
   * A tail response is authoritative for the rows in its returned range: a message the server
   * omits there was deleted, cleared or redacted. Older scrollback outside the range stays.
   */
  function reconcileTail(received, data) {
    const from = Number(data.fromSec);
    const to = Number(data.toSec);
    if (!Number.isFinite(from) || !Number.isFinite(to)) return;
    const kept = new Set(received.map(messageKey));
    for (const [key, existing] of messages) {
      const mt = Number(existing.mt);
      if (mt >= from && mt <= to && !kept.has(key)) messages.delete(key);
    }
  }

  function stopBackfill() {
    backfill?.controller.abort();
    backfill = null;
  }

  /** Drops the window and supersedes the request in flight; the next fetch starts fresh. */
  function reset() {
    stopBackfill();
    // A response for the dropped window must not merge into the next one.
    controller?.abort();
    controller = null;
    if (loading) {
      loading = false;
      emit({ type: "loading", loading: false });
    }
    messages = new Map();
    gaps = [];
    loaded = false;
    loadedTo = 0;
    loadedToIsRow = false;
    endReached = false;
    windowFrom = 0;
    windowTo = 0;
    requestedPlayhead = 0;
    emit({ type: "reset" });
  }

  /**
   * Fetches the newest tail at the playhead. Single-flight and backed off after a failure,
   * unless `replace` is set: a seek or sync change supersedes the request in flight.
   */
  function loadCurrentTail({ replace = false } = {}) {
    if (!open || recordingId === null) return;
    if (!replace && (loading || Date.now() < retryAt)) return;
    void fetchChat(currentTime, currentTime, { fresh: true, tail: true });
  }

  /**
   * Keeps the chat current as the playhead moves. A live pane polls the newest tail at the
   * playhead; a complete recording reads ahead with the window query, starting from what is
   * already loaded. A playhead that has run too far past the loaded chat starts a fresh tail
   * instead, so a request never exceeds the endpoint's window cap.
   */
  function continueChat() {
    if (!open || recordingId === null || !loaded || loading || Date.now() < retryAt) return;
    if (currentTime > loadedTo + WINDOW_AFTER_SEC) {
      reset();
      loadCurrentTail({ replace: true });
      return;
    }
    if (liveState()) {
      // A live poll fills the newest tail at the playhead; the tail is authoritative for it.
      void fetchChat(currentTime, currentTime, { tail: true });
      return;
    }
    // A complete recording keeps reading ahead with the window query: the tail wants the newest
    // rows, but forward filling must start at what is already loaded, not at its newest row.
    void fetchChat(Math.max(0, loadedToIsRow ? loadedTo : loadedTo - OVERLAP_SEC),
      Math.max(loadedTo, currentTime) + WINDOW_AFTER_SEC);
  }

  function startPolling() {
    if (pollTimer || !pollable()) return;
    pollTimer = setInterval(() => {
      if (!open || disposed || paused || isHidden()) return;
      if (!pollable()) return;
      continueChat();
    }, POLL_MS);
  }

  function stopPolling() {
    if (!pollTimer) return;
    clearInterval(pollTimer);
    pollTimer = 0;
  }

  function resume() {
    if (loaded) continueChat();
    else loadCurrentTail();
  }

  async function fetchChat(fromSec, toSec, { fresh = false, tail = false } = {}) {
    if (disposed || recordingId === null || !open || typeof fetchImpl !== "function") return;
    const from = Math.max(0, Number(fromSec) || 0);
    const requestedTo = Number(toSec);
    const fallbackTo = from + WINDOW_AFTER_SEC;
    // A tail is exactly at its requested point; only a window needs a minimum width.
    const to = tail
      ? (Number.isFinite(requestedTo) ? Math.max(0, requestedTo) : fallbackTo)
      : Math.max(from + 1, Number.isFinite(requestedTo) ? requestedTo : fallbackTo);
    const playheadAtRequest = currentTime;
    controller?.abort();
    controller = new AbortController();
    if (fresh) {
      windowFrom = from;
      // A fresh tail only covers the playhead, but ticks keep arriving while it is in flight;
      // keep the old window's forward tolerance so an ordinary tick does not abort it.
      windowTo = to + WINDOW_AFTER_SEC;
      requestedPlayhead = playheadAtRequest;
    }
    const request = controller;
    loading = true;
    emit({ type: "loading", loading: true });
    // A read-ahead the limit cut short of the playhead continues at once: a paused player sends
    // no ticks to read on, so a busy chat after a forward seek would stay behind the playhead.
    let behind = false;

    try {
      const data = await requestChat(from, to, request.signal, tail);
      if (disposed || request.signal.aborted) return;

      state = data.state;
      hasChat = Boolean(data.hasChat);
      reported = true;
      retryAt = 0;
      retryDelay = RETRY_MIN_MS;

      const received = data.messages || [];
      const added = mergeChat(received, data.gaps);

      // A `starting` or `unavailable` timeline returns no messages, so it proves nothing loaded.
      const readable = data.state !== "starting" && data.state !== "unavailable";
      if (tail && readable) reconcileTail(received, data);
      if (readable) {
        // A tail response is the newest rows up to toSec, so toSec is the end of what is known.
        // A window can be cut by the limit, and then its last row is the end instead.
        const truncated = !tail && received.length >= limit;
        const lastRow = truncated ? Number(received.at(-1).mt) : NaN;
        let end = truncated ? lastRow : Number(data.toSec);
        // While live, messages ahead of the playhead may still be written; poll for them again.
        if (liveState()) end = Math.min(end, playheadAtRequest);
        if (Number.isFinite(end) && end >= loadedTo) {
          loadedTo = end;
          loadedToIsRow = end === lastRow;
        }
        // The server clamps toSec to the recording's duration, so a short window is the end.
        endReached = !liveState() && !truncated && Number(data.toSec) < to - 0.001;
        behind = truncated && !liveState() && loadedTo < currentTime + VISIBLE_AHEAD_SEC;
        if (tail) {
          const fromRow = Number(data.fromSec);
          if (Number.isFinite(fromRow)) {
            // The tail's oldest row can be after the playhead (an empty tail at the start), but
            // that must not look like a backward seek on every tick before the first message.
            const anchor = Math.min(fromRow, playheadAtRequest);
            windowFrom = fresh ? anchor : Math.min(windowFrom, anchor);
          }
        }
      }

      loaded = true;
      emit({ type: "synced", added, notice: "" });
      if (fresh && readable && data.hasMoreBefore) {
        const start = Number(data.fromSec);
        if (Number.isFinite(start) && start > 0) void backfillBefore(start);
      }
    } catch (error) {
      if (error?.name !== "AbortError" && !request.signal.aborted) {
        retryAt = Date.now() + retryDelay;
        retryDelay = Math.min(retryDelay * 2, RETRY_MAX_MS);
        console.debug("Stream Keepr: chat fetch failed; retrying later.", error);
        emit({ type: "failed", notice: FAILED_NOTICE });
      }
    } finally {
      if (controller === request) {
        loading = false;
        controller = null;
        emit({ type: "loading", loading: false });
      }
    }
    if (behind && controller === null) continueChat();
  }

  /**
   * Fills the log with chat from before a fresh tail, newest chunk first. Stops once the log
   * overflows, the chat or recording starts, it reaches BACKFILL_MAX_SEC back from the start,
   * or a chunk hits the limit: the limit keeps a chunk's earliest rows, so a busy chunk would
   * leave a hole, and a busy chat already fills the log. A failure just ends the backfill.
   */
  async function backfillBefore(start) {
    stopBackfill();
    const job = { controller: new AbortController() };
    backfill = job;
    let to = start;
    try {
      while (to > 0 && start - to < BACKFILL_MAX_SEC && !logFull()) {
        if (disposed || !open || recordingId === null) return;
        const from = Math.max(0, to - BACKFILL_CHUNK_SEC);
        const data = await requestChat(from, to, job.controller.signal);
        if (backfill !== job) return;
        const received = data.messages || [];
        if (received.length >= limit) return;
        mergeChat(received, data.gaps);
        windowFrom = Math.min(windowFrom, from);
        emit({ type: "backfilled" });
        if (!data.hasMoreBefore) return;
        to = from;
      }
    } catch (error) {
      if (error?.name !== "AbortError") {
        console.debug("Stream Keepr: chat backfill stopped after a failed fetch.", error);
      }
    } finally {
      if (backfill === job) backfill = null;
    }
  }

  return {
    /**
     * Takes the recording's current view (`recordingId`, `limit`, `maxSyncOffsetSec`, `state`,
     * `hasChat`, `syncOffsetSec`). Another recording drops the window and takes its offset;
     * the same one keeps the window, and the offset arrives through `setSyncOffset`. Returns
     * whether the recording changed.
     */
    load(next) {
      if (disposed) return false;
      const changed = recordingId !== next.recordingId;
      recordingId = next.recordingId;
      limit = next.limit;
      maxSyncOffsetSec = next.maxSyncOffsetSec ?? 0;
      // The endpoint's answer outranks the library's summary of the same recording, which can lag
      // it (a live recording first opened before the library sees its chat). The summary still
      // applies a final state, which never reverts, and a chat log never disappears.
      if (changed || !reported || FINAL_STATES.has(next.state)) state = next.state;
      hasChat = Boolean(next.hasChat) || (!changed && hasChat);
      if (changed) {
        reported = false;
        // A filter is a view of one recording's chat; it never follows the viewer to another.
        userFilter = null;
        reset();
        syncOffset = validOffset(next.syncOffsetSec);
        // The previous recording's playhead says nothing about this one; until the player
        // reports, the first tail is at the start.
        currentTime = 0;
        paused = true;
      }
      return changed;
    },

    /** Follows the pane's open state: a closed pane neither polls nor fetches. */
    setOpen(value) {
      open = Boolean(value);
      if (open) startPolling();
      else stopPolling();
    },

    /** Fetches the first tail when none has loaded, and stops polling a finished recording. */
    settle() {
      if (!pollable()) stopPolling();
      if (open && !loaded) loadCurrentTail();
    },

    /** Applies the viewer's chat sync offset: a changed one starts a fresh tail with it. */
    setSyncOffset(value) {
      if (disposed || recordingId === null) return;
      const next = validOffset(value);
      if (next === syncOffset) return;
      syncOffset = next;
      reset();
      // A closed pane fetches nothing now; opening it loads a fresh tail with this offset.
      loadCurrentTail({ replace: true });
    },

    /**
     * Narrows the log to one chatter, or to everyone with null. `message` is any message of
     * that chatter; the chatter is identified by its Twitch user ID, or by login when it has
     * none. The same chatter again fetches nothing; another starts a fresh tail.
     */
    setUserFilter(message) {
      if (disposed || recordingId === null) return;
      const next = message ? userFilterOf(message) : null;
      if (message && !next) {
        console.debug("Stream Keepr: chat filter ignored a message with no user ID or login.");
        return;
      }
      if (userFilterKey(next) === userFilterKey(userFilter)) return;
      userFilter = next;
      reset();
      loadCurrentTail({ replace: true });
    },

    /** Returns to the current chat: the next tail, or the next window of a loaded one. */
    resume,

    /** A tab that becomes visible again catches up if it was playing. */
    wake() {
      if (open && !paused) resume();
    },

    /**
     * The playhead moved. Playing on keeps the scrollback; a seek before it, back, or far ahead
     * starts over with a fresh tail.
     */
    playhead({ time, paused: nowPaused }) {
      if (disposed || recordingId === null) return;
      const previous = currentTime;
      currentTime = Number.isFinite(time) ? time : 0;
      paused = Boolean(nowPaused);

      if (!loaded) {
        const moved = Math.abs(currentTime - requestedPlayhead) > SEEK_SEC;
        if (moved || currentTime < windowFrom || currentTime > windowTo) {
          // A seek away from the tail being loaded.
          reset();
          loadCurrentTail({ replace: true });
        } else {
          loadCurrentTail();
        }
        return;
      }

      // Polls never move windowFrom past the playhead, so they cannot trigger this.
      const backward = currentTime < previous - SEEK_SEC;
      const forwardSeek = currentTime > previous + SEEK_SEC;
      const farForward = currentTime > previous + WINDOW_AFTER_SEC;
      if (backward || farForward || currentTime < windowFrom) {
        reset();
        loadCurrentTail({ replace: true });
        return;
      }

      emit({ type: "advanced", seek: forwardSeek });
      // A live pane polls only while playing; a seek while paused polls the tail at it now.
      if (forwardSeek && liveState()) continueChat();
      // A live pane polls on a timer; a complete one reads ahead as the playhead nears the end.
      if (!liveState() && !endReached && currentTime + LOOKAHEAD_SEC > loadedTo) continueChat();
    },

    /**
     * The window as the pane draws it: the messages up to the playhead, oldest first, with the
     * oldest scrollback beyond MAX_ROWS dropped (a seek back before what is kept fetches a fresh
     * tail), and the gaps the playhead has reached.
     */
    snapshot() {
      let visible = [...messages.values()]
        .filter((message) => Number(message.mt) <= currentTime + VISIBLE_AHEAD_SEC)
        .sort((a, b) => a.mt - b.mt || String(a.id).localeCompare(String(b.id)));
      if (visible.length > MAX_ROWS) {
        for (const message of visible.slice(0, visible.length - MAX_ROWS)) {
          messages.delete(messageKey(message));
        }
        visible = visible.slice(-MAX_ROWS);
        windowFrom = Math.max(windowFrom, Number(visible[0].mt));
      }
      // A gap shows once the playhead reaches it, as a message does.
      const reached = gaps.filter((gap) => Number(gap.from) <= currentTime + VISIBLE_AHEAD_SEC);
      return {
        messages: visible,
        gaps: reached,
        state,
        hasChat,
        loaded,
        loadedTo,
        windowFrom,
        loading,
        userFilter,
      };
    },

    dispose() {
      if (disposed) return;
      disposed = true;
      controller?.abort();
      stopBackfill();
      stopPolling();
    },
  };
}
