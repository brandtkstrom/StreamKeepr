import { beforeEach, describe, expect, it } from "vitest";
import { buildBadgeCatalog } from "../../src/StreamKeepr/Components/Features/Chat/ChatPane.razor.js";
import {
  applyTypography,
  createChatRows,
  emptyText,
  failImage,
  tokenizeMentions,
} from "../../src/StreamKeepr/wwwroot/js/chat-rows.js";

// The renderer is driven with fixtures and a minimal applier that does what the pane does with a
// plan: no fetch, no transport, no scroll.

const msg = (id, mt, extra = {}) => ({
  id, mt, at: 1000 + mt, login: "alice", display: "Alice", text: `text ${id}`, ...extra,
});

function context(extra = {}) {
  return {
    state: "complete",
    hasChat: true,
    channelLogin: "streamer",
    channelColor: 0,
    emoteCatalog: new Map(),
    failedEmotes: new Set(),
    emoteVersion: 0,
    badgeCatalog: new Map(),
    failedBadges: new Set(),
    badgeVersion: 0,
    ground: () => null,
    ...extra,
  };
}

let log;
let nodes;
let rows;

/** Applies a plan to the log the way the pane does, returning the plan. */
function show(window, ctx = context()) {
  const plan = rows.plan({ gaps: [], ...window }, ctx);
  if (plan === null) return null;
  if (plan.rebuild) {
    nodes = new Map();
    log.replaceChildren();
  }
  if (plan.empty !== null) {
    nodes = new Map();
    log.textContent = plan.empty;
    return plan;
  }
  for (const key of plan.remove) {
    nodes.get(key)?.remove();
    nodes.delete(key);
  }
  let cursor = log.firstChild;
  for (const item of plan.items) {
    let node = nodes.get(item.key);
    if (item.op === "create") {
      node = item.draw();
      nodes.set(item.key, node);
    } else if (item.op === "update") {
      item.draw(node);
    }
    if (node === cursor) cursor = cursor.nextSibling;
    else log.insertBefore(node, cursor);
  }
  return plan;
}

const rowEls = () => [...log.children];
const ops = (plan) => plan.items.map((item) => `${item.op}:${item.key}`);

beforeEach(() => {
  document.body.replaceChildren();
  log = document.createElement("div");
  document.body.append(log);
  nodes = new Map();
  rows = createChatRows();
});

