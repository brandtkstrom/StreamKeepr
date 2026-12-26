import { afterEach, describe, expect, it, vi } from "vitest";
import {
  buildBadgeCatalog,
  buildEmoteCatalog,
  createChatPane,
  linkify,
  matchEmotes,
} from "../../src/StreamKeepr/Components/Features/Chat/ChatPane.razor.js";

const KEKW = {
  provider: "bttv",
  id: "5ff36d0a95e8e11f4f6f0a1c",
  code: "KEKW",
  animated: false,
  src: "https://cdn.betterttv.net/emote/5ff36d0a95e8e11f4f6f0a1c/1x.webp",
  srcset: "https://cdn.betterttv.net/emote/5ff36d0a95e8e11f4f6f0a1c/1x.webp 1x, " +
    "https://cdn.betterttv.net/emote/5ff36d0a95e8e11f4f6f0a1c/2x.webp 2x, " +
    "https://cdn.betterttv.net/emote/5ff36d0a95e8e11f4f6f0a1c/3x.webp 3x",
};

const emoteCodes = (segments) =>
  segments.filter((segment) => segment.type === "emote").map((segment) => segment.text);

const MARKUP = `
  <aside class="sk-chat" data-sk-chat data-open="true">
    <header class="sk-chat-head">
      <span class="sk-chat-title">Chat replay</span>
      <span class="sk-chat-state" data-sk="chat-state" data-state="loading" role="status" aria-live="polite" title="Loading chat…">
        <svg viewBox="0 0 24 24" aria-hidden="true" focusable="false" data-icon="HourglassEmpty"></svg>
        <span class="sk-visually-hidden" data-sk="chat-state-label">Loading chat…</span>
      </span>
      <button type="button" class="sk-chat-close" data-sk="chat-close" aria-label="Close chat">
        <svg viewBox="0 0 24 24" aria-hidden="true" focusable="false" data-icon="Close"></svg>
      </button>
    </header>
    <div data-sk="chat-body">
      <div data-sk="chat-log" role="log" aria-live="off" tabindex="0"></div>
      <span data-sk="chat-notice" role="status" aria-live="polite" hidden></span>
      <div data-sk="chat-footer" hidden>
        <button data-sk="chat-jump" type="button">Jump to current time</button>
      </div>
    </div>
  </aside>
  <div data-sk-player><button type="button" data-sk="chat">Chat</button></div>
  <button type="button" id="outside">Elsewhere</button>`;

const message = {
  id: "m1",
  mt: 5,
  at: 1794160805000,
  uid: "42",
  login: "alice",
  display: "Alice",
  color: "#00FF00",
  badges: [{ set: "moderator", version: "1", info: null }],
  text: "hello Kappa",
  emotes: [{ id: "25", ranges: [{ from: 6, to: 10 }] }],
  bits: null,
  reply: null,
  action: false,
};

function fakeFetch(payload = message) {
  return vi.fn(async (url) => ({
    ok: true,
    json: async () => ({
      v: 1,
      recordingId: "r1",
      state: "complete",
      hasChat: true,
      source: "mock",
      leadInSec: 12,
      fromSec: 0,
      toSec: Number(url.searchParams.get("toSec") ?? 120),
      syncOffsetSec: Number(url.searchParams.get("syncOffsetSec")) || 0,
      messages: [payload],
      gaps: [],
      hasMoreBefore: false,
      hasMoreAfter: false,
    }),
  }));
}

/** A complete window holding `messages`, with no lead-in, offset or gaps. */
function windowFetch(messages) {
  return vi.fn(async (url) => ({
    ok: true,
    json: async () => ({
      v: 1, recordingId: "r1", state: "complete", hasChat: true, source: "mock",
      leadInSec: 0,
      fromSec: Number(url.searchParams.get("fromSec") ?? 0),
      toSec: Number(url.searchParams.get("toSec") ?? 120),
      syncOffsetSec: 0, gaps: [],
      hasMoreBefore: false, hasMoreAfter: false, messages,
    }),
  }));
}

const VIEW = {
  recordingId: "r1",
  open: true,
  state: "complete",
  hasChat: true,
  limit: 300,
  maxSyncOffsetSec: 30,
};

const GLOBAL_SUBSCRIBER = {
  set: "subscriber",
  version: "0",
  title: "Subscriber",
  src: "https://global.test/subscriber/0",
};

const CHANNEL_SUBSCRIBER = {
  set: "subscriber",
  version: "0",
  title: "Nova Subscriber",
  src: "https://channel.test/subscriber/0",
};

const CHANNEL_SUBSCRIBER_MONTHS = {
  set: "subscriber",
  version: "3",
  title: "Nova Subscriber 3 months",
  src: "https://channel.test/subscriber/3",
};

const emoteMessage = { ...message, text: "hello KEKW", emotes: [] };

function emoteFetch(entries, { available = true, chat = emoteMessage } = {}) {
  const chatFetch = fakeFetch(chat);
  return vi.fn((url, init) => url.pathname.endsWith("/emotes")
    ? Promise.resolve({
      ok: true,
      json: async () => ({
        v: 1, available, stale: false, fetchedAt: "2026-11-14T12:34:56Z", entries,
      }),
    })
    : chatFetch(url, init));
}

function badgeFetch(entries, { available = true, chat = message, channel = [] } = {}) {
  const chatFetch = fakeFetch(chat);
  return vi.fn((url, init) => url.pathname.endsWith("/badges")
    ? Promise.resolve({
      ok: true,
      json: async () => ({
        v: 1, available, stale: false, fetchedAt: "2026-11-25T09:00:00Z",
        global: entries, channel,
      }),
    })
    : chatFetch(url, init));
}

function playhead(time) {
  document.dispatchEvent(new CustomEvent("sk:playhead", {
    detail: { recordingId: "r1", time, duration: 60, paused: true },
  }));
}

function playing(time) {
  document.dispatchEvent(new CustomEvent("sk:playhead", {
    detail: { recordingId: "r1", time, duration: 60, paused: false },
  }));
}

function flush() {
  return new Promise((resolve) => setTimeout(resolve, 0));
}

/** The message ids of the rows currently in the chat log, in order. */
function renderedIds() {
  return [...document.querySelectorAll("[data-sk='chat-log'] .sk-chat-row")]
    .map((node) => node.dataset.messageId);
}

/** The state element's observable state: data-state, swapped glyph, accessible label, tooltip. */
function chatState() {
  const node = document.querySelector("[data-sk='chat-state']");
  return {
    state: node.dataset.state,
    icon: node.querySelector("svg[data-icon]")?.dataset.icon,
    label: node.querySelector("[data-sk='chat-state-label']")?.textContent,
    title: node.getAttribute("title"),
  };
}

afterEach(() => {
  vi.useRealTimers();
  document.body.replaceChildren();
  vi.restoreAllMocks();
});

