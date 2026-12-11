// App-bar search: debounces typing so the circuit sees one query per pause, never one per
// keystroke. shortcuts.js asks for an immediate clear with an `sk:search-clear` event.
import { callDotNet } from "/js/circuit.js";
import { register } from "/js/islands.js";

export const DEBOUNCE_MS = 250;

/**
 * Attaches the field's debounce and its clear/Enter shortcuts; the returned instance is the
 * island's verb list. The field is the island's root, so nothing here outlives it.
 * @param {HTMLInputElement | null} input the search field.
 * @param {object} dotNetRef the component reference `Search` is invoked on.
 */
export function createSearchField(input, dotNetRef) {
  if (!input) return undefined;

  let timer = 0;

  const send = (value) => {
    clearTimeout(timer);
    timer = 0;
    void callDotNet(dotNetRef, "Search", value).catch(() => {});
  };

  const onInput = () => {
    clearTimeout(timer);
    timer = setTimeout(() => send(input.value.trim()), DEBOUNCE_MS);
  };

  const onKeyDown = (event) => {
    if (event.key === "Enter") {
      event.preventDefault();
      send(input.value.trim());
    }
  };

  const onClear = () => {
    input.value = "";
    send("");
  };

  input.addEventListener("input", onInput);
  input.addEventListener("keydown", onKeyDown);
  input.addEventListener("sk:search-clear", onClear);
  input.dataset.skReady = "";

  return {
    // Mirrors the URL into the field (back/forward, chips) without fighting the user's typing.
    setValue(value) {
      if (input.value.trim() === (value ?? "")) return;
      input.value = value ?? "";
    },

    dispose() {
      clearTimeout(timer);
      input.removeEventListener("input", onInput);
      input.removeEventListener("keydown", onKeyDown);
      input.removeEventListener("sk:search-clear", onClear);
      delete input.dataset.skReady;
    },
  };
}

register("search", createSearchField);
