// Collocated shell module: app-bar scroll state, focus handling for the temporary library
// drawer below 960px, and the non-modal paused-updates/retry bridge. AppShell.razor owns the
// drawer's open state; this module only moves focus and reports Escape. The selectors below
// mirror AppShell.razor: [data-shell], its <main> and <header>, and AppShell.DrawerId.
import { callDotNet } from "/js/circuit.js";
import { register } from "/js/islands.js";

let dotNetRef = null;
let shell = null;
let main = null;
let appBar = null;
let drawer = null;
let modalOpen = false;
// Below 960px the open library is modal (focus is trapped); Md and up it lies over the page and
// a click outside it closes it instead.
let trapFocus = true;
let lastFocus = null;

function onScroll() {
  appBar?.classList.toggle("scrolled", (main?.scrollTop ?? 0) > 0);
}

// The drawer's tab stops: library rows are one roving stop (tabindex="-1" on the rest), and
// rows in a collapsed group are not rendered visible, so neither counts as a trap end.
function focusableElements() {
  if (!drawer) return [];
  return Array.from(
    drawer.querySelectorAll(
      'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]',
    ),
  ).filter(
    (element) =>
      element.getAttribute("tabindex") !== "-1" &&
      element.checkVisibility?.({ visibilityProperty: true }) !== false,
  );
}

// Called by AppShell after it renders the library open or closed.
function setModalDrawer(open, modal = true) {
  trapFocus = modal;
  if (open === modalOpen) return;
  modalOpen = open;

  if (open) {
    const active = document.activeElement;
    lastFocus = active instanceof HTMLElement ? active : null;
    // Opened from inside the drawer (→ on a rail avatar, which library-keys.js follows into
    // the channel's recordings), focus is already where the viewer asked for it. This call
    // lands a render later, so moving focus here would undo that move.
    if (!drawer?.contains(active)) {
      const initial = drawer?.querySelector("[data-drawer-autofocus]");
      (initial ?? focusableElements()[0])?.focus();
    }
  } else {
    // Give focus back only if it is still in the drawer or was lost with it. A drawer action
    // that closes the drawer may already have moved focus on (Clear search focuses the search
    // field); taking it back would depend on which of the two happened first.
    const active = document.activeElement;
    const stranded = !active || active === document.body || drawer?.contains(active);
    if (stranded && lastFocus instanceof HTMLElement && lastFocus.isConnected) lastFocus.focus();
    lastFocus = null;
  }
}

function onKeyDown(event) {
  if (!modalOpen) return;

  if (event.key === "Escape") {
    // An open menu, popover or dialog (a row's Delete) takes its own Escape first, and the
    // library stays open behind a dialog.
    const target = event.target instanceof Element ? event.target : null;
    if (
      event.defaultPrevented ||
      target?.closest("[role='menu'], .mud-popover, .mud-dialog-container") ||
      document.querySelector(".mud-dialog-container")
    )
      return;
    event.preventDefault();
    void callDotNet(dotNetRef, "CloseModalDrawer")
      .catch((error) => console.warn("Stream Keepr: could not close the library drawer.", error));
    return;
  }

  if (event.key !== "Tab" || !trapFocus) return;

  const items = focusableElements();
  if (items.length === 0) return;

  const first = items[0];
  const last = items[items.length - 1];
  const inside = drawer?.contains(document.activeElement);
  if (event.shiftKey && (document.activeElement === first || !inside)) {
    event.preventDefault();
    last.focus();
  } else if (!event.shiftKey && (document.activeElement === last || !inside)) {
    event.preventDefault();
    first.focus();
  }
}

// Md and up the open library closes on a press outside it, the rest of the app bar included.
// Not outside: the library toggle, which closes it itself; the search and tally buttons, which
// open or filter it; and MudBlazor's popovers and dialogs, which live outside the drawer but
// belong to what is open.
const INSIDE_LIBRARY =
  ".sk-drawer-frame, [data-drawer-toggle], [data-library-search], [data-recording-tally], .mud-popover, .mud-dialog-container";

function onPointerDown(event) {
  if (!modalOpen || trapFocus || !dotNetRef) return;
  const target = event.target instanceof Element ? event.target : null;
  if (!target || target.closest(INSIDE_LIBRARY)) return;
  void callDotNet(dotNetRef, "CloseModalDrawer")
    .catch((error) => console.warn("Stream Keepr: could not close the library.", error));
}

function onReconnectState(event) {
  const state = event.detail?.state;
  // Mirrors HARD_LOSS in reconnect.js: only a hard circuit loss opens the reconnect modal.
  const modalVisible =
    state === "paused" || state === "failed" || state === "resume-failed";
  void callDotNet(dotNetRef, "SetReconnectModalVisible", modalVisible)
    .catch(() => {});
}

function onUpdatesPaused(event) {
  void callDotNet(dotNetRef, "SetUpdatesPaused", Boolean(event.detail))
    .catch(() => {});
}

// The app-bar search shortcut opens the drawer from Blazor; this puts the caret in its field
// once the render that opened it has landed.
function focusSearch() {
  const input = drawer?.querySelector("[data-search-input]");
  if (!(input instanceof HTMLElement)) return;
  input.focus();
  input.select?.();
}

export function init(reference) {
  dotNetRef = reference;
  shell = document.querySelector("[data-shell]");
  main = shell?.querySelector("main");
  appBar = shell?.querySelector("header");
  drawer = shell?.querySelector("#sk-drawer");

  main?.addEventListener("scroll", onScroll, { passive: true });
  onScroll();
  document.addEventListener("keydown", onKeyDown);
  document.addEventListener("pointerdown", onPointerDown, true);

  document
    .getElementById("components-reconnect-modal")
    ?.addEventListener("components-reconnect-state-changed", onReconnectState);

  // F8-T4/library code can dispatch `sk:updates-paused` to show the note.
  window.addEventListener("sk:updates-paused", onUpdatesPaused);
}

export function dispose() {
  main?.removeEventListener("scroll", onScroll);
  document.removeEventListener("keydown", onKeyDown);
  document.removeEventListener("pointerdown", onPointerDown, true);
  document
    .getElementById("components-reconnect-modal")
    ?.removeEventListener("components-reconnect-state-changed", onReconnectState);
  window.removeEventListener("sk:updates-paused", onUpdatesPaused);

  modalOpen = false;
  lastFocus = null;
  dotNetRef = null;
  shell = null;
  main = null;
  appBar = null;
  drawer = null;
}

export { focusSearch, setModalDrawer };

// The shell is document-scoped rather than element-scoped: one shell per page, and its listeners
// live on the document. The element Blazor boots it with is the shell root, used only as the key
// the registry holds it under, so a second boot replaces the first instead of stacking listeners.
register(
  "shell",
  (root, self) => {
    init(self);
    return {
      focusSearch,
      setModalDrawer,
      dispose,
    };
  },
);
