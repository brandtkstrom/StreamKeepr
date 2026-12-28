import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createChatScroll } from "../../src/StreamKeepr/wwwroot/js/chat-scroll.js";

// The controller is driven with a fake scroll surface: a div whose metrics the test sets. No
// pane, no transport and no network.

const CLIENT = 200;
let frames;
let now;
let reducedMotion;

/** A log with settable metrics. scrollTop is clamped to the scrollable range like a browser. */
function fakeLog(contentHeight = 1000) {
  const log = document.createElement("div");
  const metrics = { scrollHeight: contentHeight, scrollTop: 0 };
  Object.defineProperty(log, "scrollHeight", { get: () => metrics.scrollHeight, configurable: true });
  Object.defineProperty(log, "clientHeight", { get: () => CLIENT, configurable: true });
  Object.defineProperty(log, "scrollTop", {
    get: () => metrics.scrollTop,
    set: (value) => { metrics.scrollTop = Math.min(value, metrics.scrollHeight - CLIENT); },
    configurable: true,
  });
  log.metrics = metrics;
  return log;
}

function setup({ canJump = () => true, content = 1000, onIdle = null, smoothScroll } = {}) {
  const host = document.createElement("div");
  const log = fakeLog(content);
  const footer = document.createElement("div");
  footer.hidden = true;
  const jump = document.createElement("button");
  footer.append(jump);
  host.append(log, footer);
  document.body.append(host);
  const options = { log, footer, jump, host, canJump, onIdle };
  if (smoothScroll !== undefined) options.smoothScroll = smoothScroll;
  const scroll = createChatScroll(options);
  return { host, log, footer, jump, scroll };
}

/** Scrolls the surface the way the viewer would and reports it. */
function viewerScrollsTo(log, top) {
  // The viewer's input comes first; a scroll without it is layout, which never stops following.
  log.dispatchEvent(new Event("touchstart"));
  log.metrics.scrollTop = top;
  log.dispatchEvent(new Event("scroll"));
}

const bottom = (log) => log.metrics.scrollHeight - CLIENT;
const grow = (log, by) => { log.metrics.scrollHeight += by; };

/** Runs animation frames until none is pending, 16 ms apart. */
function runFrames(limit = 200) {
  for (let i = 0; i < limit && frames.size > 0; i++) {
    now += 16;
    const pending = [...frames.entries()];
    frames.clear();
    for (const [, callback] of pending) callback(now);
  }
}

beforeEach(() => {
  frames = new Map();
  now = 1000;
  reducedMotion = false;
  let nextId = 1;
  vi.stubGlobal("requestAnimationFrame", (callback) => {
    const id = nextId++;
    frames.set(id, callback);
    return id;
  });
  vi.stubGlobal("cancelAnimationFrame", (id) => frames.delete(id));
  vi.stubGlobal("matchMedia", () => ({ matches: reducedMotion }));
  vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
  document.body.replaceChildren();
});

describe("following", () => {
  it("starts following with no footer and a hidden scrollbar", () => {
    const { scroll, log, footer } = setup();
    scroll.refresh();
    expect(scroll.following).toBe(true);
    expect(footer.isConnected).toBe(false);
    expect(log.dataset.scrollbar).toBe("hidden");
  });

  it("stops following when the viewer scrolls away and resumes within 24 px of the end", () => {
    const { scroll, log } = setup();
    viewerScrollsTo(log, 100);
    expect(scroll.following).toBe(false);
    viewerScrollsTo(log, bottom(log) - 25);
    expect(scroll.following).toBe(false);
    viewerScrollsTo(log, bottom(log) - 23);
    expect(scroll.following).toBe(true);
  });
});