describe("message rows", () => {
  it("draws the name, colon and text of each message in order", () => {
    show({ messages: [msg("a", 1), msg("b", 2)] });
    expect(rowEls().map((row) => row.dataset.messageId)).toEqual(["a", "b"]);
    const first = rowEls()[0];
    expect(first.className).toBe("sk-chat-row");
    expect(first.dataset.mt).toBe("1");
    expect(first.querySelector(".sk-chat-name").textContent).toBe("Alice");
    expect(first.querySelector(".sk-chat-colon").textContent).toBe(": ");
    expect(first.querySelector(".sk-chat-text").textContent).toBe("text a");
  });

  it("falls back from display to login to unknown", () => {
    show({ messages: [msg("a", 1, { display: "" }), msg("b", 2, { display: "", login: "" })] });
    const names = log.querySelectorAll(".sk-chat-name");
    expect(names[0].textContent).toBe("alice");
    expect(names[1].textContent).toBe("unknown");
  });

  it("marks an action message", () => {
    show({ messages: [msg("a", 1, { action: true }), msg("b", 2)] });
    expect(rowEls()[0].classList.contains("action")).toBe(true);
    expect(rowEls()[1].classList.contains("action")).toBe(false);
  });

  it("colours a name only where it is readable on the ground", () => {
    const messages = [msg("a", 1, { color: "#ffffff" }), msg("b", 2, { color: "#777777" })];
    show({ messages }, context({ ground: () => [255, 255, 255] }));
    const names = log.querySelectorAll(".sk-chat-name");
    expect(names[0].style.color).toBe("");
    expect(names[1].style.color).toBe("");
    rows = createChatRows();
    show({ messages }, context({ ground: () => [0, 0, 0] }));
    expect(log.querySelectorAll(".sk-chat-name")[0].style.color).not.toBe("");
  });

  it("gives the streamer's own messages the channel colour", () => {
    show(
      { messages: [msg("a", 1, { login: "Streamer", color: "#ff0000" }), msg("b", 2)] },
      context({ channelColor: 3 }),
    );
    const names = log.querySelectorAll(".sk-chat-name");
    expect(names[0].dataset.channelColor).toBe("3");
    expect(names[0].style.color).toBe("var(--channel-3)");
    expect(names[1].dataset.channelColor).toBeUndefined();
  });

  it("draws a reply quote, linkified, above the badges", () => {
    show({
      messages: [msg("a", 1, {
        reply: { display: "Bob", text: "see https://example.com/x" },
        badges: [{ set: "moderator", version: "1" }],
      })],
    });
    const children = [...rowEls()[0].children];
    expect(children[0].className).toBe("sk-chat-reply");
    expect(children[0].textContent).toBe("↳ Bob: see https://example.com/x");
    expect(children[0].querySelector("a").href).toBe("https://example.com/x");
    expect(children[1].className).toBe("sk-chat-badge");
  });

  it("links only http(s) URLs and opens them safely", () => {
    show({ messages: [msg("a", 1, { text: "go https://example.com/a and javascript:alert(1)" })] });
    const links = log.querySelectorAll(".sk-chat-text a");
    expect(links).toHaveLength(1);
    expect(links[0].target).toBe("_blank");
    expect(links[0].rel).toBe("noopener noreferrer nofollow");
  });
});

describe("badges", () => {
  const badge = { set: "subscriber", version: "3", info: "12" };
  const entry = (extra = {}) => ({
    set: "subscriber", version: "3", title: "Subscriber", src: "https://cdn.example/b.png", ...extra,
  });

  it("falls back to a text chip without a catalog entry", () => {
    show({ messages: [msg("a", 1, { badges: [badge] })] });
    const chip = log.querySelector("[data-chat-badge]");
    expect(chip.tagName).toBe("SPAN");
    expect(chip.textContent).toBe("SUB");
    expect(chip.title).toBe("SUB 12");
  });

  it("uses the unmapped set name as the chip label", () => {
    show({ messages: [msg("a", 1, { badges: [{ set: "hype-train", version: "1" }] })] });
    expect(log.querySelector("[data-chat-badge]").textContent).toBe("hype-train");
  });

  it("draws a catalog image when set and version match", () => {
    show(
      { messages: [msg("a", 1, { badges: [badge] })] },
      context({ badgeCatalog: new Map([["subscriber/3", entry({ srcset: "https://cdn.example/b2.png 2x" })]]) }),
    );
    const image = log.querySelector("img[data-chat-badge]");
    expect(image.getAttribute("src")).toBe("https://cdn.example/b.png");
    expect(image.title).toBe("Subscriber 12");
    expect(image.getAttribute("srcset")).toBe("https://cdn.example/b2.png 2x");
    expect(image.getAttribute("referrerpolicy")).toBe("no-referrer");
  });

  it("draws the channel's badge over the global one with the same set and version", () => {
    const global = [entry({ title: "Global sub", src: "https://cdn.example/global.png" })];
    const channel = [entry({ title: "Channel sub", src: "https://cdn.example/channel.png" })];
    show(
      { messages: [msg("a", 1, { badges: [badge] })] },
      context({ badgeCatalog: buildBadgeCatalog(global, channel) }),
    );
    expect(log.querySelector("img[data-chat-badge]").getAttribute("src"))
      .toBe("https://cdn.example/channel.png");
  });

  it("keeps a chip for a different version than the catalog holds", () => {
    show(
      { messages: [msg("a", 1, { badges: [{ ...badge, version: "6" }] })] },
      context({ badgeCatalog: new Map([["subscriber/3", entry()]]) }),
    );
    expect(log.querySelector("img[data-chat-badge]")).toBeNull();
    expect(log.querySelector("span[data-chat-badge]")).not.toBeNull();
  });

  it("drops a srcset that has a non-https candidate", () => {
    show(
      { messages: [msg("a", 1, { badges: [badge] })] },
      context({ badgeCatalog: new Map([["subscriber/3", entry({ srcset: "http://cdn.example/b.png 2x" })]]) }),
    );
    expect(log.querySelector("img[data-chat-badge]").hasAttribute("srcset")).toBe(false);
  });

  it("swaps a failed image for its chip and remembers it", () => {
    const failedBadges = new Set();
    const ctx = context({
      badgeCatalog: new Map([["subscriber/3", entry()]]),
      failedBadges,
    });
    show({ messages: [msg("a", 1, { badges: [badge] })] }, ctx);
    failImage(log.querySelector("img[data-chat-badge]"), ctx);
    expect(failedBadges.has("subscriber/3")).toBe(true);
    expect(log.querySelector("img")).toBeNull();
    expect(log.querySelector("span[data-chat-badge]").textContent).toBe("SUB");
    expect(log.querySelector("span[data-chat-badge]").title).toBe("SUB 12");
  });

  it("keeps a failed badge a chip when the log redraws", () => {
    const ctx = context({
      badgeCatalog: new Map([["subscriber/3", entry()]]),
      failedBadges: new Set(["subscriber/3"]),
    });
    show({ messages: [msg("a", 1, { badges: [badge] })] }, ctx);
    expect(log.querySelector("img")).toBeNull();
  });
});

