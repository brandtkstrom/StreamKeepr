// Chat replay rows and gaps: the markup of message rows (badges, native and third-party emotes,
// reply quotes, links, action styling, name colour), gap rows, the log's typography, and the
// plan of what a window changes in the log. ChatPane.razor.js owns the log element, its row nodes
// and their order, the catalogs and the transport; this module never fetches and never touches
// the log. `createChatRows().plan` compares a window and its display context with what the log
// was last told to show and returns explicit create, update and keep operations plus the rows to
// remove, so a changed message under the same id redraws its own row and a no-op window changes
// nothing. The pane's behaviour contract is docs/frontend-foundation-contract.md.
import { messageKey, userFilterKey } from "/js/chat-transport.js";
import { isLiveState } from "/js/recording-state.js";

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
export function opaqueGround(element) {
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

export function badgeLookupKey(set, version) {
  return `${set}/${version}`;
}

export function isHttpsUrl(value) {
  if (typeof value !== "string") return false;
  try {
    return new URL(value).protocol === "https:";
  } catch {
    return false;
  }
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

/**
 * Writes the viewer's font size and weight (Settings › Chat) onto the pane root, as the custom
 * properties the CSS reads and the data attributes the tests read. C# owns the bounds; this
 * only applies them, so the log reflows without a refetch or a row rebuild. A missing value is
 * not a number, so an older payload cannot zero the painted state.
 */
export function applyTypography(root, scale, weight) {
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

/** The log's text when there is nothing to draw, by what the chat is waiting for. */
export function emptyText({ state, hasChat, userFilter }) {
  if (state === "starting" || (isLiveState(state) && hasChat === false)) {
    return "Waiting for the first chat message…";
  }
  if (hasChat === false) return "Chat was not captured for this recording.";
  if (userFilter) return `No messages from ${userFilter.display} yet.`;
  return "No chat at this point.";
}

// A Twitch @mention: @ followed by one or more login characters (letters, digits, underscore).
// Preceded by start-of-string or a character that cannot belong to an email local-part, so
// addresses like "user@cname.com" or "a.b@cname" stay plain text, while "@cname!", "(@cname)"
// and "hi @cname," match cleanly with trailing punctuation left outside the mention.
const MENTION_PATTERN = /(^|[^A-Za-z0-9_.+@-])@([A-Za-z0-9_]+)/g;

/**
 * Splits plain text into text and @mention segments. Mentions matching `channelLogin`
 * (case-insensitive) are marked `isChannel: true`; visible text stays exactly as typed.
 */
export function tokenizeMentions(text, channelLogin) {
  const value = String(text ?? "");
  const channelLower = typeof channelLogin === "string" && channelLogin !== ""
    ? channelLogin.toLowerCase()
    : "";
  const segments = [];
  const pattern = new RegExp(MENTION_PATTERN.source, MENTION_PATTERN.flags);
  let cursor = 0;
  let match;
  while ((match = pattern.exec(value)) !== null) {
    const prefix = match[1];
    const login = match[2];
    const mentionStart = match.index + prefix.length;
    const mentionEnd = mentionStart + 1 + login.length;
    if (mentionStart > cursor) {
      segments.push({ type: "text", text: value.slice(cursor, mentionStart) });
    }
    segments.push({
      type: "mention",
      text: `@${login}`,
      login,
      isChannel: channelLower !== "" && login.toLowerCase() === channelLower,
    });
    cursor = mentionEnd;
  }
  if (cursor < value.length) {
    segments.push({ type: "text", text: value.slice(cursor) });
  }
  return segments;
}

function isChannelOwn(message, channelLogin) {
  return typeof channelLogin === "string" && channelLogin !== "" &&
    typeof message.login === "string" && message.login.toLowerCase() === channelLogin.toLowerCase();
}

function repliesToChannel(message, channelLogin) {
  return typeof channelLogin === "string" && channelLogin !== "" &&
    typeof message.reply?.login === "string" &&
    message.reply.login.toLowerCase() === channelLogin.toLowerCase();
}

function highlightGround(ground) {
  // Highlighted rows tint the pane's ground by up to 16%; blending 16% white into `ground` is a
  // conservative upper bound so a chatter's Twitch colour never drops below 4.5:1 on a highlight.
  return ground ? ground.map((channel) => Math.round(channel + (255 - channel) * 0.16)) : null;
}

function renderGap(gap) {
  // `seconds` is wall-clock time; a gap between parts is a single point on the media timeline.
  const seconds = Math.max(1, Math.round(Number(gap.seconds)));
  const row = document.createElement("div");
  row.className = "sk-chat-gap";
  row.textContent = `Chat unavailable for ${seconds}s`;
  return row;
}

/**
 * Draws a message row, creating it or redrawing `row` in place when its content changed.
 * `surface` holds the pane's resolved `ground` ([r, g, b] or null) and `highlightsTinted`.
 */
function renderMessage(message, row, ctx, surface) {
  row.className = "sk-chat-row";
  row.dataset.messageId = message.id || "";
  row.dataset.mt = String(message.mt);
  delete row.dataset.highlight;
  row.style.removeProperty("--sk-chat-mention-accent");
  row.classList.toggle("action", Boolean(message.action));
  row.replaceChildren();

  const text = document.createElement("span");
  text.className = "sk-chat-text";
  const { mentionedChannel } = appendText(text, message.text || "", message.emotes || [], ctx);

  const own = isChannelOwn(message, ctx.channelLogin);
  const bits = Number.isInteger(message.bits) && message.bits > 0 ? message.bits : 0;
  const highlighted = Boolean(message.highlighted);
  const firstMessage = Boolean(message.firstMessage);
  const mentionHighlight = !own && (mentionedChannel || repliesToChannel(message, ctx.channelLogin));

  const primaryHighlight = highlighted
    ? "highlighted"
    : bits > 0
      ? "bits"
      : mentionHighlight
        ? "mention"
        : firstMessage
          ? "first-message"
          : null;

  const channelColor = Number(ctx.channelColor);
  const hasChannelColor = Number.isInteger(channelColor) && channelColor > 0;
  if (primaryHighlight) row.dataset.highlight = primaryHighlight;
  if ((mentionedChannel || primaryHighlight === "mention") && hasChannelColor) {
    row.style.setProperty("--sk-chat-mention-accent", `var(--channel-${channelColor})`);
  }

  const labels = [];
  if (highlighted) labels.push("Highlighted message");
  if (bits > 0) labels.push(`Cheered ${bits} ${bits === 1 ? "bit" : "bits"}`);
  if (firstMessage) labels.push("First-time chatter");
  if (labels.length > 0) {
    const label = document.createElement("div");
    label.className = "sk-chat-highlight-label";
    label.dataset.chatHighlightLabel = "";
    label.textContent = labels.join(" · ");
    row.append(label);
  }

  if (message.reply?.text) {
    const reply = document.createElement("div");
    reply.className = "sk-chat-reply";
    const who = message.reply.display || message.reply.login || "";
    reply.append(document.createTextNode(`↳ ${who}: `));
    appendLinkified(reply, message.reply.text);
    row.append(reply);
  }

  for (const badge of message.badges || []) {
    row.append(badgeNode(badge, ctx));
  }

  // A button, so the name filters the log to this chatter from the keyboard too.
  const name = document.createElement("button");
  name.type = "button";
  name.className = "sk-chat-name";
  name.dataset.chatName = "";
  name.dataset.chatUid = message.uid || "";
  name.dataset.chatLogin = message.login || "";
  name.textContent = message.display || message.login || "unknown";
  name.title = `Show only messages from ${name.textContent}`;
  let nameColor = null;
  if (own && hasChannelColor) {
    // The streamer's own messages take the channel colour the drawer shows (ChannelColor).
    name.dataset.channelColor = String(channelColor);
    nameColor = `var(--channel-${channelColor})`;
    name.style.color = nameColor;
  } else {
    const rowGround = primaryHighlight && surface.highlightsTinted
      ? highlightGround(surface.ground)
      : surface.ground;
    nameColor = readableNameColor(message.color, rowGround);
    if (nameColor) name.style.color = nameColor;
  }
  row.append(name);

  const colon = document.createElement("span");
  colon.className = "sk-chat-colon";
  // Twitch renders /me actions without a colon and in the chatter's name colour.
  colon.textContent = message.action ? " " : ": ";
  row.append(colon);

  if (message.action && nameColor) text.style.color = nameColor;
  row.append(text);
  return row;
}

function appendText(parent, value, emotes, ctx) {
  // matchEmotes validates ranges against the code-point array, so the bounds check exists once.
  const ranges = [];
  for (const emote of emotes) {
    for (const range of emote.ranges || []) {
      if (!range) continue;
      ranges.push({ from: range.from, to: range.to, id: emote.id });
    }
  }

  let mentionedChannel = false;
  for (const segment of matchEmotes(value, ranges, ctx.emoteCatalog)) {
    if (segment.type === "emote") {
      parent.append(emoteImage(segment.entry, segment.text, ctx));
    } else if (segment.type === "native") {
      parent.append(nativeEmoteImage(segment.id, segment.text));
    } else if (appendLinkified(parent, segment.text, { channelLogin: ctx.channelLogin })) {
      mentionedChannel = true;
    }
  }
  return { mentionedChannel };
}

/**
 * Appends text with absolute http(s) URLs as safe links and (when `channelLogin` is provided as
 * an option object) @mentions as styled spans; message text is never parsed as HTML. Returns
 * whether any mention matched `channelLogin`.
 */
function appendLinkified(parent, value, mentionOptions = null) {
  let mentionedChannel = false;
  for (const segment of linkify(value)) {
    if (segment.type === "link") {
      const link = document.createElement("a");
      link.href = segment.href;
      link.textContent = segment.text;
      link.target = "_blank";
      link.rel = "noopener noreferrer nofollow";
      parent.append(link);
    } else if (mentionOptions !== null) {
      for (const part of tokenizeMentions(segment.text, mentionOptions.channelLogin)) {
        if (part.type === "mention") {
          const mention = document.createElement("span");
          mention.className = part.isChannel
            ? "sk-chat-mention sk-chat-mention-channel"
            : "sk-chat-mention";
          mention.dataset.chatMention = part.isChannel ? "channel" : "other";
          mention.textContent = part.text;
          parent.append(mention);
          if (part.isChannel) mentionedChannel = true;
        } else {
          parent.append(document.createTextNode(part.text));
        }
      }
    } else {
      parent.append(document.createTextNode(segment.text));
    }
  }
  return mentionedChannel;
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
function badgeNode(badge, { badgeCatalog, failedBadges }) {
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
  // failImage replaces this image with its chip; the row never retries it.
  image.dataset.badgeKey = key;
  image.dataset.badgeSet = badge.set;
  image.dataset.badgeInfo = badge.info || "";
  return image;
}

function emoteImage(entry, code, { failedEmotes }) {
  if (failedEmotes.has(code) || !isHttpsUrl(entry?.src)) return document.createTextNode(code);
  const image = document.createElement("img");
  applyImageAttributes(image, {
    src: entry.src,
    srcset: safeSrcSet(entry.srcset),
    code,
  });
  image.setAttribute("referrerpolicy", "no-referrer");
  // failImage replaces the image with this code; the row never retries it.
  image.dataset.emoteCode = code;
  return image;
}

/**
 * An emote or badge image failed to load: remember it in `failed` (the pane's per-recording sets,
 * so a rebuilt log keeps the fallback) and swap the image for its text or chip.
 */
export function failImage(image, { failedEmotes, failedBadges }) {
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

/**
 * Tracks which rows the log was last told to show, by identity and rendered content.
 * One instance per pane.
 */
function resolveSurface(context) {
  if (context.surface) {
    const resolved = typeof context.surface.read === "function"
      ? context.surface.read()
      : context.surface;
    return {
      ground: resolved?.ground ?? null,
      highlightsTinted: resolved?.highlightsTinted !== false,
    };
  }
  return {
    ground: typeof context.ground === "function" ? context.ground() : null,
    highlightsTinted: context.highlightsTinted !== false,
  };
}

export function createChatRows() {
  let lastKey = "";
  // What every row's markup depends on (state, catalogs, surface); a change redraws.
  let shellKey = "";
  // The content each row was drawn from, by row key; null for a gap. A tail can update a
  // surviving message under the same id (a redacted reply becomes null), so the content, not the
  // id, decides a redraw.
  let drawn = new Map();
  // A fresh window replaces the log.
  let fresh = true;

  return {
    /** The window was replaced: the next plan rebuilds every row. */
    reset() {
      lastKey = "";
      fresh = true;
    },

    /**
     * What the log must do to show `window` ({ messages, gaps }) in `context`: null when nothing
     * changed since the last plan. Otherwise:
     * - `rebuild`: drop every row first; every item is then a create.
     * - `empty`: the text to show instead of rows (no items); null when there are rows.
     * - `remove`: keys of rows to take out.
     * - `items`: the log in order. `op` is "keep" (leave the node), "create" (`draw()` returns a
     *   new node) or "update" (`draw(node)` redraws that node in place).
     * `context` is the pane's current state: `state`, `hasChat`, `channelLogin`, `channelColor`,
     * `emoteCatalog`, `failedEmotes`, `emoteVersion`, `badgeCatalog`, `failedBadges`,
     * `badgeVersion`, and `surface` (`{ version, read() -> { ground, highlightsTinted } }`, read
     * only when `key` advances; tests may still pass `ground()`).
     */
    plan({ messages, gaps }, context) {
      // The payload, not just the id: a surviving message can lose its quoted reply under the
      // same id, and that change must reach the log. Each payload is serialized once and its
      // string keys both the change check and the row the item draws.
      const contents = messages.map((message) => JSON.stringify(message));
      const surfaceVersion = context.surface?.version ?? 0;
      const key = JSON.stringify(contents) + "|" +
        gaps.map((gap) => `${gap.from}:${gap.to}`).join("|") + "|" +
        (context.state ?? "") + "|" + (context.hasChat === false ? "empty" : "") +
        `|filter:${userFilterKey(context.userFilter)}` +
        `|emotes:${context.emoteVersion}|badges:${context.badgeVersion}|surface:${surfaceVersion}`;
      if (key === lastKey) return null;
      lastKey = key;

      const surface = resolveSurface(context);
      const shell = [
        context.state, context.hasChat, context.channelLogin, context.channelColor,
        context.emoteVersion, context.badgeVersion, surface.ground, surface.highlightsTinted,
      ].join("|");
      const rebuild = fresh || shell !== shellKey || drawn.size === 0;
      fresh = false;
      shellKey = shell;
      if (rebuild) drawn = new Map();

      if (messages.length === 0) {
        drawn = new Map();
        return { rebuild, empty: emptyText(context), remove: [], items: [] };
      }

      // The log in order; gaps sit where they fall among the messages.
      const entries = [];
      const pushGap = (gap) => entries.push({
        key: `g:${gap.from}:${gap.to}`, content: null, draw: () => renderGap(gap),
      });
      const gapQueue = [...gaps];
      for (const [index, message] of messages.entries()) {
        while (gapQueue.length > 0 && gapQueue[0].to <= message.mt) pushGap(gapQueue.shift());
        if (gapQueue.length > 0 && gapQueue[0].from <= message.mt) pushGap(gapQueue.shift());
        entries.push({
          key: `m:${messageKey(message)}`,
          content: contents[index],
          draw: (row = document.createElement("div")) => renderMessage(message, row, context, surface),
        });
      }
      while (gapQueue.length > 0) pushGap(gapQueue.shift());

      const wanted = new Set(entries.map((entry) => entry.key));
      const remove = [];
      for (const rowKey of drawn.keys()) {
        if (!wanted.has(rowKey)) remove.push(rowKey);
      }
      for (const rowKey of remove) drawn.delete(rowKey);

      const items = entries.map((entry) => {
        let op = "keep";
        if (!drawn.has(entry.key)) op = "create";
        else if (entry.content !== null && entry.content !== drawn.get(entry.key)) op = "update";
        if (op !== "keep") drawn.set(entry.key, entry.content);
        return { key: entry.key, op, draw: entry.draw };
      });
      return { rebuild, empty: null, remove, items };
    },
  };
}