describe("rendered", () => {
  it("glides appended rows in over several frames and lands on the end", () => {
    const { scroll, log } = setup();
    log.metrics.scrollTop = bottom(log);
    grow(log, 40);
    scroll.rendered({ appended: true });
    expect(log.metrics.scrollTop).toBe(bottom(log) - 40);
    const before = frames.size;
    expect(before).toBe(1);
    now = 1000;
    runFrames(1);
    const first = log.metrics.scrollTop;
    expect(first).toBeGreaterThan(bottom(log) - 40);
    expect(first).toBeLessThan(bottom(log));
    runFrames();
    expect(log.metrics.scrollTop).toBe(bottom(log));
    expect(frames.size).toBe(0);
  });

  it("keeps the glide's speed when rows arrive mid-glide", () => {
    const { scroll, log } = setup();
    log.metrics.scrollTop = bottom(log);
    grow(log, 100);
    scroll.rendered({ appended: true });
    runFrames(3);
    const frameBefore = [...frames.keys()];
    grow(log, 40);
    scroll.rendered({ appended: true });
    // The same frame request carries on; nothing restarts.
    expect([...frames.keys()]).toEqual(frameBefore);
  });

  it.each([
    ["a rebuild", { rebuilt: true }],
    ["rows inserted above", { inserted: true }],
    ["a redraw", { redrawn: true }],
    ["a seek", { appended: true, instant: true }],
  ])("lands instantly after %s", (_name, change) => {
    const { scroll, log } = setup();
    log.metrics.scrollTop = bottom(log);
    grow(log, 40);
    scroll.rendered(change);
    expect(log.metrics.scrollTop).toBe(bottom(log));
    expect(frames.size).toBe(0);
  });

  it("lands instantly under reduced motion", () => {
    reducedMotion = true;
    const { scroll, log } = setup();
    log.metrics.scrollTop = bottom(log);
    grow(log, 40);
    scroll.rendered({ appended: true });
    expect(log.metrics.scrollTop).toBe(bottom(log));
    expect(frames.size).toBe(0);
  });

  it("lands instantly when the end is more than one log height away", () => {
    const { scroll, log } = setup();
    log.metrics.scrollTop = bottom(log);
    grow(log, CLIENT + 1);
    scroll.rendered({ appended: true });
    expect(log.metrics.scrollTop).toBe(bottom(log));
    expect(frames.size).toBe(0);
  });

  it("does not move a scrolled-back log", () => {
    const { scroll, log } = setup();
    viewerScrollsTo(log, 100);
    grow(log, 40);
    scroll.rendered({ appended: true });
    scroll.rendered({ rebuilt: true });
    expect(log.metrics.scrollTop).toBe(100);
    expect(frames.size).toBe(0);
  });

  it("does nothing to the scroll position when no rows changed", () => {
    const { scroll, log } = setup();
    log.metrics.scrollTop = 500;
    scroll.rendered({});
    expect(log.metrics.scrollTop).toBe(500);
    expect(frames.size).toBe(0);
  });
});

describe("the glide and the viewer", () => {
  function gliding() {
    const ctx = setup();
    ctx.log.metrics.scrollTop = bottom(ctx.log);
    grow(ctx.log, 40);
    ctx.scroll.rendered({ appended: true });
    runFrames(1);
    return ctx;
  }

  it("keeps following when its own glide scrolls short of the end", () => {
    const { scroll, log } = gliding();
    log.dispatchEvent(new Event("scroll"));
    expect(scroll.following).toBe(true);
  });

  it("keeps gliding and following on a row click or a scroll down", () => {
    const { scroll, log } = gliding();
    const row = document.createElement("div");
    log.append(row);
    row.dispatchEvent(new Event("pointerdown", { bubbles: true }));
    log.dispatchEvent(new WheelEvent("wheel", { deltaY: 40 }));
    log.dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowDown" }));
    expect(frames.size).toBe(1);
    expect(scroll.following).toBe(true);
  });

  it("stops the glide on a wheel up and hands scrolling to the viewer", () => {
    const { scroll, log } = gliding();
    log.dispatchEvent(new WheelEvent("wheel", { deltaY: -40 }));
    expect(frames.size).toBe(0);
    log.dispatchEvent(new Event("scroll"));
    expect(scroll.following).toBe(false);
  });

  it.each([
    ["touchmove", new Event("touchmove")],
    ["ArrowUp", new KeyboardEvent("keydown", { key: "ArrowUp" })],
    ["PageUp", new KeyboardEvent("keydown", { key: "PageUp" })],
    ["Home", new KeyboardEvent("keydown", { key: "Home" })],
    ["Shift+Space", new KeyboardEvent("keydown", { key: " ", shiftKey: true })],
    ["a press on the scrollbar", new Event("pointerdown")],
  ])("treats %s as scroll intent", (_name, event) => {
    const { log } = gliding();
    log.dispatchEvent(event);
    expect(frames.size).toBe(0);
  });

  it("ignores Space without Shift and a press on a row", () => {
    const { log } = gliding();
    log.dispatchEvent(new KeyboardEvent("keydown", { key: " " }));
    const row = document.createElement("div");
    log.append(row);
    row.dispatchEvent(new Event("pointerdown", { bubbles: true }));
    expect(frames.size).toBe(1);
  });

  it("stops a glide that is disposed", () => {
    const { scroll } = gliding();
    scroll.dispose();
    expect(frames.size).toBe(0);
  });
});

