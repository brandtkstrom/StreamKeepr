// The Chat settings sliders' readouts (design system: ChatSettings). While a thumb moves, the
// browser repaints the readout, the fill and aria-valuetext on `input`, so nothing crosses the
// circuit per step (frontend foundation contract §11). It only paints: the value is never stored,
// snapped or clamped here. `change` stays with the component, which saves it and renders the
// same text, and C# owns the bounds, which arrive as the range's own min/max.
//
// A slider opts in with data-chat-slider="offset" (Chat sync: "+1.5 s", fill from the centre) or
// "percent" (Chat font size: "115%", fill from the left). Its readout is the
// [data-chat-slider-value] in the same [data-chat-slider-group].
//
// The font size slider also sets --sk-chat-font-scale on the section's [data-chat-preview].
//
// The text rules below repeat ChatSettings.FormatOffset, ValueText, FormatScale and
// ScaleValueText, and the fill repeats FillStyle and ScaleFillStyle; C# is the source of truth.

import { register } from "/js/islands.js";

const GROUP = "[data-chat-slider-group]";

/** The readout: "+1.5 s", "−3.0 s" (a true minus sign) or "0.0 s". */
export function formatOffset(value) {
  const sign = value > 0 ? "+" : value < 0 ? "−" : "";
  return `${sign}${Math.abs(value).toFixed(1)} s`;
}

/** aria-valuetext for the offset: "1.5 seconds later", "3 seconds earlier", "0 seconds". */
export function offsetText(value) {
  const size = Math.abs(value);
  const unit = size === 1 ? "second" : "seconds";
  if (size === 0) return `0 ${unit}`;
  return `${size} ${unit} ${value > 0 ? "later" : "earlier"}`;
}

/** The fill's two 0–1 positions along the track. */
export function fillRange(kind, value, min, max) {
  const at = max > min ? (value - min) / (max - min) : 0;
  return kind === "offset" ? [Math.min(at, 0.5), Math.max(at, 0.5)] : [0, at];
}

/** Repaints one slider's readout, fill and aria-valuetext from its current value. */
export function paint(range) {
  const kind = range.dataset.chatSlider;
  const value = Number(range.value);
  if (!Number.isFinite(value) || (kind !== "offset" && kind !== "percent")) return;

  const [lo, hi] = fillRange(kind, value, Number(range.min), Number(range.max));
  range.style.setProperty("--sk-sync-lo", String(lo));
  range.style.setProperty("--sk-sync-hi", String(hi));
  range.setAttribute("aria-valuetext", kind === "offset" ? offsetText(value) : `${value} percent`);

  // The live preview follows the font size mid-drag, with the variable ChatSettings.PreviewStyle sets.
  if (kind === "percent")
    range.closest("[data-chat-settings]")?.querySelector("[data-chat-preview]")
      ?.style.setProperty("--sk-chat-font-scale", String(value));

  const readout = range.closest(GROUP)?.querySelector("[data-chat-slider-value]");
  if (!readout) return;
  // Set the existing text node, not the element's children, so Blazor's own text patch still finds it.
  const text = kind === "offset" ? formatOffset(value) : `${value}%`;
  if (readout.firstChild) readout.firstChild.nodeValue = text;
  else readout.textContent = text;
  if (kind === "offset") readout.dataset.zero = value === 0 ? "true" : "false";
}

// The Settings page and the chat pane's preferences popover can each render ChatSettings, so
// the one `input` listener sits on the document and each island counts as an entry. It scopes
// every paint to the slider's own [data-chat-settings] section.
let entries = 0;

function onInput(event) {
  if (event.target instanceof HTMLInputElement && event.target.matches("[data-chat-slider]"))
    paint(event.target);
}

/**
 * One delegated `input` listener, shared by every ChatSettings on the page and surviving Reset.
 * The listener is document-scoped, so `root` is only the key the registry holds the island under.
 */
export function createChatSettings(root) {
  const doc = root.ownerDocument;
  if (entries++ === 0) doc.addEventListener("input", onInput);

  return {
    dispose() {
      if (entries > 0 && --entries === 0) doc.removeEventListener("input", onInput);
    },
  };
}

// ----- Blazor entry point (the registry owns the instance) -----

register("chat-settings", createChatSettings);