describe("chat replay pane", () => {
  it("reveals messages by media time and renders native emotes", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = fakeFetch();
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW });
    document.dispatchEvent(new CustomEvent("sk:playhead", {
      detail: { recordingId: "r1", time: 10, duration: 60, paused: true },
    }));
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    expect(log.textContent).toContain("hello");
    expect(log.querySelector("img")?.getAttribute("alt")).toBe("Kappa");
    expect(chatState()).toEqual({
      state: "complete", icon: "History", label: "Chat replay", title: "Chat replay",
    });

    pane.dispose();
  });

  it("asks for the playhead when it starts, so a pane opened after a paused resume loads there", async () => {
    document.body.innerHTML = MARKUP;
    // The player already resumed at 600 s, paused, before this pane existed (a remount across
    // the breakpoint, or a slow import): it heard no sk:playhead and no tick will come.
    const answer = () => document.dispatchEvent(new CustomEvent("sk:playhead", {
      detail: { recordingId: "r1", time: 600, duration: 900, paused: true },
    }));
    document.addEventListener("sk:playhead-request", answer);
    const fetch = fakeFetch();
    const pane = createChatPane(document.querySelector("[data-sk-chat]"), { fetch });

    try {
      await pane.load({ ...VIEW });
      await flush();

      const chat = fetch.mock.calls.map(([url]) => url).filter((url) => url.pathname.endsWith("/chat"));
      expect(chat).toHaveLength(1);
      expect(chat[0].searchParams.get("toSec")).toBe("600.000");
    } finally {
      document.removeEventListener("sk:playhead-request", answer);
      pane.dispose();
    }
  });

  it("toggles open state with C and notifies Blazor", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const invokeMethodAsync = vi.fn().mockResolvedValue(undefined);
    const pane = createChatPane(root, {
      fetch: fakeFetch(),
      dotNet: { invokeMethodAsync },
    });
    pane.setOpen(true);

    document.dispatchEvent(new KeyboardEvent("keydown", { key: "c", bubbles: true }));
    expect(root.dataset.open).toBe("false");
    expect(root.querySelector("[data-sk='chat-body']").inert).toBe(true);
    expect(invokeMethodAsync).toHaveBeenCalledWith("SetChatOpen", false);

    pane.dispose();
  });

  it("announces itself and its open state to the player", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const announced = [];
    const listen = (event) => announced.push(event.detail);
    document.addEventListener("sk:chat", listen);

    const pane = createChatPane(root, { fetch: fakeFetch() });
    pane.setOpen(true);
    document.dispatchEvent(new CustomEvent("sk:chat-toggle"));
    pane.dispose();
    document.removeEventListener("sk:chat", listen);

    expect(announced).toEqual([
      { available: true, open: false },
      { available: true, open: true },
      { available: true, open: false },
      { available: false, open: false },
    ]);
  });

  it("toggles and persists when the player's Chat button asks", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const invokeMethodAsync = vi.fn().mockResolvedValue(undefined);
    const pane = createChatPane(root, {
      fetch: fakeFetch(),
      dotNet: { invokeMethodAsync },
    });

    document.dispatchEvent(new CustomEvent("sk:chat-toggle"));

    expect(root.dataset.open).toBe("true");
    expect(invokeMethodAsync).toHaveBeenCalledWith("SetChatOpen", true);
    pane.dispose();
  });

  it("keeps the phone Chat tab open when the player asks to toggle", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const invokeMethodAsync = vi.fn().mockResolvedValue(undefined);
    const pane = createChatPane(root, {
      fetch: fakeFetch(),
      dotNet: { invokeMethodAsync },
    });
    await pane.load({ ...VIEW, open: false, fixedOpen: true });

    document.dispatchEvent(new CustomEvent("sk:chat-toggle"));
    document.dispatchEvent(new KeyboardEvent("keydown", { key: "c", bubbles: true }));

    expect(root.dataset.open).toBe("true");
    expect(invokeMethodAsync).not.toHaveBeenCalled();
    pane.dispose();
  });

  describe("closing the drawer", () => {
    const chatButton = () => document.querySelector("[data-sk-player] [data-sk='chat']");
    const closeButton = () => document.querySelector("[data-sk='chat-close']");
    const log = () => document.querySelector("[data-sk='chat-log']");

    function openPane() {
      document.body.innerHTML = MARKUP;
      const root = document.querySelector("[data-sk-chat]");
      const invokeMethodAsync = vi.fn().mockResolvedValue(undefined);
      const pane = createChatPane(root, {
        fetch: fakeFetch(),
        dotNet: { invokeMethodAsync },
      });
      pane.setOpen(true);
      return { root, pane, invokeMethodAsync };
    }

    function pressEscape(target = document.body, init = {}) {
      const event = new KeyboardEvent("keydown", {
        key: "Escape", bubbles: true, cancelable: true, ...init,
      });
      target.dispatchEvent(event);
      return event;
    }

    it("closes from the header's Close button and persists the closed state", () => {
      const { root, pane, invokeMethodAsync } = openPane();

      closeButton().click();

      expect(root.dataset.open).toBe("false");
      expect(document.querySelector("[data-sk='chat-body']").inert).toBe(true);
      expect(invokeMethodAsync).toHaveBeenCalledWith("SetChatOpen", false);
      pane.dispose();
    });

    it("returns focus to the player's Chat button after the Close button", () => {
      const { root, pane } = openPane();
      // A click does not focus the button on every browser, so the Close path must return focus
      // without relying on the click having moved it.
      document.getElementById("outside").focus();

      closeButton().click();

      expect(root.dataset.open).toBe("false");
      expect(document.activeElement).toBe(chatButton());
      pane.dispose();
    });

    it("leaves focus where it was when the player's Chat button closes the pane", () => {
      const { root, pane } = openPane();
      const outside = document.getElementById("outside");
      outside.focus();

      document.dispatchEvent(new CustomEvent("sk:chat-toggle"));

      expect(root.dataset.open).toBe("false");
      expect(document.activeElement).toBe(outside);
      pane.dispose();
    });

    it("closes on Escape when no overlay owns it and returns focus from inside", () => {
      const { root, pane, invokeMethodAsync } = openPane();
      log().focus();

      const event = pressEscape(log());

      expect(event.defaultPrevented).toBe(true);
      expect(root.dataset.open).toBe("false");
      expect(invokeMethodAsync).toHaveBeenCalledWith("SetChatOpen", false);
      expect(document.activeElement).toBe(chatButton());
      pane.dispose();
    });

    it("closes on Escape pressed outside the pane without moving focus", () => {
      const { root, pane } = openPane();
      const outside = document.getElementById("outside");
      outside.focus();

      pressEscape(outside);

      expect(root.dataset.open).toBe("false");
      expect(document.activeElement).toBe(outside);
      pane.dispose();
    });

    it("yields Escape while a field outside the pane is being typed in", () => {
      const { root, pane } = openPane();
      const field = document.createElement("input");
      document.body.append(field);
      field.focus();

      const event = pressEscape(field);

      expect(root.dataset.open).toBe("true");
      expect(event.defaultPrevented).toBe(false);
      pane.dispose();
    });

    it("yields Escape to an open library, dialog, menu, popover or fullscreen", () => {
      const owners = [
        `<nav id="sk-drawer" data-drawer="expanded"></nav>`,
        `<dialog open><button>OK</button></dialog>`,
        `<div role="dialog"><button>OK</button></div>`,
        `<div role="menu"><button>Speed</button></div>`,
        `<div class="mud-popover-open"><div role="menu"></div></div>`,
        `<div data-chat-prefs-panel><button>Reset</button></div>`,
      ];

      for (const owner of owners) {
        const { root, pane } = openPane();
        document.body.insertAdjacentHTML("beforeend", owner);
        log().focus();

        const event = pressEscape(log());

        expect(root.dataset.open, owner).toBe("true");
        expect(event.defaultPrevented, owner).toBe(false);
        pane.dispose();
      }
    });

    it("still closes on Escape while the chat-preferences panel is closed", () => {
      const { root, pane } = openPane();
      document.body.insertAdjacentHTML("beforeend", `<div data-chat-prefs-panel hidden></div>`);
      log().focus();

      pressEscape(log());

      expect(root.dataset.open).toBe("false");
      pane.dispose();
    });

    it("yields Escape to fullscreen", () => {
      const { root, pane } = openPane();
      Object.defineProperty(document, "fullscreenElement", {
        configurable: true,
        get: () => document.body,
      });
      try {
        log().focus();

        const event = pressEscape(log());

        expect(root.dataset.open).toBe("true");
        expect(event.defaultPrevented).toBe(false);
      } finally {
        delete document.fullscreenElement;
      }
      pane.dispose();
    });

    it("does not close on an outside click, a held Escape or a modified Escape", () => {
      const { root, pane } = openPane();

      document.body.click();
      expect(root.dataset.open).toBe("true");

      const held = pressEscape(document.body, { repeat: true });
      expect(held.defaultPrevented).toBe(false);
      expect(root.dataset.open).toBe("true");

      pressEscape(document.body, { ctrlKey: true });
      expect(root.dataset.open).toBe("true");
      pane.dispose();
    });

    it("keeps the phone tab open on Escape and on its Close control", async () => {
      document.body.innerHTML = MARKUP;
      const root = document.querySelector("[data-sk-chat]");
      const invokeMethodAsync = vi.fn().mockResolvedValue(undefined);
      const pane = createChatPane(root, {
        fetch: fakeFetch(),
        dotNet: { invokeMethodAsync },
      });
      await pane.load({ ...VIEW, open: false, fixedOpen: true });

      pressEscape(log());
      closeButton().click();

      expect(root.dataset.open).toBe("true");
      expect(invokeMethodAsync).not.toHaveBeenCalled();
      pane.dispose();
    });
  });

  it("names the channel's own messages in its channel colour", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = windowFetch([
      { ...message, id: "own", mt: 2, login: "Mock_Nova", display: "Mock_Nova", color: "#123456" },
      { ...message, id: "viewer", mt: 3 },
    ]);
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, channelLogin: "mock_nova", channelColor: 5 });
    playhead(10);
    await flush();

    const own = document.querySelector("[data-message-id='own'] [data-chat-name]");
    expect(own.dataset.channelColor).toBe("5");
    expect(own.style.color).toBe("var(--channel-5)");
    const viewer = document.querySelector("[data-message-id='viewer'] [data-chat-name]");
    expect(viewer.hasAttribute("data-channel-color")).toBe(false);
    expect(viewer.style.color).toBe("rgb(0, 255, 0)");
    pane.dispose();
  });

  it("keeps a chatter's Twitch colour only where it reaches 4.5:1 on the pane", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    root.style.backgroundColor = "rgb(55, 55, 64)"; // the surface token, #373740
    const fetch = windowFetch([
      { ...message, id: "bright", mt: 2, color: "#00FF00" },
      { ...message, id: "dark", mt: 3, color: "#9146FF" },
    ]);
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW });
    playhead(10);
    await flush();

    const name = (id) => document.querySelector(`[data-message-id='${id}'] [data-chat-name]`);
    expect(name("bright").style.color).toBe("rgb(0, 255, 0)");
    // #9146FF is 2.6:1 on #373740, so the name keeps text-primary from the log.
    expect(name("dark").style.color).toBe("");
    pane.dispose();
  });

  it("redraws names against the new ground when fullscreen starts or ends (ADR-0020)", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    root.style.backgroundColor = "rgb(245, 245, 245)"; // a light ground the name cannot reach
    const fetch = windowFetch([{ ...message, id: "pale", mt: 2, color: "#EEEEEE" }]);
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW });
    playhead(10);
    await flush();

    const name = () => document.querySelector("[data-message-id='pale'] [data-chat-name]");
    expect(name().style.color).toBe("");

    // Fullscreen puts the pane on black (player-background), where #EEEEEE reads.
    root.style.backgroundColor = "rgb(0, 0, 0)";
    document.dispatchEvent(new Event("fullscreenchange"));
    expect(name().style.color).toBe("rgb(238, 238, 238)");

    root.style.backgroundColor = "rgb(245, 245, 245)";
    document.dispatchEvent(new Event("fullscreenchange"));
    expect(name().style.color).toBe("");
    pane.dispose();
  });

  it("keeps chatter colours on untinted highlighted rows in watch-row fullscreen and ignores C when fullscreen excludes the pane", async () => {
    document.body.innerHTML = `<div data-watch-top><div data-watch-chat>${MARKUP}</div></div><video id="vid"></video>`;
    const watchTop = document.querySelector("[data-watch-top]");
    const video = document.querySelector("#vid");
    const root = document.querySelector("[data-sk-chat]");
    root.style.backgroundColor = "rgb(39, 39, 47)";
    // #808080 fails on tinted drawer highlights, but passes 4.5:1 on untinted #000000 in fullscreen.
    const fetch = windowFetch([
      { ...message, id: "hl", mt: 2, color: "#808080", highlighted: true },
    ]);
    const pane = createChatPane(root, { fetch });
    let currentFs = null;
    Object.defineProperty(document, "fullscreenElement", {
      configurable: true,
      get: () => currentFs,
    });

    try {
      await pane.load({ ...VIEW });
      playhead(10);
      await flush();

      const name = () => document.querySelector("[data-message-id='hl'] [data-chat-name]");
      expect(name().style.color).toBe("");

      currentFs = watchTop;
      root.style.backgroundColor = "rgb(0, 0, 0)";
      document.dispatchEvent(new Event("fullscreenchange"));
      expect(name().style.color).toBe("rgb(128, 128, 128)");

      // Inside watch-row fullscreen, C still toggles the pane.
      document.dispatchEvent(new KeyboardEvent("keydown", { key: "c", bubbles: true, cancelable: true }));
      expect(root.dataset.open).toBe("false");
      document.dispatchEvent(new KeyboardEvent("keydown", { key: "c", bubbles: true, cancelable: true }));
      expect(root.dataset.open).toBe("true");

      // When fullscreen covers only the video (or player alone), C leaves the hidden pane alone.
      currentFs = video;
      document.dispatchEvent(new Event("fullscreenchange"));
      document.dispatchEvent(new KeyboardEvent("keydown", { key: "c", bubbles: true, cancelable: true }));
      expect(root.dataset.open).toBe("true");
    } finally {
      delete document.fullscreenElement;
      pane.dispose();
    }
  });

  describe("chat sync", () => {
    /** A loaded pane with the playhead at 10 s and its first tail fetched. */
    async function syncPane(view = VIEW) {
      document.body.innerHTML = MARKUP;
      const root = document.querySelector("[data-sk-chat]");
      const fetch = fakeFetch();
      const pane = createChatPane(root, { fetch });
      await pane.load({ ...view });
      playhead(10);
      await flush();
      const offsets = () => fetch.mock.calls.map(([url]) => url.searchParams.get("syncOffsetSec"));
      return { pane, offsets };
    }

    it("sends the viewer's offset from Settings with every fetch", async () => {
      // A per-recording offset an earlier version saved no longer applies.
      const saved = new Map([["sk-chat", JSON.stringify({ v: 1, offsets: { r1: 9 } })]]);
      vi.stubGlobal("localStorage", { getItem: (key) => saved.get(key) ?? null, setItem: () => {} });
      const { pane, offsets } = await syncPane({ ...VIEW, syncOffsetSec: -4 });
      vi.unstubAllGlobals();

      expect(offsets().length).toBeGreaterThan(0);
      expect(new Set(offsets())).toEqual(new Set(["-4.000"]));
      pane.dispose();
    });

    it("applies a changed offset at once, refetching around the playhead", async () => {
      const { pane, offsets } = await syncPane();
      const before = offsets().length;

      pane.setSyncOffset(1.5);
      await flush();
      expect(offsets().slice(before)).toEqual(["1.500"]);

      // The same offset again fetches nothing; one past the limit is clamped to it.
      pane.setSyncOffset(1.5);
      pane.setSyncOffset(45);
      await flush();
      expect(offsets().slice(before)).toEqual(["1.500", "30.000"]);
      pane.dispose();
    });

    it("never writes the offset to browser storage", async () => {
      const setItem = vi.spyOn(Storage.prototype, "setItem");
      const { pane } = await syncPane();

      pane.setSyncOffset(2);
      await flush();

      expect(setItem).not.toHaveBeenCalled();
      pane.dispose();
    });
  });

  it("keeps one fetch in flight until the first tail loads", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = vi.fn(() => new Promise(() => {}));
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW });
    for (let i = 0; i < 6; i++) playhead(0.25 + i * 0.25);
    await flush();

    expect(fetch).toHaveBeenCalledTimes(1);
    expect(fetch.mock.calls[0][1].signal.aborted).toBe(false);

    pane.dispose();
  });

  it("refetches a near seek that lands while the first tail is loading", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pending = [];
    const fetch = vi.fn((url, { signal }) => new Promise((resolve) => {
      pending.push({ url, signal, resolve });
    }));
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW });
    playhead(100);
    await flush();

    expect(fetch).toHaveBeenCalledTimes(2);
    expect(pending[0].signal.aborted).toBe(true);
    expect(pending[1].url.searchParams.get("tail")).toBe("true");
    expect(pending[1].url.searchParams.get("toSec")).toBe("100.000");

    pane.dispose();
  });

  it("backs off before retrying a failed fetch", async () => {
    vi.useFakeTimers();
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = vi.fn(async () => ({ ok: false, status: 503, json: async () => ({}) }));
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW });
    await vi.advanceTimersByTimeAsync(0);
    playhead(0.25);
    playhead(0.5);
    await vi.advanceTimersByTimeAsync(0);
    expect(fetch).toHaveBeenCalledTimes(1);
    expect(fetch.mock.calls[0][0].searchParams.get("tail")).toBe("true");
    expect(document.querySelector("[data-sk='chat-notice']").textContent)
      .toBe("Chat could not be loaded.");

    await vi.advanceTimersByTimeAsync(1000);
    playhead(1.0);
    await vi.advanceTimersByTimeAsync(0);
    expect(fetch).toHaveBeenCalledTimes(2);

    // The next wait doubles.
    await vi.advanceTimersByTimeAsync(1000);
    playhead(1.5);
    await vi.advanceTimersByTimeAsync(0);
    expect(fetch).toHaveBeenCalledTimes(2);

    pane.dispose();
  });

  it("shows the load error outside the footer and clears it on recovery", async () => {
    vi.useFakeTimers();
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    let calls = 0;
    const fetch = vi.fn(async () => {
      calls++;
      if (calls === 1) return { ok: false, status: 503, json: async () => ({}) };
      return {
        ok: true,
        json: async () => ({
          v: 1, recordingId: "r1", state: "complete", hasChat: true, source: "mock",
          leadInSec: 0, fromSec: 0, toSec: 120, syncOffsetSec: 0, gaps: [],
          hasMoreBefore: false, hasMoreAfter: false, messages: [message],
        }),
      };
    });
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW });
    await vi.advanceTimersByTimeAsync(0);

    const notice = document.querySelector("[data-sk='chat-notice']");
    expect(notice.hidden).toBe(false);
    expect(notice.textContent).toBe("Chat could not be loaded.");
    expect(notice.closest("[data-sk='chat-footer']")).toBeNull();
    expect(document.querySelector("[data-sk='chat-footer']")).toBeNull();
    expect(chatState()).toEqual({
      state: "disconnected", icon: "WifiOff", label: "Chat disconnected", title: "Chat disconnected",
    });

    await vi.advanceTimersByTimeAsync(1000);
    playhead(10);
    await vi.advanceTimersByTimeAsync(0);

    expect(notice.hidden).toBe(true);
    expect(notice.textContent).toBe("");
    expect(document.querySelector("[data-sk='chat-footer']")).toBeNull();
    expect(chatState()).toEqual({
      state: "complete", icon: "History", label: "Chat replay", title: "Chat replay",
    });

    pane.dispose();
  });

  it("returns a disconnected pane to live after a successful live fetch", async () => {
    vi.useFakeTimers();
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    let calls = 0;
    const fetch = vi.fn(async () => {
      calls++;
      if (calls === 1) return { ok: false, status: 503, json: async () => ({}) };
      return {
        ok: true,
        json: async () => ({
          v: 1, recordingId: "r1", state: "recording", hasChat: true, source: "mock",
          leadInSec: 0, fromSec: 0, toSec: 120, syncOffsetSec: 0, gaps: [],
          hasMoreBefore: false, hasMoreAfter: false, messages: [],
        }),
      };
    });
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, state: "recording" });
    await vi.advanceTimersByTimeAsync(0);
    expect(chatState().state).toBe("disconnected");

    await vi.advanceTimersByTimeAsync(1000);
    playhead(10);
    await vi.advanceTimersByTimeAsync(0);
    expect(chatState()).toEqual({
      state: "live", icon: "Wifi", label: "Chat connected", title: "Chat connected",
    });

    pane.dispose();
  });

  it("toggles with C even while focus is inside the pane and returns focus on close", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root, { fetch: fakeFetch() });
    pane.setOpen(true);

    const log = document.querySelector("[data-sk='chat-log']");
    log.focus();
    log.dispatchEvent(
      new KeyboardEvent("keydown", { key: "c", bubbles: true, cancelable: true }));
    expect(root.dataset.open).toBe("false");
    expect(document.activeElement).toBe(
      document.querySelector("[data-sk-player] [data-sk='chat']"));

    document.body.dispatchEvent(
      new KeyboardEvent("keydown", { key: "c", repeat: true, bubbles: true, cancelable: true }));
    expect(root.dataset.open).toBe("false");

    pane.dispose();
  });

  it("refetches around a seek that lands while the first window is loading", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pending = [];
    const fetch = vi.fn((url, { signal }) => new Promise((resolve) => {
      pending.push({ url, signal, resolve });
    }));
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW });
    playhead(1800);
    playhead(1800.25);
    await flush();

    expect(fetch).toHaveBeenCalledTimes(2);
    expect(pending[0].signal.aborted).toBe(true);
    expect(pending[1].url.searchParams.get("tail")).toBe("true");
    expect(pending[1].url.searchParams.get("toSec")).toBe("1800.000");
    expect(pending[1].url.searchParams.get("fromSec")).toBeNull();

    pane.dispose();
  });

  it("keeps a captured live chat visible when a stale summary payload arrives", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root);

    await pane.load({ ...VIEW, open: false, state: "recording", hasChat: true });

    await pane.load({ ...VIEW, open: false, state: "recording", hasChat: false });
    expect(chatState()).toEqual({
      state: "live", icon: "Wifi", label: "Chat connected", title: "Chat connected",
    });

    pane.dispose();
  });

  it("does not call a live timeline gap 'waiting for chat' once chat exists", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root);

    await pane.load({ ...VIEW, open: false, state: "starting", hasChat: true });
    expect(chatState()).toEqual({
      state: "live", icon: "Wifi", label: "Chat connected", title: "Chat connected",
    });

    pane.dispose();
  });

  it("spins the Sync glyph while reconnecting, then returns to Wifi on recording", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root);

    await pane.load({ ...VIEW, open: false, state: "reconnecting", hasChat: true });
    expect(chatState()).toEqual({
      state: "reconnecting", icon: "Sync", label: "Reconnecting", title: "Reconnecting",
    });

    await pane.load({ ...VIEW, open: false, state: "recording", hasChat: true });
    expect(chatState()).toEqual({
      state: "live", icon: "Wifi", label: "Chat connected", title: "Chat connected",
    });

    pane.dispose();
  });

  it("keeps waiting for chat while reconnecting with no chat captured", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root);

    await pane.load({ ...VIEW, open: false, state: "reconnecting", hasChat: false });
    expect(chatState()).toEqual({
      state: "starting", icon: "Schedule", label: "Waiting for chat…", title: "Waiting for chat…",
    });

    pane.dispose();
  });

  it.each([
    ["starting", "starting", "Schedule", "Waiting for chat…"],
    ["complete", "empty", "SpeakerNotesOff", "No chat captured"],
    ["unavailable", "unavailable", "CloudOff", "Chat unavailable"],
  ])("maps a %s payload with no chat to its icon and label", async (state, expectedState, icon, label) => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root);

    await pane.load({ ...VIEW, open: false, state, hasChat: false });
    expect(chatState()).toEqual({
      state: expectedState,
      icon,
      label,
      title: label,
    });

    pane.dispose();
  });

  it("polls the live tail at the playhead", async () => {
    vi.useFakeTimers();
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = vi.fn(async (url) => ({
      ok: true,
      json: async () => ({
        v: 1, recordingId: "r1", state: "recording", hasChat: true, source: "mock",
        leadInSec: 12, fromSec: Number(url.searchParams.get("fromSec")),
        toSec: Number(url.searchParams.get("toSec")), syncOffsetSec: 0,
        messages: [], gaps: [], hasMoreBefore: false, hasMoreAfter: false,
      }),
    }));
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, state: "recording" });
    await vi.advanceTimersByTimeAsync(0);
    document.dispatchEvent(new CustomEvent("sk:playhead", {
      detail: { recordingId: "r1", time: 100, duration: 4000, paused: false },
    }));
    await vi.advanceTimersByTimeAsync(0);
    // Play on to t = 3000 in small steps, as a viewer at the live edge would.
    for (let t = 101; t <= 3000; t += 1) {
      document.dispatchEvent(new CustomEvent("sk:playhead", {
        detail: { recordingId: "r1", time: t, duration: 4000, paused: false },
      }));
    }
    await vi.advanceTimersByTimeAsync(600);

    const [url] = fetch.mock.calls.at(-1);
    expect(url.searchParams.get("tail")).toBe("true");
    expect(url.searchParams.get("fromSec")).toBeNull();
    expect(url.searchParams.get("toSec")).toBe("3000.000");

    pane.dispose();
  });

  describe("scrollback", () => {
    // Behaves like ChatReader: one message every 1/rate s of media time, the range clamped to
    // the duration, a window keeping its earliest rows and a tail its newest, and the requested
    // toSec echoed back.
    // While live, a message exists only once the live edge has passed it. `earlier` reports
    // hasMoreBefore for any window after 0, as the server does when older chat exists.
    function chatServer({
      state, rate = 1, duration = 100_000, liveEdge = () => Infinity, earlier = false,
    }) {
      return vi.fn(async (url) => {
        const tail = url.searchParams.get("tail") === "true";
        const limit = Number(url.searchParams.get("limit"));
        const to = Math.min(Number(url.searchParams.get("toSec")), duration);
        const newest = Math.min(to, liveEdge());
        // A tail scans at most 30 minutes back; a window starts at its requested fromSec.
        const from = tail
          ? Math.max(0, newest - 1800)
          : Number(url.searchParams.get("fromSec"));
        const messages = [];
        for (let i = Math.ceil(from * rate); i / rate <= newest; i++) {
          messages.push({ ...message, id: `m${i}`, mt: i / rate, text: `message ${i}`, emotes: [] });
        }
        const returned = tail ? messages.slice(-limit) : messages.slice(0, limit);
        return {
          ok: true,
          json: async () => ({
            v: 1, recordingId: "r1", state, hasChat: true, source: "mock", leadInSec: 12,
            fromSec: tail ? (returned[0]?.mt ?? to) : from, toSec: to, syncOffsetSec: 0,
            messages: returned, gaps: [],
            hasMoreBefore: tail
              ? returned.length > 0 && returned[0].mt > 0
              : earlier && from > 0,
            hasMoreAfter: tail ? false : messages.length > limit,
          }),
        };
      });
    }

    function play(time) {
      document.dispatchEvent(new CustomEvent("sk:playhead", {
        detail: { recordingId: "r1", time, duration: 100_000, paused: false },
      }));
    }

    /** Gives the log a full viewport so a fresh tail does not start an older backfill. */
    function fullLog() {
      const log = document.querySelector("[data-sk='chat-log']");
      Object.defineProperty(log, "clientHeight", { configurable: true, get: () => 40 });
      Object.defineProperty(log, "scrollHeight", {
        configurable: true, get: () => log.children.length * 20,
      });
      Object.defineProperty(log, "scrollTop", {
        configurable: true, get: () => 0, set: () => {},
      });
      return log;
    }

    // Rows render up to 0.5 s past the playhead, so at t the newest row is at t + 0.5.
    async function playThrough(from, to, step = 1) {
      for (let t = from; t <= to; t += step) {
        play(t);
        await vi.advanceTimersByTimeAsync(step * 1000);
      }
    }

    it("keeps live messages as polls follow the playhead", async () => {
      vi.useFakeTimers();
      document.body.innerHTML = MARKUP;
      fullLog();
      let now = 600;
      const fetch = chatServer({ state: "recording", liveEdge: () => now + 2 });
      const pane = createChatPane(document.querySelector("[data-sk-chat]"),
        { fetch });

      await pane.load({ ...VIEW, state: "recording" });
      // Join at the live edge, then play on in player-sized steps while the pane polls.
      for (now = 600; now <= 720; now += 0.25) {
        play(now);
        await vi.advanceTimersByTimeAsync(250);
      }
      // One more poll at the last playhead, so the newest row is fetched.
      await vi.advanceTimersByTimeAsync(500);

      const ids = renderedIds();
      // The fresh tail held the newest 300 rows; later polls kept them and added the rest.
      expect(ids[0]).toBe("m301");
      expect(ids.at(-1)).toBe("m720");
      expect(ids).toHaveLength(420);
      // Every poll is a tail at the playhead, not a window with a start.
      for (const [url] of fetch.mock.calls.slice(1)) {
        expect(url.searchParams.get("tail")).toBe("true");
        expect(url.searchParams.get("fromSec")).toBeNull();
        expect(Number(url.searchParams.get("toSec"))).toBeLessThanOrEqual(720);
      }

      pane.dispose();
    });

    it("fetches ahead and keeps earlier messages as a complete recording plays", async () => {
      vi.useFakeTimers();
      document.body.innerHTML = MARKUP;
      const fetch = chatServer({ state: "complete", duration: 1000 });
      const pane = createChatPane(document.querySelector("[data-sk-chat]"),
        { fetch });

      await pane.load({ ...VIEW });
      await playThrough(10, 400, 5);

      const ids = renderedIds();
      // Past the first window's end (130 s) and past the old 300 s retention.
      expect(ids[0]).toBe("m0");
      expect(ids.at(-1)).toBe("m400");
      expect(ids).toHaveLength(401);

      pane.dispose();
    });

    it("fills a busy complete seek from the newest tail", async () => {
      vi.useFakeTimers();
      document.body.innerHTML = MARKUP;
      fullLog();
      const fetch = chatServer({ state: "complete", rate: 20, duration: 2000 });
      const pane = createChatPane(document.querySelector("[data-sk-chat]"),
        { fetch });

      await pane.load({ ...VIEW });
      await vi.advanceTimersByTimeAsync(0);
      play(1000);
      await vi.advanceTimersByTimeAsync(0);

      // Twenty messages a second at 1000 s: the newest 300, not the oldest.
      const ids = renderedIds();
      expect(ids[0]).toBe("m19701");
      expect(ids.at(-1)).toBe("m20000");
      expect(ids).toHaveLength(300);

      pane.dispose();
    });

    it("continues past windows the server truncated at the limit", async () => {
      vi.useFakeTimers();
      document.body.innerHTML = MARKUP;
      // Twenty messages a second with a limit of 50: each window holds only 2.45 s, less than
      // the 5 s overlap, so a continuation must start at the last row it received.
      const fetch = chatServer({ state: "complete", rate: 20, duration: 1000 });
      const pane = createChatPane(document.querySelector("[data-sk-chat]"),
        { fetch });

      await pane.load({ ...VIEW, limit: 50 });
      await vi.advanceTimersByTimeAsync(0);
      await playThrough(10, 40);

      const ids = renderedIds();
      expect(ids[0]).toBe("m0");
      expect(ids.at(-1)).toBe("m810");
      expect(ids).toHaveLength(811);

      pane.dispose();
    });

    it("drops the oldest rows once the retained history is full", async () => {
      vi.useFakeTimers();
      document.body.innerHTML = MARKUP;
      const fetch = chatServer({ state: "complete", rate: 25, duration: 1000 });
      const pane = createChatPane(document.querySelector("[data-sk-chat]"),
        { fetch });

      await pane.load({ ...VIEW });
      await playThrough(10, 60, 5);

      const ids = renderedIds();
      expect(ids).toHaveLength(1000);
      expect(ids[0]).toBe("m513");
      expect(ids.at(-1)).toBe("m1512");

      pane.dispose();
    });

    it("backfills earlier chat when a quiet live pane opens", async () => {
      vi.useFakeTimers();
      document.body.innerHTML = MARKUP;
      // One message every 20 s: the fresh 30 s window alone would show two rows.
      let now = 1000;
      const fetch = chatServer({
        state: "recording", rate: 0.05, liveEdge: () => now + 2, earlier: true,
      });
      const pane = createChatPane(document.querySelector("[data-sk-chat]"),
        { fetch });

      await pane.load({ ...VIEW, state: "recording" });
      await vi.advanceTimersByTimeAsync(0);
      play(now);
      await vi.advanceTimersByTimeAsync(2000);

      const ids = renderedIds();
      expect(ids[0]).toBe("m0");
      expect(ids.at(-1)).toBe("m50");
      expect(ids).toHaveLength(51);

      pane.dispose();
    });

    it("backfills 30 minutes before the tail's oldest row", async () => {
      vi.useFakeTimers();
      document.body.innerHTML = MARKUP;
      const fetch = chatServer({ state: "complete", rate: 0.05, duration: 10_000, earlier: true });
      const pane = createChatPane(document.querySelector("[data-sk-chat]"),
        { fetch });

      await pane.load({ ...VIEW });
      await vi.advanceTimersByTimeAsync(0);
      play(5000);
      await vi.advanceTimersByTimeAsync(2000);

      // The tail at 5000 s scans back to 3200 s. Backfill starts there and reaches 30 minutes
      // further back, to 1400 s; at rate 0.05 the first row is at 1420 s.
      const ids = renderedIds();
      expect(ids[0]).toBe("m70");
      expect(ids.at(-1)).toBe("m250");

      pane.dispose();
    });

    it("does not backfill a chunk the limit cut short", async () => {
      vi.useFakeTimers();
      document.body.innerHTML = MARKUP;
      // Ten messages a second: an earlier 120 s chunk overflows the limit, and keeping its
      // first 300 rows would leave a hole before the open window.
      const fetch = chatServer({ state: "complete", rate: 10, duration: 10_000, earlier: true });
      const pane = createChatPane(document.querySelector("[data-sk-chat]"),
        { fetch });

      await pane.load({ ...VIEW });
      await vi.advanceTimersByTimeAsync(0);
      play(1000);
      await vi.advanceTimersByTimeAsync(2000);

      // Only the tail's newest 300 rows, with no older rows above a hole.
      const ids = renderedIds();
      expect(ids[0]).toBe("m9701");
      expect(ids.at(-1)).toBe("m10000");
      expect(ids).toHaveLength(300);

      pane.dispose();
    });

    it("drops a backfill chunk that lands after a seek", async () => {
      vi.useFakeTimers();
      document.body.innerHTML = MARKUP;
      const server = chatServer({ state: "complete", rate: 1, duration: 10_000 });
      let release = null;
      // Hold the first backfill chunk (581–701 s) until after the seek.
      const fetch = vi.fn((url, init) => Number(url.searchParams.get("toSec")) === 701
        && url.searchParams.get("tail") !== "true"
        ? new Promise((resolve) => { release = () => resolve(server(url, init)); })
        : server(url, init));
      const pane = createChatPane(document.querySelector("[data-sk-chat]"),
        { fetch });

      await pane.load({ ...VIEW });
      await vi.advanceTimersByTimeAsync(0);
      play(1000);
      await vi.advanceTimersByTimeAsync(0);
      expect(release).not.toBeNull();

      play(3000);
      await vi.advanceTimersByTimeAsync(0);
      release();
      await vi.advanceTimersByTimeAsync(2000);

      // Every row is from the new tail and its own backfill, none from before 1000 s.
      const ids = renderedIds();
      expect(ids.every((id) => Number(id.slice(1)) > 1000)).toBe(true);
      expect(ids.at(-1)).toBe("m3000");

      pane.dispose();
    });
  });

  describe("smooth scrolling", () => {
    afterEach(() => {
      vi.unstubAllGlobals();
    });

    // One message a second from 0 s, so a playhead at t reveals m0 … m(t).
    const steady = Array.from({ length: 30 }, (_, i) =>
      ({ ...message, id: `m${i}`, mt: i, text: `message ${i}`, emotes: [] }));

    /**
     * Gives the log a layout jsdom lacks: 20 px rows in a 40 px viewport. scrollTop rounds to
     * whole pixels and clamps to the end, as a browser on a 1x display does.
     */
    function layout(log) {
      let top = 0;
      Object.defineProperty(log, "clientHeight", { configurable: true, get: () => 40 });
      Object.defineProperty(log, "scrollHeight", {
        configurable: true, get: () => log.children.length * 20,
      });
      Object.defineProperty(log, "scrollTop", {
        configurable: true,
        get: () => top,
        set: (value) => { top = Math.min(Math.max(Math.round(value), 0), end(log)); },
      });
      return log;
    }

    async function openPane({ fetch = windowFetch(steady), view = VIEW } = {}) {
      document.body.innerHTML = MARKUP;
      const log = layout(document.querySelector("[data-sk='chat-log']"));
      const pane = createChatPane(document.querySelector("[data-sk-chat]"),
        { fetch });
      await pane.load({ ...view });
      await flush();
      // From here on animation frames run only when a test advances them.
      vi.useFakeTimers();
      return { pane, log };
    }

    // Playback in one-second steps, as the player's throttled playhead reports it.
    function playPaused(from, to) {
      for (let t = from; t <= to; t++) playhead(t);
    }

    // The same, with the player reporting that it is playing.
    function playPlaying(from, to) {
      for (let t = from; t <= to; t++) playing(t);
    }

    const rows = (log) => [...log.querySelectorAll(".sk-chat-row")];
    const end = (log) => Math.max(log.scrollHeight - log.clientHeight, 0);
    const jump = () => document.querySelector("[data-sk='chat-jump']");
    const footer = () => document.querySelector("[data-sk='chat-footer']");
    const frames = (count) => vi.advanceTimersByTime(count * 16);
    // Long enough for any glide to land.
    const settle = () => frames(120);

    /** Each frame's scrollTop over `count` frames. */
    function track(log, count) {
      const tops = [];
      for (let i = 0; i < count; i++) {
        frames(1);
        tops.push(log.scrollTop);
      }
      return tops;
    }

    function scrollAway(log) {
      log.dispatchEvent(new WheelEvent("wheel", { deltaY: -100, bubbles: true }));
      log.scrollTop = 0;
      log.dispatchEvent(new Event("scroll"));
    }

    it("keeps rendered rows and appends new ones as playback runs on", async () => {
      const { pane, log } = await openPane();
      playPaused(1, 2);
      const before = rows(log);
      expect(before.map((row) => row.dataset.messageId)).toEqual(["m0", "m1", "m2"]);

      playPaused(3, 4);
      const after = rows(log);
      expect(after.map((row) => row.dataset.messageId)).toEqual(["m0", "m1", "m2", "m3", "m4"]);
      // The same elements, not a rebuild: a rebuilt log jumps and drops the browser's anchor.
      for (const [index, row] of before.entries()) expect(after[index]).toBe(row);

      pane.dispose();
    });

    it("glides new rows in over several frames, easing in and landing on the end", async () => {
      const { pane, log } = await openPane();
      playPaused(1, 3);
      settle();
      const start = log.scrollTop;
      expect(start).toBe(end(log));

      playhead(4);
      expect(log.scrollTop).toBe(start);
      const tops = track(log, 40);
      const steps = tops.map((top, i) => top - (i === 0 ? start : tops[i - 1]));

      expect(steps.every((step) => step >= 0)).toBe(true);
      expect(steps.filter((step) => step > 0).length).toBeGreaterThan(5);
      // Eases in: the first frame moves less than the fastest one.
      expect(steps[0]).toBeLessThan(Math.max(...steps));
      expect(tops.at(-1)).toBe(end(log));

      pane.dispose();
    });

    it("keeps its speed when more rows arrive mid-glide instead of starting over", async () => {
      const { pane, log } = await openPane();
      playPaused(1, 3);
      settle();
      playhead(4);
      // Still speeding up, where a restart from rest shows most.
      frames(3);
      const before = log.scrollTop;
      frames(1);
      const stepBefore = log.scrollTop - before;
      expect(stepBefore).toBeGreaterThan(0);

      playhead(5);
      const at = log.scrollTop;
      frames(1);
      // A restarted animation would start again from rest; the glide only gains distance.
      expect(log.scrollTop - at).toBeGreaterThanOrEqual(stepBefore);
      settle();
      expect(log.scrollTop).toBe(end(log));

      pane.dispose();
    });

    it("lands instantly when the end is more than a screen away", async () => {
      const { pane, log } = await openPane();
      playPaused(1, 3);
      settle();
      // Three rows (60 px) arrive before any frame runs, as after a throttled tab.
      playPaused(4, 6);
      expect(log.scrollTop).toBe(end(log));

      pane.dispose();
    });

    it("lands instantly after a short seek ahead within the kept window", async () => {
      const { pane, log } = await openPane();
      playPaused(1, 2);
      settle();
      // Eight seconds ahead keeps the scrollback but must not sweep through the burst.
      playhead(10);
      expect(log.scrollTop).toBe(end(log));

      pane.dispose();
    });

    it("scrolls new rows in instantly when the viewer prefers reduced motion", async () => {
      vi.stubGlobal("matchMedia", (query) =>
        ({ matches: query === "(prefers-reduced-motion: reduce)" }));
      const { pane, log } = await openPane();
      playPaused(1, 3);
      settle();

      playhead(4);
      expect(log.scrollTop).toBe(end(log));

      pane.dispose();
    });

    it("keeps following while its own glide is under way", async () => {
      const { pane, log } = await openPane();
      playPaused(1, 3);
      settle();
      // Two rows (40 px), so the glide is still short of the bottom after a frame.
      playPaused(4, 5);
      frames(1);
      // Mid-glide the log is still above the bottom; that is not the viewer leaving.
      expect(end(log) - log.scrollTop).toBeGreaterThan(24);
      log.dispatchEvent(new Event("scroll"));
      settle();
      playhead(6);
      settle();
      expect(log.scrollTop).toBe(end(log));
      expect(footer()).toBeNull();

      pane.dispose();
    });

    it("keeps following when the viewer clicks a row or scrolls down mid-glide", async () => {
      const { pane, log } = await openPane();
      playPaused(1, 3);
      settle();
      playhead(4);
      frames(2);
      rows(log)[0].dispatchEvent(new MouseEvent("pointerdown", { bubbles: true }));
      log.dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowDown", bubbles: true }));
      log.dispatchEvent(new WheelEvent("wheel", { deltaY: 100, bubbles: true }));
      log.dispatchEvent(new Event("scroll"));
      settle();
      expect(log.scrollTop).toBe(end(log));

      pane.dispose();
    });

    it("stops gliding and following when the viewer scrolls up mid-glide", async () => {
      const { pane, log } = await openPane();
      playPaused(1, 3);
      settle();
      playhead(4);
      frames(2);

      scrollAway(log);
      settle();
      playhead(5);
      settle();

      // Neither the glide under way nor the new row pulls the log back down.
      expect(log.scrollTop).toBe(0);

      pane.dispose();
    });

    it("stops following on an upward scroll key or a scrollbar press", async () => {
      for (const intent of [
        (log) => log.dispatchEvent(new KeyboardEvent("keydown", { key: "PageUp", bubbles: true })),
        (log) => log.dispatchEvent(new MouseEvent("pointerdown", { bubbles: true })),
      ]) {
        const { pane, log } = await openPane();
        playPaused(1, 3);
        settle();
        playhead(4);
        frames(2);
        intent(log);
        log.scrollTop = 0;
        log.dispatchEvent(new Event("scroll"));
        playhead(5);
        settle();
        expect(log.scrollTop).toBe(0);
        pane.dispose();
        vi.useRealTimers();
      }
    });

    it("jumps to the current time instantly", async () => {
      const { pane, log } = await openPane();
      playPaused(1, 5);
      settle();
      scrollAway(log);
      playPaused(6, 8);

      jump().click();
      expect(log.scrollTop).toBe(end(log));

      pane.dispose();
    });

    describe("replay reset", () => {
      it("reattaches to the playhead when playback resumes after a pause", async () => {
        const { pane, log } = await openPane();
        playPaused(1, 3);
        settle();
        scrollAway(log);
        expect(log.scrollTop).toBe(0);

        playing(4);
        settle();

        expect(log.scrollTop).toBe(end(log));
        expect(footer()).toBeNull();

        pane.dispose();
      });

      it("renders the footer only while the viewer is behind", async () => {
        const { pane, log } = await openPane();
        playPaused(1, 3);
        settle();
        expect(footer()).toBeNull();

        scrollAway(log);
        expect(footer()).not.toBeNull();
        expect(footer().hidden).toBe(false);
        expect(jump().hidden).toBe(false);
        expect(jump().textContent).toBe("Jump to current time");

        jump().click();
        expect(footer()).toBeNull();
        expect(log.scrollTop).toBe(end(log));

        pane.dispose();
      });

      it("reattaches on a forward seek beyond the seek threshold", async () => {
        const { pane, log } = await openPane();
        playPlaying(1, 3);
        settle();
        scrollAway(log);
        expect(footer()).not.toBeNull();

        playing(10);

        expect(log.scrollTop).toBe(end(log));
        expect(footer()).toBeNull();

        pane.dispose();
      });

      it("lands on the seeked chat for a qualifying seek while paused", async () => {
        const { pane, log } = await openPane();
        playPaused(1, 3);
        settle();
        scrollAway(log);

        playhead(10);

        expect(log.scrollTop).toBe(end(log));
        expect(footer()).toBeNull();

        pane.dispose();
      });

      it("hides the footer when the chat is unavailable or not captured", async () => {
        const { pane, log } = await openPane();
        playPaused(1, 3);
        settle();
        scrollAway(log);
        expect(footer()).not.toBeNull();

        await pane.load({ ...VIEW, state: "unavailable", hasChat: false });
        expect(footer()).toBeNull();

        await pane.load({ ...VIEW });
        expect(footer()).not.toBeNull();

        pane.dispose();
      });

      it("reattaches when the pane is reopened after playback moved on", async () => {
        const { pane, log } = await openPane();
        playPlaying(1, 3);
        settle();
        scrollAway(log);

        pane.setOpen(false);
        playing(4);
        pane.setOpen(true);

        expect(log.scrollTop).toBe(end(log));
        expect(footer()).toBeNull();

        pane.dispose();
      });

      it("keeps the scrollback on a pause, a rate change, a small move or another recording", async () => {
        const { pane, log } = await openPane();
        playPlaying(1, 3);
        settle();
        scrollAway(log);

        playing(4); // an ordinary tick, less than the seek threshold
        playing(4); // the same time again, as a rate change reports
        playhead(4); // a pause by itself
        document.dispatchEvent(new CustomEvent("sk:playhead", {
          detail: { recordingId: "r2", time: 30, duration: 60, paused: false },
        }));

        expect(log.scrollTop).toBe(0);
        expect(footer()).not.toBeNull();

        pane.dispose();
      });

      it("counts chat that arrives while the viewer is behind", async () => {
        vi.useFakeTimers();
        document.body.innerHTML = MARKUP;
        const log = layout(document.querySelector("[data-sk='chat-log']"));
        let now = 10;
        const fetch = vi.fn(async (url) => ({
          ok: true,
          json: async () => ({
            v: 1, recordingId: "r1", state: "recording", hasChat: true, source: "mock",
            leadInSec: 0,
            fromSec: Number(url.searchParams.get("fromSec")),
            toSec: Number(url.searchParams.get("toSec")),
            syncOffsetSec: 0, gaps: [], hasMoreBefore: false, hasMoreAfter: false,
            messages: steady.filter((entry) => entry.mt <= now),
          }),
        }));
        const pane = createChatPane(document.querySelector("[data-sk-chat]"),
          { fetch });
        await pane.load({ ...VIEW, state: "recording" });
        await vi.advanceTimersByTimeAsync(0);
        playing(5);
        await vi.advanceTimersByTimeAsync(0);
        scrollAway(log);
        expect(log.scrollTop).toBe(0);

        now = 13;
        await vi.advanceTimersByTimeAsync(500);

        expect(log.scrollTop).toBe(0);
        expect(jump().textContent).toBe("Jump to current time (3)");
        expect(footer()).not.toBeNull();

        pane.dispose();
        vi.useRealTimers();
      });
    });

    it("stops its glide when the pane is disposed", async () => {
      const { pane, log } = await openPane();
      playPaused(1, 3);
      settle();
      playhead(4);
      frames(1);
      const top = log.scrollTop;
      pane.dispose();
      settle();
      expect(log.scrollTop).toBe(top);
    });

    it("lands at the end when backfill fills the log above a following view", async () => {
      vi.useFakeTimers();
      // One message every 20 s; the fresh tail at 1000 s shows two rows, then backfill
      // adds older rows above them.
      const fetch = vi.fn(async (url) => {
        const tail = url.searchParams.get("tail") === "true";
        const to = Number(url.searchParams.get("toSec"));
        const from = tail ? Math.max(0, to - 20) : Number(url.searchParams.get("fromSec"));
        const messages = [];
        for (let i = Math.ceil(from / 20); i * 20 <= to; i++) {
          messages.push({ ...message, id: `m${i}`, mt: i * 20, text: `message ${i}`, emotes: [] });
        }
        return {
          ok: true,
          json: async () => ({
            v: 1, recordingId: "r1", state: "complete", hasChat: true, source: "mock",
            leadInSec: 0, fromSec: tail ? (messages[0]?.mt ?? to) : from, toSec: to,
            syncOffsetSec: 0, gaps: [],
            hasMoreBefore: from > 0, hasMoreAfter: false, messages,
          }),
        };
      });
      document.body.innerHTML = MARKUP;
      const log = layout(document.querySelector("[data-sk='chat-log']"));
      const pane = createChatPane(document.querySelector("[data-sk-chat]"),
        { fetch });
      await pane.load({ ...VIEW });
      await vi.advanceTimersByTimeAsync(0);
      playhead(1000);
      await vi.advanceTimersByTimeAsync(2000);

      expect(rows(log).length).toBeGreaterThan(2);
      expect(log.scrollTop).toBe(end(log));

      pane.dispose();
    });

    it("redraws kept rows when the channel colour changes", async () => {
      const view = { ...VIEW, channelLogin: "alice", channelColor: 3 };
      const { pane, log } = await openPane({ view });
      playPaused(1, 2);
      await pane.load({ ...view, channelColor: 5 });
      playhead(3);
      const colors = [...log.querySelectorAll("[data-chat-name]")]
        .map((name) => name.dataset.channelColor);
      expect(colors).toEqual(["5", "5", "5", "5"]);

      pane.dispose();
    });

    it("places gap rows among kept rows as later chat arrives", async () => {
      const fetch = vi.fn(async () => ({
        ok: true,
        json: async () => ({
          v: 1, recordingId: "r1", state: "complete", hasChat: true, source: "mock",
          leadInSec: 0, fromSec: 0, toSec: 120, syncOffsetSec: 0,
          gaps: [{ from: 2.5, to: 2.5, seconds: 40 }],
          hasMoreBefore: false, hasMoreAfter: false, messages: steady,
        }),
      }));
      const { pane, log } = await openPane({ fetch });

      playPaused(1, 2);
      const kept = rows(log)[0];
      playPaused(3, 4);
      const order = [...log.children].map((child) =>
        child.classList.contains("sk-chat-gap") ? "gap" : child.dataset.messageId);
      expect(order).toEqual(["m0", "m1", "m2", "gap", "m3", "m4"]);
      expect(rows(log)[0]).toBe(kept);

      pane.dispose();
    });

    it("keeps a later gap hidden, so new rows glide in at the end", async () => {
      const fetch = vi.fn(async () => ({
        ok: true,
        json: async () => ({
          v: 1, recordingId: "r1", state: "complete", hasChat: true, source: "mock",
          leadInSec: 0, fromSec: 0, toSec: 120, syncOffsetSec: 0,
          gaps: [{ from: 20, to: 20, seconds: 40 }],
          hasMoreBefore: false, hasMoreAfter: false, messages: steady,
        }),
      }));
      const { pane, log } = await openPane({ fetch });
      playPaused(1, 3);
      settle();
      expect(log.querySelector(".sk-chat-gap")).toBeNull();

      playhead(4);
      expect(log.lastElementChild.dataset.messageId).toBe("m4");
      // An append glides; a row put in above another would land instantly.
      expect(log.scrollTop).toBeLessThan(end(log));
      settle();
      expect(log.scrollTop).toBe(end(log));

      pane.dispose();
    });

    it("jumps straight to new rows when the payload starts with smooth scrolling off", async () => {
      const { pane, log } = await openPane({ view: { ...VIEW, smoothScroll: false } });
      playPaused(1, 3);
      settle();

      playhead(4);
      expect(log.lastElementChild.dataset.messageId).toBe("m4");
      expect(log.scrollTop).toBe(end(log));

      pane.dispose();
    });

    it("toggles smooth scrolling live without refetching or rebuilding, and cancels an active glide", async () => {
      const fetch = vi.fn(async () => ({
        ok: true,
        json: async () => ({
          v: 1, recordingId: "r1", state: "complete", hasChat: true, source: "mock",
          leadInSec: 0, fromSec: 0, toSec: 120, syncOffsetSec: 0,
          gaps: [], hasMoreBefore: false, hasMoreAfter: false, messages: steady,
        }),
      }));
      const { pane, log } = await openPane({ fetch });
      playPaused(1, 3);
      settle();
      const firstRow = rows(log)[0];
      const calls = fetch.mock.calls.length;

      // Turning smooth scrolling off mid-glide cancels it and lands on the newest row immediately.
      playhead(4);
      expect(log.scrollTop).toBeLessThan(end(log));

      pane.setSmoothScroll(false);
      expect(log.scrollTop).toBe(end(log));
      expect(fetch.mock.calls).toHaveLength(calls);
      expect(rows(log)[0]).toBe(firstRow);

      // Subsequent appends jump straight to the end.
      playhead(5);
      expect(log.scrollTop).toBe(end(log));

      // Turning it back on restores gliding on future appends without refetching or rebuilding.
      pane.setSmoothScroll(true);
      playhead(6);
      expect(log.scrollTop).toBeLessThan(end(log));
      settle();
      expect(log.scrollTop).toBe(end(log));
      expect(fetch.mock.calls).toHaveLength(calls);
      expect(rows(log)[0]).toBe(firstRow);

      pane.dispose();
    });

    it("keeps the smooth scrolling state when a later payload omits it", async () => {
      const { pane, log } = await openPane({ view: { ...VIEW, smoothScroll: false } });
      playPaused(1, 3);
      settle();

      await pane.load({ ...VIEW });
      playhead(4);
      expect(log.scrollTop).toBe(end(log));

      pane.dispose();
    });
  });

  it("toggles badges without refetching or rebuilding the log", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const badges = [
      { set: "moderator", version: "1", info: null },
      { set: "subscriber", version: "12", info: "12" },
      { set: "glhf-pledge", version: "1", info: null },
    ];
    const fetch = fakeFetch({ ...message, badges });
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW });
    playhead(10);
    await flush();

    const log = root.querySelector("[data-sk='chat-log']");
    const row = log.querySelector("[data-message-id]");
    expect(root.dataset.badges).toBe("true");
    expect([...log.querySelectorAll("span[data-chat-badge]")].map((chip) => chip.textContent))
      .toEqual(["MOD", "SUB", "glhf-pledge"]);

    const calls = fetch.mock.calls.length;

    pane.setShowBadges(false);

    // The root carries the state the pane rule reads. No refetch, and the row nodes stay put,
    // so turning it back on needs no rebuild and the viewer keeps their place.
    expect(root.dataset.badges).toBe("false");
    expect(fetch.mock.calls).toHaveLength(calls);
    expect(log.querySelector("[data-message-id]")).toBe(row);

    pane.setShowBadges(true);

    expect(root.dataset.badges).toBe("true");
  });

  it("keeps the painted badge state when an older payload omits it", async () => {
    document.body.innerHTML = MARKUP.replace(
      'data-open="true"', 'data-open="true" data-badges="false"');
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root, { fetch: fakeFetch() });

    await pane.load({ ...VIEW });

    expect(root.dataset.badges).toBe("false");
  });

  it("starts with badges off when the payload says so", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root, { fetch: fakeFetch() });

    await pane.load({ ...VIEW, showBadges: false });

    expect(root.dataset.badges).toBe("false");

    // A recording reload carries the viewer's current value.
    await pane.load({ ...VIEW, showBadges: true });

    expect(root.dataset.badges).toBe("true");
  });
});

