// Chat replay pane. Blazor renders the skeleton once; this module owns the log, polling,
// auto-scroll, the C shortcut, the header's Close control and Escape (with focus return), and
// applies the viewer's chat sync offset, font size and weight, which .NET sends from
// Settings › Chat. The player owns the <video> element.
import { callDotNet } from "/js/circuit.js";
import { setIcon } from "/js/island-icons.js";
import { shortcutBlocked } from "/js/player-keys.js";
import { isLiveState } from "/js/recording-state.js";
import { isEditable } from "/js/shortcuts.js";

const HOOKS = [
  "chat-state", "chat-close", "chat-body", "chat-log", "chat-jump", "chat-notice", "chat-footer",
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

const POLL_MS = 500;
// After a failed fetch, wait before the next attempt; the wait doubles up to the cap.
const RETRY_MIN_MS = 1000;
const RETRY_MAX_MS = 30_000;
const WINDOW_AFTER_SEC = 120;
// Each continuation re-reads this much before what is loaded; ids dedupe the overlap.
const OVERLAP_SEC = 5;
// A complete recording fetches its next window when the playhead gets this close to its end.
const LOOKAHEAD_SEC = 30;
// Scrollback kept and rendered. Older rows drop off the top so a 12-hour live session does not
// grow the DOM forever. Not the fetch limit; the server's limits arrive in the load payload.
const MAX_ROWS = 1000;
// A fresh tail starts at the playhead, so after it loads the pane fetches older chat in chunks
// until the log overflows, the chat starts, or it has reached this far back from the tail's
// oldest row.
const BACKFILL_CHUNK_SEC = 120;
const BACKFILL_MAX_SEC = 1800;
// A playhead move larger than this between events is a seek, not playback.
const SEEK_SEC = 2;
// The glide to the newest row is a critically damped spring on the distance left. Rows that
// arrive mid-glide add distance without resetting its speed, so busy chat flows on instead of
// stopping and starting with every batch, as a restarted native smooth scroll does. Higher
// settles sooner; 12 per second settles in about 0.4 s.
const GLIDE_RATE = 12;
// The longest frame the glide integrates; a longer one (a throttled tab) counts as this.
const GLIDE_MAX_STEP_SEC = 0.05;
// A viewer's scroll intent reveals the log's scrollbar for this long, long enough to cover a
// wheel or touch gesture and short enough not to linger. While chat stays behind it is shown
// anyway, so only an intent that does not move the log depends on this countdown.
const SCROLLBAR_IDLE_MS = 800;
// Keys that scroll the log towards older chat; they hand scrolling back to the viewer.
const SCROLL_UP_KEYS = new Set(["ArrowUp", "PageUp", "Home"]);
const BADGE_LABELS = {
  broadcaster: "BROADCASTER",
  founder: "FOUNDER",
  lead_moderator: "LEAD MOD",
  moderator: "MOD",
  staff: "STAFF",
  subscriber: "SUB",
  turbo: "TURBO",
  vip: "VIP",
};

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

const clamp = (value, min, max) => Math.min(Math.max(value, min), max);

function validColor(value) {
  return typeof value === "string" && /^#[0-9a-f]{6}$/i.test(value) ? value : null;
}

// WCAG relative luminance of an [r, g, b] colour in 0–255.
function luminance([r, g, b]) {
  const linear = (channel) => {
    const value = channel / 255;
    return value <= 0.03928 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
  };
  return 0.2126 * linear(r) + 0.7152 * linear(g) + 0.0722 * linear(b);
}

function hexChannels(hex) {
  return [1, 3, 5].map((start) => parseInt(hex.slice(start, start + 2), 16));
}

/** The pane's ground as [r, g, b], or null when it is not an opaque rgb() colour. */
function opaqueGround(element) {
  const match = /^rgba?\((\d+),\s*(\d+),\s*(\d+)(?:,\s*([\d.]+))?\)$/
    .exec(element ? getComputedStyle(element).backgroundColor : "");
  if (!match || (match[4] !== undefined && Number(match[4]) < 1)) return null;
  return match.slice(1, 4).map(Number);
}

/**
 * A chatter's Twitch colour where it reaches 4.5:1 on the pane's ground (ChatPane card);
 * otherwise null, so the name keeps text-primary. An unreadable ground keeps the colour.
 */
export function readableNameColor(value, ground) {
  const color = validColor(value);
  if (!color || !ground) return color;
  const [light, dark] = [luminance(hexChannels(color)), luminance(ground)].sort((a, b) => b - a);
  return (light + 0.05) / (dark + 0.05) >= 4.5 ? color : null;
}

function apiUrl(recordingId) {
  return new URL(
    `/api/recordings/${encodeURIComponent(recordingId)}/chat`,
    window.location.origin,
  );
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

function badgeLookupKey(set, version) {
  return `${set}/${version}`;
}

function isHttpsUrl(value) {
  if (typeof value !== "string") return false;
  try {
    return new URL(value).protocol === "https:";
  } catch {
    return false;
  }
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

/**
 * Splits message text into text, Twitch-emote, and third-party-emote segments. Matching runs on
 * code points so a native range cannot split a surrogate pair; only U+0020 separates tokens, and
 * every character between native ranges is preserved. `nativeRanges` are inclusive code-point
 * ranges, as chat messages already store them.
 */
export function matchEmotes(text, nativeRanges, catalog) {
  const chars = Array.from(String(text ?? ""));
  const ranges = [];
  for (const range of nativeRanges || []) {
    if (!range || !Number.isInteger(range.from) || !Number.isInteger(range.to)) continue;
    if (range.from < 0 || range.to < range.from || range.to >= chars.length) continue;
    ranges.push(range);
  }
  ranges.sort((a, b) => a.from - b.from);

  const segments = [];
  let pending = "";

  const flushText = () => {
    if (pending !== "") {
      segments.push({ type: "text", text: pending });
      pending = "";
    }
  };

  const matchToken = (start, end) => {
    const token = chars.slice(start, end).join("");
    const entry = catalog?.get(token);
    if (entry) {
      flushText();
      segments.push({ type: "emote", text: token, entry });
    } else {
      pending += token;
    }
  };

  const matchPlain = (start, end) => {
    let tokenStart = start;
    for (let index = start; index < end; index++) {
      if (chars[index] !== " ") continue;
      if (tokenStart < index) matchToken(tokenStart, index);
      pending += " ";
      tokenStart = index + 1;
    }
    if (tokenStart < end) matchToken(tokenStart, end);
  };

  let cursor = 0;
  for (const range of ranges) {
    if (range.from < cursor) continue;
    matchPlain(cursor, range.from);
    flushText();
    segments.push({
      type: "native",
      text: chars.slice(range.from, range.to + 1).join(""),
      id: range.id,
    });
    cursor = range.to + 1;
  }
  matchPlain(cursor, chars.length);
  flushText();
  return segments;
}

// An absolute http(s) URL, up to whitespace or a character that would end it in prose.
// Only explicit schemes link; bare domains and protocol-relative values stay text.
const URL_PATTERN = /\bhttps?:\/\/[^\s<>"']+/gi;

/**
 * The regex only finds http(s) candidates; parsing and the protocol check reject anything that
 * does not normalize to http or https. Returns the normalized href, or null so it stays text.
 */
function safeHttpUrl(value) {
  try {
    const url = new URL(value);
    return url.protocol === "http:" || url.protocol === "https:" ? url.href : null;
  } catch {
    return null;
  }
}

const SENTENCE_END = new Set([".", ",", "!", "?", ";", ":", "*"]);
const BRACKET_PAIRS = { ")": "(", "]": "[", "}": "{" };

/**
 * Cuts a candidate before a comma or semicolon in its host. A host cannot contain either, so
 * "example.com,it" is the URL "example.com" followed by sentence text, not a longer host.
 */
function cutAuthority(value) {
  const start = value.indexOf("://") + 3;
  const rest = value.slice(start);
  const authorityEnd = rest.search(/[/?#]/);
  const authority = authorityEnd === -1 ? rest : rest.slice(0, authorityEnd);
  const hostStart = authority.lastIndexOf("@") + 1;
  const bad = authority.slice(hostStart).search(/[,;]/);
  return bad === -1 ? value : value.slice(0, start + hostStart + bad);
}

/**
 * Drops punctuation that belongs to the sentence around the link. A closing bracket stays when
 * it closes one inside the URL, so a balanced path such as Foo_(bar) links whole.
 */
function trimUrlEnd(value) {
  let end = value.length;
  while (end > 0) {
    const last = value[end - 1];
    if (SENTENCE_END.has(last)) {
      end--;
      continue;
    }
    const opener = BRACKET_PAIRS[last];
    if (!opener) break;
    const head = value.slice(0, end);
    const opens = [...head].filter((character) => character === opener).length;
    const closes = [...head].filter((character) => character === last).length;
    if (closes <= opens) break;
    end--;
  }
  return value.slice(0, end);
}

/**
 * Splits text into plain-text and link segments. Only absolute http:// and https:// URLs link,
 * and a link segment's text is exactly what the chatter typed.
 */
export function linkify(text) {
  const value = String(text ?? "");
  const segments = [];
  const pattern = new RegExp(URL_PATTERN.source, URL_PATTERN.flags);
  let cursor = 0;
  let match;
  while ((match = pattern.exec(value)) !== null) {
    const start = match.index;
    const link = trimUrlEnd(cutAuthority(match[0]));
    const href = safeHttpUrl(link);
    if (start > cursor) segments.push({ type: "text", text: value.slice(cursor, start) });
    segments.push(href === null
      ? { type: "text", text: link }
      : { type: "link", text: link, href });
    cursor = start + link.length;
    // A candidate can swallow what follows it (a sentence comma in the host, or a second URL).
    // Re-scan from the accepted end so the remainder is matched on its own.
    pattern.lastIndex = cursor;
  }
  if (cursor < value.length) segments.push({ type: "text", text: value.slice(cursor) });
  return segments;
}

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
  let currentTime = 0;
  let paused = true;
  // The playhead's paused flag from the previous event, so only a pause -> play transition
  // reattaches the log; a rate change or seek while already playing must not.
  let wasPaused = true;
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
  let messages = new Map();
  let gaps = [];
  let syncOffset = 0;
  // The viewer's "Show badges" preference. The root attribute drives the pane rule that hides
  // images and chips, so a change costs no rebuild and keeps the viewer's place.
  let showBadges = root?.dataset.badges !== "false";
  let following = true;
  // The scrollbar is hidden while following, except for a short reveal after the viewer's own
  // scroll intent. A hidden bar leaves wheel, touch, keyboard and programmatic scrolling alone.
  let scrollbarRevealed = false;
  let scrollbarTimer = 0;
  let newCount = 0;
  let lastRenderKey = "";
  // The log's row and gap elements by key. Renders keep them, so new chat appends instead of
  // rebuilding the log, which would jump the scroll position and lose the browser's anchor.
  let rowNodes = new Map();
  // The content each row was drawn from, by row key. A tail can update a surviving message
  // under the same id (a redacted reply becomes null), so the content decides a redraw.
  let rowContents = new Map();
  // What every row's markup depends on (state, emote catalog, background); a change redraws.
  let shellKey = "";
  // A fresh fetch replaces the log and lands at its end without animating.
  let freshLog = true;
  // The pane's own glide to the end, while one is under way. Scroll events it causes pass rows
  // short of the bottom; they must not read as the viewer scrolling away.
  let glideFrame = 0;
  let glideTime = 0;
  let glideVelocity = 0;
  // Sub-pixel progress a display that rounds scrollTop to whole pixels would drop.
  let glideCarry = 0;
  let pollTimer = 0;
  // The backfill in progress, if any. It has its own request so polls never abort it.
  let backfill = null;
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
  // The pane's background, read once per render for the name-contrast check.
  let ground = null;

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
    if (open) {
      startPolling();
      maybeFetchEmotes();
      maybeFetchBadges();
    } else {
      stopPolling();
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

  function isChannelOwn(message) {
    const channel = view?.channelLogin;
    return typeof channel === "string" && channel !== "" &&
      typeof message.login === "string" && message.login.toLowerCase() === channel.toLowerCase();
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

  /**
   * Fetches the newest tail at the playhead. Single-flight and backed off after a failure,
   * unless `replace` is set: a seek or sync change supersedes the request in flight.
   */
  function loadCurrentTail({ replace = false } = {}) {
    if (!open || !view) return;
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
    if (!open || !view || !loaded || loading || Date.now() < retryAt) return;
    if (currentTime > loadedTo + WINDOW_AFTER_SEC) {
      resetWindow();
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

  function resume() {
    if (loaded) continueChat();
    else loadCurrentTail();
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
    jumpToCurrent();
    resume();
  }

  function resetWindow() {
    stopBackfill();
    messages = new Map();
    gaps = [];
    loaded = false;
    loadedTo = 0;
    loadedToIsRow = false;
    endReached = false;
    windowFrom = 0;
    windowTo = 0;
    requestedPlayhead = 0;
    lastRenderKey = "";
    freshLog = true;
    following = true;
    newCount = 0;
    stopScrollbarReveal();
    updateFollowingUi();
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
    // The root already carries these for the first frame; applying the payload keeps a
    // reinitialized pane in step without a scroll or a log rebuild.
    applyTypography(next.fontScale, next.fontWeight);
    // A session's chat log can appear while the recording is live, but it never disappears.
    // Keep a true value when a stale summary payload says false, and keep status in step.
    if (!changed && hadChat) view = { ...next, hasChat: true };
    open = fixedOpen || Boolean(next.open);
    if (changed) {
      resetWindow();
      wasPaused = true;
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
      syncOffset = validOffset(next.syncOffsetSec);
      status(next.hasChat ? "loading" : "empty");
      notice("");
    }
    applyOpen();
    updateStatus();
    updateFollowingUi();
    // The same recording reloaded with another offset: apply it like a Settings change.
    if (!changed) setSyncOffset(next.syncOffsetSec);
    if (view.state === "complete" || view.state === "unavailable") stopPolling();
    if (open && (changed || !loaded)) loadCurrentTail();
  }

  function startPolling() {
    if (pollTimer || !view || view.state === "complete" || view.state === "unavailable") return;
    pollTimer = window.setInterval(() => {
      if (!open || disposed || paused || document.hidden) return;
      if (!view || view.state === "complete" || view.state === "unavailable") return;
      continueChat();
    }, POLL_MS);
  }

  function stopPolling() {
    if (!pollTimer) return;
    window.clearInterval(pollTimer);
    pollTimer = 0;
  }

  async function fetchChat(fromSec, toSec, { fresh = false, tail = false } = {}) {
    if (disposed || !view || !open || typeof fetchImpl !== "function") return;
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
    el["chat-log"]?.setAttribute("aria-busy", "true");

    try {
      const data = await requestChat(from, to, request.signal, tail);
      if (disposed || request.signal.aborted) return;

      notice("");
      view.state = data.state;
      view.hasChat = Boolean(data.hasChat);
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
        const truncated = !tail && received.length >= view.limit;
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
      if (!following && added > 0) {
        newCount += added;
        updateFollowingUi();
      }
      updateStatus();
      render();
      if (fresh && readable && data.hasMoreBefore) {
        const start = Number(data.fromSec);
        if (Number.isFinite(start) && start > 0) void backfillBefore(start);
      }
    } catch (error) {
      if (error?.name !== "AbortError" && !request.signal.aborted) {
        retryAt = Date.now() + retryDelay;
        retryDelay = Math.min(retryDelay * 2, RETRY_MAX_MS);
        status("disconnected");
        notice("Chat could not be loaded.");
        console.debug("Stream Keepr: chat fetch failed; retrying later.", error);
      }
    } finally {
      if (controller === request) {
        loading = false;
        controller = null;
        el["chat-log"]?.removeAttribute("aria-busy");
      }
    }
  }

  async function requestChat(from, to, signal, tail = false) {
    const url = apiUrl(view.recordingId);
    if (tail) {
      url.searchParams.set("tail", "true");
      url.searchParams.set("toSec", to.toFixed(3));
    } else {
      url.searchParams.set("fromSec", from.toFixed(3));
      url.searchParams.set("toSec", to.toFixed(3));
    }
    url.searchParams.set("limit", String(view.limit));
    url.searchParams.set("syncOffsetSec", syncOffset.toFixed(3));
    const response = await fetchImpl(url, { signal });
    if (!response.ok) throw new Error(`chat ${response.status}`);
    return response.json();
  }

  /** Adds messages and gaps to the log's data; returns how many messages are new. */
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

  function logFull() {
    const log = el["chat-log"];
    return Boolean(log) && log.scrollHeight > log.clientHeight;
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
        if (disposed || !open || !view) return;
        const from = Math.max(0, to - BACKFILL_CHUNK_SEC);
        const data = await requestChat(from, to, job.controller.signal);
        if (backfill !== job) return;
        const received = data.messages || [];
        if (received.length >= view.limit) return;
        mergeChat(received, data.gaps);
        windowFrom = Math.min(windowFrom, from);
        render();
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

  function stopBackfill() {
    backfill?.controller.abort();
    backfill = null;
  }

  function liveState() {
    return isLiveState(view?.state);
  }

  function messageKey(message) {
    return message.id || `${message.at}-${message.login}-${message.text}`;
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

  /** Paints what depends on chat following: the log's scrollbar and the conditional footer. */
  function updateFollowingUi() {
    // An unavailable or not-yet-captured chat has no position to jump to; the status and
    // notice explain it instead.
    const behind = !following && Boolean(view) && view.hasChat !== false &&
      view.state !== "unavailable";
    syncScrollbar();
    const footer = el["chat-footer"];
    const button = el["chat-jump"];
    if (!footer) return;
    if (!behind) {
      // No footer at all at the current position: no container, border, padding or reserved
      // height. The node is kept so its listener survives until the viewer scrolls away.
      footer.remove();
    } else {
      // Behind, even with nothing new: the jump control is the way back. The initial markup
      // hides the footer so it cannot flash before this module runs.
      footer.hidden = false;
      if (!footer.isConnected) el["chat-body"]?.append(footer);
    }
    if (button) {
      button.textContent = newCount > 0
        ? `Jump to current time (${newCount})`
        : "Jump to current time";
    }
  }

  function syncScrollbar() {
    const log = el["chat-log"];
    if (!log) return;
    const next = !following || scrollbarRevealed ? "visible" : "hidden";
    if (log.dataset.scrollbar !== next) log.dataset.scrollbar = next;
  }

  /** Cancels the idle countdown without repainting; the caller decides what the log shows. */
  function stopScrollbarReveal() {
    if (scrollbarTimer !== 0) {
      window.clearTimeout(scrollbarTimer);
      scrollbarTimer = 0;
    }
    scrollbarRevealed = false;
  }

  /** Reveals the bar for the viewer's scroll intent and restarts its idle countdown. */
  function revealScrollbar() {
    stopScrollbarReveal();
    scrollbarRevealed = true;
    syncScrollbar();
    scrollbarTimer = window.setTimeout(() => {
      stopScrollbarReveal();
      syncScrollbar();
    }, SCROLLBAR_IDLE_MS);
  }

  function nearBottom() {
    const log = el["chat-log"];
    return log.scrollHeight - log.scrollTop - log.clientHeight < 24;
  }

  function onScroll() {
    // Only the viewer's own input (onScrollIntent) stops following mid-glide.
    if (glideFrame !== 0) return;
    const atBottom = nearBottom();
    if (atBottom !== following) {
      following = atBottom;
      if (following) newCount = 0;
      // Only the viewer's scroll brings chat back to the end here: the jump and a fresh window
      // set following themselves, and the glide returns above. Keep the bar for the idle delay
      // so a wheel-down, End or momentum does not drop it the moment it lands.
      if (following) revealScrollbar();
      updateFollowingUi();
    }
  }

  /** Wheel up, touch, pointer or key input on the log hands scrolling back to the viewer. */
  function onScrollIntent(event) {
    // Clicks on rows (names, text selection) and keys that do not scroll up keep following;
    // a press on the log itself is its scrollbar.
    if (event.type === "wheel" && event.deltaY >= 0) return;
    if (event.type === "keydown" && !SCROLL_UP_KEYS.has(event.key) &&
      !(event.key === " " && event.shiftKey)) return;
    if (event.type === "pointerdown" && event.target !== el["chat-log"]) return;
    revealScrollbar();
    stopGlide();
  }

  function prefersReducedMotion() {
    return globalThis.matchMedia?.("(prefers-reduced-motion: reduce)")?.matches === true;
  }

  /**
   * Scrolls the log to its newest row. "smooth" glides unless the viewer prefers reduced
   * motion or the end is more than a screen away, where a glide would sweep through old chat
   * (a burst, or a tab that was throttled); "instant" is for a fresh fetch or a seek.
   */
  function scrollToEnd(behavior) {
    const log = el["chat-log"];
    if (!log) return;
    const distance = log.scrollHeight - log.clientHeight - log.scrollTop;
    if (behavior !== "smooth" || prefersReducedMotion() || distance > log.clientHeight) {
      stopGlide();
      log.scrollTop = log.scrollHeight;
      return;
    }
    // A glide under way keeps its speed; the new rows only move its end.
    if (glideFrame === 0) glideFrame = requestAnimationFrame(glide);
  }

  /** One frame of the glide: a critically damped spring, so it eases in and never overshoots. */
  function glide(now) {
    const log = el["chat-log"];
    const dt = glideTime === 0 ? 1 / 60 : Math.min((now - glideTime) / 1000, GLIDE_MAX_STEP_SEC);
    glideTime = now;
    const top = log.scrollTop + glideCarry;
    // Read each frame: pruned rows shift scrollTop and the end together, and new rows move the end.
    const distance = log.scrollHeight - log.clientHeight - top;
    glideVelocity += (GLIDE_RATE * GLIDE_RATE * distance - 2 * GLIDE_RATE * glideVelocity) * dt;
    const step = Math.max(glideVelocity * dt, 0);
    if (distance < 0.5 || step >= distance) {
      stopGlide();
      log.scrollTop = log.scrollHeight;
      return;
    }
    log.scrollTop = top + step;
    glideCarry = top + step - log.scrollTop;
    glideFrame = requestAnimationFrame(glide);
  }

  function stopGlide() {
    if (glideFrame !== 0) cancelAnimationFrame(glideFrame);
    glideFrame = 0;
    glideTime = 0;
    glideVelocity = 0;
    glideCarry = 0;
  }

  function jumpToCurrent() {
    following = true;
    newCount = 0;
    stopScrollbarReveal();
    updateFollowingUi();
    // Up to MAX_ROWS of scrollback may lie between; an animation would sweep through it all.
    scrollToEnd("instant");
  }

  /** Draws the log. `instant`: a seek within the kept window lands without animating. */
  function render({ instant = false } = {}) {
    const log = el["chat-log"];
    if (!log) return;
    let visible = [...messages.values()]
      .filter((message) => Number(message.mt) <= currentTime + 0.5)
      .sort((a, b) => a.mt - b.mt || String(a.id).localeCompare(String(b.id)));
    if (visible.length > MAX_ROWS) {
      // Drop the oldest scrollback. A seek back before what is kept fetches a fresh tail.
      for (const message of visible.slice(0, visible.length - MAX_ROWS)) {
        messages.delete(messageKey(message));
      }
      visible = visible.slice(-MAX_ROWS);
      windowFrom = Math.max(windowFrom, Number(visible[0].mt));
    }
    // A gap shows once the playhead reaches it, as a message does. One shown early would sit
    // below the newest row, and every new row would then go in above it instead of at the end.
    const reached = gaps.filter((gap) => Number(gap.from) <= currentTime + 0.5);
    // The payload, not just the id: a surviving message can lose its quoted reply under the
    // same id, and that change must reach the log. Each payload is serialized once and its
    // string keys both the change check and the row the item draws.
    const contents = visible.map((message) => JSON.stringify(message));
    const key = JSON.stringify(contents) + "|" +
      reached.map((gap) => `${gap.from}:${gap.to}`).join("|") + "|" +
      (view?.state ?? "") + "|" + (view?.hasChat === false ? "empty" : "") +
      `|emotes:${emoteVersion}|badges:${badgeVersion}`;
    if (key === lastRenderKey) return;
    lastRenderKey = key;

    ground = opaqueGround(root);
    const shell = [view?.state, view?.hasChat, view?.channelLogin, view?.channelColor,
      emoteVersion, badgeVersion, ground].join("|");
    const rebuild = freshLog || shell !== shellKey || rowNodes.size === 0;
    freshLog = false;
    shellKey = shell;
    if (rebuild) {
      rowNodes = new Map();
      rowContents = new Map();
      log.replaceChildren();
    }

    if (visible.length === 0) {
      rowNodes = new Map();
      rowContents = new Map();
      if (view?.state === "starting" || (liveState() && view?.hasChat === false)) {
        log.textContent = "Waiting for the first chat message…";
      } else if (view?.hasChat === false) {
        log.textContent = "Chat was not captured for this recording.";
      } else {
        log.textContent = "No chat at this point.";
      }
      updateFollowingUi();
      return;
    }

    // The log in order; gaps sit where they fall among the messages. A message item carries the
    // content it was drawn from, so a kept row whose content changed redraws in place.
    const items = [];
    const pushGap = (gap) => items.push({
      key: `g:${gap.from}:${gap.to}`, content: null, draw: () => renderGap(gap),
    });
    const gapQueue = [...reached];
    for (const [index, message] of visible.entries()) {
      while (gapQueue.length > 0 && gapQueue[0].to <= message.mt) pushGap(gapQueue.shift());
      if (gapQueue.length > 0 && gapQueue[0].from <= message.mt) pushGap(gapQueue.shift());
      items.push({
        key: `m:${messageKey(message)}`,
        content: contents[index],
        draw: (row) => renderMessage(message, row),
      });
    }
    while (gapQueue.length > 0) pushGap(gapQueue.shift());

    const wanted = new Set(items.map((item) => item.key));
    for (const [itemKey, node] of rowNodes) {
      if (!wanted.has(itemKey)) {
        node.remove();
        rowNodes.delete(itemKey);
        rowContents.delete(itemKey);
      }
    }
    // Walk the log once: kept nodes in place are skipped, so playing on only appends at the end
    // and drops pruned rows from the top. `appended` is a new row after every kept one;
    // `inserted` is one above a kept row, as backfill adds older chat. `redrawn` is a kept row
    // whose content changed, such as a surviving reply that is now redacted.
    let cursor = log.firstChild;
    let appended = false;
    let inserted = false;
    let redrawn = false;
    for (const item of items) {
      let node = rowNodes.get(item.key);
      if (!node) {
        node = item.draw();
        rowNodes.set(item.key, node);
        rowContents.set(item.key, item.content);
        if (cursor === null) appended = true;
        else inserted = true;
      } else if (item.content !== null && item.content !== rowContents.get(item.key)) {
        // Redraw the same node: the viewer keeps their place and the row's identity.
        item.draw(node);
        rowContents.set(item.key, item.content);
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
    if (following && (rebuild || appended || inserted || redrawn)) {
      scrollToEnd(rebuild || inserted || redrawn || instant ? "instant" : "smooth");
    }
    updateFollowingUi();
  }

  function renderGap(gap) {
    // `seconds` is wall-clock time; a gap between parts is a single point on the media timeline.
    const seconds = Math.max(1, Math.round(Number(gap.seconds)));
    const row = document.createElement("div");
    row.className = "sk-chat-gap";
    row.textContent = `Chat unavailable for ${seconds}s`;
    return row;
  }

  /** Draws a message row, creating it or redrawing `row` in place when its content changed. */
  function renderMessage(message, row = document.createElement("div")) {
    row.className = "sk-chat-row";
    row.dataset.messageId = message.id || "";
    row.dataset.mt = String(message.mt);
    row.classList.toggle("action", Boolean(message.action));
    row.replaceChildren();

    if (message.reply?.text) {
      const reply = document.createElement("div");
      reply.className = "sk-chat-reply";
      const who = message.reply.display || message.reply.login || "";
      reply.append(document.createTextNode(`↳ ${who}: `));
      appendLinkified(reply, message.reply.text);
      row.append(reply);
    }

    for (const badge of message.badges || []) {
      row.append(badgeNode(badge));
    }

    const name = document.createElement("span");
    name.className = "sk-chat-name";
    name.dataset.chatName = "";
    name.textContent = message.display || message.login || "unknown";
    const channelColor = Number(view?.channelColor);
    if (isChannelOwn(message) && Number.isInteger(channelColor) && channelColor > 0) {
      // The streamer's own messages take the channel colour the drawer shows (ChannelColor).
      name.dataset.channelColor = String(channelColor);
      name.style.color = `var(--channel-${channelColor})`;
    } else {
      const color = readableNameColor(message.color, ground);
      if (color) name.style.color = color;
    }
    row.append(name);

    const colon = document.createElement("span");
    colon.className = "sk-chat-colon";
    colon.textContent = ": ";
    row.append(colon);

    const text = document.createElement("span");
    text.className = "sk-chat-text";
    appendText(text, message.text || "", message.emotes || []);
    row.append(text);
    return row;
  }

  function appendText(parent, value, emotes) {
    // matchEmotes validates ranges against the code-point array, so the bounds check exists once.
    const ranges = [];
    for (const emote of emotes) {
      for (const range of emote.ranges || []) {
        if (!range) continue;
        ranges.push({ from: range.from, to: range.to, id: emote.id });
      }
    }

    for (const segment of matchEmotes(value, ranges, emoteCatalog)) {
      if (segment.type === "emote") {
        parent.append(emoteImage(segment.entry, segment.text));
      } else if (segment.type === "native") {
        parent.append(nativeEmoteImage(segment.id, segment.text));
      } else {
        appendLinkified(parent, segment.text);
      }
    }
  }

  /** Appends text with absolute http(s) URLs as safe links; message text is never parsed as HTML. */
  function appendLinkified(parent, value) {
    for (const segment of linkify(value)) {
      if (segment.type === "link") {
        const link = document.createElement("a");
        link.href = segment.href;
        link.textContent = segment.text;
        link.target = "_blank";
        link.rel = "noopener noreferrer nofollow";
        parent.append(link);
      } else {
        parent.append(document.createTextNode(segment.text));
      }
    }
  }

  /** The shared alt/title and lazy/async attributes for emotes and badges. */
  function applyImageAttributes(image, { src, srcset, code }) {
    image.src = src;
    if (srcset) image.setAttribute("srcset", srcset);
    image.alt = code;
    image.title = code;
    image.setAttribute("loading", "lazy");
    image.setAttribute("decoding", "async");
  }

  function nativeEmoteImage(id, name) {
    if (typeof id !== "string" || !/^[A-Za-z0-9_]+$/.test(id)) {
      return document.createTextNode(name);
    }
    const image = document.createElement("img");
    const base = `https://static-cdn.jtvnw.net/emoticons/v2/${encodeURIComponent(id)}/default/dark`;
    applyImageAttributes(image, {
      src: `${base}/1.0`,
      srcset: `${base}/1.0 1x, ${base}/2.0 2x, ${base}/3.0 3x`,
      code: name,
    });
    return image;
  }

  function safeSrcSet(value) {
    if (typeof value !== "string") return "";
    const candidates = value.split(",").map((candidate) => candidate.trim()).filter(Boolean);
    if (candidates.length === 0) return "";
    for (const candidate of candidates) {
      if (!isHttpsUrl(candidate.split(/\s+/)[0])) return "";
    }
    return candidates.join(", ");
  }

  /** The set/version lookup key, or null when the stored badge is malformed. */
  function badgeKey(badge) {
    if (typeof badge?.set !== "string" || typeof badge?.version !== "string") return null;
    return badgeLookupKey(badge.set, badge.version);
  }

  /** The existing text chip, used both for unknown badges and for failed images. */
  function badgeChip(badge) {
    const label = BADGE_LABELS[badge.set] || badge.set;
    const chip = document.createElement("span");
    chip.className = "sk-chat-badge";
    chip.dataset.chatBadge = "";
    chip.textContent = label;
    chip.title = badge.info ? `${label} ${badge.info}` : label;
    return chip;
  }

  /** A catalog image when set and version match, otherwise the text chip. */
  function badgeNode(badge) {
    const key = badgeKey(badge);
    const entry = key ? badgeCatalog.get(key) : null;
    if (!entry || failedBadges.has(key)) return badgeChip(badge);

    const image = document.createElement("img");
    image.className = "sk-chat-badge-img";
    image.dataset.chatBadge = "";
    applyImageAttributes(image, {
      src: entry.src,
      srcset: safeSrcSet(entry.srcset),
      code: entry.title,
    });
    image.title = badge.info ? `${entry.title} ${badge.info}` : entry.title;
    image.setAttribute("referrerpolicy", "no-referrer");
    // The error handler replaces this image with its chip; the row never retries it.
    image.dataset.badgeKey = key;
    image.dataset.badgeSet = badge.set;
    image.dataset.badgeInfo = badge.info || "";
    return image;
  }

  function emoteImage(entry, code) {
    if (failedEmotes.has(code) || !isHttpsUrl(entry?.src)) return document.createTextNode(code);
    const image = document.createElement("img");
    applyImageAttributes(image, {
      src: entry.src,
      srcset: safeSrcSet(entry.srcset),
      code,
    });
    image.setAttribute("referrerpolicy", "no-referrer");
    // The error handler replaces the image with this code; the row never retries it.
    image.dataset.emoteCode = code;
    return image;
  }

  function onImageError(event) {
    const image = event.target;
    const code = image?.dataset?.emoteCode;
    if (code) {
      failedEmotes.add(code);
      image.replaceWith(document.createTextNode(code));
      return;
    }

    const key = image?.dataset?.badgeKey;
    if (!key) return;
    failedBadges.add(key);
    image.replaceWith(badgeChip({
      set: image.dataset.badgeSet,
      info: image.dataset.badgeInfo || null,
    }));
  }

  function onPlayhead(event) {
    const detail = event.detail || {};
    if (!view || detail.recordingId !== view.recordingId) return;
    const previous = currentTime;
    currentTime = Number.isFinite(detail.time) ? detail.time : 0;
    const nowPaused = Boolean(detail.paused);
    const resumed = wasPaused && !nowPaused;
    wasPaused = nowPaused;
    paused = nowPaused;
    // Starting playback always returns the chat to the playhead, even when the viewer left it
    // in older scrollback during the pause.
    if (resumed) jumpToCurrent();

    if (!loaded) {
      const moved = Math.abs(currentTime - requestedPlayhead) > SEEK_SEC;
      if (moved || currentTime < windowFrom || currentTime > windowTo) {
        // A seek away from the tail being loaded.
        resetWindow();
        loadCurrentTail({ replace: true });
      } else {
        loadCurrentTail();
      }
      return;
    }

    // Playing on keeps the scrollback; a seek before it, back, or far ahead starts over.
    // Polls never move windowFrom past the playhead, so they cannot trigger this.
    const backward = currentTime < previous - SEEK_SEC;
    const forwardSeek = currentTime > previous + SEEK_SEC;
    const farForward = currentTime > previous + WINDOW_AFTER_SEC;
    if (backward || farForward || currentTime < windowFrom) {
      resetWindow();
      loadCurrentTail({ replace: true });
      return;
    }

    // A forward seek within the kept window lands on the seeked chat instead of leaving the
    // viewer in older scrollback; resetWindow already handles the cases above.
    render({ instant: forwardSeek });
    if (forwardSeek) jumpToCurrent();
    // A live pane polls on a timer; a complete one reads ahead as the playhead nears the end.
    if (!liveState() && !endReached && currentTime + LOOKAHEAD_SEC > loadedTo) continueChat();
  }

  /** An offset within the endpoint's limit; anything else is 0. */
  function validOffset(value) {
    const number = Number(value);
    const max = view?.maxSyncOffsetSec ?? 0;
    return Number.isFinite(number) ? clamp(number, -max, max) : 0;
  }

  /**
   * Writes the viewer's font size and weight (Settings › Chat) onto the pane root, as the custom
   * properties the CSS reads and the data attributes the tests read. C# owns the bounds; this
   * only applies them, so the log reflows without a refetch or a row rebuild. A missing value is
   * not a number, so an older payload cannot zero the painted state.
   */
  function applyTypography(scale, weight) {
    if (!root) return;
    if (typeof scale === "number" && Number.isFinite(scale)) {
      root.dataset.fontScale = String(scale);
      root.style.setProperty("--sk-chat-font-scale", String(scale));
    }
    if (typeof weight === "number" && Number.isFinite(weight)) {
      root.dataset.fontWeight = String(weight);
      root.style.setProperty("--sk-chat-font-weight", String(weight));
    }
  }

  /**
   * Applies a Settings › Chat typography change to the open pane. A following log stays at its
   * newest row after the reflow; a scrolled-back log keeps the viewer's place, which the
   * browser's scroll anchoring holds. No refetch and no rebuild.
   */
  function setTypography(scale, weight) {
    if (disposed) return;
    const wasFollowing = following;
    applyTypography(scale, weight);
    if (wasFollowing) scrollToEnd("instant");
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
   * Applies the viewer's chat sync offset (Settings › Chat): chat is refetched around the
   * playhead with it. The same offset again fetches nothing.
   */
  function setSyncOffset(value) {
    if (disposed || !view) return;
    const next = validOffset(value);
    if (next === syncOffset) return;
    syncOffset = next;
    resetWindow();
    // A closed pane fetches nothing now; opening it loads a fresh tail with this offset.
    loadCurrentTail({ replace: true });
  }

  on(el["chat-log"], "scroll", onScroll, { passive: true });
  for (const type of ["wheel", "touchmove", "pointerdown", "keydown"]) {
    on(el["chat-log"], type, onScrollIntent, { passive: true });
  }
  // Image errors do not bubble, so capture them at the log. Emotes and badges share the handler.
  on(el["chat-log"], "error", onImageError, { capture: true });
  on(el["chat-jump"], "click", jumpToCurrent);
  on(el["chat-close"], "click", () => closeFromUi({ alwaysReturnFocus: true }));
  on(document, "sk:playhead", onPlayhead);
  on(document, "sk:chat-toggle", toggleAndPersist);
  on(document, "keydown", (event) => {
    // Escape closes only when nothing else owns it (library, dialog, menu, popover,
    // fullscreen, a field). The phone tab owns its own disclosure and never closes.
    if (event.key !== "Escape" || fixedOpen || !open || escapeOwned(event, ownerDoc)) return;
    event.preventDefault();
    closeFromUi();
  });
  on(document, "keydown", (event) => {
    // Holding C must not flap the pane.
    if (fixedOpen || event.repeat || event.key.toLowerCase() !== "c") return;
    if (shortcutBlocked(event, document)) return;
    event.preventDefault();
    toggleAndPersist();
  });
  on(document, "visibilitychange", () => {
    if (!document.hidden && open && !paused) resume();
  });

  applyBadges();
  applyOpen();
  updateFollowingUi();

  return {
    load,
    setOpen,
    setSyncOffset,
    setShowBadges,
    refreshEmotes,
    setTypography,
    dispose() {
      if (disposed) return;
      disposed = true;
      controller?.abort();
      emoteController?.abort();
      badgeController?.abort();
      stopBackfill();
      stopPolling();
      stopGlide();
      // The log is left as it is; only the pending idle timer is cancelled, so a disposed pane
      // never writes to it again.
      stopScrollbarReveal();
      listeners.abort();
      announce(false);
      rowNodes = new Map();
      if (el["chat-log"]) el["chat-log"].replaceChildren();
    },
  };
}

const panes = new WeakMap();

export async function init(root, self, view) {
  if (!root) return;
  panes.get(root)?.dispose();
  const pane = createChatPane(root, { dotNet: self });
  panes.set(root, pane);
  await pane.load(view);
}

export async function load(root, view) {
  await panes.get(root)?.load(view);
}

export function setOpen(root, open) {
  panes.get(root)?.setOpen(open);
}

export function setSyncOffset(root, offset) {
  panes.get(root)?.setSyncOffset(offset);
}

export function refreshEmotes(root, enabled) {
  panes.get(root)?.refreshEmotes(enabled);
}

export function setShowBadges(root, value) {
  panes.get(root)?.setShowBadges(value);
}

export function setTypography(root, scale, weight) {
  panes.get(root)?.setTypography(scale, weight);
}

export function dispose(root) {
  panes.get(root)?.dispose();
  panes.delete(root);
}
