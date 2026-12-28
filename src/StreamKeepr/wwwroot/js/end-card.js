// The end card (player contract §8a, #490): what the player shows over a recording that has
// ended. It offers the recording up next, counting down when autoplay will start it, or a few
// suggestions from any channel. The server decides which recordings those are; this module draws
// them and owns the countdown. The player says when a recording ended and what stops the count.

export const COUNTDOWN_MS = 10_000;
const TICK_MS = 250;

/** The hooks VideoPlayer.razor renders for the card. */
export const END_CARD_HOOKS = [
  "end-card", "end-heading", "end-count", "end-next", "end-play", "end-cancel", "end-replay",
  "end-suggestions", "end-library", "end-status",
];

/**
 * @param {Record<string, HTMLElement>} el the player's hook elements
 * @param {object} options
 * @param {() => boolean} options.connected whether the circuit can carry a navigation
 * @param {() => boolean} options.interrupted true once the viewer opened something else
 * @param {(recordingId: string, how: { pageLoad: boolean }) => void} options.onHandover the
 *   recording up next is being opened, by loading the page when the circuit cannot carry it
 * @param {() => void} options.onReplay
 * @param {(open: boolean) => void} options.onToggle
 */
export function createEndCard(el, { connected, interrupted, onHandover, onReplay, onToggle }) {
  const doc = el["end-card"].ownerDocument;
  let upNext = null; // { next, suggestions } from the server; null until it has answered
  let open = false;
  let earlierSuggestions = []; // suggestions already on the card when a first recording up next arrived
  let timer = 0;
  let ticker = 0;
  let deadline = 0;

  const counting = () => timer !== 0;

  function follow(event, item, handover) {
    if (event.defaultPrevented || event.button > 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey)
      return;
    stop();
    // The router answers link clicks from a document listener, through the circuit. While that is
    // down the click must not reach it, so the browser loads the page instead.
    const pageLoad = !connected();
    if (pageLoad) event.stopPropagation();
    if (handover) onHandover(item.id, { pageLoad });
  }

  function describe(item) {
    const parts = [];
    if (item.thumbnailUrl) {
      const image = doc.createElement("img");
      image.src = item.thumbnailUrl;
      image.alt = "";
      parts.push(image);
    }
    const text = doc.createElement("span");
    text.className = "text";
    const title = doc.createElement("b");
    title.textContent = item.title;
    const meta = doc.createElement("span");
    meta.className = "meta";
    meta.textContent = `${item.streamer} · ${item.date}`;
    text.append(title, meta);
    parts.push(text);
    return parts;
  }

  function renderCount() {
    const seconds = Math.max(1, Math.ceil((deadline - Date.now()) / 1000));
    const text = counting() ? `Starts in ${seconds} s` : "";
    if (el["end-count"].textContent !== text) el["end-count"].textContent = text;
  }

  function renderCounting() {
    const active = counting();
    const cancel = el["end-cancel"];
    // Cancel goes with the countdown; a viewer who was on it lands on the button beside it.
    if (!active && cancel === doc.activeElement) el["end-play"].focus({ preventScroll: true });
    cancel.hidden = !active;
    el["end-count"].hidden = !active;
    el["end-card"].toggleAttribute("data-counting", active);
    renderCount();
  }

  function render() {
    const next = upNext?.next ?? null;
    const suggestions = next ? earlierSuggestions.filter((item) => item.id !== next.id) : (upNext?.suggestions ?? []);
    el["end-heading"].textContent = next
      ? "Up next"
      : suggestions.length ? "You’re caught up. Watch something else?" : "You’ve seen everything";

    el["end-next"].hidden = !next;
    el["end-play"].hidden = !next;
    if (next) {
      el["end-next"].replaceChildren(...describe(next));
      el["end-play"].href = next.href;
    }

    el["end-suggestions"].hidden = suggestions.length === 0;
    el["end-suggestions"].replaceChildren(...suggestions.map((item) => {
      const link = doc.createElement("a");
      link.href = item.href;
      link.dataset.recordingId = item.id;
      link.append(...describe(item));
      link.addEventListener("click", (event) => follow(event, item, false));
      const row = doc.createElement("li");
      row.append(link);
      return row;
    }));

    el["end-library"].hidden = Boolean(next) || suggestions.length > 0;
    renderCounting();
  }

  function start() {
    clearTimers();
    deadline = Date.now() + COUNTDOWN_MS;
    timer = setTimeout(finish, COUNTDOWN_MS);
    ticker = setInterval(() => {
      if (interrupted()) stop();
      else renderCount();
    }, TICK_MS);
  }

  function clearTimers() {
    clearTimeout(timer);
    clearInterval(ticker);
    timer = 0;
    ticker = 0;
  }

  function stop() {
    if (!counting()) return;
    clearTimers();
    renderCounting();
  }

  function finish() {
    const blocked = interrupted() || !connected();
    stop();
    // The link itself is followed, so the handover is ordinary navigation with a history entry.
    if (!blocked) el["end-play"].click();
  }

  function announce() {
    const next = upNext?.next;
    el["end-status"].textContent = next
      ? `Up next: ${next.title}.${counting() ? ` Starts in ${COUNTDOWN_MS / 1000} seconds.` : ""}`
      : el["end-heading"].textContent;
  }

  function close() {
    clearTimers();
    earlierSuggestions = [];
    el["end-status"].textContent = "";
    if (!open) return;
    open = false;
    el["end-card"].hidden = true;
    renderCounting();
    onToggle(false);
  }

  const listeners = new AbortController();
  const on = (name, handler) => el[name].addEventListener("click", handler, { signal: listeners.signal });
  on("end-play", (event) => follow(event, upNext?.next, true));
  on("end-library", (event) => {
    if (!connected()) event.stopPropagation();
  });
  on("end-cancel", stop);
  on("end-replay", onReplay);

  return {
    isOpen: () => open,

    /** The server's answer for the open recording; it can change while the card is showing. */
    setUpNext(value) {
      const before = upNext;
      upNext = value ?? null;
      if (!open) return;
      if (!upNext) {
        close();
        return;
      }

      const was = before?.next?.id;
      const is = upNext.next?.id;
      // Newer than what the viewer was offered: it leads the card, above what was there, and
      // never starts by itself.
      if (!was && is) earlierSuggestions = before?.suggestions ?? [];
      else if (!is) earlierSuggestions = [];
      const restart = counting() && is !== was;
      if (restart) {
        if (is) start();
        else clearTimers();
      }
      render();
      if (is !== was) announce();
    },

    /** The open recording ended. `countdown` is false when autoplay may not move on by itself. */
    show({ countdown }) {
      if (!upNext) return;
      open = true;
      earlierSuggestions = [];
      if (countdown && upNext.next && !interrupted()) start();
      el["end-card"].hidden = false;
      render();
      announce();
      onToggle(true);
    },

    /** Leaves the card as a suggestion. */
    stop,
    close,

    dispose() {
      close();
      listeners.abort();
    },
  };
}