describe("chat scrollbar", () => {
  // One message a second from 0 s, so a playhead at t reveals m0 … m(t).
  const steady = Array.from({ length: 30 }, (_, i) =>
    ({ ...message, id: `m${i}`, mt: i, text: `message ${i}`, emotes: [] }));

  /** Gives the log a layout jsdom lacks: 20 px rows in a 40 px viewport that clamps at the end. */
  function layout(log) {
    let top = 0;
    Object.defineProperty(log, "clientHeight", { configurable: true, get: () => 40 });
    Object.defineProperty(log, "scrollHeight", {
      configurable: true, get: () => log.children.length * 20,
    });
    Object.defineProperty(log, "scrollTop", {
      configurable: true,
      get: () => top,
      set: (value) => {
        top = Math.min(Math.max(Math.round(value), 0), Math.max(log.scrollHeight - 40, 0));
      },
    });
    return log;
  }

  async function openPane() {
    document.body.innerHTML = MARKUP;
    const log = layout(document.querySelector("[data-sk='chat-log']"));
    const fetch = windowFetch(steady);
    const pane = createChatPane(document.querySelector("[data-sk-chat]"), { fetch });
    await pane.load({ ...VIEW });
    await flush();
    // From here on animation frames and the reveal's idle timer run only when advanced.
    vi.useFakeTimers();
    return { pane, log, fetch };
  }

  const frames = (count) => vi.advanceTimersByTime(count * 16);
  const settle = () => frames(120);
  const bar = (log) => log.dataset.scrollbar;

  function playPaused(from, to) {
    for (let t = from; t <= to; t++) playhead(t);
  }

  function scrollAway(log) {
    log.dispatchEvent(new WheelEvent("wheel", { deltaY: -100, bubbles: true }));
    log.scrollTop = 0;
    log.dispatchEvent(new Event("scroll"));
  }

  it("returns to the playhead and resyncs its chat after 5 s without interaction while playing", async () => {
    const { pane, log, fetch } = await openPane();
    playing(3);
    settle();
    // Let the read-ahead that play started answer, so the resync is not single-flighted into it.
    await vi.advanceTimersByTimeAsync(0);
    scrollAway(log);
    const footer = document.querySelector("[data-sk='chat-footer']");
    expect(footer.isConnected).toBe(true);
    const requests = fetch.mock.calls.length;

    vi.advanceTimersByTime(4999);
    expect(footer.isConnected).toBe(true);
    vi.advanceTimersByTime(1);

    expect(footer.isConnected).toBe(false);
    expect(log.scrollTop).toBe(end(log));
    // The data half too: the loaded chat is carried on from the playhead.
    expect(fetch.mock.calls.length).toBe(requests + 1);

    pane.dispose();
  });

  it("leaves scrollback alone while paused, and while the pointer is over the pane", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();
    scrollAway(log);
    const footer = document.querySelector("[data-sk='chat-footer']");
    vi.advanceTimersByTime(60_000);
    expect(footer.isConnected).toBe(true);

    // Resuming is its own resync; scroll away again and hover.
    playing(3);
    expect(footer.isConnected).toBe(false);
    scrollAway(log);
    document.querySelector("[data-sk='chat-body']").dispatchEvent(new Event("pointerenter"));
    vi.advanceTimersByTime(60_000);
    expect(footer.isConnected).toBe(true);

    pane.dispose();
  });

  it("keeps following when the log moves without the viewer's input", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();
    // Rows growing late, pruning or anchoring move scrollTop; only the viewer leaves the end.
    log.scrollTop = 0;
    log.dispatchEvent(new Event("scroll"));
    expect(document.querySelector("[data-sk='chat-footer']")).toBeNull();

    pane.dispose();
  });

  it("hides the bar while chat follows the newest row", async () => {
    const { pane, log } = await openPane();
    expect(bar(log)).toBe("hidden");

    playPaused(1, 3);
    settle();
    expect(bar(log)).toBe("hidden");

    pane.dispose();
  });

  it("shows the bar while the viewer is behind", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();

    scrollAway(log);

    expect(bar(log)).toBe("visible");
    settle();
    expect(bar(log)).toBe("visible");

    pane.dispose();
  });

  it("keeps the bar after scrolling back to the newest row, then hides it when idle", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();
    scrollAway(log);
    // The reveal from the wheel up has long expired; the bar stays only because chat is behind.
    settle();

    // A wheel down (or End, or momentum) back to the end is not scroll intent.
    log.dispatchEvent(new WheelEvent("wheel", { deltaY: 100, bubbles: true }));
    log.scrollTop = end(log);
    log.dispatchEvent(new Event("scroll"));
    expect(bar(log)).toBe("visible");

    frames(30);
    expect(bar(log)).toBe("visible");

    frames(30);
    expect(bar(log)).toBe("hidden");

    pane.dispose();
  });

  it("reveals the bar on scroll intent, then hides it after the idle delay", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();

    // A wheel up from the bottom is the viewer scrolling; the log has not moved yet.
    log.dispatchEvent(new WheelEvent("wheel", { deltaY: -100, bubbles: true }));
    expect(bar(log)).toBe("visible");

    frames(30);
    expect(bar(log)).toBe("visible");

    frames(30);
    expect(bar(log)).toBe("hidden");

    pane.dispose();
  });

  it("never reveals the bar for its own glide or new chat", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();

    playhead(4);
    frames(1);
    // The pane's glide reports scroll events of its own; they are not viewer intent.
    log.dispatchEvent(new Event("scroll"));
    settle();
    expect(bar(log)).toBe("hidden");

    pane.dispose();
  });

  const end = (log) => Math.max(log.scrollHeight - log.clientHeight, 0);

  it("does not keep the bar up for the pane's own scroll to the end", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();

    log.dispatchEvent(new MouseEvent("pointerdown", { bubbles: true }));
    frames(30);
    // A rebuild's instant landing on the newest row is the pane's scroll, not the viewer's.
    log.scrollTop = end(log);
    log.dispatchEvent(new Event("scroll"));
    frames(30);

    expect(bar(log)).toBe("hidden");
    pane.dispose();
  });

  it("does not reveal the bar for a wheel down or a click on a row", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();

    log.dispatchEvent(new WheelEvent("wheel", { deltaY: 100, bubbles: true }));
    log.querySelector(".sk-chat-row").dispatchEvent(new MouseEvent("pointerdown", { bubbles: true }));

    expect(bar(log)).toBe("hidden");
    pane.dispose();
  });

  it("reveals the bar for an upward scroll key, not a downward one", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();

    log.dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowDown", bubbles: true }));
    expect(bar(log)).toBe("hidden");

    log.dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowUp", bubbles: true }));
    expect(bar(log)).toBe("visible");

    pane.dispose();
  });

  it("hides the bar when the pane is reopened", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();
    scrollAway(log);
    expect(bar(log)).toBe("visible");

    pane.setOpen(false);
    pane.setOpen(true);

    expect(bar(log)).toBe("hidden");
    pane.dispose();
  });

  it("hides the bar again on Jump to current time", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();
    scrollAway(log);
    expect(bar(log)).toBe("visible");

    document.querySelector("[data-sk='chat-jump']").click();

    expect(bar(log)).toBe("hidden");
    pane.dispose();
  });

  it("hides the bar when playback resumes at the playhead", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();
    scrollAway(log);
    expect(bar(log)).toBe("visible");

    playing(4);

    expect(bar(log)).toBe("hidden");
    pane.dispose();
  });

  it("hides the bar when a fresh window replaces the log", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();
    scrollAway(log);
    expect(bar(log)).toBe("visible");

    pane.setSyncOffset(1.5);

    expect(bar(log)).toBe("hidden");
    pane.dispose();
  });

  it("leaves the bar alone once the pane is disposed", async () => {
    const { pane, log } = await openPane();
    playPaused(1, 3);
    settle();
    log.dispatchEvent(new WheelEvent("wheel", { deltaY: -100, bubbles: true }));
    expect(bar(log)).toBe("visible");

    pane.dispose();
    frames(60);

    // A disposed pane cancels its idle timer instead of writing to the log again.
    expect(bar(log)).toBe("visible");
  });
});

