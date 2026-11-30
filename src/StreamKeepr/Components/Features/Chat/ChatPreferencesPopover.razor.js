// The chat-preferences popover (design system: ChatPane, ChatSettings). Blazor renders the
// trigger and the panel once; this module only toggles the panel's `hidden` attribute, so the
// ChatSettings inside keeps its Blazor state and the chat pane's JS-owned log is never touched.
// It owns open/close, focus (first control on open, the trigger on close), Escape, and an
// outside press. The panel carries no role="dialog": player-keys.js and ChatPane.razor.js treat
// any dialog in the document as owning the keyboard, even a hidden one.

const roots = new WeakMap();

/** Wires one popover root (`[data-chat-prefs]`). Calling it again for the same root does nothing. */
export function init(root) {
  if (roots.has(root)) return;

  const doc = root.ownerDocument;
  const trigger = root.querySelector("[data-chat-prefs-trigger]");
  const panel = root.querySelector("[data-chat-prefs-panel]");
  if (!trigger || !panel) return;

  const listeners = new AbortController();
  const { signal } = listeners;
  const isOpen = () => !panel.hidden;

  const setOpen = (open) => {
    panel.hidden = !open;
    trigger.setAttribute("aria-expanded", open ? "true" : "false");
  };

  const open = () => {
    setOpen(true);
    const first = panel.querySelector("[data-chat-settings] :is(button, input, select, a[href])") ??
      panel.querySelector("button, input, select, a[href]");
    first?.focus();
  };

  const close = ({ returnFocus = true } = {}) => {
    if (!isOpen()) return;
    setOpen(false);
    if (returnFocus) trigger.focus();
  };

  trigger.addEventListener("click", () => (isOpen() ? close() : open()), { signal });
  for (const button of panel.querySelectorAll("[data-chat-prefs-close]")) {
    button.addEventListener("click", () => close(), { signal });
  }

  doc.addEventListener("keydown", (event) => {
    if (event.key !== "Escape" || !isOpen()) return;
    if (event.repeat || event.isComposing || event.defaultPrevented) return;
    if (event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return;
    // The panel is the topmost layer: it takes this Escape, so the chat pane does not also close.
    event.preventDefault();
    close();
  }, { signal });

  doc.addEventListener("pointerdown", (event) => {
    if (!isOpen()) return;
    const target = event.target;
    if (target instanceof Node && (panel.contains(target) || trigger.contains(target))) return;
    // The press itself then moves focus (to a control that takes it, or off to the body), and
    // that happens after this handler. Give focus back to the trigger only when it lands
    // nowhere, so a press on another control keeps the focus it asked for.
    close({ returnFocus: false });
    setTimeout(() => {
      const active = doc.activeElement;
      if (!active || active === doc.body) trigger.focus();
    }, 0);
  }, { signal, capture: true });

  // A closed chat pane hides the trigger and panel with it; do not come back open.
  doc.addEventListener("sk:chat", (event) => {
    if (event.detail?.open === false) close({ returnFocus: false });
  }, { signal });

  roots.set(root, listeners);
}

/** Removes the listeners `init` added. */
export function dispose(root) {
  roots.get(root)?.abort();
  roots.delete(root);
}