describe("footer and unseen count", () => {
  it("exists only while behind, with no unseen count at first", () => {
    const { scroll, log, footer, jump } = setup();
    scroll.refresh();
    expect(footer.isConnected).toBe(false);
    viewerScrollsTo(log, 100);
    expect(footer.isConnected).toBe(true);
    expect(footer.hidden).toBe(false);
    expect(jump.textContent).toBe("Jump to current time");
    viewerScrollsTo(log, bottom(log));
    expect(footer.isConnected).toBe(false);
  });

  it("counts chat that arrives while behind and clears it on return", () => {
    const { scroll, log, jump } = setup();
    viewerScrollsTo(log, 100);
    scroll.addUnseen(2);
    scroll.addUnseen(1);
    expect(scroll.unseen).toBe(3);
    expect(jump.textContent).toBe("Jump to current time (3)");
    viewerScrollsTo(log, bottom(log));
    expect(scroll.unseen).toBe(0);
  });

  it("does not count chat while following or a zero batch", () => {
    const { scroll, log } = setup();
    scroll.addUnseen(5);
    expect(scroll.unseen).toBe(0);
    viewerScrollsTo(log, 100);
    scroll.addUnseen(0);
    expect(scroll.unseen).toBe(0);
  });

  it("shows no footer while the chat has no position to jump to", () => {
    let available = false;
    const { scroll, log, footer } = setup({ canJump: () => available });
    viewerScrollsTo(log, 100);
    expect(footer.isConnected).toBe(false);
    available = true;
    scroll.refresh();
    expect(footer.isConnected).toBe(true);
  });
});

describe("jump to current time", () => {
  it("lands instantly, clears the unseen count and removes the footer", () => {
    const { scroll, log, footer, jump } = setup();
    viewerScrollsTo(log, 100);
    scroll.addUnseen(4);
    jump.click();
    expect(scroll.following).toBe(true);
    expect(scroll.unseen).toBe(0);
    expect(footer.isConnected).toBe(false);
    expect(log.metrics.scrollTop).toBe(bottom(log));
    expect(frames.size).toBe(0);
  });

  it("hides the scrollbar again", () => {
    const { scroll, log } = setup();
    viewerScrollsTo(log, 100);
    expect(log.dataset.scrollbar).toBe("visible");
    scroll.jumpToCurrent();
    expect(log.dataset.scrollbar).toBe("hidden");
  });
});

describe("scrollbar reveal", () => {
  it("is visible while behind", () => {
    const { log } = setup();
    viewerScrollsTo(log, 100);
    expect(log.dataset.scrollbar).toBe("visible");
  });

  it("is revealed for 800 ms by the viewer's scroll intent, then hidden", () => {
    const { scroll, log } = setup();
    scroll.refresh();
    log.dispatchEvent(new WheelEvent("wheel", { deltaY: -10 }));
    expect(log.dataset.scrollbar).toBe("visible");
    vi.advanceTimersByTime(799);
    expect(log.dataset.scrollbar).toBe("visible");
    vi.advanceTimersByTime(1);
    expect(log.dataset.scrollbar).toBe("hidden");
  });

  it("restarts the countdown on further intent", () => {
    const { log } = setup();
    log.dispatchEvent(new WheelEvent("wheel", { deltaY: -10 }));
    vi.advanceTimersByTime(500);
    log.dispatchEvent(new WheelEvent("wheel", { deltaY: -10 }));
    vi.advanceTimersByTime(500);
    expect(log.dataset.scrollbar).toBe("visible");
    vi.advanceTimersByTime(300);
    expect(log.dataset.scrollbar).toBe("hidden");
  });

  it("is revealed for 800 ms when the viewer scrolls back to the newest row", () => {
    const { log } = setup();
    viewerScrollsTo(log, 100);
    viewerScrollsTo(log, bottom(log));
    expect(log.dataset.scrollbar).toBe("visible");
    vi.advanceTimersByTime(800);
    expect(log.dataset.scrollbar).toBe("hidden");
  });

  it("is not revealed by new chat or the pane's own glide", () => {
    const { scroll, log } = setup();
    log.metrics.scrollTop = bottom(log);
    grow(log, 40);
    scroll.rendered({ appended: true });
    runFrames(1);
    log.dispatchEvent(new Event("scroll"));
    expect(log.dataset.scrollbar).toBe("hidden");
  });

  it("is hidden by a reset, a resume and a jump, cancelling the countdown", () => {
    for (const action of [
      (s) => s.resetWindow(),
      (s) => { s.playhead({ paused: true }); s.playhead({ paused: false }); },
      (s) => s.jumpToCurrent(),
    ]) {
      const { scroll, log } = setup();
      log.dispatchEvent(new WheelEvent("wheel", { deltaY: -10 }));
      action(scroll);
      expect(log.dataset.scrollbar).toBe("hidden");
      vi.advanceTimersByTime(800);
      expect(log.dataset.scrollbar).toBe("hidden");
      document.body.replaceChildren();
    }
  });

  it("writes nothing after dispose", () => {
    const { scroll, log } = setup();
    log.dispatchEvent(new WheelEvent("wheel", { deltaY: -10 }));
    scroll.dispose();
    vi.advanceTimersByTime(800);
    expect(log.dataset.scrollbar).toBe("visible");
    log.dispatchEvent(new WheelEvent("wheel", { deltaY: -10 }));
    expect(vi.getTimerCount()).toBe(0);
  });
});

