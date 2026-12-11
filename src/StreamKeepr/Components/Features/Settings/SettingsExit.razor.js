// The Settings page's exit (design system: SettingsPage, Keyboard). Esc exits unless something
// else already owns it: a field being typed in, a dialog, a menu or another open popover. An
// open tooltip owns nothing, so it never blocks the exit. A held key repeats; only the first
// press counts, so history never skips a page.
import { callDotNet } from "/js/circuit.js";
import { register } from "/js/islands.js";
import { isEditable } from "/js/shortcuts.js";

const OVERLAY = "dialog[open], [role='dialog'], [role='menu'], .mud-overlay, .mud-popover-open:not(.mud-tooltip)";

/** Whether `event` should exit Settings, given what is open in `doc`. */
export function shouldExit(event, doc = document) {
  if (event.key !== "Escape" || event.repeat || event.defaultPrevented || event.isComposing) return false;
  if (event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return false;

  const target = event.target;
  if (isEditable(target)) return false;
  if (target instanceof Element && target.closest(OVERLAY)) return false;
  return doc.querySelector(OVERLAY) === null;
}

/**
 * The Settings exit. `component` is the page's DotNetObjectReference; Escape calls its
 * `ExitAsync`. One Settings page at a time: the registry disposes this island before booting it
 * again, so a re-render never leaves two listeners on the document. The listener is
 * document-scoped, so `root` is only the key the registry holds the island under.
 */
export function createSettingsExit(root, component) {
  const doc = root.ownerDocument;
  const listener = (event) => {
    if (!shouldExit(event, doc)) return;
    event.preventDefault();
    void callDotNet(component, "ExitAsync")
      .catch((error) => console.warn("Stream Keepr: could not exit Settings.", error));
  };
  doc.addEventListener("keydown", listener);

  return {
    back: () => back(doc),
    dispose: () => doc.removeEventListener("keydown", listener),
  };
}

/** Goes back one entry in the document's browser history. */
export function back(doc = document) {
  doc.defaultView.history.back();
}

// ----- Blazor entry point (the registry owns the instance) -----

register("settings-exit", (root, component) => createSettingsExit(root, component));