describe("third-party emotes in the pane", () => {
  it("fetches the catalog once and renders a safe static image", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = emoteFetch([KEKW]);
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    playhead(10);
    await flush();

    const image = document.querySelector("[data-sk='chat-log'] img[alt='KEKW']");
    expect(image).not.toBeNull();
    expect(image.getAttribute("title")).toBe("KEKW");
    expect(image.getAttribute("loading")).toBe("lazy");
    expect(image.getAttribute("decoding")).toBe("async");
    expect(image.getAttribute("referrerpolicy")).toBe("no-referrer");
    expect(image.getAttribute("src")).toBe(KEKW.src);
    expect(image.getAttribute("srcset")).toBe(KEKW.srcset);
    expect(fetch.mock.calls.filter(([url]) => url.pathname === "/api/recordings/r1/emotes"))
      .toHaveLength(1);

    pane.dispose();
  });

  it("renders global entries when no channel catalog is present", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = emoteFetch([KEKW]);
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    playhead(10);
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    expect(log.querySelector("img[alt='KEKW']")).not.toBeNull();
    expect(log.textContent).toContain("hello ");

    pane.dispose();
  });

  it("renders an animated entry's server-provided animated asset", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const catjam = {
      provider: "bttv",
      id: "566ca38765dbbdab32ec0560",
      code: "CatJAM",
      animated: true,
      src: "https://cdn.betterttv.net/emote/566ca38765dbbdab32ec0560/1x.webp",
      srcset: "https://cdn.betterttv.net/emote/566ca38765dbbdab32ec0560/1x.webp 1x, " +
        "https://cdn.betterttv.net/emote/566ca38765dbbdab32ec0560/2x.webp 2x",
    };
    const fetch = emoteFetch([catjam], {
      chat: { ...emoteMessage, text: "hello CatJAM" },
    });
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    playhead(10);
    await flush();

    const image = document.querySelector("[data-sk='chat-log'] img[alt='CatJAM']");
    expect(image).not.toBeNull();
    expect(image.getAttribute("src")).toBe(catjam.src);
    expect(image.getAttribute("srcset")).toBe(catjam.srcset);

    pane.dispose();
  });

  it("fetches the catalog again when the enabled providers change, and drops it when none is left", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = emoteFetch([KEKW]);
    const pane = createChatPane(root, { fetch });
    const emoteCalls = () =>
      fetch.mock.calls.filter(([url]) => url.pathname === "/api/recordings/r1/emotes").length;

    await pane.load({ ...VIEW, emotesEnabled: false });
    await flush();
    playhead(10);
    await flush();
    const log = document.querySelector("[data-sk='chat-log']");
    expect(emoteCalls()).toBe(0);
    expect(log.querySelector("img[alt='KEKW']")).toBeNull();

    pane.refreshEmotes(true);
    await flush();
    expect(emoteCalls()).toBe(1);
    expect(log.querySelector("img[alt='KEKW']")).not.toBeNull();

    pane.refreshEmotes(true);
    await flush();
    expect(emoteCalls()).toBe(2);

    pane.refreshEmotes(false);
    await flush();
    expect(emoteCalls()).toBe(2);
    expect(log.querySelector("img[alt='KEKW']")).toBeNull();

    pane.dispose();
  });

  it("keeps a modifier code as text when the catalog omits it", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = emoteFetch([KEKW], {
      chat: { ...emoteMessage, text: "w! hello KEKW" },
    });
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    playhead(10);
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    expect(log.querySelector("img[alt='w!']")).toBeNull();
    expect(log.textContent).toContain("w! hello");
    expect(log.querySelector("img[alt='KEKW']")).not.toBeNull();

    pane.dispose();
  });

  it("omits an image set that is not entirely https", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const unsafe = {
      ...KEKW,
      code: "UNSAFE",
      srcset: "http://cdn.betterttv.net/emote/unsafe/1x.webp 1x, " +
        "https://cdn.betterttv.net/emote/unsafe/2x.webp 2x",
    };
    const fetch = emoteFetch([unsafe], {
      chat: { ...emoteMessage, text: "hello UNSAFE" },
    });
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    playhead(10);
    await flush();

    const image = document.querySelector("[data-sk='chat-log'] img[alt='UNSAFE']");
    expect(image).not.toBeNull();
    expect(image.getAttribute("src")).toBe(unsafe.src);
    expect(image.hasAttribute("srcset")).toBe(false);

    pane.dispose();
  });

  it("makes no catalog request while disabled or closed", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = emoteFetch([KEKW]);
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, emotesEnabled: false });
    await flush();
    expect(fetch.mock.calls.some(([url]) => url.pathname.endsWith("/emotes"))).toBe(false);

    await pane.load({ ...VIEW, open: false, emotesEnabled: true });
    await flush();
    expect(fetch.mock.calls.some(([url]) => url.pathname.endsWith("/emotes"))).toBe(false);

    pane.setOpen(true);
    await flush();
    expect(fetch.mock.calls.filter(([url]) => url.pathname === "/api/recordings/r1/emotes"))
      .toHaveLength(1);

    pane.dispose();
  });

  it("requests the catalog once per recording load", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = emoteFetch([KEKW]);
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    await pane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    expect(fetch.mock.calls.filter(([url]) => url.pathname === "/api/recordings/r1/emotes"))
      .toHaveLength(1);

    await pane.load({ ...VIEW, recordingId: "r2", emotesEnabled: true });
    await flush();
    expect(fetch.mock.calls.filter(([url]) => url.pathname === "/api/recordings/r2/emotes"))
      .toHaveLength(1);

    pane.dispose();
  });

  it("re-renders once when the catalog arrives after messages are visible", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const chatFetch = fakeFetch(emoteMessage);
    let release;
    const fetch = vi.fn((url, init) => url.pathname.endsWith("/emotes")
      ? new Promise((resolve) => {
        release = () => resolve({
          ok: true,
          json: async () => ({
            v: 1, available: true, stale: false, fetchedAt: null, entries: [KEKW],
          }),
        });
      })
      : chatFetch(url, init));
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    playhead(10);
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    expect(log.querySelector("img[alt='KEKW']")).toBeNull();
    expect(log.textContent).toContain("KEKW");

    release();
    await flush();

    expect(log.querySelectorAll("img[alt='KEKW']")).toHaveLength(1);
    expect(fetch.mock.calls.filter(([url]) => url.pathname.endsWith("/emotes"))).toHaveLength(1);

    pane.dispose();
  });

  it("keeps text when the catalog is unavailable or the request fails", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const unavailable = emoteFetch([KEKW], { available: false });
    const pane = createChatPane(root, { fetch: unavailable });

    await pane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    playhead(10);
    await flush();
    expect(document.querySelector("[data-sk='chat-log'] img[alt='KEKW']")).toBeNull();
    expect(document.querySelector("[data-sk='chat-log']").textContent).toContain("KEKW");
    pane.dispose();

    document.body.innerHTML = MARKUP;
    const failing = vi.fn((url, init) => url.pathname.endsWith("/emotes")
      ? Promise.resolve({ ok: false, status: 503, json: async () => ({}) })
      : fakeFetch(emoteMessage)(url, init));
    const failedPane = createChatPane(document.querySelector("[data-sk-chat]"),
      { fetch: failing });
    await failedPane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    playhead(10);
    playhead(11);
    playhead(12);
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    expect(log.textContent).toContain("KEKW");
    expect(log.querySelector("img[alt='KEKW']")).toBeNull();
    expect(document.querySelector("[data-sk='chat-notice']").textContent).toBe("");
    expect(failing.mock.calls.filter(([url]) => url.pathname.endsWith("/emotes"))).toHaveLength(1);
    failedPane.dispose();
  });

  it("keeps reply quotes and Twitch ranges as plain text and native images", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const kappa = { ...KEKW, id: "kappa", code: "Kappa", src: "https://cdn.betterttv.net/emote/kappa/1x.webp" };
    const fetch = emoteFetch([kappa, KEKW], {
      chat: {
        ...message,
        text: "hello Kappa KEKW",
        reply: { display: "Bob", login: "bob", text: "KEKW" },
      },
    });
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    playhead(10);
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    const images = [...log.querySelectorAll("img")];
    // Kappa is a Twitch range, so the BTTV entry with the same code loses.
    expect(images.find((image) => image.alt === "Kappa").src)
      .toContain("static-cdn.jtvnw.net");
    expect(log.querySelector("img[alt='KEKW']")).not.toBeNull();
    expect(log.querySelector(".sk-chat-reply").querySelector("img")).toBeNull();
    expect(log.querySelector(".sk-chat-reply").textContent).toContain("KEKW");

    pane.dispose();
  });

  it("ignores a catalog response that arrives after the recording changes", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const other = { ...KEKW, id: "other", code: "OTHER", src: "https://cdn.betterttv.net/emote/other/1x.webp" };
    const chatFetch = fakeFetch({ ...emoteMessage, text: "hello OTHER" });
    let release;
    const fetch = vi.fn((url, init) => {
      if (url.pathname === "/api/recordings/r1/emotes") {
        return new Promise((resolve) => {
          release = () => resolve({
            ok: true,
            json: async () => ({
              v: 1, available: true, stale: false, fetchedAt: null, entries: [KEKW],
            }),
          });
        });
      }
      if (url.pathname === "/api/recordings/r2/emotes") {
        return Promise.resolve({
          ok: true,
          json: async () => ({
            v: 1, available: true, stale: false, fetchedAt: null, entries: [other],
          }),
        });
      }
      return chatFetch(url, init);
    });
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    await pane.load({ ...VIEW, recordingId: "r2", emotesEnabled: true });
    await flush();
    document.dispatchEvent(new CustomEvent("sk:playhead", {
      detail: { recordingId: "r2", time: 10, duration: 60, paused: true },
    }));
    await flush();

    release();
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    expect(log.querySelectorAll("img[alt='OTHER']")).toHaveLength(1);
    expect(log.querySelector("img[alt='KEKW']")).toBeNull();

    pane.dispose();
  });

  it("falls back to text on image error and never retries after a rebuild", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = emoteFetch([KEKW]);
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    playhead(10);
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    const image = log.querySelector("img[alt='KEKW']");
    expect(image).not.toBeNull();
    image.dispatchEvent(new Event("error"));

    expect(log.querySelector("img[alt='KEKW']")).toBeNull();
    expect(log.textContent).toContain("KEKW");

    // A sync change rebuilds the log from the same messages.
    pane.setSyncOffset(1);
    await flush();

    expect(log.querySelector("img[alt='KEKW']")).toBeNull();
    expect(log.textContent).toContain("KEKW");
    expect(fetch.mock.calls.filter(([url]) => url.pathname === "/api/recordings/r1/emotes"))
      .toHaveLength(1);

    pane.dispose();
  });
});

