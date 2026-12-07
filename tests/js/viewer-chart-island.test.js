import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createViewerChart } from "../../src/StreamKeepr/Components/Features/Player/ViewerChart.razor.js";
import { createWatchDataStore } from "../../src/StreamKeepr/wwwroot/js/watch-data.js";

// The Viewers panel's chart island (design system: Viewers; the chart is #211, wall clock and
// media gaps are ADR-0019). These tests moved here from stats-panel.test.js when the chart left
// the stats panel.
const MARKUP = `
  <section data-viewers-panel>
    <button><span data-viewers-hint></span></button>
    <div data-sk-viewers>
      <div data-sk="viewer-readout">
        <span data-sk="viewer-at">Viewers at 0:00</span><span data-sk="viewer-count">—</span>
        <dl>
          <dt data-sk="viewer-now-label">Now</dt><dd data-sk="viewer-now">—</dd>
          <dt>Average</dt><dd data-sk="viewer-average">—</dd>
          <dt>Peak</dt><dd><span data-sk="viewer-peak">—</span> <span data-sk="viewer-peak-at"></span></dd>
        </dl>
      </div>
      <div data-sk="viewer-chart" role="img" aria-label="No viewer data for this recording.">
        <svg data-sk="viewer-svg" viewBox="0 0 1000 100"></svg><span data-sk="tip-viewers"></span>
      </div>
      <table data-sk="table-viewers"><tbody data-sk="rows-viewers"></tbody></table>
    </div>
  </section>`;

function fakeDotNet() {
  const calls = [];
  return {
    calls,
    invokeMethodAsync: vi.fn(async (identifier, ...args) => {
      calls.push([identifier, ...args]);
    }),
  };
}

const VIEWER_SAMPLES = [
  { at: 0, count: 380 },
  { at: 600, count: 900 },
  { at: 2280, count: 1658 },
  { at: 3000, count: 1658 },
  { at: 3720, count: 1492 },
];

function viewerBody(recordingId = "r1", samples = VIEWER_SAMPLES, durationSec = 3733) {
  return { v: 1, recordingId, durationSec, samples };
}

function timelineBody(recordingId = "r1", {
  state = "complete",
  mediaDurationSec = 0,
  wallDurationSec = 0,
  pieces = [],
  mediaGaps = [],
} = {}) {
  return { v: 1, recordingId, state, mediaDurationSec, wallDurationSec, pieces, mediaGaps };
}