describe("emotes", () => {
  const KEKW = { code: "KEKW", src: "https://cdn.example/kekw.webp", srcset: "https://cdn.example/kekw2.webp 2x" };

  it("draws a native emote from its range", () => {
    show({
      messages: [msg("a", 1, { text: "hi Kappa", emotes: [{ id: "25", ranges: [{ from: 3, to: 7 }] }] })],
    });
    const image = log.querySelector(".sk-chat-text img");
    expect(image.getAttribute("src")).toBe("https://static-cdn.jtvnw.net/emoticons/v2/25/default/dark/1.0");
    expect(image.alt).toBe("Kappa");
    expect(log.querySelector(".sk-chat-text").textContent).toBe("hi ");
  });

  it("keeps the text for a native emote with an unsafe id", () => {
    show({
      messages: [msg("a", 1, { text: "Kappa", emotes: [{ id: "../x", ranges: [{ from: 0, to: 4 }] }] })],
    });
    expect(log.querySelector("img")).toBeNull();
    expect(log.querySelector(".sk-chat-text").textContent).toBe("Kappa");
  });

  it("draws a third-party emote from the catalog with lazy, no-referrer attributes", () => {
    show(
      { messages: [msg("a", 1, { text: "lol KEKW" })] },
      context({ emoteCatalog: new Map([["KEKW", KEKW]]) }),
    );
    const image = log.querySelector(".sk-chat-text img");
    expect(image.getAttribute("src")).toBe(KEKW.src);
    expect(image.getAttribute("srcset")).toBe(KEKW.srcset);
    expect(image.getAttribute("loading")).toBe("lazy");
    expect(image.getAttribute("decoding")).toBe("async");
    expect(image.getAttribute("referrerpolicy")).toBe("no-referrer");
    expect(image.title).toBe("KEKW");
  });

  it("leaves a code as text when the catalog entry has no https source", () => {
    show(
      { messages: [msg("a", 1, { text: "KEKW" })] },
      context({ emoteCatalog: new Map([["KEKW", { code: "KEKW", src: "http://x/k.png" }]]) }),
    );
    expect(log.querySelector("img")).toBeNull();
    expect(log.querySelector(".sk-chat-text").textContent).toBe("KEKW");
  });

  it("swaps a failed image for its code and keeps it text on the next draw", () => {
    const failedEmotes = new Set();
    const ctx = context({ emoteCatalog: new Map([["KEKW", KEKW]]), failedEmotes });
    show({ messages: [msg("a", 1, { text: "KEKW" })] }, ctx);
    failImage(log.querySelector("img"), ctx);
    expect(failedEmotes.has("KEKW")).toBe(true);
    expect(log.querySelector(".sk-chat-text").textContent).toBe("KEKW");
    rows = createChatRows();
    show({ messages: [msg("a", 1, { text: "KEKW" })] }, ctx);
    expect(log.querySelector("img")).toBeNull();
  });

  it("ignores an image that is neither an emote nor a badge", () => {
    const image = document.createElement("img");
    log.append(image);
    failImage(image, context());
    expect(log.contains(image)).toBe(true);
  });
});