describe("badges in the pane", () => {
  const MOD_BADGE = {
    set: "moderator",
    version: "1",
    title: "Moderator",
    src: "https://static-cdn.jtvnw.net/badges/v1/moderator/1",
    srcset: "https://static-cdn.jtvnw.net/badges/v1/moderator/1 1x, " +
      "https://static-cdn.jtvnw.net/badges/v1/moderator/2 2x, " +
      "https://static-cdn.jtvnw.net/badges/v1/moderator/3 4x",
  };

  it("renders the matching catalog image in place of the chip", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const badges = [
      { set: "moderator", version: "1", info: "Lead" },
      { set: "subscriber", version: "12", info: "12" },
      { set: "glhf-pledge", version: "1", info: null },
    ];
    const fetch = badgeFetch([MOD_BADGE], { chat: { ...message, badges } });
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, badgesEnabled: true });
    await flush();
    playhead(10);
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    const image = log.querySelector("img[data-chat-badge]");
    expect(image).not.toBeNull();
    expect(image.getAttribute("src")).toBe(MOD_BADGE.src);
    expect(image.getAttribute("srcset")).toBe(MOD_BADGE.srcset);
    expect(image.getAttribute("alt")).toBe("Moderator");
    expect(image.getAttribute("title")).toBe("Moderator Lead");
    expect(image.getAttribute("loading")).toBe("lazy");
    expect(image.getAttribute("decoding")).toBe("async");
    expect(image.getAttribute("referrerpolicy")).toBe("no-referrer");

    // Unknown versions and sets keep the existing chip, info included.
    const chips = [...log.querySelectorAll("span[data-chat-badge]")];
    expect(chips.map((chip) => chip.textContent)).toEqual(["SUB", "glhf-pledge"]);
    expect(chips[0].getAttribute("title")).toBe("SUB 12");
    expect(fetch.mock.calls.filter(([url]) => url.pathname === "/api/recordings/r1/badges"))
      .toHaveLength(1);

    pane.dispose();
  });

  it("falls back to the chip once when a badge image fails", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const badges = [{ set: "moderator", version: "1", info: null }];
    const fetch = badgeFetch([MOD_BADGE], { chat: { ...message, badges } });
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, badgesEnabled: true });
    await flush();
    playhead(10);
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    const image = log.querySelector("img[data-chat-badge]");
    expect(image).not.toBeNull();
    image.dispatchEvent(new Event("error"));

    expect(log.querySelector("img[data-chat-badge]")).toBeNull();
    expect(log.querySelector("span[data-chat-badge]").textContent).toBe("MOD");

    // A rebuild from the same messages keeps the chip and never retries the image.
    pane.setSyncOffset(1);
    await flush();

    expect(log.querySelector("img[data-chat-badge]")).toBeNull();
    expect(log.querySelector("span[data-chat-badge]").textContent).toBe("MOD");
    expect(fetch.mock.calls.filter(([url]) => url.pathname === "/api/recordings/r1/badges"))
      .toHaveLength(1);

    pane.dispose();
  });

  it("fetches once per recording open, not per message, reload or reopen", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = badgeFetch([MOD_BADGE]);
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, badgesEnabled: true });
    await flush();
    playhead(10);
    await flush();
    playhead(11);
    await flush();
    await pane.load({ ...VIEW, badgesEnabled: true });
    await flush();

    pane.setOpen(false);
    pane.setOpen(true);
    await flush();

    expect(fetch.mock.calls.filter(([url]) => url.pathname === "/api/recordings/r1/badges"))
      .toHaveLength(1);

    pane.dispose();
  });

  it("makes no badge request while disabled or closed", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = badgeFetch([MOD_BADGE]);
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, badgesEnabled: false });
    await flush();
    expect(fetch.mock.calls.some(([url]) => url.pathname.endsWith("/badges"))).toBe(false);

    await pane.load({ ...VIEW, open: false, badgesEnabled: true });
    await flush();
    expect(fetch.mock.calls.some(([url]) => url.pathname.endsWith("/badges"))).toBe(false);

    pane.setOpen(true);
    await flush();
    expect(fetch.mock.calls.filter(([url]) => url.pathname === "/api/recordings/r1/badges"))
      .toHaveLength(1);

    pane.dispose();
  });

  it("prefers channel badges over global ones at the same version", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const badges = [
      { set: "subscriber", version: "0", info: "6" },
      { set: "subscriber", version: "3", info: null },
      { set: "subscriber", version: "12", info: "12" },
    ];
    const fetch = badgeFetch([GLOBAL_SUBSCRIBER], {
      channel: [CHANNEL_SUBSCRIBER, CHANNEL_SUBSCRIBER_MONTHS],
      chat: { ...message, badges },
    });
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, badgesEnabled: true });
    await flush();
    playhead(10);
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    const images = [...log.querySelectorAll("img[data-chat-badge]")];
    expect(images.map((image) => image.getAttribute("src")))
      .toEqual([CHANNEL_SUBSCRIBER.src, CHANNEL_SUBSCRIBER_MONTHS.src]);
    expect(images[0].getAttribute("alt")).toBe("Nova Subscriber");
    expect(images[0].getAttribute("title")).toBe("Nova Subscriber 6");

    // subscriber/12 exists in neither scope, so it keeps the chip; the global subscriber/0
    // never renders because the channel owns that exact version.
    const chips = [...log.querySelectorAll("span[data-chat-badge]")];
    expect(chips.map((chip) => chip.textContent)).toEqual(["SUB"]);
    expect(chips[0].getAttribute("title")).toBe("SUB 12");

    pane.dispose();
  });
});