describe("fresh window", () => {
  it("resumes following and clears the unseen count", () => {
    const { scroll, log, footer } = setup();
    viewerScrollsTo(log, 100);
    scroll.addUnseen(3);
    scroll.resetWindow();
    expect(scroll.following).toBe(true);
    expect(scroll.unseen).toBe(0);
    expect(footer.isConnected).toBe(false);
  });
});

describe("playhead", () => {
  it("returns to the newest row when playback starts, even from scrollback", () => {
    const { scroll, log, footer } = setup();
    scroll.playhead({ paused: true });
    viewerScrollsTo(log, 100);
    scroll.addUnseen(2);
    scroll.playhead({ paused: false });
    expect(scroll.following).toBe(true);
    expect(scroll.unseen).toBe(0);
    expect(footer.isConnected).toBe(false);
    expect(log.metrics.scrollTop).toBe(bottom(log));
  });

  it("treats the first event of a recording as a resume when it is playing", () => {
    const { scroll, log } = setup();
    viewerScrollsTo(log, 100);
    scroll.playhead({ paused: false });
    expect(scroll.following).toBe(true);
  });

  it("leaves scrollback alone for a pause, a rate change and ordinary ticks", () => {
    const { scroll, log } = setup();
    scroll.playhead({ paused: false });
    viewerScrollsTo(log, 100);
    scroll.playhead({ paused: false });
    scroll.playhead({ paused: false, rate: 2 });
    scroll.playhead({ paused: true });
    expect(scroll.following).toBe(false);
    expect(log.metrics.scrollTop).toBe(100);
  });

  it("counts the first event after resetPlayback as a resume again", () => {
    const { scroll, log } = setup();
    scroll.playhead({ paused: false });
    viewerScrollsTo(log, 100);
    scroll.playhead({ paused: false });
    expect(scroll.following).toBe(false);
    scroll.resetPlayback();
    scroll.playhead({ paused: false });
    expect(scroll.following).toBe(true);
  });
});

describe("reflow", () => {
  it("keeps a following log at the newest row and a scrolled-back log in place", () => {
    const { scroll, log } = setup();
    log.metrics.scrollTop = bottom(log);
    grow(log, 60);
    scroll.reflowed();
    expect(log.metrics.scrollTop).toBe(bottom(log));
    viewerScrollsTo(log, 100);
    grow(log, 60);
    scroll.reflowed();
    expect(log.metrics.scrollTop).toBe(100);
  });
});