describe("gaps", () => {
  it("places a gap among messages as the playhead reaches it", () => {
    show({
      messages: [msg("a", 1), msg("b", 10)],
      gaps: [{ from: 4, to: 6, seconds: 2.4 }],
    });
    expect(rowEls().map((row) => row.className)).toEqual(["sk-chat-row", "sk-chat-gap", "sk-chat-row"]);
    expect(rowEls()[1].textContent).toBe("Chat unavailable for 2s");
  });

  it("shows at least one second for a gap between parts", () => {
    show({ messages: [msg("a", 1)], gaps: [{ from: 5, to: 5, seconds: 0 }] });
    expect(rowEls()[1].textContent).toBe("Chat unavailable for 1s");
  });

  it("puts a gap after the last message when nothing follows it", () => {
    show({ messages: [msg("a", 1)], gaps: [{ from: 5, to: 6, seconds: 3 }] });
    expect(rowEls().at(-1).className).toBe("sk-chat-gap");
  });
});

describe("empty states", () => {
  it.each([
    [{ state: "starting", hasChat: false }, "Waiting for the first chat message…"],
    [{ state: "starting", hasChat: true }, "Waiting for the first chat message…"],
    [{ state: "recording", hasChat: false }, "Waiting for the first chat message…"],
    [{ state: "complete", hasChat: false }, "Chat was not captured for this recording."],
    [{ state: "complete", hasChat: true }, "No chat at this point."],
  ])("explains %o", (view, text) => {
    expect(emptyText(view)).toBe(text);
    show({ messages: [] }, context(view));
    expect(log.textContent).toBe(text);
  });

  it("clears the rows when the window empties", () => {
    show({ messages: [msg("a", 1)] });
    const plan = show({ messages: [] });
    expect(plan.empty).toBe("No chat at this point.");
    expect(log.querySelector(".sk-chat-row")).toBeNull();
    // Rows return as creates, not as stale keeps.
    expect(ops(show({ messages: [msg("a", 1)] }))).toEqual(["create:m:a"]);
  });
});

