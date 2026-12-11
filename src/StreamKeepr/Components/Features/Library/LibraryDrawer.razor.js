// Focus for the drawer's sort menu. MudMenu renders its items in the popover provider a frame or
// two after it opens, and leaves focus on its trigger after a pointer open, so the first Escape
// would only move focus into the list. Focusing the current choice on open follows the
// menu-button pattern: one Escape closes the menu and returns focus to the trigger. The no-match
// state uses the same helper to hand focus on once its button has gone.
import { register } from "/js/islands.js";
import {
  armRowCollapse as armRowCollapseIn,
  disarmRowCollapse as disarmRowCollapseIn,
  dispose as disposeKeys,
  focusAfterDelete as focusRowAfterDelete,
  init as initKeys,
  scrollCurrentIntoView as scrollCurrentIntoViewIn,
  scrollToTop as scrollToTopIn,
} from "/js/library-keys.js";

/**
 * Focuses the first element matching `selector` once it exists.
 * @returns {Promise<boolean>} whether it was focused within `maxFrames` animation frames.
 */
export function focusWhenPresent(selector, doc = document, maxFrames = 30) {
  return new Promise((resolve) => {
    let frame = 0;
    const attempt = () => {
      const element = doc.querySelector(selector);
      if (element) {
        element.focus();
        resolve(true);
        return;
      }

      if (frame++ >= maxFrames) {
        resolve(false);
        return;
      }

      doc.defaultView.requestAnimationFrame(attempt);
    };

    attempt();
  });
}

// The selectors the drawer focuses live outside the island's root: the sort menu renders in the
// popover provider and the no-match button in the drawer's own body, so the verb stays
// document-wide, as it was before the registry owned the drawer.
// The island's root is the options list, which is the element the key handling is scoped to, so
// the drawer owns both the list's focus and its keys. Blazor names verbs, never a second module.
register("library-drawer", (root) => {
  initKeys(root);
  return {
    focus(selector) {
      return focusWhenPresent(selector);
    },
    scrollToTop() {
      scrollToTopIn(root);
    },
    scrollCurrentIntoView() {
      scrollCurrentIntoViewIn(root);
    },
    focusAfterDelete(index, recordingId) {
      focusRowAfterDelete(root, index, recordingId);
    },
    armRowCollapse(recordingId) {
      armRowCollapseIn(root, recordingId);
    },
    disarmRowCollapse() {
      disarmRowCollapseIn(root);
    },
    dispose() {
      disposeKeys(root);
    },
  };
});
