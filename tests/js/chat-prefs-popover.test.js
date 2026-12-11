import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { boot, dispose } from "../../src/StreamKeepr/wwwroot/js/islands.js";

const componentsCss = readFileSync(
  resolve(import.meta.dirname, "../../src/StreamKeepr/wwwroot/css/components.css"),
  "utf8",
);

const MARKUP = `
  <div id="host">
    <div class="sk-chat-prefs" data-chat-prefs>
      <button type="button" data-chat-prefs-trigger aria-expanded="false" aria-controls="panel"
              aria-label="Chat preferences">Aa</button>
      <div id="panel" data-chat-prefs-panel hidden>
        <button type="button" data-chat-prefs-close aria-label="Close chat preferences">x</button>
        <div data-chat-settings>
          <button type="button" id="reset">Reset</button>
          <input type="range" id="range" />
        </div>
        <a href="/settings#chat" id="link">Chat settings</a>
      </div>
    </div>
    <button type="button" id="outside">Elsewhere</button>
    <div id="inert-area">Nothing focusable</div>
  </div>`;

const mount = async () => {
  document.body.innerHTML = MARKUP;
  const root = document.querySelector("[data-chat-prefs]");
  await boot("chat-prefs", root);
  return {
    root,
    trigger: document.querySelector("[data-chat-prefs-trigger]"),
    panel: document.querySelector("[data-chat-prefs-panel]"),
  };
};

const press = (key, target = document.activeElement ?? document.body, init = {}) => {
  const event = new KeyboardEvent("keydown", { key, bubbles: true, cancelable: true, ...init });
  target.dispatchEvent(event);
  return event;
};

afterEach(() => {
  const root = document.querySelector("[data-chat-prefs]");
  if (root) dispose("chat-prefs", root);
  document.body.innerHTML = "";
});

describe("chat preferences popover", () => {
  it("starts closed and opens from the trigger, focusing the panel's first control", async () => {
    const { trigger, panel } = await mount();
    expect(panel.hidden).toBe(true);

    trigger.click();

    expect(panel.hidden).toBe(false);
    expect(trigger.getAttribute("aria-expanded")).toBe("true");
    expect(document.activeElement.id).toBe("reset");
  });

  it("closes from the trigger again, and from the close control, returning focus to the trigger", async () => {
    const { trigger, panel } = await mount();
    trigger.click();
    trigger.click();
    expect(panel.hidden).toBe(true);
    expect(trigger.getAttribute("aria-expanded")).toBe("false");

    trigger.click();
    document.querySelector("[data-chat-prefs-close]").click();
    expect(panel.hidden).toBe(true);
    expect(document.activeElement).toBe(trigger);
  });

  it("closes on Escape from inside the panel and returns focus to the trigger", async () => {
    const { trigger, panel } = await mount();
    trigger.click();

    const event = press("Escape");

    expect(panel.hidden).toBe(true);
    expect(document.activeElement).toBe(trigger);
    // The chat pane's own Escape handler yields to a handled key.
    expect(event.defaultPrevented).toBe(true);
  });

  it("ignores Escape while closed, held, or modified", async () => {
    const { trigger, panel } = await mount();
    const closedPress = press("Escape", document.body);
    expect(closedPress.defaultPrevented).toBe(false);

    trigger.click();
    press("Escape", document.activeElement, { repeat: true });
    press("Escape", document.activeElement, { shiftKey: true });
    expect(panel.hidden).toBe(false);
  });

  it("closes on a pointer press outside and returns focus to the trigger when focus lands nowhere", async () => {
    const { trigger, panel } = await mount();
    trigger.click();

    // A press on a non-focusable area leaves focus on the body once its default action runs.
    document.querySelector("#inert-area").dispatchEvent(new Event("pointerdown", { bubbles: true }));
    document.activeElement.blur();
    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(panel.hidden).toBe(true);
    expect(trigger.getAttribute("aria-expanded")).toBe("false");
    expect(document.activeElement).toBe(trigger);
  });

  it("keeps the focus a pressed control took when the press closes the panel", async () => {
    const { trigger, panel } = await mount();
    trigger.click();
    const outside = document.querySelector("#outside");

    outside.dispatchEvent(new Event("pointerdown", { bubbles: true }));
    outside.focus();
    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(panel.hidden).toBe(true);
    expect(document.activeElement).toBe(outside);
  });

  it("stays open for presses inside the panel and on the trigger", async () => {
    const { trigger, panel } = await mount();
    trigger.click();

    document.querySelector("#range").dispatchEvent(new Event("pointerdown", { bubbles: true }));
    trigger.dispatchEvent(new Event("pointerdown", { bubbles: true }));

    expect(panel.hidden).toBe(false);
  });

  it("closes when the chat pane closes, without taking focus", async () => {
    const { trigger, panel } = await mount();
    trigger.click();
    document.querySelector("#outside").focus();

    document.dispatchEvent(new CustomEvent("sk:chat", { detail: { available: true, open: false } }));

    expect(panel.hidden).toBe(true);
    expect(trigger.getAttribute("aria-expanded")).toBe("false");
    expect(document.activeElement.id).toBe("outside");
  });

  it("stops listening after dispose", async () => {
    const { root, trigger, panel } = await mount();
    dispose("chat-prefs", root);

    trigger.click();

    expect(panel.hidden).toBe(true);
  });

  it("keeps the fullscreen preferences panel sized to the viewport, untints channel mentions, and disables idle header hits", () => {
    // .sk-chat-head becomes position: absolute (64px, borderless) in fullscreen, so .sk-chat-prefs-panel
    // must size against 100dvh at top: 64px rather than resolving 100% against the 64px header.
    expect(componentsCss).toMatch(
      /\.sk-watch-top:fullscreen\s+\.sk-chat-prefs-panel\s*\{[^}]*top:\s*64px;[^}]*max-height:\s*calc\(100dvh\s*-\s*64px\s*-\s*96px\)/,
    );
    expect(componentsCss).toMatch(
      /\.sk-watch-top:fullscreen\s+\.sk-chat-mention-channel\s*\{[^}]*background:\s*transparent/,
    );
    expect(componentsCss).toMatch(
      /\.sk-watch-top:fullscreen:has\(\.sk-player\.idle\)\s+\.sk-watch-chat:not\(:hover,\s*:focus-within,\s*:has\(\[data-chat-prefs-panel\]:not\(\[hidden\]\)\)\)\s+\.sk-chat-head\s*\{[^}]*opacity:\s*0;[^}]*pointer-events:\s*none/,
    );
  });
});