describe("create, update, remove and keep", () => {
  it("creates every row of a fresh window", () => {
    const plan = show({ messages: [msg("a", 1), msg("b", 2)] });
    expect(plan.rebuild).toBe(true);
    expect(plan.items.map((item) => item.op)).toEqual(["create", "create"]);
    expect(plan.remove).toEqual([]);
  });

  it("keeps rows that are unchanged and creates only the new one", () => {
    show({ messages: [msg("a", 1)] });
    const kept = rowEls()[0];
    const plan = show({ messages: [msg("a", 1), msg("b", 2)] });
    expect(plan.rebuild).toBe(false);
    expect(plan.items.map((item) => item.op)).toEqual(["keep", "create"]);
    expect(rowEls()[0]).toBe(kept);
  });

  it("creates rows above a kept row, as backfill does", () => {
    show({ messages: [msg("b", 5)] });
    const kept = rowEls()[0];
    const plan = show({ messages: [msg("a", 1), msg("b", 5)] });
    expect(plan.items.map((item) => item.op)).toEqual(["create", "keep"]);
    expect(rowEls().map((row) => row.dataset.messageId)).toEqual(["a", "b"]);
    expect(rowEls()[1]).toBe(kept);
  });

  it("removes a row that left the window and keeps the others", () => {
    show({ messages: [msg("a", 1), msg("b", 2), msg("c", 3)] });
    const [first, , third] = rowEls();
    const plan = show({ messages: [msg("a", 1), msg("c", 3)] });
    expect(plan.remove).toEqual(["m:b"]);
    expect(rowEls()).toEqual([first, third]);
  });

  it("creates a row again when a removed message returns", () => {
    show({ messages: [msg("a", 1), msg("b", 2)] });
    show({ messages: [msg("b", 2)] });
    const plan = show({ messages: [msg("a", 1), msg("b", 2)] });
    expect(plan.items.map((item) => item.op)).toEqual(["create", "keep"]);
    expect(rowEls().map((row) => row.dataset.messageId)).toEqual(["a", "b"]);
  });

  it("drops scrollback from the top", () => {
    show({ messages: [msg("a", 1), msg("b", 2)] });
    const plan = show({ messages: [msg("b", 2), msg("c", 3)] });
    expect(plan.remove).toEqual(["m:a"]);
    expect(rowEls().map((row) => row.dataset.messageId)).toEqual(["b", "c"]);
  });

  it("updates a message that changed under the same id, in the same node", () => {
    show({ messages: [msg("a", 1, { reply: { display: "Bob", text: "quoted" } }), msg("b", 2)] });
    const [node, other] = rowEls();
    expect(node.querySelector(".sk-chat-reply")).not.toBeNull();

    // The redacted-reply regression (#406): the surviving message loses its quote.
    const plan = show({ messages: [msg("a", 1, { reply: null }), msg("b", 2)] });

    expect(plan.rebuild).toBe(false);
    expect(plan.items.map((item) => item.op)).toEqual(["update", "keep"]);
    expect(rowEls()[0]).toBe(node);
    expect(rowEls()[1]).toBe(other);
    expect(node.querySelector(".sk-chat-reply")).toBeNull();
    expect(node.querySelector(".sk-chat-text").textContent).toBe("text a");
  });

  it("updates a row whose text, badges or emotes changed", () => {
    show({ messages: [msg("a", 1)] });
    expect(show({ messages: [msg("a", 1, { text: "edited" })] }).items[0].op).toBe("update");
    expect(rowEls()[0].querySelector(".sk-chat-text").textContent).toBe("edited");
  });

  it("never updates a gap", () => {
    const window = { messages: [msg("a", 1)], gaps: [{ from: 3, to: 4, seconds: 1 }] };
    show(window);
    const plan = show({ ...window, messages: [msg("a", 1), msg("b", 9)] });
    expect(plan.items.find((item) => item.key.startsWith("g:")).op).toBe("keep");
  });

  it("returns null for a window and context it already planned, touching nothing", () => {
    const window = { messages: [msg("a", 1), msg("b", 2)], gaps: [{ from: 1, to: 2, seconds: 1 }] };
    show(window);
    const before = log.innerHTML;
    const node = rowEls()[0];
    expect(rows.plan({ ...window }, context())).toBeNull();
    expect(show({ ...window, messages: window.messages.map((m) => ({ ...m })) })).toBeNull();
    expect(log.innerHTML).toBe(before);
    expect(rowEls()[0]).toBe(node);
  });

  it("does not read the ground for a no-op window", () => {
    show({ messages: [msg("a", 1)] });
    let reads = 0;
    rows.plan({ gaps: [], messages: [msg("a", 1)] }, context({ ground: () => { reads++; return null; } }));
    expect(reads).toBe(0);
  });
});