describe("layout scrolls", () => {
  it("keeps following when the log moves without the viewer's input", () => {
    const { scroll, log } = setup();
    log.metrics.scrollTop = bottom(log);
    // Rows pruned above, a clamp or anchoring move scrollTop with no input from the viewer.
    log.metrics.scrollTop = 100;
    log.dispatchEvent(new Event("scroll"));
    expect(scroll.following).toBe(true);
  });

  it("treats a scroll long after the viewer's last input as layout", () => {
    const clock = vi.spyOn(performance, "now").mockReturnValue(5000);
    const { scroll, log } = setup();
    log.dispatchEvent(new Event("wheel"));
    clock.mockReturnValue(6001);
    log.metrics.scrollTop = 100;
    log.dispatchEvent(new Event("scroll"));
    expect(scroll.following).toBe(true);
  });

  it("counts a scroll during a held press as the viewer's, however long it lasts", () => {
    const clock = vi.spyOn(performance, "now").mockReturnValue(5000);
    const { scroll, log } = setup();
    log.metrics.scrollTop = bottom(log);
    // A scrollbar drag held well past the input window.
    log.dispatchEvent(new Event("pointerdown"));
    clock.mockReturnValue(20_000);
    log.metrics.scrollTop = 50;
    log.dispatchEvent(new Event("scroll"));
    expect(scroll.following).toBe(false);
    document.dispatchEvent(new Event("pointerup"));
    log.metrics.scrollTop = bottom(log);
    log.dispatchEvent(new Event("scroll"));
    // Reaching the end follows again whoever moved it.
    expect(scroll.following).toBe(true);
  });
});

describe("idle return", () => {
  function behindWhilePlaying(options) {
    const parts = setup(options);
    parts.scroll.playhead({ paused: false });
    viewerScrollsTo(parts.log, 100);
    expect(parts.scroll.following).toBe(false);
    return parts;
  }

  it("returns to the playhead after 5 s without interaction while playing", () => {
    const { scroll, log } = behindWhilePlaying();
    vi.advanceTimersByTime(4999);
    expect(scroll.following).toBe(false);
    vi.advanceTimersByTime(1);
    expect(scroll.following).toBe(true);
    expect(log.metrics.scrollTop).toBe(bottom(log));
  });

  it("calls the pane's resync instead of the jump alone when given one", () => {
    const onIdle = vi.fn();
    const { scroll } = behindWhilePlaying({ onIdle });
    vi.advanceTimersByTime(5000);
    expect(onIdle).toHaveBeenCalledTimes(1);
    expect(scroll.following).toBe(false);
  });

  it("restarts the countdown on each scroll, click or key", () => {
    const { scroll, log } = behindWhilePlaying();
    for (const type of ["wheel", "pointerdown", "keydown", "touchmove"]) {
      vi.advanceTimersByTime(4000);
      log.dispatchEvent(new Event(type));
    }
    document.dispatchEvent(new Event("pointerup"));
    vi.advanceTimersByTime(4999);
    expect(scroll.following).toBe(false);
    vi.advanceTimersByTime(1);
    expect(scroll.following).toBe(true);
  });

  it("holds while the pointer is over the pane and restarts in full when it leaves", () => {
    const { scroll, host } = behindWhilePlaying();
    host.dispatchEvent(new Event("pointerenter"));
    vi.advanceTimersByTime(60_000);
    expect(scroll.following).toBe(false);
    host.dispatchEvent(new Event("pointerleave"));
    vi.advanceTimersByTime(4999);
    expect(scroll.following).toBe(false);
    vi.advanceTimersByTime(1);
    expect(scroll.following).toBe(true);
  });

  it("holds while keyboard focus is in the pane, but not for focus a click left", () => {
    const { scroll, log, jump } = behindWhilePlaying();
    const visible = vi.spyOn(jump, "matches").mockImplementation((sel) => sel === ":focus-visible");
    jump.dispatchEvent(new FocusEvent("focusin", { bubbles: true }));
    vi.advanceTimersByTime(60_000);
    expect(scroll.following).toBe(false);
    jump.dispatchEvent(new FocusEvent("focusout", { bubbles: true, relatedTarget: null }));
    vi.advanceTimersByTime(5000);
    expect(scroll.following).toBe(true);

    viewerScrollsTo(log, 100);
    visible.mockReturnValue(false);
    jump.dispatchEvent(new FocusEvent("focusin", { bubbles: true }));
    vi.advanceTimersByTime(5000);
    expect(scroll.following).toBe(true);
  });

  it("does not run while paused; resuming returns to the playhead instead", () => {
    const { scroll } = behindWhilePlaying();
    scroll.playhead({ paused: true });
    vi.advanceTimersByTime(60_000);
    expect(scroll.following).toBe(false);
    scroll.playhead({ paused: false });
    expect(scroll.following).toBe(true);
  });

  it("does not run while following, and stops once the viewer returns", () => {
    const onIdle = vi.fn();
    const { scroll, log } = setup({ onIdle });
    scroll.playhead({ paused: false });
    vi.advanceTimersByTime(60_000);
    viewerScrollsTo(log, 100);
    viewerScrollsTo(log, bottom(log));
    vi.advanceTimersByTime(60_000);
    expect(onIdle).not.toHaveBeenCalled();
  });

  it("is cancelled by dispose", () => {
    const onIdle = vi.fn();
    const { scroll } = behindWhilePlaying({ onIdle });
    scroll.dispose();
    vi.advanceTimersByTime(60_000);
    expect(onIdle).not.toHaveBeenCalled();
  });
});