describe("badge catalog scopes", () => {
  it("looks up the channel scope first for the exact set and version", () => {
    const catalog = buildBadgeCatalog([GLOBAL_SUBSCRIBER], [CHANNEL_SUBSCRIBER]);

    expect(catalog.get("subscriber/0")).toBe(CHANNEL_SUBSCRIBER);
  });

  it("never borrows a different version from either scope", () => {
    const catalog = buildBadgeCatalog([GLOBAL_SUBSCRIBER], [CHANNEL_SUBSCRIBER_MONTHS]);

    expect(catalog.get("subscriber/0")).toBe(GLOBAL_SUBSCRIBER);
    expect(catalog.get("subscriber/3")).toBe(CHANNEL_SUBSCRIBER_MONTHS);
    expect(catalog.has("subscriber/12")).toBe(false);
  });
});

describe("third-party emote matching", () => {
  it("matches only whole space-delimited codes, never inside a larger word", () => {
    const catalog = buildEmoteCatalog([KEKW]);

    expect(emoteCodes(matchEmotes("KappaKappa", [], catalog))).toEqual([]);
    expect(emoteCodes(matchEmotes("hello KEKW", [], catalog))).toEqual(["KEKW"]);
    expect(emoteCodes(matchEmotes("KEKW KEKW", [], catalog))).toEqual(["KEKW", "KEKW"]);
  });

  it("is case-sensitive and keeps punctuation as part of the code", () => {
    const brazil = { ...KEKW, id: "a", code: "Brazil", src: "https://cdn.betterttv.net/emote/a/1x.webp" };
    const upper = { ...KEKW, id: "b", code: "BRAZIL", src: "https://cdn.betterttv.net/emote/b/1x.webp" };
    const smile = { ...KEKW, id: "c", code: "D:", src: "https://cdn.betterttv.net/emote/c/1x.webp" };
    const tf = { ...KEKW, id: "d", code: ":tf:", src: "https://cdn.betterttv.net/emote/d/1x.webp" };
    const amp = { ...KEKW, id: "e", code: "M&Mjc", src: "https://cdn.betterttv.net/emote/e/1x.webp" };
    const catalog = buildEmoteCatalog([brazil, upper, smile, tf, amp]);

    expect(matchEmotes("Brazil", [], catalog)[0].entry).toBe(brazil);
    expect(matchEmotes("BRAZIL", [], catalog)[0].entry).toBe(upper);
    expect(emoteCodes(matchEmotes("D: D", [], catalog))).toEqual(["D:"]);
    expect(emoteCodes(matchEmotes(":tf: M&Mjc", [], catalog))).toEqual([":tf:", "M&Mjc"]);
  });

  it("leaves a modifier code as text when a provider drops it from the catalog", () => {
    const catalog = buildEmoteCatalog([KEKW]);
    const segments = matchEmotes("w! hello", [], catalog);

    expect(emoteCodes(segments)).toEqual([]);
    expect(segments.map((segment) => segment.text).join("")).toBe("w! hello");
  });

  it("keeps every character and the first catalog entry for a code", () => {
    const first = { ...KEKW, id: "first" };
    const second = { ...KEKW, id: "second" };
    const catalog = buildEmoteCatalog([first, second]);
    const segments = matchEmotes("  KEKW   x ", [], catalog);

    expect(segments.map((segment) => segment.type === "emote" ? "KEKW" : segment.text).join(""))
      .toBe("  KEKW   x ");
    expect(segments.find((segment) => segment.type === "emote").entry).toBe(first);
  });

  it("falls back to text when the first entry for a code has an invalid src", () => {
    const invalid = { ...KEKW, id: "invalid", src: "http://cdn.betterttv.net/emote/a/1x.webp" };
    const valid = { ...KEKW, id: "valid", src: "https://cdn.betterttv.net/emote/b/1x.webp" };
    const catalog = buildEmoteCatalog([invalid, valid]);

    expect([...catalog.keys()]).toEqual([]);
    expect(emoteCodes(matchEmotes("KEKW", [], catalog))).toEqual([]);
  });

  it("protects native ranges and never forms a token across one", () => {
    const catalog = buildEmoteCatalog([KEKW]);

    // "KE" and "KW" are adjacent on screen but the native range separates them.
    const split = matchEmotes("KEKW", [{ from: 2, to: 3, id: "25" }], catalog);
    expect(emoteCodes(split)).toEqual([]);
    expect(split.map((segment) => segment.text).join("")).toBe("KEKW");
    expect(split.find((segment) => segment.type === "native")).toMatchObject({
      text: "KW", id: "25",
    });

    const around = matchEmotes("a KEKW", [{ from: 2, to: 5, id: "25" }], catalog);
    expect(emoteCodes(around)).toEqual([]);
    expect(around.find((segment) => segment.type === "native").text).toBe("KEKW");
  });

  it("accepts only absolute https image URLs and ignores invalid native ranges", () => {
    const catalog = buildEmoteCatalog([
      { ...KEKW, id: "http", code: "HTTP", src: "http://cdn.betterttv.net/emote/a/1x.webp" },
      { ...KEKW, id: "relative", code: "RELATIVE", src: "/emote/a/1x.webp" },
      { ...KEKW, id: "empty", code: "", src: "https://cdn.betterttv.net/emote/a/1x.webp" },
      { ...KEKW, id: "ok", code: "OK", src: "https://cdn.betterttv.net/emote/ok/1x.webp" },
    ]);
    expect([...catalog.keys()]).toEqual(["OK"]);

    // Out-of-range, reversed, and overlapping ranges cannot split or drop text.
    const segments = matchEmotes("hello OK", [
      { from: 99, to: 100, id: "25" },
      { from: 3, to: 1, id: "25" },
      { from: 1, to: 4, id: "25" },
      { from: 3, to: 6, id: "25" },
    ], catalog);
    expect(segments.map((segment) => segment.text).join("")).toBe("hello OK");
    expect(emoteCodes(segments)).toEqual(["OK"]);
  });

  it("uses code-point ranges around non-BMP characters", () => {
    const catalog = buildEmoteCatalog([KEKW]);
    // Code points: 0🔥 1(space) 2K 3E 4K 5W. A UTF-16 index would split the emoji.
    const native = matchEmotes("🔥 KEKW", [{ from: 2, to: 5, id: "25" }], catalog);
    expect(emoteCodes(native)).toEqual([]);
    expect(native.find((segment) => segment.type === "native").text).toBe("KEKW");
    expect(native[0].text).toBe("🔥 ");

    const emote = matchEmotes("🔥 KEKW 😀", [{ from: 0, to: 0, id: "25" }], catalog);
    expect(emote[0]).toMatchObject({ type: "native", text: "🔥" });
    expect(emoteCodes(emote)).toEqual(["KEKW"]);
    expect(emote.at(-1).text).toBe(" 😀");
  });
});