describe("rebuilds", () => {
  const base = () => show({ messages: [msg("a", 1), msg("b", 2)] });

  // The state and the catalog versions are part of the no-op check, so they redraw on their own.
  it.each([
    ["the view state", { state: "recording" }],
    ["the chat being captured", { hasChat: false }],
    ["the emote catalog", { emoteVersion: 1 }],
    ["the badge catalog", { badgeVersion: 1 }],
  ])("redraws every row when %s changes", (_name, change) => {
    base();
    const before = rowEls();
    const plan = show({ messages: [msg("a", 1), msg("b", 2)] }, context(change));
    expect(plan.rebuild).toBe(true);
    expect(plan.items.map((item) => item.op)).toEqual(["create", "create"]);
    expect(rowEls().every((row, index) => row !== before[index])).toBe(true);
  });

  // The channel identity and the background are not part of the no-op check (as before this
  // module): they redraw the log the next time the window changes.
  it.each([
    ["the channel login", { channelLogin: "other" }],
    ["the channel colour", { channelColor: 4 }],
    ["the background", { ground: () => [1, 2, 3] }],
  ])("redraws every row at the next window change after %s changes", (_name, change) => {
    base();
    expect(show({ messages: [msg("a", 1), msg("b", 2)] }, context(change))).toBeNull();
    const plan = show({ messages: [msg("a", 1), msg("b", 2), msg("c", 3)] }, context(change));
    expect(plan.rebuild).toBe(true);
    expect(plan.items.map((item) => item.op)).toEqual(["create", "create", "create"]);
  });

  it("redraws every row after reset, as a fresh window does", () => {
    base();
    rows.reset();
    const plan = show({ messages: [msg("a", 1), msg("b", 2)] });
    expect(plan.rebuild).toBe(true);
  });
});

describe("typography", () => {
  it("writes the scale and weight to the root", () => {
    const root = document.createElement("div");
    applyTypography(root, 1.25, 600);
    expect(root.dataset.fontScale).toBe("1.25");
    expect(root.style.getPropertyValue("--sk-chat-font-scale")).toBe("1.25");
    expect(root.dataset.fontWeight).toBe("600");
    expect(root.style.getPropertyValue("--sk-chat-font-weight")).toBe("600");
  });

  it("leaves what is painted when a value is missing or not a number", () => {
    const root = document.createElement("div");
    applyTypography(root, 1.25, 600);
    applyTypography(root, undefined, Number.NaN);
    expect(root.dataset.fontScale).toBe("1.25");
    expect(root.dataset.fontWeight).toBe("600");
  });

  it("does nothing without a root", () => {
    expect(() => applyTypography(null, 1, 400)).not.toThrow();
  });
});

