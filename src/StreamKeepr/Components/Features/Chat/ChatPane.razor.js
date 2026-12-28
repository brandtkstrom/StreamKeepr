// Chat replay pane. Blazor renders the skeleton once; this module owns the log, auto-scroll, the C
// shortcut, the header's Close control and Escape (with focus return), and applies the viewer's
// chat sync offset, font size and weight, which .NET sends from Settings › Chat. Which chat window
// is loaded and how it is fetched belongs to /js/chat-transport.js; whether the log follows the
// playhead and how it scrolls belongs to /js/chat-scroll.js. The player owns the <video>.
import { callDotNet } from "/js/circuit.js";
import { setIcon } from "/js/island-icons.js";
import { shortcutBlocked } from "/js/player-keys.js";
import { createChatTransport } from "/js/chat-transport.js";
import { createChatScroll } from "/js/chat-scroll.js";
import {
  applyTypography,
  badgeLookupKey,
  createChatRows,
  failImage,
  isHttpsUrl,
  linkify,
  matchEmotes,
  opaqueGround,
  readableNameColor,
} from "/js/chat-rows.js";
import { isLiveState } from "/js/recording-state.js";
import { isEditable } from "/js/shortcuts.js";
import { register } from "/js/islands.js";

const HOOKS = [
  "chat-state", "chat-close", "chat-body", "chat-log", "chat-jump", "chat-notice", "chat-footer",
  "chat-filter", "chat-filter-label", "chat-filter-clear",
];

// The header's decorative icon and accessible wording per data-state. The wording is the old
// visible status text, now carried by the visually hidden label and the title. `reconnecting`
// reuses the player's Reconnecting chip glyph and wording so the two read the same. The
// `loading` entry mirrors the initial Razor header; keep the glyph and wording in step.
const CHAT_STATES = Object.freeze({
  loading: { icon: "HourglassEmpty", label: "Loading chat…" },
  live: { icon: "Wifi", label: "Chat connected" },
  reconnecting: { icon: "Sync", label: "Reconnecting" },
  starting: { icon: "Schedule", label: "Waiting for chat…" },
  empty: { icon: "SpeakerNotesOff", label: "No chat captured" },
  complete: { icon: "History", label: "Chat replay" },
  unavailable: { icon: "CloudOff", label: "Chat unavailable" },
  disconnected: { icon: "WifiOff", label: "Chat disconnected" },
});

// Escape first yields to whatever else owns it: a field being typed in, the library, a dialog,
// menu or popover, or the browser's own fullscreen. The chat drawer is a
// plain aside with no focus trap, so nothing else claims Escape for it. This overlaps the
// overlay list in SettingsExit.razor.js; keep the two in step
// until they share one module.
const ESCAPE_OWNERS = [
  "dialog[open]",
  "[role='dialog']",
  "[role='menu']:not([hidden])",
  ".mud-overlay",
  ".mud-popover-open:not(.mud-tooltip)",
  // The chat-preferences panel is hidden when closed, so only an open one owns Escape.
  "[data-chat-prefs-panel]:not([hidden])",
].join(", ");
// AppShell.razor owns the library's open state on the drawer it renders (AppShell.DrawerId).
const LIBRARY_OPEN = "#sk-drawer[data-drawer='expanded']";
// VideoPlayer.razor's Chat toggle; closing returns focus there when it came from inside the pane.
const PLAYER_CHAT_BUTTON = "[data-sk-player] [data-sk='chat']";

