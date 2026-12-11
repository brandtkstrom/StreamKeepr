import { afterEach, describe, expect, it, vi } from "vitest";
import {
  back,
  createSettingsExit,
  shouldExit,
} from "../../src/StreamKeepr/Components/Features/Settings/SettingsExit.razor.js";

function press(target, init = {}) {
  const event = new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true, ...init });
  target.dispatchEvent(event);
  return event;
}

function page() {
  return { invokeMethodAsync: vi.fn(() => Promise.resolve()) };
}

describe("SettingsExit.razor.js", () => {
  let exit;

  // The island listens on the document; the root is only the key the registry holds it under.
  function mount(component, root = document.body) {
    exit = createSettingsExit(root, component);
    return exit;
  }

  afterEach(() => {
    exit?.dispose();
    exit = null;
    document.body.innerHTML = "";
  });

  it("exits on Escape from the page", () => {
    const component = page();
    mount(component);

    const event = press(document.body);

    expect(component.invokeMethodAsync).toHaveBeenCalledWith("ExitAsync");
    expect(event.defaultPrevented).toBe(true);
  });

  it("ignores other keys, modifiers, composition and handled events", () => {
    expect(shouldExit(new KeyboardEvent("keydown", { key: "Enter" }), document)).toBe(false);
    expect(shouldExit(new KeyboardEvent("keydown", { key: "Escape", ctrlKey: true }), document)).toBe(false);
    expect(shouldExit(new KeyboardEvent("keydown", { key: "Escape", isComposing: true }), document)).toBe(false);
    // Holding Esc repeats the key; only the first press exits, so history never skips a page.
    expect(shouldExit(new KeyboardEvent("keydown", { key: "Escape", repeat: true }), document)).toBe(false);

    const handled = new KeyboardEvent("keydown", { key: "Escape", cancelable: true });
    handled.preventDefault();
    expect(shouldExit(handled, document)).toBe(false);
  });

  it("leaves Escape to fields, dialogs, menus and open popovers", () => {
    document.body.innerHTML = `
      <input id="field" />
      <div role="dialog"><button id="in-dialog">OK</button></div>`;
    const component = page();
    mount(component);

    press(document.getElementById("field"));
    press(document.getElementById("in-dialog"));
    expect(component.invokeMethodAsync).not.toHaveBeenCalled();

    // An open dialog or menu anywhere owns Escape, even when focus sits outside it.
    press(document.body);
    expect(component.invokeMethodAsync).not.toHaveBeenCalled();

    document.body.innerHTML = `<div class="mud-popover mud-popover-open"><div role="menu"></div></div>`;
    press(document.body);
    expect(component.invokeMethodAsync).not.toHaveBeenCalled();
  });

  it("still exits while only a tooltip is open", () => {
    document.body.innerHTML = `<div class="mud-popover mud-popover-open mud-tooltip">Exit settings (Esc)</div>`;
    const component = page();
    mount(component);

    press(document.body);

    expect(component.invokeMethodAsync).toHaveBeenCalledTimes(1);
  });

  it("handles a failed call when the circuit is gone", async () => {
    const component = { invokeMethodAsync: vi.fn(() => Promise.reject(new Error("circuit closed"))) };
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    mount(component);

    press(document.body);
    await Promise.resolve();
    await Promise.resolve();

    // An unhandled rejection would fail the run; the island reports it instead.
    expect(warn).toHaveBeenCalled();
    warn.mockRestore();
  });

  it("goes back through the document's own history", () => {
    const root = document.createElement("div");
    const history = { back: vi.fn() };
    const backOneEntry = vi.spyOn(root.ownerDocument.defaultView.history, "back").mockImplementation(() => {});

    mount(page(), root);
    exit.back();

    expect(backOneEntry).toHaveBeenCalledTimes(1);
    backOneEntry.mockRestore();
    // `back` stays usable on its own, against any document's history.
    back({ defaultView: { history } });
    expect(history.back).toHaveBeenCalledTimes(1);
  });

  it("uninstalls from the document it was installed on", () => {
    const other = document.implementation.createHTMLDocument("other");
    const component = page();
    mount(component, other.body);

    exit.dispose();
    press(other.body);

    expect(component.invokeMethodAsync).not.toHaveBeenCalled();
  });

  it("stops listening once disposed", () => {
    const component = page();
    mount(component);
    exit.dispose();

    press(document.body);

    expect(component.invokeMethodAsync).not.toHaveBeenCalled();
  });
});