describe("mentions and message highlights", () => {
  it("tokenizes @mentions case-insensitively and preserves typed text", () => {
    expect(tokenizeMentions("hi @Streamer, check @bob and @streamer_2!", "streamer")).toEqual([
      { type: "text", text: "hi " },
      { type: "mention", text: "@Streamer", login: "Streamer", isChannel: true },
      { type: "text", text: ", check " },
      { type: "mention", text: "@bob", login: "bob", isChannel: false },
      { type: "text", text: " and " },
      { type: "mention", text: "@streamer_2", login: "streamer_2", isChannel: false },
      { type: "text", text: "!" },
    ]);
  });

  it("ignores email addresses and double-@ tokens in tokenizeMentions", () => {
    expect(tokenizeMentions("mail user@streamer.com a.b@streamer @@streamer", "streamer"))
      .toEqual([{ type: "text", text: "mail user@streamer.com a.b@streamer @@streamer" }]);
  });

  it("matches mentions inside parentheses and trailing punctuation", () => {
    expect(tokenizeMentions("(@CName) and @cname.", "cname")).toEqual([
      { type: "text", text: "(" },
      { type: "mention", text: "@CName", login: "CName", isChannel: true },
      { type: "text", text: ") and " },
      { type: "mention", text: "@cname", login: "cname", isChannel: true },
      { type: "text", text: "." },
    ]);
  });

  it("highlights a message row and inline pill when tagging the channel", () => {
    show(
      { messages: [msg("a", 1, { text: "hey @Streamer nice play!" })] },
      context({ channelLogin: "streamer", channelColor: 5 }),
    );
    const row = rowEls()[0];
    expect(row.dataset.highlight).toBe("mention");
    expect(row.style.getPropertyValue("--sk-chat-mention-accent")).toBe("var(--channel-5)");
    expect(row.querySelector("[data-chat-highlight-label]")).toBeNull();
    const mention = row.querySelector("[data-chat-mention='channel']");
    expect(mention.textContent).toBe("@Streamer");
    expect(mention.classList.contains("sk-chat-mention-channel")).toBe(true);
    expect(row.querySelector(".sk-chat-text").textContent).toBe("hey @Streamer nice play!");
  });

  it("styles other @mentions inline without highlighting the row", () => {
    show(
      { messages: [msg("a", 1, { text: "hi @bob" })] },
      context({ channelLogin: "streamer", channelColor: 2 }),
    );
    const row = rowEls()[0];
    expect(row.dataset.highlight).toBeUndefined();
    const mention = row.querySelector("[data-chat-mention='other']");
    expect(mention.textContent).toBe("@bob");
    expect(mention.classList.contains("sk-chat-mention-channel")).toBe(false);
  });

  it("does not treat @channel inside an http(s) URL as a mention", () => {
    show(
      { messages: [msg("a", 1, { text: "see https://example.com/@streamer/clips" })] },
      context({ channelLogin: "streamer", channelColor: 3 }),
    );
    const row = rowEls()[0];
    expect(row.dataset.highlight).toBeUndefined();
    expect(row.querySelector("[data-chat-mention]")).toBeNull();
    expect(row.querySelector(".sk-chat-text a").href).toBe("https://example.com/@streamer/clips");
  });

  it("keeps the inline pill but skips row-level mention highlight on the streamer's own message", () => {
    show(
      { messages: [msg("a", 1, { login: "streamer", display: "Streamer", text: "@streamer test" })] },
      context({ channelLogin: "streamer", channelColor: 4 }),
    );
    const row = rowEls()[0];
    expect(row.dataset.highlight).toBeUndefined();
    expect(row.querySelector("[data-chat-mention='channel']").textContent).toBe("@streamer");
  });

  it("highlights a reply to the channel and clears highlight when the reply is redacted in place", () => {
    const ctx = context({ channelLogin: "streamer", channelColor: 2 });
    show({
      messages: [msg("a", 1, {
        text: "thanks!",
        reply: { id: "p1", login: "Streamer", display: "Streamer", text: "welcome" },
      })],
    }, ctx);
    const row = rowEls()[0];
    expect(row.dataset.highlight).toBe("mention");
    expect(row.style.getPropertyValue("--sk-chat-mention-accent")).toBe("var(--channel-2)");

    const plan = show({ messages: [msg("a", 1, { text: "thanks!", reply: null })] }, ctx);
    expect(plan.items[0].op).toBe("update");
    expect(rowEls()[0]).toBe(row);
    expect(row.dataset.highlight).toBeUndefined();
    expect(row.style.getPropertyValue("--sk-chat-mention-accent")).toBe("");
  });

  it("highlights Channel Points highlighted messages, cheers with bits, and first-time chatters", () => {
    show({
      messages: [
        msg("h", 1, { highlighted: true, text: "notice me" }),
        msg("b1", 2, { bits: 1, text: "Cheer1" }),
        msg("b100", 3, { bits: 100, text: "Cheer100" }),
        msg("b0", 4, { bits: 0, text: "zero" }),
        msg("f", 5, { firstMessage: true, text: "hello!" }),
      ],
    });
    const [h, b1, b100, b0, f] = rowEls();
    expect(h.dataset.highlight).toBe("highlighted");
    expect(h.querySelector("[data-chat-highlight-label]").textContent).toBe("Highlighted message");
    expect(b1.dataset.highlight).toBe("bits");
    expect(b1.querySelector("[data-chat-highlight-label]").textContent).toBe("Cheered 1 bit");
    expect(b100.dataset.highlight).toBe("bits");
    expect(b100.querySelector("[data-chat-highlight-label]").textContent).toBe("Cheered 100 bits");
    expect(b0.dataset.highlight).toBeUndefined();
    expect(b0.querySelector("[data-chat-highlight-label]")).toBeNull();
    expect(f.dataset.highlight).toBe("first-message");
    expect(f.querySelector("[data-chat-highlight-label]").textContent).toBe("First-time chatter");
  });

  it("composes multiple highlight cues by priority while preserving all labels and inline mentions", () => {
    show({
      messages: [msg("all", 1, {
        highlighted: true,
        bits: 250,
        firstMessage: true,
        text: "hi @streamer!",
      })],
    }, context({ channelLogin: "streamer", channelColor: 6 }));
    const row = rowEls()[0];
    expect(row.dataset.highlight).toBe("highlighted");
    expect(row.querySelector("[data-chat-highlight-label]").textContent)
      .toBe("Highlighted message · Cheered 250 bits · First-time chatter");
    expect(row.querySelector("[data-chat-mention='channel']").textContent).toBe("@streamer");
  });

  it("renders /me action messages without a colon and in the chatter's readable name colour", () => {
    show(
      {
        messages: [
          msg("a", 1, { action: true, color: "#ffffff", text: "waves" }),
          msg("b", 2, { action: true, color: "#111111", text: "lurks" }),
          msg("c", 3, { action: true, login: "streamer", display: "Streamer", text: "streams" }),
        ],
      },
      context({ channelLogin: "streamer", channelColor: 3, ground: () => [0, 0, 0] }),
    );
    const [a, b, c] = rowEls();
    expect(a.querySelector(".sk-chat-colon").textContent).toBe(" ");
    expect(a.querySelector(".sk-chat-text").style.color).toBe("rgb(255, 255, 255)");
    expect(b.querySelector(".sk-chat-colon").textContent).toBe(" ");
    expect(b.querySelector(".sk-chat-text").style.color).toBe("");
    expect(c.querySelector(".sk-chat-colon").textContent).toBe(" ");
    expect(c.querySelector(".sk-chat-text").style.color).toBe("var(--channel-3)");
  });

  it("drops a borderline chatter colour on highlighted rows so contrast stays readable", () => {
    // #8f8f8f reaches 4.5:1 on #27272f (~4.9:1) but drops below 4.5:1 once tinted by 16%.
    show(
      {
        messages: [
          msg("plain", 1, { color: "#8f8f8f", text: "plain" }),
          msg("hl", 2, { color: "#8f8f8f", highlighted: true, text: "highlighted" }),
        ],
      },
      context({ ground: () => [39, 39, 47] }),
    );
    const [plain, hl] = rowEls();
    expect(plain.querySelector(".sk-chat-name").style.color).not.toBe("");
    expect(hl.querySelector(".sk-chat-name").style.color).toBe("");
  });

  it("checks highlighted chatter colours directly against black when fullscreen drops the row tint", () => {
    // #808080 is ~5.3:1 on #000000, but ~3.3:1 on highlightGround([0, 0, 0]) = rgb(41, 41, 41).
    show(
      { messages: [msg("hl", 1, { color: "#808080", highlighted: true, text: "highlighted" })] },
      context({ surface: { version: 0, read: () => ({ ground: [0, 0, 0], highlightsTinted: true }) } }),
    );
    expect(rowEls()[0].querySelector(".sk-chat-name").style.color).toBe("");

    const plan = show(
      { messages: [msg("hl", 1, { color: "#808080", highlighted: true, text: "highlighted" })] },
      context({ surface: { version: 1, read: () => ({ ground: [0, 0, 0], highlightsTinted: false }) } }),
    );
    expect(plan?.rebuild).toBe(true);
    expect(rowEls()[0].querySelector(".sk-chat-name").style.color).toBe("rgb(128, 128, 128)");
  });
});

