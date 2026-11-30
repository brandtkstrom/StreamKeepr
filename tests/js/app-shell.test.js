import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import * as shell from "../../src/StreamKeepr/Components/Layout/AppShell.razor.js";

// The shell AppShell.razor renders, reduced to what the drawer's focus handling reads.
function makeShell() {
  document.body.innerHTML = `
    <div data-shell>
      <header><button id="library">Library</button><input id="search" type="search"></header>
      <nav id="sk-drawer"><button id="row">Row</button></nav>
      <main></main>
    </div>`;
  return {
    library: document.getElementById("library"),
    search: document.getElementById("search"),
    row: document.getElementById("row"),
  };
}

describe("AppShell.razor.js temporary drawer focus", () => {
  let elements;

  beforeEach(() => {
    elements = makeShell();
    shell.init({ invokeMethodAsync: () => Promise.resolve() });
  });

  afterEach(() => {
    shell.dispose();
    document.body.replaceChildren();
  });

  it("moves focus into the drawer on open and back to the trigger on close", () => {
    elements.library.focus();

    shell.setModalDrawer(true);
    expect(document.activeElement).toBe(elements.row);

    shell.setModalDrawer(false);
    expect(document.activeElement).toBe(elements.library);
  });

  it("focuses the drawer's marked initial control instead of its first tab stop", () => {
    elements.library.focus();
    const marked = document.createElement("a");
    marked.href = "/r/1";
    marked.setAttribute("data-drawer-autofocus", "");
    document.getElementById("sk-drawer").prepend(marked);

    shell.setModalDrawer(true);

    expect(document.activeElement).toBe(marked);
  });

  it("focuses the library search field when the shell asks for search", () => {
    const input = document.createElement("input");
    input.type = "search";
    input.setAttribute("data-search-input", "");
    document.getElementById("sk-drawer").append(input);

    shell.focusSearch();

    expect(document.activeElement).toBe(input);
  });

  it("leaves focus alone on open when it is already in the drawer", () => {
    // → on a rail avatar opens the library, and library-keys.js has moved focus to the channel's
    // first recording; the open must not pull it back to the drawer's first control.
    document.getElementById("sk-drawer").insertAdjacentHTML("beforeend", "<a id='recording' href='/r/1'>Recording</a>");
    const recording = document.getElementById("recording");
    recording.focus();

    shell.setModalDrawer(true);

    expect(document.activeElement).toBe(recording);
  });

  it("returns focus when it was lost with the drawer", () => {
    elements.library.focus();
    shell.setModalDrawer(true);
    elements.row.blur();

    shell.setModalDrawer(false);

    expect(document.activeElement).toBe(elements.library);
  });

  it("leaves focus alone when a drawer action already moved it outside", () => {
    // Clear search focuses the search field as its navigation closes the drawer.
    elements.library.focus();
    shell.setModalDrawer(true);
    elements.search.focus();

    shell.setModalDrawer(false);

    expect(document.activeElement).toBe(elements.search);
  });
});

describe("AppShell.razor.js library over the page (Md and up)", () => {
  let calls;
  let elements;

  beforeEach(() => {
    elements = makeShell();
    // The drawer frame MudDrawer renders around the nav, and the menu button.
    const frame = document.createElement("aside");
    frame.className = "sk-drawer-frame";
    document.querySelector("[data-shell]").append(frame);
    frame.append(document.getElementById("sk-drawer"));
    elements.library.setAttribute("data-drawer-toggle", "");
    calls = [];
    shell.init({ invokeMethodAsync: (name) => { calls.push(name); return Promise.resolve(); } });
  });

  afterEach(() => {
    shell.dispose();
    document.body.replaceChildren();
  });

  const press = (target) => target.dispatchEvent(new MouseEvent("pointerdown", { bubbles: true }));

  it("closes on a press outside it, but not inside it, on the menu button, the search trigger, or in a popover", () => {
    shell.setModalDrawer(true, false);
    const popover = document.createElement("div");
    popover.className = "mud-popover";
    document.body.append(popover);
    const search = document.createElement("button");
    search.setAttribute("data-library-search", "");
    document.querySelector("header").append(search);

    press(elements.row);
    press(elements.library);
    press(search);
    press(popover);
    expect(calls).toEqual([]);

    press(document.querySelector("main"));
    expect(calls).toEqual(["CloseModalDrawer"]);
  });

  it("closes on a press elsewhere on the app bar, such as Settings", () => {
    shell.setModalDrawer(true, false);
    const settings = document.createElement("a");
    document.querySelector("header").append(settings);

    press(settings);
    expect(calls).toEqual(["CloseModalDrawer"]);
  });

  it("stays open behind a dialog when Escape closes the dialog", () => {
    shell.setModalDrawer(true, false);
    const dialog = document.createElement("div");
    dialog.className = "mud-dialog-container";
    const cancel = document.createElement("button");
    dialog.append(cancel);
    document.body.append(dialog);
    cancel.focus();

    cancel.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true }));
    // The dialog's own handler may move focus to the body before the event reaches the shell.
    document.body.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true }));
    expect(calls).toEqual([]);
  });

  it("closes on Escape and does not trap Tab", () => {
    shell.setModalDrawer(true, false);
    elements.row.focus();

    const tab = new KeyboardEvent("keydown", { key: "Tab", bubbles: true, cancelable: true });
    document.dispatchEvent(tab);
    expect(tab.defaultPrevented).toBe(false);

    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true }));
    expect(calls).toEqual(["CloseModalDrawer"]);
  });

  it("leaves outside presses alone while the phone's drawer is modal", () => {
    shell.setModalDrawer(true, true);
    press(document.querySelector("main"));
    expect(calls).toEqual([]);
  });
});
