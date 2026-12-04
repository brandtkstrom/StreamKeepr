import { afterEach, beforeEach, describe, expect, it } from "vitest";
import {
  dispose,
  init,
  update,
} from "../../src/StreamKeepr/Components/Features/Player/ViewerCountValue.razor.js";
import {
  publishTimeline,
  resetTimelineStore,
} from "../../src/StreamKeepr/wwwroot/js/recording-timeline.js";
import { publishViewers, resetViewerStore } from "../../src/StreamKeepr/wwwroot/js/viewer-store.js";

const MARKUP = `
  <button data-viewers-toggle>
    <span data-sk-viewer-count>
      <span class="num">
        <span data-sk="viewer-estimate-mark"></span>
        <span data-sk="viewer-count-value">—</span>
      </span>
      <span data-sk="viewer-count-at"></span>
      <span data-sk="viewer-estimate-text"></span>
    </span>
  </button>`;

const SAMPLES = [
  { at: 0, count: 380 },
  { at: 600, count: 900 },
  { at: 2280, count: 1658 },
];

function hook(name) {
  return document.querySelector(`[data-sk="${name}"]`);
}

function playhead(time, recordingId = "r1") {
  document.dispatchEvent(new CustomEvent("sk:playhead", {
    detail: { recordingId, time, duration: 3733, paused: false, rate: 1, live: false },
  }));
}

describe("ViewerCountValue.razor.js", () => {
  let root;

  beforeEach(() => {
    document.body.innerHTML = MARKUP;
    root = document.querySelector("[data-sk-viewer-count]");
    resetViewerStore();
    resetTimelineStore();
  });

  afterEach(() => {
    dispose(root);
    document.body.replaceChildren();
  });

  it("starts with a dash and no samples", () => {
    init(root, { recordingId: "r1" });

    expect(hook("viewer-count-value").textContent).toBe("—");
    expect(hook("viewer-count-at").textContent).toBe("");
    expect(hook("viewer-estimate-mark").textContent).toBe("");
    expect(hook("viewer-estimate-text").textContent).toBe("");
  });

  it("shows the interpolated count at the playhead and marks it estimated", () => {
    init(root, { recordingId: "r1" });
    publishViewers({ recordingId: "r1", durationSec: 3733, samples: SAMPLES });

    playhead(300);

    expect(hook("viewer-count-value").textContent).toBe("640");
    expect(hook("viewer-count-at").textContent).toBe("5:00");
    expect(hook("viewer-estimate-mark").textContent).toBe("~");
    expect(hook("viewer-estimate-text").textContent).toBe("estimated");
    expect(root.getAttribute("data-estimated")).toBe("true");
  });

  it("drops the estimate marker on an exact sample and follows the playhead", () => {
    init(root, { recordingId: "r1" });
    publishViewers({ recordingId: "r1", durationSec: 3733, samples: SAMPLES });

    playhead(600);
    expect(hook("viewer-count-value").textContent).toBe("900");
    expect(hook("viewer-count-at").textContent).toBe("10:00");
    expect(hook("viewer-estimate-mark").textContent).toBe("");
    expect(hook("viewer-estimate-text").textContent).toBe("");
    expect(root.getAttribute("data-estimated")).toBe("false");

    playhead(2280);
    expect(hook("viewer-count-value").textContent).toBe("1,658");
    expect(hook("viewer-count-at").textContent).toBe("38:00");
  });

  it("maps media playhead to wall time across a gap so it agrees with the viewer tile", () => {
    init(root, { recordingId: "r1" });
    publishViewers({
      recordingId: "r1",
      durationSec: 1800,
      samples: [
        { at: 0, count: 100 },
        { at: 600, count: 400 },
        { at: 1260, count: 660 },
        { at: 1500, count: 800 },
      ],
    });
    // 600 s unrecorded gap between piece 1 (0..600) and piece 2 (wall 1200..1800, media 600..1200).
    publishTimeline({
      recordingId: "r1",
      pieces: [
        { wallStart: 0, mediaStart: 0, seconds: 600 },
        { wallStart: 1200, mediaStart: 600, seconds: 600 },
      ],
      mediaGaps: [{ kind: "unrecorded", wallStart: 600, mediaAt: 600, seconds: 600 }],
    });

    // Media 700 s -> wall 1300 s (21:40); estimate between 1260 (660) and 1500 (800) is 683.
    playhead(700);
    expect(hook("viewer-count-at").textContent).toBe("21:40");
    expect(hook("viewer-count-value").textContent).toBe("683");
    expect(hook("viewer-estimate-mark").textContent).toBe("~");
  });

  it("ignores another recording's playhead and resets on a recording change", () => {
    init(root, { recordingId: "r1" });
    publishViewers({ recordingId: "r1", durationSec: 3733, samples: SAMPLES });
    playhead(300);

    playhead(600, "r2");
    expect(hook("viewer-count-value").textContent).toBe("640");

    update(root, { recordingId: "r2" });
    expect(hook("viewer-count-value").textContent).toBe("—");
    expect(hook("viewer-count-at").textContent).toBe("");

    publishViewers({
      recordingId: "r2",
      durationSec: 60,
      samples: [{ at: 0, count: 7 }, { at: 60, count: 17 }],
    });
    playhead(30, "r2");
    expect(hook("viewer-count-value").textContent).toBe("12");
    expect(hook("viewer-count-at").textContent).toBe("0:30");
  });
});
