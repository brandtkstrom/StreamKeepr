// Player keyboard shortcuts (player contract §7). This module only decides which action a
// keydown means; the player runs it. `/` and Esc belong to shortcuts.js and are never claimed.

import { isEditable } from "/js/shortcuts.js";

const LETTERS = {
  k: "toggle-play",
  j: "back-10",
  l: "forward-10",
  m: "mute",
  f: "fullscreen",
  t: "theater",
  i: "stats",
};

// The desktop settings sheet ([data-settings-sheet]) has no overlay, so it blocks the keys only
// while focus is inside it; the player beside it keeps them.
function overlayOpen(doc, target) {
  if (target instanceof Element && target.closest("dialog[open], [role='menu'], [role='dialog'], [data-settings-sheet]")) return true;
  return doc.querySelector("dialog[open], [role='dialog'], [role='menu']:not([hidden])") !== null;
}

/**
 * True when no single-letter app shortcut may act on this key: it was handled, is mid-IME,
 * has a modifier, targets an editable field or the settings sheet, or an overlay is open. The player and the chat
 * pane's C both use it.
 * @param {KeyboardEvent} event
 * @param {Document} [doc]
 */
export function shortcutBlocked(event, doc = document) {
  if (event.defaultPrevented || event.isComposing) return true;
  if (event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return true;
  return isEditable(event.target) || overlayOpen(doc, event.target);
}

/**
 * @param {KeyboardEvent} event
 * @param {Document} [doc]
 * @returns {string | null} the action, or null when the player must leave the key alone
 */
export function playerAction(event, doc = document) {
  if (shortcutBlocked(event, doc)) return null;
  if (event.key === "/" || event.key === "Escape") return null;

  const target = event.target;

  const element = target instanceof Element ? target : null;
  // The phone Chat tab's preferences panel is outside the pane, so it has its own hook.
  if (element?.closest("[data-sk-chat], [data-chat-prefs]")) return null;

  if (event.key === " " || event.key.toLowerCase() === "k") {
    // Native activation wins on buttons and links.
    if (element?.closest("button, a[href], [role='button'], [role='switch']")) return null;
    return "toggle-play";
  }

  if (event.key === "ArrowLeft" || event.key === "ArrowRight") {
    // Sliders handle their own arrows; the drawer's tree keys win inside the library.
    if (element?.closest("[role='slider'], [role='tree'], #sk-drawer")) return null;
    return event.key === "ArrowLeft" ? "back-5" : "forward-5";
  }

  return LETTERS[event.key.toLowerCase()] ?? null;
}