describe("chat linkification", () => {
  it("links absolute http and https URLs and keeps the typed text", () => {
    expect(linkify("see https://example.com and http://example.com/path?q=1")).toEqual([
      { type: "text", text: "see " },
      { type: "link", text: "https://example.com", href: "https://example.com/" },
      { type: "text", text: " and " },
      { type: "link", text: "http://example.com/path?q=1", href: "http://example.com/path?q=1" },
    ]);
  });

  it("keeps sentence punctuation outside the link and balances brackets in the URL", () => {
    const text = "(see https://example.com/a). and https://en.wikipedia.org/wiki/Foo_(bar), plus https://example.com/b]";
    const segments = linkify(text);
    expect(segments.filter((segment) => segment.type === "link")).toEqual([
      { type: "link", text: "https://example.com/a", href: "https://example.com/a" },
      {
        type: "link",
        text: "https://en.wikipedia.org/wiki/Foo_(bar)",
        href: "https://en.wikipedia.org/wiki/Foo_(bar)",
      },
      { type: "link", text: "https://example.com/b", href: "https://example.com/b" },
    ]);
    expect(segments.map((segment) => segment.text).join("")).toBe(text);
  });

  it("trims a trailing semicolon, colon, or unmatched brace", () => {
    const text = "https://example.com/a; https://example.com/b: https://example.com/c}";
    const segments = linkify(text);
    expect(segments.filter((segment) => segment.type === "link").map((segment) => segment.text))
      .toEqual([
        "https://example.com/a",
        "https://example.com/b",
        "https://example.com/c",
      ]);
    expect(segments.map((segment) => segment.text).join("")).toBe(text);
  });

  it("ends a URL before a comma that continues the sentence", () => {
    expect(linkify("check https://example.com,it is great")).toEqual([
      { type: "text", text: "check " },
      { type: "link", text: "https://example.com", href: "https://example.com/" },
      { type: "text", text: ",it is great" },
    ]);
  });

  it("links adjacent URLs separated by punctuation on their own", () => {
    const text = "https://a.com,https://b.com";
    const segments = linkify(text);
    expect(segments.filter((segment) => segment.type === "link").map((segment) => segment.text))
      .toEqual(["https://a.com", "https://b.com"]);
    expect(segments.map((segment) => segment.text).join("")).toBe(text);
  });

  it("trims emphasis markers around a URL", () => {
    expect(linkify("**https://example.com**")).toEqual([
      { type: "text", text: "**" },
      { type: "link", text: "https://example.com", href: "https://example.com/" },
      { type: "text", text: "**" },
    ]);
  });

  it("leaves other schemes, bare hosts, and malformed values as text", () => {
    for (const text of [
      "javascript:alert(1)",
      "data:text/html,<b>x</b>",
      "file:///etc/passwd",
      "ftp://example.com",
      "//example.com",
      "www.example.com",
      "example.com",
      "http://",
      "https:// example.com",
    ]) {
      const segments = linkify(text);
      expect(segments.every((segment) => segment.type === "text")).toBe(true);
      expect(segments.map((segment) => segment.text).join("")).toBe(text);
    }
  });

  it("links uppercase schemes and URLs around and inside Unicode text", () => {
    expect(linkify("HTTPS://Example.COM/Path")).toEqual([
      { type: "link", text: "HTTPS://Example.COM/Path", href: "https://example.com/Path" },
    ]);

    const text = "見て https://example.com/パス?q=日本 です";
    const segments = linkify(text);
    expect(segments.find((segment) => segment.type === "link")).toEqual({
      type: "link",
      text: "https://example.com/パス?q=日本",
      href: "https://example.com/%E3%83%91%E3%82%B9?q=%E6%97%A5%E6%9C%AC",
    });
    expect(segments.map((segment) => segment.text).join("")).toBe(text);
  });
});

describe("chat links in the pane", () => {
  it("renders a message URL as a safe link in a new tab", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root, {
      fetch: windowFetch([{ ...message, text: "see https://example.com now", emotes: [] }]),
    });

    await pane.load({ ...VIEW });
    playhead(10);
    await flush();

    const link = document.querySelector(".sk-chat-text a");
    expect(link).not.toBeNull();
    expect(link.getAttribute("href")).toBe("https://example.com/");
    expect(link.textContent).toBe("https://example.com");
    expect(link.target).toBe("_blank");
    expect(link.rel).toBe("noopener noreferrer nofollow");
    expect(document.querySelector(".sk-chat-text").textContent).toBe("see https://example.com now");

    pane.dispose();
  });

  it("links reply quote URLs and keeps the quote prefix plain", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root, {
      fetch: windowFetch([{
        ...message,
        text: "look",
        emotes: [],
        reply: { display: "Bob", login: "bob", text: "see https://example.com and KEKW" },
      }]),
    });

    await pane.load({ ...VIEW });
    playhead(10);
    await flush();

    const reply = document.querySelector(".sk-chat-reply");
    const links = reply.querySelectorAll("a");
    expect(links).toHaveLength(1);
    expect(links[0].getAttribute("href")).toBe("https://example.com/");
    expect(links[0].textContent).toBe("https://example.com");
    expect(reply.textContent).toBe("↳ Bob: see https://example.com and KEKW");
    expect(reply.querySelector("img")).toBeNull();

    pane.dispose();
  });

  it("renders every URL in a message once and keeps the punctuation outside", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const text = "a https://one.example/x, b http://two.example/y.";
    const pane = createChatPane(root, {
      fetch: windowFetch([{ ...message, text, emotes: [] }]),
    });

    await pane.load({ ...VIEW });
    playhead(10);
    await flush();

    const links = [...document.querySelectorAll(".sk-chat-text a")];
    expect(links.map((link) => link.textContent)).toEqual([
      "https://one.example/x",
      "http://two.example/y",
    ]);
    expect(links.map((link) => link.getAttribute("href"))).toEqual([
      "https://one.example/x",
      "http://two.example/y",
    ]);
    expect(document.querySelector(".sk-chat-text").textContent).toBe(text);

    pane.dispose();
  });

  it("links a URL next to an emote without consuming the emote", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const kappa = { ...KEKW, id: "kappa", code: "Kappa", src: "https://cdn.betterttv.net/emote/kappa/1x.webp" };
    const pane = createChatPane(root, {
      fetch: emoteFetch([kappa], {
        chat: { ...message, text: "see https://example.com Kappa", emotes: [] },
      }),
    });

    await pane.load({ ...VIEW, emotesEnabled: true });
    await flush();
    playhead(10);
    await flush();

    const text = document.querySelector(".sk-chat-text");
    expect(text.querySelector("img")?.getAttribute("alt")).toBe("Kappa");
    expect(text.querySelector("a")?.textContent).toBe("https://example.com");
    expect(text.textContent).toBe("see https://example.com ");

    pane.dispose();
  });

  it("never links text inside a native emote range", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root, {
      fetch: windowFetch([{
        ...message,
        text: "https://example.com/Kappa",
        emotes: [{ id: "25", ranges: [{ from: 20, to: 24 }] }],
      }]),
    });

    await pane.load({ ...VIEW });
    playhead(10);
    await flush();

    const text = document.querySelector(".sk-chat-text");
    expect(text.querySelector("a")?.textContent).toBe("https://example.com/");
    expect(text.querySelector("a img")).toBeNull();
    expect(text.querySelector("img")?.getAttribute("alt")).toBe("Kappa");

    pane.dispose();
  });

  it("keeps HTML-looking message text inert", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const text = '<b>bold</b> <img src=x onerror="alert(1)"> https://example.com';
    const pane = createChatPane(root, {
      fetch: windowFetch([{ ...message, text, emotes: [] }]),
    });

    await pane.load({ ...VIEW });
    playhead(10);
    await flush();

    const body = document.querySelector(".sk-chat-text");
    expect(body.querySelector("b")).toBeNull();
    expect(body.querySelector("img")).toBeNull();
    expect(body.textContent).toBe(text);
    expect(body.querySelector("a")?.textContent).toBe("https://example.com");

    pane.dispose();
  });

  it("links URLs in action text and keeps the action row", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root, {
      fetch: windowFetch([{
        ...message,
        action: true,
        text: "waves at https://example.com",
        emotes: [],
      }]),
    });

    await pane.load({ ...VIEW });
    playhead(10);
    await flush();

    const row = document.querySelector(".sk-chat-row");
    expect(row.classList.contains("action")).toBe(true);
    expect(row.querySelector(".sk-chat-text a")?.getAttribute("href")).toBe("https://example.com/");

    pane.dispose();
  });

  it("keeps a link clickable in theater-mode markup", async () => {
    document.body.innerHTML = '<div class="sk-shell" data-theater-mode>' + MARKUP + "</div>";
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root, {
      fetch: windowFetch([{ ...message, text: "see https://example.com", emotes: [] }]),
    });

    await pane.load({ ...VIEW });
    playhead(10);
    await flush();

    const link = document.querySelector(".sk-chat-text a");
    expect(link.getAttribute("href")).toBe("https://example.com/");
    expect(link.closest("[inert]")).toBeNull();
    expect(document.querySelector("[data-sk='chat-log']").closest("[inert]")).toBeNull();

    pane.dispose();
  });
});