/** Whether something other than the chat drawer owns this Escape press. */
function escapeOwned(event, doc) {
  if (event.defaultPrevented || event.repeat || event.isComposing) return true;
  if (event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return true;
  if (doc.fullscreenElement) return true;

  const target = event.target;
  if (isEditable(target)) return true;
  if (target instanceof Element && target.closest(ESCAPE_OWNERS)) return true;
  return doc.querySelector(ESCAPE_OWNERS) !== null || doc.querySelector(LIBRARY_OPEN) !== null;
}

function emotesUrl(recordingId) {
  return new URL(
    `/api/recordings/${encodeURIComponent(recordingId)}/emotes`,
    window.location.origin,
  );
}

function badgesUrl(recordingId) {
  return new URL(
    `/api/recordings/${encodeURIComponent(recordingId)}/badges`,
    window.location.origin,
  );
}

/**
 * Builds the code-to-entry lookup for a catalog response. The server already orders and dedupes
 * entries; a Map keeps the first entry for a code, which is the documented precedence. Provider
 * data is untrusted, so only absolute https image sources enter the catalog.
 */
export function buildEmoteCatalog(entries) {
  const catalog = new Map();
  const claimed = new Set();
  for (const entry of entries || []) {
    if (!entry || typeof entry.code !== "string" || entry.code === "") continue;
    // First entry wins even when its src is invalid: the code then falls back to text and a
    // later duplicate must not replace it.
    if (claimed.has(entry.code)) continue;
    claimed.add(entry.code);
    if (!isHttpsUrl(entry.src)) continue;
    catalog.set(entry.code, entry);
  }
  return catalog;
}

/**
 * Builds the set/version lookup for both badge catalog scopes. A channel entry wins over a global
 * entry with the same exact set and version; a different version is a different key, so a channel
 * badge never stands in for a missing global version. The server already validates and orders
 * each scope; first entry wins within a scope, and catalog data is untrusted, so only absolute
 * https sources with a title enter the catalog.
 */
export function buildBadgeCatalog(global = [], channel = []) {
  const catalog = new Map();
  for (const entry of [...channel, ...global]) {
    if (!entry || typeof entry.set !== "string" || typeof entry.version !== "string") continue;
    if (typeof entry.title !== "string" || entry.title === "") continue;
    if (!isHttpsUrl(entry.src)) continue;
    const key = badgeLookupKey(entry.set, entry.version);
    if (!catalog.has(key)) catalog.set(key, entry);
  }
  return catalog;
}

// The row, gap and emote markup lives in /js/chat-rows.js; these keep the pane's public surface.
export { linkify, matchEmotes, readableNameColor };

export function createChatPane(root, {
  dotNet = null,
  fetch: fetchImpl = globalThis.fetch?.bind(globalThis),
} = {}) {
  const el = Object.fromEntries(HOOKS.map((name) => [name, root.querySelector(`[data-sk="${name}"]`)]));
  const ownerDoc = root?.ownerDocument ?? document;
  const listeners = new AbortController();
  const on = (target, type, handler, options = {}) =>
    target?.addEventListener(type, handler, { signal: listeners.signal, ...options });

  let view = null;
  let open = false;
  // The phone Chat tab owns the disclosure: no toggle or C may close it (#175).
  let fixedOpen = false;
  let disposed = false;
  // The viewer's "Show badges" preference. The root attribute drives the pane rule that hides
  // images and chips, so a change costs no rebuild and keeps the viewer's place.
  let showBadges = root?.dataset.badges !== "false";
  // The log's row and gap elements by key. Renders keep them, so new chat appends instead of
  // rebuilding the log, which would jump the scroll position and lose the browser's anchor.
  // The renderer decides which of them are created, updated or removed.
  let rowNodes = new Map();
  const rows = createChatRows();
  let emoteCatalog = new Map();
  // Codes whose image failed stay text for this recording, even when the log rebuilds.
  let failedEmotes = new Set();
  // The catalog is requested once per recording load, at the first moment the open pane is
  // enabled; a failure leaves text and is not retried per message.
  let emoteAttempted = false;
  let emoteController = null;
  // A catalog that arrives after the log is visible must rebuild it exactly once.
  let emoteVersion = 0;
  let badgeCatalog = new Map();
  // Set/version pairs whose image failed stay chips for this recording, even when the log rebuilds.
  let failedBadges = new Set();
  // The badge catalog is requested once per recording load, in parallel with the emotes.
  let badgeAttempted = false;
  let badgeController = null;
  // A badge catalog that arrives after the log is visible must rebuild it exactly once.
  let badgeVersion = 0;
  let surfaceVersion = 0; // bumped when fullscreen may have changed the pane's surface

  function readSurface() {
    const currentFs = ownerDoc.fullscreenElement ?? ownerDoc.webkitFullscreenElement ?? null;
    const row = root?.closest?.("[data-watch-top]") ?? null;
    return {
      ground: opaqueGround(root),
      highlightsTinted: !(row !== null && currentFs === row),
    };
  }

  // The transport owns which chat window is loaded and how it is fetched; the pane draws what it
  // publishes and is the only DOM owner. Catalogs, typography and preferences stay here.
  const transport = createChatTransport({
    fetch: fetchImpl,
    origin: window.location.origin,
    isHidden: () => document.hidden,
    logFull,
    onChange: onTransportChange,
  });

  // Following, the glide, the footer and the scrollbar belong to the scroll controller; the pane
  // tells it when rows changed and what the playhead did.
  const scroll = createChatScroll({
    log: el["chat-log"],
    footer: el["chat-footer"],
    jump: el["chat-jump"],
    host: el["chat-body"],
    // An unavailable or not-yet-captured chat has no position to jump to; the status and
    // notice explain it instead.
    canJump: () => Boolean(view) && view.hasChat !== false && view.state !== "unavailable",
    // Left behind while playing, the pane returns to the playhead after a quiet spell.
    onIdle: resync,
  });

  function status(state) {
    const node = el["chat-state"];
    if (!node) return;
    const info = CHAT_STATES[state];
    if (!info) {
      // A key outside the map is a programmer error; surface it without breaking the pane.
      console.warn("Stream Keepr: unknown chat state.", state);
      return;
    }
    node.dataset.state = state;
    node.title = info.label;
    // The hidden label node stays put while the glyph swaps; never assign textContent on the
    // status element, which would destroy the label and the icon.
    const label = node.querySelector("[data-sk='chat-state-label']");
    if (label) label.textContent = info.label;
    setIcon(node, info.icon);
  }

  function notice(text) {
    const node = el["chat-notice"];
    if (!node) return;
    const value = text || "";
    // Unhide before writing so a live region that was display:none is announced.
    node.hidden = value === "";
    node.textContent = value;
  }

  function applyOpen() {
    if (!root) return;
    root.dataset.open = open ? "true" : "false";
    if (el["chat-body"]) el["chat-body"].inert = !open;
    announce();
    transport.setOpen(open);
    if (open) {
      maybeFetchEmotes();
      maybeFetchBadges();
    }
  }

  // The player's Chat button mirrors this pane (player contract §5): it shows while a pane
  // exists and its pressed state follows `open`.
  function announce(available = true) {
    document.dispatchEvent(new CustomEvent("sk:chat", {
      detail: { available, open: available && open },
    }));
  }

  // Only a close the viewer asked for returns focus, and only when it was inside the pane: the
  // Close button, Escape, or C from the log. The player's Chat button already has focus when it
  // closes, so it is left alone.
  function focusChatButton() {
    const button = ownerDoc.querySelector(PLAYER_CHAT_BUTTON);
    if (button instanceof HTMLElement && !button.hidden) button.focus();
  }

  function maybeFetchEmotes() {
    if (disposed || !open || !view?.emotesEnabled || emoteAttempted) return;
    emoteAttempted = true;
    void fetchEmotes(view.recordingId);
  }

  // An admin changed the enabled providers: fetch the catalog again, keeping the drawn emotes
  // until the new one arrives, or drop them at once when no provider is left.
  function refreshEmotes(enabled) {
    if (!view) return;
    view = { ...view, emotesEnabled: Boolean(enabled) };
    emoteController?.abort();
    emoteController = null;
    emoteAttempted = false;
    if (!view.emotesEnabled) {
      emoteCatalog = new Map();
      failedEmotes = new Set();
      emoteVersion++;
      render();
      return;
    }
    maybeFetchEmotes();
  }

  async function fetchEmotes(recordingId) {
    if (typeof fetchImpl !== "function") return;
    const request = new AbortController();
    emoteController = request;
    try {
      const response = await fetchImpl(emotesUrl(recordingId), { signal: request.signal });
      if (!response.ok) throw new Error(`emotes ${response.status}`);
      const data = await response.json();
      if (disposed || request.signal.aborted || view?.recordingId !== recordingId) return;
      emoteCatalog = buildEmoteCatalog(data.available ? data.entries : []);
      emoteVersion++;
      render();
    } catch (error) {
      // A catalog failure is invisible by design; chat text remains the fallback.
      if (error?.name !== "AbortError") {
        console.debug("Stream Keepr: emote catalog fetch failed; chat stays text.", error);
      }
    } finally {
      if (emoteController === request) emoteController = null;
    }
  }

  function maybeFetchBadges() {
    if (disposed || !open || !view?.badgesEnabled || badgeAttempted) return;
    badgeAttempted = true;
    void fetchBadges(view.recordingId);
  }

  // Separate state from the emote fetch on purpose: the two catalogs fail independently and
  // each is attempted once per recording, so neither can keep the other from rendering.
  async function fetchBadges(recordingId) {
    if (typeof fetchImpl !== "function") return;
    const request = new AbortController();
    badgeController = request;
    try {
      const response = await fetchImpl(badgesUrl(recordingId), { signal: request.signal });
      if (!response.ok) throw new Error(`badges ${response.status}`);
      const data = await response.json();
      if (disposed || request.signal.aborted || view?.recordingId !== recordingId) return;
      const scopes = data.available ? data : {};
      badgeCatalog = buildBadgeCatalog(scopes.global, scopes.channel);
      badgeVersion++;
      render();
    } catch (error) {
      // A catalog failure is invisible by design; chat keeps its text chips.
      if (error?.name !== "AbortError") {
        console.debug("Stream Keepr: badge catalog fetch failed; chat keeps its text chips.", error);
      }
    } finally {
      if (badgeController === request) badgeController = null;
    }
  }

  function toggleAndPersist() {
    if (fixedOpen) return;
    setOpen(!open, { returnFocus: true });
    persistOpen(open);
  }

  // The header's Close button and Escape close the same way C does, and persist the closed
  // state. It is a close control, not a toggle: there is never an "open" variant in the pane.
  // The Close button always returns focus to the player's Chat button: a click does not focus
  // the button on every browser (Safari), so "focus was inside" cannot be required there.
  function closeFromUi({ alwaysReturnFocus = false } = {}) {
    if (fixedOpen || !open) return;
    setOpen(false, { returnFocus: true, forceFocus: alwaysReturnFocus });
    persistOpen(false);
  }

  async function persistOpen(value) {
    try {
      await callDotNet(dotNet, "SetChatOpen", value);
    } catch (error) {
      // A closed circuit has no preference store left to update; the DOM already
      // reflects the user's action.
      console.debug("Stream Keepr: chat open state was not persisted.", error);
    }
  }

  function setOpen(next, { returnFocus = false, forceFocus = false } = {}) {
    if (fixedOpen) {
      if (!open) {
        open = true;
        openAtPlayhead();
      }
      return;
    }

    const value = Boolean(next);
    if (open === value) return;
    // Capture focus before the pane hides: a Blazor-driven close never moves it, and a close
    // from outside the pane leaves it where the viewer had it. The Close button is the one path
    // that forces the return, because a click does not focus a button in every browser.
    const restore = returnFocus && !value &&
      (forceFocus || root?.contains(ownerDoc.activeElement) === true);
    open = value;
    if (open) openAtPlayhead();
    else {
      applyOpen();
      if (restore) focusChatButton();
    }
  }

  /** Applies an already-set open state and returns the pane to the current chat. */
  function openAtPlayhead() {
    applyOpen();
    // A closed pane misses the resume path; opening it lands on the current chat.
    resync();
  }

  /**
   * Returns the pane to the playhead, both halves at once: the log follows its newest row, and
   * the chat loaded covers the playhead (the next tail, or the next window of a loaded one).
   * Opening the pane and the idle return go through here; resuming playback needs only the
   * scroll half, since the transport continues from the playhead event itself.
   */
  function resync() {
    scroll.jumpToCurrent();
    transport.resume();
  }

  /** The transport dropped its window: the log starts over, following the playhead. */
  function resetLog() {
    rows.reset();
    scroll.resetWindow();
  }

  /** Shows the chatter filter's banner, or hides it when the log shows everyone. */
  function renderFilterBar() {
    const bar = el["chat-filter"];
    if (!bar) return;
    const filter = transport.snapshot().userFilter;
    bar.hidden = filter === null;
    if (el["chat-filter-label"]) {
      el["chat-filter-label"].textContent = filter ? `Showing messages from ${filter.display}` : "";
    }
  }

  /** Narrows the log to a chatter (a `{ uid, login, display }` message), or to everyone with null. */
  function setUserFilter(message) {
    if (disposed || !view) return;
    const hadFocus = el["chat-filter"]?.contains(ownerDoc.activeElement) ?? false;
    transport.setUserFilter(message);
    renderFilterBar();
    // The banner holding focus (its clear button) just hid; keep keyboard users in the pane.
    if (hadFocus && message === null) el["chat-log"]?.focus({ preventScroll: true });
    // The empty log's text changes with the filter even when no row does.
    render();
  }

  function onNameClick(event) {
    const name = event.target instanceof Element ? event.target.closest("[data-chat-name]") : null;
    if (!name) return;
    setUserFilter({
      uid: name.dataset.chatUid || null,
      login: name.dataset.chatLogin || "",
      display: name.textContent,
    });
  }

  /** Draws what the transport publishes. */
  function onTransportChange(change) {
    switch (change.type) {
      case "reset":
        resetLog();
        break;
      case "loading":
        if (change.loading) el["chat-log"]?.setAttribute("aria-busy", "true");
        else el["chat-log"]?.removeAttribute("aria-busy");
        break;
      case "synced": {
        notice(change.notice);
        const current = transport.snapshot();
        view.state = current.state;
        view.hasChat = current.hasChat;
        scroll.addUnseen(change.added);
        updateStatus();
        render();
        break;
      }
      case "backfilled":
        render();
        break;
      case "advanced":
        // A forward seek within the kept window lands on the seeked chat instead of leaving the
        // viewer in older scrollback.
        render({ instant: change.seek });
        if (change.seek) scroll.jumpToCurrent();
        break;
      case "failed":
        status("disconnected");
        notice(change.notice);
        break;
    }
  }

  async function load(next) {
    if (disposed || !next) return;
    const changed = view?.recordingId !== next.recordingId;
    const hadChat = view?.hasChat === true;
    view = next;
    fixedOpen = Boolean(next.fixedOpen);
    // The payload is a boundary: a missing value must not overwrite the state the server
    // painted (an older payload would otherwise turn the chips back on).
    if (typeof next.showBadges === "boolean") setShowBadges(next.showBadges);
    if (typeof next.smoothScroll === "boolean") setSmoothScroll(next.smoothScroll);
    // The root already carries these for the first frame; applying the payload keeps a
    // reinitialized pane in step without a scroll or a log rebuild.
    applyTypography(root, next.fontScale, next.fontWeight);
    // A session's chat log can appear while the recording is live, but it never disappears.
    // Keep a true value when a stale summary payload says false, and keep status in step.
    if (!changed && hadChat) view = { ...next, hasChat: true };
    open = fixedOpen || Boolean(next.open);
    transport.load(view);
    if (changed) {
      renderFilterBar();
      scroll.resetPlayback();
      emoteController?.abort();
      emoteController = null;
      emoteCatalog = new Map();
      failedEmotes = new Set();
      emoteAttempted = false;
      emoteVersion++;
      badgeController?.abort();
      badgeController = null;
      badgeCatalog = new Map();
      failedBadges = new Set();
      badgeAttempted = false;
      badgeVersion++;
      status(next.hasChat ? "loading" : "empty");
      notice("");
    }
    applyOpen();
    updateStatus();
    scroll.refresh();
    // The same recording reloaded with another offset: apply it like a Settings change.
    if (!changed) setSyncOffset(next.syncOffsetSec);
    // A pane that starts after the player positioned itself (a remount across the breakpoint, a
    // slow import, a resume while paused) has heard no sk:playhead; the player answers this at
    // once, so the first tail is at the playhead instead of at 0.
    document.dispatchEvent(new CustomEvent("sk:playhead-request"));
    transport.settle();
  }

  /** Whether the log has filled its box, which ends a backfill. */
  function logFull() {
    const log = el["chat-log"];
    return Boolean(log) && log.scrollHeight > log.clientHeight;
  }

  function liveState() {
    return isLiveState(view?.state);
  }

  function updateStatus() {
    if (!view) return;
    if (view.state === "unavailable") {
      status("unavailable");
      return;
    }
    if (view.state === "starting") {
      // The timeline can be briefly unreadable during a live part transition. Once a chat
      // log exists the connection is up; do not call that "waiting".
      status(view.hasChat === true ? "live" : "starting");
      return;
    }
    if (view.hasChat === false) {
      // A reconnecting session with no chat has nothing to reconnect to, so it keeps waiting.
      status(liveState() ? "starting" : "empty");
      return;
    }
    if (view.state === "reconnecting") {
      status("reconnecting");
      return;
    }
    if (liveState()) {
      status("live");
      return;
    }
    status("complete");
  }

  /** The display state the renderer draws rows from. */
  function displayContext() {
    return {
      state: view?.state,
      hasChat: view?.hasChat,
      channelLogin: view?.channelLogin,
      channelColor: view?.channelColor,
      emoteCatalog,
      failedEmotes,
      emoteVersion,
      badgeCatalog,
      failedBadges,
      badgeVersion,
      userFilter: transport.snapshot().userFilter,
      surface: { version: surfaceVersion, read: readSurface },
    };
  }

  /** Applies the renderer's plan to the log. `instant`: a seek within the kept window lands without animating. */
  function render({ instant = false } = {}) {
    const log = el["chat-log"];
    if (!log) return;
    // Gaps show once the playhead reaches them, as messages do. One shown early would sit
    // below the newest row, and every new row would then go in above it instead of at the end.
    const plan = rows.plan(transport.snapshot(), displayContext());
    if (plan === null) return;

    if (plan.rebuild) {
      rowNodes = new Map();
      log.replaceChildren();
    }

    if (plan.empty !== null) {
      rowNodes = new Map();
      log.textContent = plan.empty;
      scroll.refresh();
      return;
    }

    for (const key of plan.remove) {
      rowNodes.get(key)?.remove();
      rowNodes.delete(key);
    }
    // Walk the log once: kept nodes in place are skipped, so playing on only appends at the end
    // and drops pruned rows from the top. `appended` is a new row after every kept one;
    // `inserted` is one above a kept row, as backfill adds older chat. `redrawn` is a kept row
    // whose content changed, such as a surviving reply that is now redacted.
    let cursor = log.firstChild;
    let appended = false;
    let inserted = false;
    let redrawn = false;
    for (const item of plan.items) {
      let node = rowNodes.get(item.key);
      if (item.op === "create") {
        node = item.draw();
        rowNodes.set(item.key, node);
        if (cursor === null) appended = true;
        else inserted = true;
      } else if (item.op === "update") {
        // Redraw the same node: the viewer keeps their place and the row's identity.
        item.draw(node);
        redrawn = true;
      }
      if (node === cursor) {
        cursor = cursor.nextSibling;
      } else {
        log.insertBefore(node, cursor);
      }
    }

    // Only new chat at the end animates. Older rows above (backfill) would otherwise leave a
    // following view on the oldest rows, since anchoring holds no anchor at the top. A redraw
    // can shorten a row, so a following view lands on the end again without animating.
    scroll.rendered({ rebuilt: plan.rebuild, appended, inserted, redrawn, instant });
  }

  function onImageError(event) {
    failImage(event.target, { failedEmotes, failedBadges });
  }

  function onPlayhead(event) {
    const detail = event.detail || {};
    if (!view || detail.recordingId !== view.recordingId) return;
    const paused = Boolean(detail.paused);
    // Starting playback always returns the chat to the playhead, even when the viewer left it
    // in older scrollback during the pause.
    // The transport carries on by itself: a live pane polls again, a complete one reads ahead.
    scroll.playhead({ paused });
    transport.playhead({ time: detail.time, paused });
  }

  /**
   * Applies a Settings › Chat typography change to the open pane. A following log stays at its
   * newest row after the reflow; a scrolled-back log keeps the viewer's place, which the
   * browser's scroll anchoring holds. No refetch and no rebuild.
   */
  function setTypography(scale, weight) {
    if (disposed) return;
    applyTypography(root, scale, weight);
    scroll.reflowed();
  }

  function applyBadges() {
    if (root) root.dataset.badges = showBadges ? "true" : "false";
  }

  /**
   * Applies "Show badges" (Settings › Chat). The pane rule hides images and chips, so this only
   * flips the root attribute: no refetch, no rebuild, no scroll movement.
   */
  function setShowBadges(value) {
    if (disposed) return;
    const next = value !== false;
    if (next === showBadges) return;
    showBadges = next;
    applyBadges();
  }

  /**
   * Applies "Smooth scrolling" (Settings › Chat) without refetching or rebuilding the log.
   */
  function setSmoothScroll(value) {
    if (disposed) return;
    scroll.setSmoothScroll(value);
  }

  /**
   * Applies the viewer's chat sync offset (Settings › Chat): chat is refetched around the
   * playhead with it. The same offset again fetches nothing.
   */
  function setSyncOffset(value) {
    if (disposed || !view) return;
    transport.setSyncOffset(value);
  }

  // Image errors do not bubble, so capture them at the log. Emotes and badges share the handler.
  on(el["chat-log"], "error", onImageError, { capture: true });
  on(el["chat-log"], "click", onNameClick);
  on(el["chat-filter-clear"], "click", () => setUserFilter(null));
  on(el["chat-close"], "click", () => closeFromUi({ alwaysReturnFocus: true }));
  on(document, "sk:playhead", onPlayhead);
  on(document, "sk:chat-toggle", toggleAndPersist);
  on(document, "keydown", (event) => {
    // Escape closes only when nothing else owns it (library, dialog, menu, popover,
    // fullscreen, a field); the browser owns it in fullscreen, where the filter's clear button
    // is the way out. One press does one thing: leave the chatter filter first, else close the
    // pane. The phone tab owns its own disclosure and never closes.
    if (event.key !== "Escape" || !open || escapeOwned(event, ownerDoc)) return;
    if (transport.snapshot().userFilter !== null) {
      event.preventDefault();
      setUserFilter(null);
      return;
    }
    if (fixedOpen) return;
    event.preventDefault();
    closeFromUi();
  });
  on(document, "keydown", (event) => {
    // Holding C must not flap the pane, and fullscreen covering another element hides the pane.
    if (fixedOpen || event.repeat || event.key.toLowerCase() !== "c") return;
    const currentFs = ownerDoc.fullscreenElement ?? ownerDoc.webkitFullscreenElement ?? null;
    if (currentFs !== null && !currentFs.contains(root)) return;
    if (shortcutBlocked(event, document)) return;
    event.preventDefault();
    toggleAndPersist();
  });
  on(document, "visibilitychange", () => {
    if (!document.hidden) transport.wake();
  });
  // Fullscreen puts the pane on black without highlight tints (ADR-0020) and leaving it restores
  // the drawer's ground, so the names' contrast check runs again against the surface rows sit on.
  const groundChanged = () => {
    surfaceVersion++;
    render({ instant: true });
  };
  on(document, "fullscreenchange", groundChanged);
  on(document, "webkitfullscreenchange", groundChanged);

  applyBadges();
  applyOpen();
  scroll.refresh();

  return {
    load,
    setOpen,
    setSyncOffset,
    setUserFilter,
    setShowBadges,
    setSmoothScroll,
    refreshEmotes,
    setTypography,
    dispose() {
      if (disposed) return;
      disposed = true;
      transport.dispose();
      emoteController?.abort();
      badgeController?.abort();
      scroll.dispose();
      listeners.abort();
      announce(false);
      rowNodes = new Map();
      if (el["chat-log"]) el["chat-log"].replaceChildren();
    },
  };
}

// ----- Blazor entry point (one pane per root; the registry owns the instance) -----

register("chat", async (root, self, view) => {
  const pane = createChatPane(root, { dotNet: self });
  await pane.load(view);
  return pane;
});
