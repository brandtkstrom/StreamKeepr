import { afterEach, describe, expect, it, vi } from "vitest";
import { createChatPane } from "../../src/StreamKeepr/Components/Features/Chat/ChatPane.razor.js";

// Clicking a chatter's name narrows the replay to them: the pane asks the endpoint for that
// chatter alone, shows a banner with a clear control, and leaves it again on Escape.

const MARKUP = `
  <aside class="sk-chat" data-sk-chat data-open="true">
    <button type="button" data-sk="chat-close">Close</button>
    <div data-sk="chat-body">
      <div data-sk="chat-filter" role="status" hidden>
        <span data-sk="chat-filter-label"></span>
        <button type="button" data-sk="chat-filter-clear">Clear</button>
      </div>
      <div data-sk="chat-log" role="log" tabindex="0"></div>
      <span data-sk="chat-notice" hidden></span>
      <div data-sk="chat-footer" hidden><button data-sk="chat-jump" type="button">Jump</button></div>
    </div>
  </aside>`;

const VIEW = {
  recordingId: "r1", open: true, state: "complete", hasChat: true, limit: 300, maxSyncOffsetSec: 30,
};

const chatter = (id, mt, uid, login) => ({
  id, mt, at: 1_000 + mt, uid, login, display: login.toUpperCase(), color: null,
  badges: [], text: `text ${id}`, emotes: [], bits: null, reply: null, action: false,
});
const EVERYONE = [chatter("a1", 1, "42", "alice"), chatter("b1", 2, "7", "bob"), chatter("n1", 3, null, "nobody")];

/** The endpoint's rule: user ID exactly, else login (any case) for a message with no ID. */
function matchesFilter(message, userId, login) {
  if (userId) return message.uid === userId;
  if (login) return !message.uid && message.login.toLowerCase() === login.toLowerCase();
  return true;
}

/** A server that honours `userId` / `login` the way the endpoint does. */
function filteringFetch() {
  return vi.fn(async (url) => {
    const params = url.searchParams;
    const userId = params.get("userId");
    const login = params.get("login");
    const messages = EVERYONE.filter((m) => matchesFilter(m, userId, login));
    return {
      ok: true,
      json: async () => ({
        v: 1, recordingId: "r1", state: "complete", hasChat: true, source: "mock", leadInSec: 0,
        fromSec: 0, toSec: Number(params.get("toSec") ?? 120), syncOffsetSec: 0,
        messages, gaps: [], hasMoreBefore: false, hasMoreAfter: false,
      }),
    };
  });
}

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));
const playhead = (time) => document.dispatchEvent(new CustomEvent("sk:playhead", {
  detail: { recordingId: "r1", time, duration: 60, paused: true },
}));
const ids = () => [...document.querySelectorAll("[data-sk='chat-log'] .sk-chat-row")]
  .map((node) => node.dataset.messageId);
const bar = () => document.querySelector("[data-sk='chat-filter']");
const nameOf = (id) => document.querySelector(`.sk-chat-row[data-message-id='${id}'] [data-chat-name]`);
const chatCalls = (fetch) => fetch.mock.calls.map(([url]) => url).filter((url) => url.pathname.endsWith("/chat"));

async function openPane(fetch = filteringFetch()) {
  document.body.innerHTML = MARKUP;
  const pane = createChatPane(document.querySelector("[data-sk-chat]"), { fetch });
  await pane.load({ ...VIEW });
  playhead(10);
  await flush();
  return { pane, fetch };
}

afterEach(() => {
  document.body.replaceChildren();
  vi.restoreAllMocks();
});

