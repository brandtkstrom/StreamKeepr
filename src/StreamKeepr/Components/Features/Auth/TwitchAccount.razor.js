// Connecting feedback for the top-bar "Connect with Twitch" link. The link is a full-page
// navigation to the OAuth endpoint and works without this module; a click only shows that
// Twitch is on its way. One delegated listener covers every render of the link.
// TwitchConnectLabel.razor renders the link's icon ([data-twitch-icon]) and label (.lbl).
// The listener is document-scoped, so the island's root is only the key the registry holds it under.

import { register } from "/js/islands.js";

const CONNECT = "[data-twitch-connect]";

const BUSY_LABEL = "Waiting for Twitch…";

// The icon and label each busy link showed, put back as they were when it resets.
const idle = new WeakMap();

export function showConnecting(link) {
  if (link.getAttribute("aria-busy") === "true") return;
  link.setAttribute("aria-busy", "true");
  const spinner = document.createElement("span");
  spinner.className = "sk-spin";
  spinner.dataset.spinner = "";
  spinner.setAttribute("aria-hidden", "true");
  const icon = link.querySelector("[data-twitch-icon]");
  const label = link.querySelector(".lbl");
  idle.set(link, { icon, label: label?.textContent });
  icon?.replaceWith(spinner);
  if (label) label.textContent = BUSY_LABEL;
}

export function resetConnecting(link) {
  if (link.getAttribute("aria-busy") !== "true") return;
  link.removeAttribute("aria-busy");
  const saved = idle.get(link);
  idle.delete(link);
  const spinner = link.querySelector("[data-spinner]");
  if (saved?.icon) spinner?.replaceWith(saved.icon);
  else spinner?.remove();
  const label = link.querySelector(".lbl");
  if (label && saved?.label !== undefined) label.textContent = saved.label;
}

function onClick(event) {
  if (event.defaultPrevented || event.button > 0 || event.metaKey || event.ctrlKey || event.shiftKey) return;
  const link = event.target instanceof Element ? event.target.closest(CONNECT) : null;
  if (link) showConnecting(link);
}

// Disconnect is a MudMenuItem, which cannot be a submit button; submit the antiforgery form
// it names instead, exactly as the button would.
export function submitForm(id, doc = document) {
  const form = doc.getElementById(id);
  if (form instanceof HTMLFormElement) form.requestSubmit();
}

/**
 * The account control. Blazor calls `submitForm` for Disconnect; the module registers the rest.
 */
export function createTwitchAccount(root) {
  const doc = root.ownerDocument;
  const win = doc.defaultView;

  // Back from Twitch through the back/forward cache: the link must not stay "waiting".
  const onPageShow = (event) => {
    if (event.persisted) doc.querySelectorAll(CONNECT).forEach(resetConnecting);
  };

  doc.addEventListener("click", onClick);
  win?.addEventListener("pageshow", onPageShow);

  return {
    submitForm: (id) => submitForm(id, doc),
    dispose() {
      doc.removeEventListener("click", onClick);
      win?.removeEventListener("pageshow", onPageShow);
    },
  };
}

// ----- Blazor entry point (one account control per page; the registry owns the instance) -----

register("twitch", createTwitchAccount);