describe("smooth scroll preference", () => {
  it("lands instantly when initialized with smooth scrolling off", () => {
    const { scroll, log } = setup({ smoothScroll: false });
    log.metrics.scrollTop = bottom(log);
    grow(log, 40);
    scroll.rendered({ appended: true });
    expect(log.metrics.scrollTop).toBe(bottom(log));
    expect(frames.size).toBe(0);
  });

  it("switches between instant jumps and gliding when toggled live", () => {
    const { scroll, log } = setup();
    log.metrics.scrollTop = bottom(log);

    scroll.setSmoothScroll(false);
    grow(log, 40);
    scroll.rendered({ appended: true });
    expect(log.metrics.scrollTop).toBe(bottom(log));
    expect(frames.size).toBe(0);

    scroll.setSmoothScroll(true);
    grow(log, 40);
    scroll.rendered({ appended: true });
    expect(log.metrics.scrollTop).toBe(bottom(log) - 40);
    expect(frames.size).toBe(1);
    runFrames();
    expect(log.metrics.scrollTop).toBe(bottom(log));
  });

  it("keeps instant scrolling under OS reduced motion even when smooth scrolling is on", () => {
    reducedMotion = true;
    const { scroll, log } = setup({ smoothScroll: false });
    log.metrics.scrollTop = bottom(log);
    scroll.setSmoothScroll(true);
    grow(log, 40);
    scroll.rendered({ appended: true });
    expect(log.metrics.scrollTop).toBe(bottom(log));
    expect(frames.size).toBe(0);
  });

  it("cancels an active glide and snaps to the newest row when turned off mid-glide while following", () => {
    const { scroll, log } = setup();
    log.metrics.scrollTop = bottom(log);
    grow(log, 80);
    scroll.rendered({ appended: true });
    runFrames(1);
    expect(frames.size).toBe(1);
    expect(log.metrics.scrollTop).toBeLessThan(bottom(log));

    scroll.setSmoothScroll(false);

    expect(frames.size).toBe(0);
    expect(log.metrics.scrollTop).toBe(bottom(log));
    expect(scroll.following).toBe(true);
    expect(log.dataset.scrollbar).toBe("hidden");
  });

  it("leaves a scrolled-back log in place when toggled off or on", () => {
    const { scroll, log } = setup();
    viewerScrollsTo(log, 100);
    scroll.setSmoothScroll(false);
    expect(log.metrics.scrollTop).toBe(100);
    expect(scroll.following).toBe(false);
    scroll.setSmoothScroll(true);
    expect(log.metrics.scrollTop).toBe(100);
    expect(scroll.following).toBe(false);
    expect(frames.size).toBe(0);
  });

  it("does not move the log or schedule a glide when turned back on", () => {
    const { scroll, log } = setup({ smoothScroll: false });
    log.metrics.scrollTop = bottom(log) - 10;
    scroll.setSmoothScroll(true);
    expect(log.metrics.scrollTop).toBe(bottom(log) - 10);
    expect(frames.size).toBe(0);
  });

  it("ignores setSmoothScroll after dispose", () => {
    const { scroll, log } = setup();
    log.metrics.scrollTop = bottom(log);
    grow(log, 80);
    scroll.rendered({ appended: true });
    runFrames(1);
    const topBefore = log.metrics.scrollTop;
    scroll.dispose();
    scroll.setSmoothScroll(false);
    expect(log.metrics.scrollTop).toBe(topBefore);
    expect(frames.size).toBe(0);
  });
});