describe("chat typography", () => {
  it("applies the viewer's font settings as custom properties without a rebuild", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const fetch = fakeFetch();
    const pane = createChatPane(root, { fetch });
    await pane.load({ ...VIEW });
    playhead(10);
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    const row = log.querySelector("[data-message-id]");
    const calls = fetch.mock.calls.length;

    pane.setTypography(120, 700);

    expect(root.dataset.fontScale).toBe("120");
    expect(root.dataset.fontWeight).toBe("700");
    expect(root.style.getPropertyValue("--sk-chat-font-scale")).toBe("120");
    expect(root.style.getPropertyValue("--sk-chat-font-weight")).toBe("700");
    expect(fetch.mock.calls).toHaveLength(calls);
    expect(log.querySelector("[data-message-id]")).toBe(row);

    pane.dispose();
  });

  it("applies the payload font settings on load", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root, { fetch: fakeFetch() });

    await pane.load({ ...VIEW, fontScale: 120, fontWeight: 500 });

    expect(root.dataset.fontScale).toBe("120");
    expect(root.dataset.fontWeight).toBe("500");
    expect(root.style.getPropertyValue("--sk-chat-font-scale")).toBe("120");
    expect(root.style.getPropertyValue("--sk-chat-font-weight")).toBe("500");

    pane.dispose();
  });

  it("keeps the painted font settings when an older payload omits them", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    root.style.setProperty("--sk-chat-font-scale", "110");
    root.dataset.fontScale = "110";
    const pane = createChatPane(root, { fetch: fakeFetch() });

    await pane.load({ ...VIEW, fontScale: null, fontWeight: null });

    expect(root.dataset.fontScale).toBe("110");
    expect(root.style.getPropertyValue("--sk-chat-font-scale")).toBe("110");

    pane.dispose();
  });

  it("keeps a following log at the end when the font changes, and leaves a scrolled-back log put", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const pane = createChatPane(root, { fetch: fakeFetch() });
    await pane.load({ ...VIEW });
    playhead(10);
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    let scrollTop = 1000;
    Object.defineProperty(log, "scrollHeight", { configurable: true, value: 1000 });
    Object.defineProperty(log, "clientHeight", { configurable: true, value: 300 });
    Object.defineProperty(log, "scrollTop", {
      configurable: true,
      get: () => scrollTop,
      set: (value) => { scrollTop = value; },
    });

    // Following: the reflow lands on the newest row.
    pane.setTypography(120, 400);
    expect(log.scrollTop).toBe(1000);

    // Scrolled back: the viewer keeps their place.
    log.dispatchEvent(new WheelEvent("wheel", { deltaY: -100, bubbles: true }));
    log.scrollTop = 0;
    log.dispatchEvent(new Event("scroll"));
    pane.setTypography(130, 400);
    expect(log.scrollTop).toBe(0);

    pane.dispose();
  });
});

describe("bounded tail fill", () => {
  function tailPayload({
    messages = [], fromSec = 0, toSec = 0, hasMoreBefore = false, state = "recording",
  } = {}) {
    return {
      v: 1, recordingId: "r1", state, hasChat: true, source: "mock", leadInSec: 0,
      fromSec, toSec, syncOffsetSec: 0, gaps: [], messages,
      hasMoreBefore, hasMoreAfter: false,
    };
  }

  /** Returns each payload in turn, repeating the last one if a test makes more calls. */
  function payloadFetch(payloads) {
    let index = 0;
    return vi.fn(async () => {
      const payload = payloads[Math.min(index, payloads.length - 1)];
      index++;
      return { ok: true, json: async () => payload };
    });
  }

  function row(id, mt) {
    return { ...message, id, mt, text: id, emotes: [] };
  }

  it("fills a fresh pane from the newest tail at the playhead", async () => {
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const older = { ...message, id: "m301", mt: 301, text: "older", emotes: [] };
    const newest = { ...message, id: "m600", mt: 600, text: "newest", emotes: [] };
    const fetch = payloadFetch([
      tailPayload({ messages: [older, newest], fromSec: 301, toSec: 600 }),
    ]);
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, state: "recording" });
    playhead(600);
    await flush();

    const [url] = fetch.mock.calls.at(-1);
    expect(url.searchParams.get("tail")).toBe("true");
    expect(url.searchParams.get("toSec")).toBe("600.000");
    expect(url.searchParams.get("fromSec")).toBeNull();
    expect(url.searchParams.get("limit")).toBe("300");
    expect(url.searchParams.get("syncOffsetSec")).toBe("0.000");
    expect(document.querySelector("[data-message-id='m600']")).not.toBeNull();
    expect(document.querySelector("[data-message-id='m301']")).not.toBeNull();

    pane.dispose();
  });

  it("removes a row the tail stops returning inside its range", async () => {
    vi.useFakeTimers();
    document.body.innerHTML = MARKUP;
    const fetch = payloadFetch([
      tailPayload({ toSec: 0 }),
      tailPayload({
        fromSec: 5,
        toSec: 600,
        messages: [row("m0", 5), row("m1", 10), row("m2", 20), row("m3", 30)],
      }),
      tailPayload({ fromSec: 10, toSec: 600, messages: [row("m1", 10), row("m3", 30)] }),
    ]);
    const pane = createChatPane(document.querySelector("[data-sk-chat]"),
      { fetch });

    await pane.load({ ...VIEW, state: "recording" });
    await vi.advanceTimersByTimeAsync(0);
    playing(600);
    await vi.advanceTimersByTimeAsync(0);
    expect(renderedIds()).toEqual(["m0", "m1", "m2", "m3"]);

    // The next tail still covers m2's time, but no longer returns it: it was deleted.
    await vi.advanceTimersByTimeAsync(500);
    expect(renderedIds()).toEqual(["m0", "m1", "m3"]);

    pane.dispose();
  });

  it("redraws a surviving row in place when its quoted reply is redacted", async () => {
    vi.useFakeTimers();
    document.body.innerHTML = MARKUP;
    const root = document.querySelector("[data-sk-chat]");
    const log = root.querySelector("[data-sk='chat-log']");
    // Rows are 20 px, or 30 px with a quote, in a 40 px viewport. A redacted quote shortens
    // the log, so a following view must land on the new end, not the old one.
    const height = () => [...log.children].reduce(
      (sum, row) => sum + (row.querySelector(".sk-chat-reply") ? 30 : 20), 0);
    let top = 0;
    const end = () => Math.max(height() - 40, 0);
    Object.defineProperty(log, "clientHeight", { configurable: true, get: () => 40 });
    Object.defineProperty(log, "scrollHeight", { configurable: true, get: height });
    Object.defineProperty(log, "scrollTop", {
      configurable: true,
      get: () => top,
      set: (value) => { top = Math.min(Math.max(Math.round(value), 0), end()); },
    });

    const quoted = (text) => ({
      ...row("m1", 10),
      reply: { display: "Bob", login: "bob", text },
    });
    const withReply = (m1) => [row("m0", 1), m1, row("m2", 20)];
    const fetch = payloadFetch([
      tailPayload({ toSec: 0 }),
      tailPayload({ fromSec: 1, toSec: 600, messages: withReply(quoted("the quoted line")) }),
      // A content change while following: the row redraws and the view stays at the end.
      tailPayload({ fromSec: 1, toSec: 600, messages: withReply(quoted("an edited line")) }),
      // The quote was redacted: the same id comes back without it.
      tailPayload({ fromSec: 1, toSec: 600, messages: withReply(row("m1", 10)) }),
    ]);
    const pane = createChatPane(root, { fetch });

    await pane.load({ ...VIEW, state: "recording" });
    await vi.advanceTimersByTimeAsync(0);
    playing(600);
    await vi.advanceTimersByTimeAsync(0);

    const before = document.querySelector("[data-message-id='m1']");
    expect(before.querySelector(".sk-chat-reply").textContent).toBe("↳ Bob: the quoted line");
    expect(log.scrollTop).toBe(end());

    await vi.advanceTimersByTimeAsync(500);

    const edited = document.querySelector("[data-message-id='m1']");
    expect(edited).toBe(before);
    expect(edited.querySelector(".sk-chat-reply").textContent).toBe("↳ Bob: an edited line");
    expect(log.scrollTop).toBe(end());
    expect(document.querySelector("[data-sk='chat-footer']")).toBeNull();

    // A viewer who scrolled away keeps their place through the redraw.
    log.dispatchEvent(new WheelEvent("wheel", { deltaY: -100, bubbles: true }));
    log.scrollTop = 0;
    log.dispatchEvent(new Event("scroll"));
    expect(document.querySelector("[data-sk='chat-footer']")).not.toBeNull();

    await vi.advanceTimersByTimeAsync(500);

    const after = document.querySelector("[data-message-id='m1']");
    expect(after).toBe(before);
    expect(after.querySelector(".sk-chat-reply")).toBeNull();
    expect(after.querySelector(".sk-chat-text").textContent).toBe("m1");
    expect(renderedIds()).toEqual(["m0", "m1", "m2"]);
    expect(log.scrollTop).toBe(0);
    expect(document.querySelector("[data-sk='chat-footer']")).not.toBeNull();
    // One tail per poll: the redraw triggers no refetch or window reset.
    expect(fetch).toHaveBeenCalledTimes(4);

    pane.dispose();
  });

  it("backfills older chat from the tail's oldest row", async () => {
    vi.useFakeTimers();
    document.body.innerHTML = MARKUP;
    const fetch = payloadFetch([
      tailPayload({ toSec: 0 }),
      tailPayload({
        fromSec: 500,
        toSec: 600,
        messages: [row("m500", 500), row("m600", 600)],
        hasMoreBefore: true,
      }),
      tailPayload({ fromSec: 0, toSec: 500 }),
    ]);
    const pane = createChatPane(document.querySelector("[data-sk-chat]"),
      { fetch });

    await pane.load({ ...VIEW, state: "recording" });
    await vi.advanceTimersByTimeAsync(0);
    playing(600);
    await vi.advanceTimersByTimeAsync(0);

    const backfill = fetch.mock.calls.find(([url]) => url.searchParams.get("tail") === null);
    expect(backfill).toBeDefined();
    expect(backfill[0].searchParams.get("fromSec")).toBe("380.000");
    expect(backfill[0].searchParams.get("toSec")).toBe("500.000");

    pane.dispose();
  });

  it("stops backfilling 30 minutes before the tail's oldest row", async () => {
    vi.useFakeTimers();
    document.body.innerHTML = MARKUP;
    const reply = (payload) => ({ ok: true, json: async () => payload });
    const fetch = vi.fn(async (url) => {
      const tail = url.searchParams.get("tail") === "true";
      const to = Number(url.searchParams.get("toSec"));
      if (tail) {
        return reply(to < 10
          ? tailPayload({ state: "complete", toSec: 1 })
          : tailPayload({
            state: "complete",
            fromSec: 4700,
            toSec: 5000,
            messages: [row("m4700", 4700), row("m5000", 5000)],
            hasMoreBefore: true,
          }));
      }
      return reply(tailPayload({
        state: "complete",
        fromSec: Math.max(0, to - 120),
        toSec: to,
        hasMoreBefore: to > 2900,
      }));
    });
    const pane = createChatPane(document.querySelector("[data-sk-chat]"),
      { fetch });

    await pane.load({ ...VIEW });
    await vi.advanceTimersByTimeAsync(0);
    playing(5000);
    await vi.advanceTimersByTimeAsync(2000);

    const chunks = fetch.mock.calls
      .map(([url]) => url.searchParams)
      .filter((params) => params.get("tail") === null);
    expect(chunks.length).toBeGreaterThan(1);
    expect(chunks.every((params) => Number(params.get("toSec")) >= 2900)).toBe(true);
    expect(chunks.every((params) => Number(params.get("fromSec")) >= 2900)).toBe(true);
    expect(chunks.some((params) => params.get("fromSec") === "2900.000")).toBe(true);

    pane.dispose();
  });

  it("does not refetch on every tick before the first live message", async () => {
    vi.useFakeTimers();
    document.body.innerHTML = MARKUP;
    const fetch = payloadFetch([tailPayload({ fromSec: 1, toSec: 1 })]);
    const pane = createChatPane(document.querySelector("[data-sk-chat]"),
      { fetch });

    await pane.load({ ...VIEW, state: "recording" });
    await vi.advanceTimersByTimeAsync(0);
    for (const time of [0.25, 0.5, 0.75]) {
      playing(time);
      await vi.advanceTimersByTimeAsync(0);
    }

    expect(fetch).toHaveBeenCalledTimes(1);

    pane.dispose();
  });

  it("renders an empty tail at the recording end", async () => {
    document.body.innerHTML = MARKUP;
    const fetch = payloadFetch([
      tailPayload({ state: "complete", fromSec: 60, toSec: 60 }),
    ]);
    const pane = createChatPane(document.querySelector("[data-sk-chat]"),
      { fetch });

    await pane.load({ ...VIEW });
    await flush();
    playhead(60);
    await flush();

    const log = document.querySelector("[data-sk='chat-log']");
    expect(log.textContent).toBe("No chat at this point.");
    expect(document.querySelector("[data-sk='chat-notice']").hidden).toBe(true);

    pane.dispose();
  });

  it("keeps loaded rows when a tail reports an unreadable state", async () => {
    vi.useFakeTimers();
    document.body.innerHTML = MARKUP;
    const fetch = payloadFetch([
      tailPayload({ toSec: 0 }),
      tailPayload({ fromSec: 5, toSec: 600, messages: [row("m1", 5)] }),
      tailPayload({ state: "unavailable", fromSec: 0, toSec: 600 }),
    ]);
    const pane = createChatPane(document.querySelector("[data-sk-chat]"),
      { fetch });

    await pane.load({ ...VIEW, state: "recording" });
    await vi.advanceTimersByTimeAsync(0);
    playing(600);
    await vi.advanceTimersByTimeAsync(0);
    expect(renderedIds()).toEqual(["m1"]);

    await vi.advanceTimersByTimeAsync(500);
    expect(renderedIds()).toEqual(["m1"]);

    pane.dispose();
  });

  it("keeps a complete recording's read-ahead as a window query", async () => {
    document.body.innerHTML = MARKUP;
    const fetch = payloadFetch([
      tailPayload({ state: "complete", toSec: 1, messages: [row("m0", 0)] }),
      tailPayload({
        state: "complete",
        fromSec: 0,
        toSec: 130,
        messages: [row("m0", 0), row("m10", 10)],
      }),
    ]);
    const pane = createChatPane(document.querySelector("[data-sk-chat]"),
      { fetch });

    await pane.load({ ...VIEW });
    await flush();
    playhead(10);
    await flush();

    const calls = fetch.mock.calls.map(([url]) => url.searchParams);
    expect(calls[0].get("tail")).toBe("true");
    // At the recording start the tail is at the playhead, not 120 s ahead of it.
    expect(calls[0].get("toSec")).toBe("0.000");
    expect(calls[1].get("tail")).toBeNull();
    expect(calls[1].get("fromSec")).toBe("0.000");
    expect(calls[1].get("toSec")).toBe("130.000");

    pane.dispose();
  });
});
