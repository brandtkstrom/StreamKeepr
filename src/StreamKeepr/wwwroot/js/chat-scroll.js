// Chat replay following and scroll state: whether the log follows the playhead, the glide to the
// newest row, the near-bottom rule, the footer and its unseen count, the scrollbar reveal, and
// the viewer's scroll intent. ChatPane.razor.js owns the log's rows and tells this module when
// they changed; the module reads the log's scroll metrics and performs the scroll, and paints only
// the log's `data-scrollbar` and the footer. It never fetches and never creates rows. The pane's
// behaviour contract is docs/frontend-foundation-contract.md.

// The glide to the newest row is a critically damped spring on the distance left. Rows that
// arrive mid-glide add distance without resetting its speed, so busy chat flows on instead of
// stopping and starting with every batch, as a restarted native smooth scroll does. Higher
// settles sooner; 12 per second settles in about 0.4 s.
const GLIDE_RATE = 12;
// The longest frame the glide integrates; a longer one (a throttled tab) counts as this.
const GLIDE_MAX_STEP_SEC = 0.05;
// A viewer's scroll intent reveals the log's scrollbar for this long, long enough to cover a
// wheel or touch gesture and short enough not to linger. While chat stays behind it is shown
// anyway, so only an intent that does not move the log depends on this countdown.
const SCROLLBAR_IDLE_MS = 800;
// A log left behind while playback runs returns to the playhead after this long without the
// viewer's interaction. Hovering the pane or focus inside it counts as interaction for as long as
// it lasts, as on Twitch, so a viewer reading scrollback is not pulled away mid-message.
const IDLE_RESYNC_MS = 5000;
// A scroll event this soon after the viewer's own input is theirs (wheel momentum, a key repeat);
// a later one moved by layout (rows pruned or growing, anchoring, clamping) and must not stop
// following.
const INPUT_WINDOW_MS = 1000;
// Closer to the end than this counts as at the newest row.
const NEAR_BOTTOM_PX = 24;
// Keys that scroll the log towards older chat; they hand scrolling back to the viewer.
const SCROLL_UP_KEYS = new Set(["ArrowUp", "PageUp", "Home"]);
const INTENT_EVENTS = ["wheel", "touchmove", "pointerdown", "keydown"];
// Input that can scroll the log, in either direction; it marks the next scroll events as the viewer's.
const INPUT_EVENTS = ["wheel", "touchstart", "touchmove", "pointerdown", "keydown"];

/**
 * @param {object} parts
 * @param {HTMLElement | null} parts.log The scroll surface; its rows belong to the pane.
 * @param {HTMLElement | null} [parts.footer] Holds the jump control; kept out of the DOM while following.
 * @param {HTMLElement | null} [parts.jump] The Jump to current time button.
 * @param {HTMLElement | null} [parts.host] Where the footer returns to when the viewer falls behind.
 * @param {() => boolean} [parts.canJump] Whether there is a current position to jump to; false for
 *   an unavailable or not-yet-captured chat, which shows no footer.
 * @param {() => void} [parts.onIdle] Returns the log to the playhead after IDLE_RESYNC_MS without
 *   interaction while playing; the pane resyncs its chat too. Defaults to the jump alone.
 * @param {boolean} [parts.smoothScroll=true] Whether newly appended rows glide while following;
 *   OS reduced motion still forces instant scrolling regardless of this preference.
 */