/** A fake fetch: each call records its URL and signal and answers /viewers and /timeline. */
function viewerFetch(
  respondViewers = (url) => viewerBody(/\/recordings\/([^/]+)\//.exec(url)[1], []),
  respondTimeline = (url) => timelineBody(/\/recordings\/([^/]+)\//.exec(url)[1]),
) {
  const calls = [];
  const fake = vi.fn(async (url, init) => {
    calls.push({ url, signal: init?.signal });
    const handler = url.endsWith("/timeline") ? respondTimeline : respondViewers;
    const body = await handler(url, init);
    if (body === 404) return { ok: false, status: 404, json: async () => ({}) };
    if (body === 500) return { ok: false, status: 500, json: async () => ({}) };
    return { ok: true, status: 200, json: async () => body };
  });
  fake.calls = calls;
  return fake;
}

const withSamples = (respondTimeline) =>
  viewerFetch((url) => viewerBody(/\/recordings\/([^/]+)\//.exec(url)[1]), respondTimeline);

async function flush() {
  for (let index = 0; index < 8; index++) await Promise.resolve();
}

function hook(name) {
  return document.querySelector(`[data-sk="${name}"]`);
}

function hint() {
  return document.querySelector("[data-viewers-hint]");
}

describe("ViewerChart.razor.js", () => {
  let dotNet;
  let chart;

  beforeEach(() => {
    vi.useFakeTimers();
    document.body.innerHTML = MARKUP;
    dotNet = fakeDotNet();
  });

  afterEach(() => {
    chart?.dispose();
    chart = null;
    vi.useRealTimers();
    document.body.replaceChildren();
  });

  function start({ state = "recording", fetch = viewerFetch(), chapters, watchData } = {}) {
    chart = createViewerChart(
      document.querySelector("[data-sk-viewers]"),
      watchData ? { dotNet, watchData } : { dotNet, fetch },
    );
    chart.init({ recordingId: "r1", state, chapters });
    return chart;
  }

  describe("chart", () => {
    function playhead(time, recordingId = "r1") {
      document.dispatchEvent(new CustomEvent("sk:playhead", {
        detail: { recordingId, time, duration: 3733, paused: false, rate: 1, live: false },
      }));
    }

    function chartBox() {
      hook("viewer-chart").getBoundingClientRect = () => ({
        left: 0, width: 1000, top: 0, height: 100, right: 1000, bottom: 100,
      });
    }

    it("fetches the samples and timeline, draws the readout, chart and table, and tells .NET there are some", async () => {
      const fetch = withSamples();
      start({ state: "saved", fetch });
      await flush();

      expect(fetch).toHaveBeenCalledTimes(2);
      expect(fetch.calls.map((c) => c.url)).toEqual([
        "/api/recordings/r1/viewers",
        "/api/recordings/r1/timeline",
      ]);
      expect(dotNet.calls).toContainEqual(["SetHasSamples", true]);

      expect(hook("viewer-now-label").textContent).toBe("Last");
      expect(hook("viewer-now").textContent).toBe("1,492");
      expect(hook("viewer-peak").textContent).toBe("1,658");
      expect(hook("viewer-peak-at").textContent).toBe("at 38:00");
      expect(hook("viewer-average").textContent).toBe("1,218");
      expect(hook("viewer-chart").getAttribute("aria-label")).toBe(
        "Viewer count over the recording: from 380 at the start to a peak of 1,658 at 38:00, 1,492 at the end.");

      const svg = hook("viewer-svg");
      // VIEWER_SAMPLES are > 90 s apart, so they draw dashed no-samples bridges.
      expect(svg.querySelectorAll("[data-series='no-samples']")).toHaveLength(1);
      expect(svg.querySelectorAll("[data-gridline]")).toHaveLength(3);
      const xLabels = [...hook("viewer-chart").querySelectorAll("[data-axis='x']")].map((n) => n.textContent);
      expect(xLabels).toEqual(["0:00", "15:00", "30:00", "45:00", "1:02:13"]);
      const yLabels = [...hook("viewer-chart").querySelectorAll("[data-axis='y']")].map((n) => n.textContent);
      expect(yLabels).toEqual(["0", "1k", "2k"]);
      // A finished recording has no live edge; the peak is marked on the line.
      expect(hook("viewer-chart").querySelector("[data-live-edge]")).toBeNull();
      expect(hook("viewer-chart").querySelector("[data-peak]")).not.toBeNull();

      const table = [...document.querySelectorAll('[data-sk="rows-viewers"] tr')]
        .map((row) => [...row.children].map((cell) => cell.textContent));
      expect(table).toHaveLength(5);
      expect(table[2]).toEqual(["38:00", "1,658"]);
    });

    it("marks chapter starts on the baseline and the peak on the signal", async () => {
      start({ state: "saved", fetch: withSamples(), chapters: [0, 750, 2280, 2830] });
      await flush();

      const chart = hook("viewer-chart");
      const chapters = [...chart.querySelectorAll("[data-chapter]")];
      expect(chapters).toHaveLength(3);
      expect(chapters.map((node) => node.style.left)).toEqual(["20.09%", "61.08%", "75.81%"]);

      const peak = chart.querySelector("[data-peak]");
      expect(peak).not.toBeNull();
      expect(peak.style.left).toBe("61.08%");
      expect(peak.style.top).toBe("17.1%");
    });

    it("fetches the final samples and timeline once when the capture finishes, then stops refreshing", async () => {
      const fetch = withSamples();
      start({ state: "recording", fetch });
      await flush();

      chart.update({ state: "saved" });
      await flush();
      expect(fetch).toHaveBeenCalledTimes(4);
      expect(hook("viewer-chart").querySelector("[data-live-edge]")).toBeNull();
      expect(hook("viewer-now-label").textContent).toBe("Last");

      vi.advanceTimersByTime(180_000);
      expect(fetch).toHaveBeenCalledTimes(4);
    });

    it("draws the live edge while recording and grows with each refresh", async () => {
      let samples = VIEWER_SAMPLES.slice(0, 3);
      let durationSec = 2300;
      start({
        state: "recording",
        fetch: viewerFetch(() => viewerBody("r1", samples, durationSec)),
      });
      await flush();

      const edge = () => hook("viewer-chart").querySelector("[data-live-edge]");
      expect(edge()).not.toBeNull();
      expect(edge().style.left).toBe("99.13%");
      expect(hook("viewer-chart").getAttribute("aria-label")).toContain("1,658 now.");
      expect(hook("viewer-now-label").textContent).toBe("Now");

      samples = VIEWER_SAMPLES;
      durationSec = 3733;
      vi.advanceTimersByTime(60_000);
      await flush();

      expect(document.querySelectorAll('[data-sk="rows-viewers"] tr')).toHaveLength(5);
      expect(edge().style.left).toBe("99.65%");
      expect(hook("viewer-now").textContent).toBe("1,492");
    });

    it("ignores a response that belongs to the previous recording", async () => {
      const resolvers = [];
      const fetch = viewerFetch((url) => new Promise((resolve) => resolvers.push({ url, resolve })));
      start({ state: "saved", fetch });

      chart.update({ recordingId: "r2", playlistUrl: "/media/ann/r2/index.m3u8", state: "saved" });
      expect(fetch.calls[0].signal.aborted).toBe(true);
      expect(fetch.calls[1].signal.aborted).toBe(true);
      expect(fetch.calls[2].url).toBe("/api/recordings/r2/viewers");
      expect(fetch.calls[3].url).toBe("/api/recordings/r2/timeline");

      // r1 answers late (its abort was ignored), and then r2 answers with samples.
      resolvers[0].resolve(viewerBody("r1"));
      await flush();
      expect(hook("viewer-now").textContent).toBe("—");

      resolvers[1].resolve(viewerBody("r2", [{ at: 0, count: 7 }], 60));
      await flush();
      expect(hook("viewer-now").textContent).toBe("7");
    });

    it("lets a live tick join a request still in flight instead of starting another", async () => {
      const resolvers = [];
      const fetch = viewerFetch(() => new Promise((resolve) => resolvers.push(resolve)));
      start({ state: "recording", fetch });

      vi.advanceTimersByTime(60_000);
      expect(fetch).toHaveBeenCalledTimes(2);
      expect(fetch.calls[0].signal.aborted).toBe(false);

      resolvers[0](viewerBody("r1", [{ at: 0, count: 50 }, { at: 60, count: 60 }], 61));
      await flush();
      expect(hook("viewer-now").textContent).toBe("60");

      vi.advanceTimersByTime(60_000);
      expect(fetch.calls.filter((call) => call.url.endsWith("/viewers"))).toHaveLength(2);
    });

    it("ignores a body for another recording", async () => {
      start({ state: "saved", fetch: viewerFetch(() => viewerBody("other")) });
      await flush();

      expect(hook("viewer-now").textContent).toBe("—");
    });

    it("follows the playhead in the readout and on the chart", async () => {
      start({ state: "saved", fetch: withSamples() });
      await flush();

      playhead(2300);
      expect(hook("viewer-at").textContent).toBe("Viewers at 38:20");
      expect(hook("viewer-count").textContent).toBe("1,658");
      const line = hook("viewer-chart").querySelector("[data-playhead]");
      expect(line.style.left).toBe("61.61%");
      expect(line.querySelector("[data-playhead-tag]").textContent).toBe("38:20");
      // The tag slides by the playhead's 0–1 position so it stays inside the chart at the ends.
      expect(Number(line.style.getPropertyValue("--at"))).toBeCloseTo(0.6161, 3);

      // Another recording's player events are not this chart's playhead.
      playhead(10, "r9");
      expect(hook("viewer-at").textContent).toBe("Viewers at 38:20");

      playhead(599);
      expect(hook("viewer-count").textContent).toBe("899");
    });

    it("shows a hover tooltip and clears it on leave", async () => {
      start({ state: "saved", fetch: withSamples() });
      await flush();
      chartBox();

      const chart = hook("viewer-chart");
      chart.dispatchEvent(new MouseEvent("pointermove", { clientX: 611, bubbles: true }));
      expect(hook("tip-viewers").textContent).toBe("38:00 · 1,658 viewers");

      chart.dispatchEvent(new MouseEvent("pointerleave"));
      expect(hook("tip-viewers").textContent).toBe("");
    });

    it("keeps an active tooltip through a live refresh", async () => {
      let samples = VIEWER_SAMPLES.slice(0, 3);
      start({ state: "recording", fetch: viewerFetch(() => viewerBody("r1", samples, 3733)) });
      await flush();
      chartBox();

      const chart = hook("viewer-chart");
      chart.dispatchEvent(new MouseEvent("pointermove", { clientX: 611, bubbles: true }));
      expect(hook("tip-viewers").textContent).toBe("38:00 · 1,658 viewers");

      samples = [...VIEWER_SAMPLES.slice(0, 2), { at: 2280, count: 1700 }];
      vi.advanceTimersByTime(60_000);
      await flush();

      expect(hook("tip-viewers").textContent).toBe("38:00 · 1,700 viewers");
      expect(hook("viewer-svg").querySelector("[data-crosshair]").getAttribute("visibility")).toBe("visible");
    });

    it("marks the chart active while touched, so the tooltip shows without hover", async () => {
      start({ state: "saved", fetch: withSamples() });
      await flush();
      chartBox();
      const chart = hook("viewer-chart");

      chart.dispatchEvent(new MouseEvent("pointerdown", { clientX: 611, button: 0, bubbles: true }));
      expect(chart.hasAttribute("data-active")).toBe(true);
      expect(hook("tip-viewers").textContent).toBe("38:00 · 1,658 viewers");

      chart.dispatchEvent(new MouseEvent("pointerup", { clientX: 611, bubbles: true }));
      expect(chart.hasAttribute("data-active")).toBe(false);
    });

    it("seeks through .NET on click and while dragging", async () => {
      start({ state: "saved", fetch: withSamples() });
      await flush();
      chartBox();
      const chart = hook("viewer-chart");
      const seeks = () => dotNet.calls.filter(([name]) => name === "Seek").map(([, at]) => at);

      chart.dispatchEvent(new MouseEvent("pointerdown", { clientX: 500, button: 0, bubbles: true }));
      await flush();
      expect(seeks()).toEqual([1866.5]);

      chart.dispatchEvent(new MouseEvent("pointermove", { clientX: 250, buttons: 1, bubbles: true }));
      await flush();
      expect(seeks()).toEqual([1866.5, 933.25]);

      chart.dispatchEvent(new MouseEvent("pointerup", { clientX: 250, bubbles: true }));
      chart.dispatchEvent(new MouseEvent("pointermove", { clientX: 900, bubbles: true }));
      await flush();
      expect(seeks()).toEqual([1866.5, 933.25]);
    });

    it("reports no samples, so the panel stays hidden, and treats 404 the same", async () => {
      const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
      start({ state: "saved", fetch: viewerFetch(() => 404) });
      await flush();

      expect(dotNet.calls).toEqual([["SetHasSamples", false]]);
      expect(hint().textContent).toBe("");
      expect(warn).not.toHaveBeenCalled();
    });

    it("writes the collapsed peak summary and does not follow the playhead", async () => {
      start({ state: "saved", fetch: withSamples() });
      await flush();
      expect(hint().textContent).toBe("peak 1,658 at 38:00");

      playhead(2300);
      expect(hint().textContent).toBe("peak 1,658 at 38:00");
      expect(hook("viewer-at").textContent).toBe("Viewers at 38:20");
    });

    it("shares the samples through the watch-data store for the Statistics overlay", async () => {
      const watchData = createWatchDataStore({ fetch: withSamples() });
      const observer = watchData.observe("r1", () => {});
      start({ state: "saved", watchData });
      await flush();

      expect(observer.viewers).toMatchObject({ recordingId: "r1", durationSec: 3733, samples: VIEWER_SAMPLES });
      watchData.reset();
    });

    it("fetches a finished recording once", async () => {
      const fetch = withSamples();
      start({ state: "saved", fetch });
      await flush();

      vi.advanceTimersByTime(180_000);
      await flush();
      expect(fetch).toHaveBeenCalledTimes(2);
    });

    it("refreshes every 60 s while live, and stops on dispose", async () => {
      const fetch = withSamples();
      start({ state: "recording", fetch });
      await flush();
      expect(fetch).toHaveBeenCalledTimes(2);

      vi.advanceTimersByTime(60_000);
      await flush();
      expect(fetch).toHaveBeenCalledTimes(4);

      chart.dispose();
      chart = null;
      vi.advanceTimersByTime(180_000);
      expect(fetch).toHaveBeenCalledTimes(4);
    });

    it("refetches on Reconnecting -> Recording", async () => {
      const fetch = withSamples();
      start({ state: "reconnecting", fetch });
      await flush();
      expect(fetch).toHaveBeenCalledTimes(2);

      chart.update({ state: "recording" });
      await flush();
      expect(fetch).toHaveBeenCalledTimes(4);
    });

    it("aborts pending requests on dispose", () => {
      const pending = viewerFetch(
        () => new Promise(() => {}),
        () => new Promise(() => {}),
      );
      start({ state: "saved", fetch: pending });

      chart.dispose();
      chart = null;
      expect(pending.calls[0].signal.aborted).toBe(true);
      expect(pending.calls[1].signal.aborted).toBe(true);
    });

    describe("wall clock and media gaps (ADR-0019)", () => {
      // 0..600s piece 1, 600..1200s unrecorded (10 min), 1200..1500s piece 2,
      // 1500..1590s ad break (1:30), 1590..1800s piece 3; wall=1800s, media=1110s.
      const PIECES = [
        { wallStart: 0, mediaStart: 0, seconds: 600 },
        { wallStart: 1200, mediaStart: 600, seconds: 300 },
        { wallStart: 1590, mediaStart: 900, seconds: 210 },
      ];
      const MEDIA_GAPS = [
        { kind: "unrecorded", wallStart: 600, mediaAt: 600, seconds: 600 },
        { kind: "ad", wallStart: 1500, mediaAt: 900, seconds: 90 },
      ];
      const GAP_SAMPLES = [
        { at: 0, count: 100 },
        { at: 60, count: 160 },
        { at: 600, count: 400 },
        { at: 900, count: 500 }, // sample during unrecorded stretch
        { at: 1200, count: 600 },
        { at: 1260, count: 660 },
        { at: 1500, count: 800 },
        { at: 1590, count: 900 },
        { at: 1800, count: 1000 },
      ];

      function fetchWithGaps() {
        return viewerFetch(
          () => viewerBody("r1", GAP_SAMPLES, 1800),
          () => timelineBody("r1", {
            state: "complete",
            mediaDurationSec: 1110,
            wallDurationSec: 1800,
            pieces: PIECES,
            mediaGaps: MEDIA_GAPS,
          }),
        );
      }

      it("maps media playhead to wall time on the tile, playhead line, and estimate across a gap", async () => {
        const watchData = createWatchDataStore({ fetch: fetchWithGaps() });
        start({ state: "saved", watchData });
        await flush();

        // Shares the timeline through the store for the chip and the Statistics Stream row.
        expect(watchData.snapshot("r1", "timeline")?.pieces).toEqual(PIECES);

        // Media 700 s is 100 s into piece 2 -> wall 1300 s (21:40).
        playhead(700);
        expect(hook("viewer-at").textContent).toBe("Viewers at 21:40");
        // Between wall 1260 (660) and 1500 (800): 660 + (40/240)*140 = 683.33 -> 683.
        expect(hook("viewer-count").textContent).toBe("683");
        const line = hook("viewer-chart").querySelector("[data-playhead]");
        expect(line.style.left).toBe("72.22%");
        expect(line.querySelector("[data-playhead-tag]").textContent).toBe("21:40");
      });

      it("renders unrecorded and ad bands, tooltips for both kinds, accessible sentence, and table rows", async () => {
        start({ state: "saved", fetch: fetchWithGaps() });
        await flush();
        chartBox();

        const svg = hook("viewer-svg");
        const bands = [...svg.querySelectorAll('[data-series="no-media"]')];
        expect(bands).toHaveLength(2);
        expect(bands.map((b) => b.getAttribute("data-gap-kind"))).toEqual(["unrecorded", "ad"]);
        expect(svg.querySelectorAll('[data-series="line"]')).toHaveLength(1);
        expect(svg.querySelectorAll('[data-series="area"]')).toHaveLength(1);
        expect(svg.querySelectorAll('[data-series="no-samples"]')).toHaveLength(1);

        // Accessible sentence adds "with 2 media gaps".
        expect(hook("viewer-chart").getAttribute("aria-label")).toContain(", with 2 media gaps.");

        // Hidden table includes chronological rows for both media gaps.
        const gapRows = [...document.querySelectorAll('[data-sk="rows-viewers"] tr[data-media-gap]')]
          .map((row) => [row.getAttribute("data-media-gap"), ...[...row.children].map((c) => c.textContent)]);
        expect(gapRows).toEqual([
          ["unrecorded", "10:00", "not recorded, 10 min"],
          ["ad", "25:00", "ad break, 1 min 30 s"],
        ]);

        // Hover over unrecorded band (wall 900 -> x=500 of 1000).
        const chartEl = hook("viewer-chart");
        chartEl.dispatchEvent(new MouseEvent("pointermove", { clientX: 500, bubbles: true }));
        expect(hook("tip-viewers").textContent).toBe("15:00 · 500 viewers\nNot recorded · 10:00");
        expect(hook("tip-viewers").querySelector(".tip-gap")?.textContent).toBe("Not recorded · 10:00");

        // Hover over ad break band (wall 1545 -> x=858 of 1000).
        chartEl.dispatchEvent(new MouseEvent("pointermove", { clientX: 858, bubbles: true }));
        expect(hook("tip-viewers").textContent).toContain("Ad break · 1:30");
        expect(hook("tip-viewers").querySelector(".tip-gap")?.textContent).toBe("Ad break · 1:30");

        // Hover over recorded piece 1 (wall 60 -> x=33 of 1000) shows only the sample line.
        chartEl.dispatchEvent(new MouseEvent("pointermove", { clientX: 33, bubbles: true }));
        expect(hook("tip-viewers").textContent).toBe("1:00 · 160 viewers");
        expect(hook("tip-viewers").querySelector(".tip-gap")).toBeNull();
      });

      it("void-seeks to gap mediaAt inside a no-media span, and to media end after the last piece", async () => {
        // Add 200 s uncovered tail after piece 3 (wall 1800..2000).
        start({
          state: "saved",
          fetch: viewerFetch(
            () => viewerBody("r1", [...GAP_SAMPLES, { at: 2000, count: 950 }], 2000),
            () => timelineBody("r1", {
              state: "complete",
              mediaDurationSec: 1110,
              wallDurationSec: 2000,
              pieces: PIECES,
              mediaGaps: MEDIA_GAPS,
            }),
          ),
        });
        await flush();
        chartBox();

        const chartEl = hook("viewer-chart");
        const seeks = () => dotNet.calls.filter(([name]) => name === "Seek").map(([, at]) => at);

        // Click inside unrecorded gap (wall 900 -> x=450 of 1000) -> seeks to gap mediaAt (600).
        chartEl.dispatchEvent(new MouseEvent("pointerdown", { clientX: 450, button: 0, bubbles: true }));
        await flush();
        expect(seeks()).toEqual([600]);

        // Drag into ad break (wall 1545 -> x=772.5 of 1000) -> seeks to ad break mediaAt (900).
        chartEl.dispatchEvent(new MouseEvent("pointermove", { clientX: 772.5, buttons: 1, bubbles: true }));
        await flush();
        expect(seeks()).toEqual([600, 900]);

        // Drag into piece 2 (wall 1300 -> x=650 of 1000) -> seeks to media 700.
        chartEl.dispatchEvent(new MouseEvent("pointermove", { clientX: 650, buttons: 1, bubbles: true }));
        await flush();
        expect(seeks()).toEqual([600, 900, 700]);

        // Drag past the last piece (wall 1900 -> x=950 of 1000) -> seeks to media end (1110).
        chartEl.dispatchEvent(new MouseEvent("pointermove", { clientX: 950, buttons: 1, bubbles: true }));
        await flush();
        expect(seeks()).toEqual([600, 900, 700, 1110]);
      });

      it("still renders viewer samples if /timeline fails", async () => {
        const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
        start({
          state: "saved",
          fetch: viewerFetch(
            () => viewerBody("r1", VIEWER_SAMPLES, 3733),
            () => 500,
          ),
        });
        await flush();

        expect(hook("viewer-now").textContent).toBe("1,492");
        expect(warn).toHaveBeenCalledOnce();
      });
    });
  });
});