describe("chat user filter", () => {
  it("draws each name as a button", async () => {
    const { pane } = await openPane();
    expect(nameOf("a1").tagName).toBe("BUTTON");
    expect(nameOf("a1").type).toBe("button");
    pane.dispose();
  });

  it("narrows the log to the clicked chatter and shows the banner", async () => {
    const { pane, fetch } = await openPane();
    expect(ids()).toEqual(["a1", "b1", "n1"]);
    expect(bar().hidden).toBe(true);

    nameOf("a1").click();
    await flush();

    const last = chatCalls(fetch).at(-1);
    expect(last.searchParams.get("userId")).toBe("42");
    expect(last.searchParams.has("login")).toBe(false);
    expect(ids()).toEqual(["a1"]);
    expect(bar().hidden).toBe(false);
    expect(bar().textContent).toContain("Showing messages from ALICE");
    pane.dispose();
  });

  it("filters by login for a chatter with no user id", async () => {
    const { pane, fetch } = await openPane();
    nameOf("n1").click();
    await flush();

    const last = chatCalls(fetch).at(-1);
    expect(last.searchParams.get("login")).toBe("nobody");
    expect(last.searchParams.has("userId")).toBe(false);
    expect(ids()).toEqual(["n1"]);
    pane.dispose();
  });

  it("switches directly to another chatter, and ignores a click on the active one", async () => {
    const { pane, fetch } = await openPane();
    nameOf("a1").click();
    await flush();
    const afterFirst = chatCalls(fetch).length;

    nameOf("a1").click();
    await flush();
    expect(chatCalls(fetch)).toHaveLength(afterFirst);

    pane.setUserFilter({ uid: "7", login: "bob", display: "BOB" });
    await flush();
    expect(chatCalls(fetch).at(-1).searchParams.get("userId")).toBe("7");
    expect(ids()).toEqual(["b1"]);
    pane.dispose();
  });

  it("clears with the banner button", async () => {
    const { pane, fetch } = await openPane();
    nameOf("a1").click();
    await flush();

    document.querySelector("[data-sk='chat-filter-clear']").click();
    await flush();

    const last = chatCalls(fetch).at(-1);
    expect(last.searchParams.has("userId")).toBe(false);
    expect(ids()).toEqual(["a1", "b1", "n1"]);
    expect(bar().hidden).toBe(true);
    pane.dispose();
  });

  it("keeps keyboard focus in the pane when the focused clear button hides", async () => {
    const { pane } = await openPane();
    nameOf("a1").click();
    await flush();
    const clear = document.querySelector("[data-sk='chat-filter-clear']");
    clear.focus();

    clear.click();
    await flush();

    expect(document.activeElement).toBe(document.querySelector("[data-sk='chat-log']"));
    pane.dispose();
  });

  it("leaves the filter on Escape before it closes the pane", async () => {
    const { pane } = await openPane();
    nameOf("a1").click();
    await flush();

    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true }));
    await flush();

    expect(bar().hidden).toBe(true);
    expect(ids()).toEqual(["a1", "b1", "n1"]);
    expect(document.querySelector("[data-sk-chat]").dataset.open).toBe("true");
    pane.dispose();
  });

  it("names the chatter in the empty log", async () => {
    const empty = vi.fn(async (url) => ({
      ok: true,
      json: async () => ({
        v: 1, recordingId: "r1", state: "complete", hasChat: true, source: "mock", leadInSec: 0,
        fromSec: 0, toSec: Number(url.searchParams.get("toSec") ?? 120), syncOffsetSec: 0,
        messages: url.searchParams.has("userId") ? [] : EVERYONE,
        gaps: [], hasMoreBefore: false, hasMoreAfter: false,
      }),
    }));
    const { pane } = await openPane(empty);

    nameOf("a1").click();
    await flush();

    expect(document.querySelector("[data-sk='chat-log']").textContent).toBe("No messages from ALICE yet.");
    expect(bar().hidden).toBe(false);
    pane.dispose();
  });

  it("drops the filter when another recording loads", async () => {
    const { pane } = await openPane();
    nameOf("a1").click();
    await flush();

    await pane.load({ ...VIEW, recordingId: "r2" });
    expect(bar().hidden).toBe(true);
    pane.dispose();
  });
});