export function createChatScroll({
  log,
  footer = null,
  jump = null,
  host = null,
  canJump = () => true,
  onIdle = null,
  smoothScroll: initialSmoothScroll = true,
}) {
  const listeners = new AbortController();
  const on = (target, type, handler, options = {}) =>
    target?.addEventListener(type, handler, { signal: listeners.signal, ...options });

  let following = true;
  let smoothScroll = initialSmoothScroll !== false;
  let newCount = 0;
  // The playhead's paused flag from the previous event, so only a pause -> play transition
  // returns the log to the playhead; a rate change or seek while already playing must not.
  let wasPaused = true;
  // The scrollbar is hidden while following, except for a short reveal after the viewer's own
  // scroll intent. A hidden bar leaves wheel, touch, keyboard and programmatic scrolling alone.
  let scrollbarRevealed = false;
  let scrollbarTimer = 0;
  // The pane's own glide to the end, while one is under way. Scroll events it causes pass rows
  // short of the bottom; they must not read as the viewer scrolling away.
  let glideFrame = 0;
  let glideTime = 0;
  let glideVelocity = 0;
  // Sub-pixel progress a display that rounds scrollTop to whole pixels would drop.
  let glideCarry = 0;
  // When the viewer last gave input that can scroll the log, and whether a press on the log (its
  // scrollbar) is still held: only then does a scroll away from the end stop following.
  let inputAt = -Infinity;
  let pressing = false;
  // The idle resync: armed only while behind, playing, and neither hovered nor focused.
  let playing = false;
  let hovering = false;
  let focused = false;
  let idleTimer = 0;
  let disposed = false;

  /** Paints what depends on following: the log's scrollbar and the conditional footer. */
  function paint() {
    syncScrollbar();
    if (!footer) return;
    if (following || !canJump()) {
      // No footer at all at the current position: no container, border, padding or reserved
      // height. The node is kept so its listener survives until the viewer scrolls away.
      footer.remove();
    } else {
      // Behind, even with nothing new: the jump control is the way back. The initial markup
      // hides the footer so it cannot flash before this module runs.
      footer.hidden = false;
      if (!footer.isConnected) host?.append(footer);
    }
    if (jump) {
      jump.textContent = newCount > 0
        ? `Jump to current time (${newCount})`
        : "Jump to current time";
    }
  }

  function syncScrollbar() {
    if (!log) return;
    const next = !following || scrollbarRevealed ? "visible" : "hidden";
    if (log.dataset.scrollbar !== next) log.dataset.scrollbar = next;
  }

  /** Cancels the scrollbar's reveal countdown without repainting; the caller decides what shows. */
  function stopScrollbarReveal() {
    if (scrollbarTimer !== 0) {
      window.clearTimeout(scrollbarTimer);
      scrollbarTimer = 0;
    }
    scrollbarRevealed = false;
  }

  /** Reveals the bar for the viewer's scroll intent and restarts its reveal countdown. */
  function revealScrollbar() {
    stopScrollbarReveal();
    scrollbarRevealed = true;
    syncScrollbar();
    scrollbarTimer = window.setTimeout(() => {
      stopScrollbarReveal();
      syncScrollbar();
    }, SCROLLBAR_IDLE_MS);
  }

  function stopIdle() {
    if (idleTimer !== 0) {
      window.clearTimeout(idleTimer);
      idleTimer = 0;
    }
  }

  /** (Re)starts the idle countdown when it applies, and cancels it otherwise. */
  function armIdle() {
    stopIdle();
    if (disposed || following || !playing || hovering || focused) return;
    idleTimer = window.setTimeout(() => {
      idleTimer = 0;
      if (onIdle) onIdle();
      else jumpToCurrent();
    }, IDLE_RESYNC_MS);
  }

  function keyboardFocus(target) {
    try {
      return target.matches(":focus-visible");
    } catch {
      // A browser without :focus-visible treats all focus as the viewer's.
      return true;
    }
  }

  function viewerScrolling() {
    return pressing || performance.now() - inputAt < INPUT_WINDOW_MS;
  }

  /** Any input that can scroll the log marks the viewer as active and restarts the idle countdown. */
  function onInput(event) {
    inputAt = performance.now();
    // A held press drags the scrollbar or a text selection, which can scroll for as long as it lasts.
    if (event.type === "pointerdown") pressing = true;
    armIdle();
  }

  function nearBottom() {
    return log.scrollHeight - log.scrollTop - log.clientHeight < NEAR_BOTTOM_PX;
  }

  function onScroll() {
    // Only the viewer's own input (onScrollIntent) stops following mid-glide.
    if (glideFrame !== 0) return;
    const atBottom = nearBottom();
    // Reaching the end always follows again; leaving it only counts when the viewer moved it.
    if (atBottom !== following && (atBottom || viewerScrolling())) {
      following = atBottom;
      if (following) newCount = 0;
      // Only the viewer's scroll brings chat back to the end here: the jump and a fresh window
      // set following themselves, and the glide returns above. Keep the bar for the idle delay
      // so a wheel-down, End or momentum does not drop it the moment it lands.
      if (following) revealScrollbar();
      paint();
      armIdle();
    }
  }

  /** Wheel up, touch, pointer or key input on the log hands scrolling back to the viewer. */
  function onScrollIntent(event) {
    // Clicks on rows (names, text selection) and keys that do not scroll up keep following;
    // a press on the log itself is its scrollbar.
    if (event.type === "wheel" && event.deltaY >= 0) return;
    if (event.type === "keydown" && !SCROLL_UP_KEYS.has(event.key) &&
      !(event.key === " " && event.shiftKey)) return;
    if (event.type === "pointerdown" && event.target !== log) return;
    revealScrollbar();
    stopGlide();
  }

  function prefersReducedMotion() {
    return globalThis.matchMedia?.("(prefers-reduced-motion: reduce)")?.matches === true;
  }

  /**
   * Scrolls the log to its newest row. "smooth" glides unless smooth scrolling is turned off,
   * the viewer prefers reduced motion, or the end is more than a screen away, where a glide
   * would sweep through old chat (a burst, or a tab that was throttled); "instant" is for a
   * fresh fetch or a seek.
   */
  function scrollToEnd(behavior) {
    if (!log) return;
    const distance = log.scrollHeight - log.clientHeight - log.scrollTop;
    if (behavior !== "smooth" || !smoothScroll || prefersReducedMotion() || distance > log.clientHeight) {
      stopGlide();
      log.scrollTop = log.scrollHeight;
      return;
    }
    // A glide under way keeps its speed; the new rows only move its end.
    if (glideFrame === 0) glideFrame = requestAnimationFrame(glide);
  }

  /** One frame of the glide: a critically damped spring, so it eases in and never overshoots. */
  function glide(now) {
    const dt = glideTime === 0 ? 1 / 60 : Math.min((now - glideTime) / 1000, GLIDE_MAX_STEP_SEC);
    glideTime = now;
    const top = log.scrollTop + glideCarry;
    // Read each frame: pruned rows shift scrollTop and the end together, and new rows move the end.
    const distance = log.scrollHeight - log.clientHeight - top;
    glideVelocity += (GLIDE_RATE * GLIDE_RATE * distance - 2 * GLIDE_RATE * glideVelocity) * dt;
    const step = Math.max(glideVelocity * dt, 0);
    if (distance < 0.5 || step >= distance) {
      stopGlide();
      log.scrollTop = log.scrollHeight;
      return;
    }
    log.scrollTop = top + step;
    glideCarry = top + step - log.scrollTop;
    glideFrame = requestAnimationFrame(glide);
  }

  function stopGlide() {
    if (glideFrame !== 0) cancelAnimationFrame(glideFrame);
    glideFrame = 0;
    glideTime = 0;
    glideVelocity = 0;
    glideCarry = 0;
  }

  /** Back to the newest row, instantly: up to the kept scrollback may lie between. */
  function jumpToCurrent() {
    following = true;
    newCount = 0;
    stopIdle();
    stopScrollbarReveal();
    paint();
    scrollToEnd("instant");
  }

  on(log, "scroll", onScroll, { passive: true });
  for (const type of INTENT_EVENTS) on(log, type, onScrollIntent, { passive: true });
  for (const type of INPUT_EVENTS) on(log, type, onInput, { passive: true });
  const release = () => { pressing = false; };
  on(log?.ownerDocument, "pointerup", release);
  on(log?.ownerDocument, "pointercancel", release);
  // Hover and keyboard focus anywhere in the pane hold the idle countdown; leaving restarts it
  // in full. Focus a click left behind is not held: the click itself restarted the countdown, and
  // that focus would otherwise hold it until the viewer clicked elsewhere.
  const surface = host ?? log;
  on(surface, "pointerenter", () => { hovering = true; armIdle(); });
  on(surface, "pointerleave", () => { hovering = false; armIdle(); });
  on(surface, "focusin", (event) => {
    focused = keyboardFocus(event.target);
    armIdle();
  });
  on(surface, "focusout", (event) => {
    if (surface.contains(event.relatedTarget)) return;
    focused = false;
    armIdle();
  });
  on(jump, "click", jumpToCurrent);

  return {
    get following() {
      return following;
    },
    get unseen() {
      return newCount;
    },

    /** Repaints the footer and scrollbar after something `canJump` reads changed. */
    refresh: paint,
    jumpToCurrent,

    /** The transport dropped its window: following resumes from the new one, landing instantly. */
    resetWindow() {
      following = true;
      newCount = 0;
      stopIdle();
      stopScrollbarReveal();
      paint();
    },

    /** A different recording loaded: the next playhead event counts as a fresh start. */
    resetPlayback() {
      wasPaused = true;
    },

    /**
     * The playhead moved. Starting playback returns the log to the playhead, even from
     * scrollback; a pause stops the idle countdown.
     */
    playhead({ paused }) {
      const nowPaused = Boolean(paused);
      const resumed = wasPaused && !nowPaused;
      wasPaused = nowPaused;
      if (playing !== !nowPaused) {
        playing = !nowPaused;
        armIdle();
      }
      if (resumed) jumpToCurrent();
    },

    /** Chat arrived while the viewer is behind; it counts as unseen. */
    addUnseen(count) {
      if (following || !(count > 0)) return;
      newCount += count;
      paint();
    },

    /**
     * The pane changed the log's rows. A following log goes to its newest row: with a glide for
     * rows appended at the end, instantly after a rebuild, rows added above (backfill), a redraw
     * (which can shorten a row) or a seek. A scrolled-back log keeps the viewer's place.
     */
    rendered({ rebuilt = false, appended = false, inserted = false, redrawn = false, instant = false } = {}) {
      if (following && (rebuilt || appended || inserted || redrawn)) {
        scrollToEnd(rebuilt || inserted || redrawn || instant ? "instant" : "smooth");
      }
      paint();
    },

    /** A reflow (typography) keeps a following log at its newest row. */
    reflowed() {
      if (following) scrollToEnd("instant");
    },

    /**
     * Turns smooth gliding on or off for newly appended rows while following. Disabling
     * mid-glide cancels the active frame and snaps straight to the newest row if following;
     * scrolled-back logs and re-enabling leave the current scroll position alone.
     */
    setSmoothScroll(enabled) {
      if (disposed) return;
      const next = enabled !== false;
      if (next === smoothScroll) return;
      smoothScroll = next;
      if (!smoothScroll && glideFrame !== 0) {
        stopGlide();
        if (following && log) log.scrollTop = log.scrollHeight;
      }
    },

    dispose() {
      if (disposed) return;
      disposed = true;
      stopGlide();
      // The log is left as it is; only the pending timers are cancelled, so a disposed pane
      // never writes to it again.
      stopScrollbarReveal();
      stopIdle();
      listeners.abort();
    },
  };
}
