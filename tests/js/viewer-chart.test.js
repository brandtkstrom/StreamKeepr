import { describe, expect, it } from "vitest";
import {
  drawViewerChart,
  estimateViewersAtMedia,
  formatCompactCount,
  formatGapDuration,
  formatMediaGapTableValue,
  formatViewerTip,
  NO_SAMPLE_GAP_SEC,
  viewerChartBandAt,
  viewerChartGeometry,
  viewerChartLabel,
  viewerChartPointAt,
  viewerChartTimeAt,
  viewerCountEstimateAt,
  viewerSummary,
} from "../../src/StreamKeepr/wwwroot/js/viewer-chart.js";

const SAMPLES = [
  { at: 0, count: 380 },
  { at: 600, count: 900 },
  { at: 2280, count: 1658 },
  { at: 3000, count: 1658 },
  { at: 3720, count: 1492 },
];

describe("viewerSummary", () => {
  it("derives now, peak with its first time, and the rounded average", () => {
    expect(viewerSummary(SAMPLES)).toEqual({
      now: 1492,
      peak: 1658,
      peakAt: 2280,
      average: 1218,
    });
  });

  it("is all null without samples", () => {
    expect(viewerSummary([])).toEqual({ now: null, peak: null, peakAt: null, average: null });
    expect(viewerSummary(undefined)).toEqual({ now: null, peak: null, peakAt: null, average: null });
  });
});

describe("viewerCountEstimateAt", () => {
  it("returns the exact sample on a sample time", () => {
    expect(viewerCountEstimateAt(SAMPLES, 0)).toEqual({ count: 380, estimated: false });
    expect(viewerCountEstimateAt(SAMPLES, 600)).toEqual({ count: 900, estimated: false });
    expect(viewerCountEstimateAt(SAMPLES, 2280)).toEqual({ count: 1658, estimated: false });
  });

  it("interpolates linearly between samples with different counts", () => {
    expect(viewerCountEstimateAt(SAMPLES, 300)).toEqual({ count: 640, estimated: true });
    expect(viewerCountEstimateAt(SAMPLES, 599.9)).toEqual({ count: 900, estimated: true });
  });

  it("treats equal neighbours as an exact count between samples", () => {
    expect(viewerCountEstimateAt(SAMPLES, 2400)).toEqual({ count: 1658, estimated: false });
  });

  it("clamps to the first or last sample outside the series", () => {
    expect(viewerCountEstimateAt([{ at: 10, count: 5 }], 9)).toEqual({ count: 5, estimated: true });
    expect(viewerCountEstimateAt(SAMPLES, 9999)).toEqual({ count: 1492, estimated: true });
    expect(viewerCountEstimateAt([{ at: 10, count: 5 }], 10)).toEqual({ count: 5, estimated: false });
    expect(viewerCountEstimateAt(SAMPLES, 3720)).toEqual({ count: 1492, estimated: false });
  });

  it("is empty without samples or a finite playhead", () => {
    expect(viewerCountEstimateAt([], 9)).toEqual({ count: null, estimated: false });
    expect(viewerCountEstimateAt(SAMPLES, Number.NaN)).toEqual({ count: null, estimated: false });
  });
});

describe("estimateViewersAtMedia", () => {
  const PIECES = [
    { wallStart: 0, mediaStart: 0, seconds: 600 },
    { wallStart: 1200, mediaStart: 600, seconds: 2520 },
  ];

  it("maps the media playhead to wall time through the timeline, then estimates there", () => {
    // Media 900 is wall 1500 (after a 600 s unrecorded span): between 900 at 600 and 1,658 at 2280.
    expect(estimateViewersAtMedia({ samples: SAMPLES }, { pieces: PIECES }, 900)).toEqual({
      wallAt: 1500, count: 1306, estimated: true,
    });
  });

  it("falls back to media time without a timeline, and has no count without samples", () => {
    expect(estimateViewersAtMedia({ samples: SAMPLES }, null, 600)).toEqual({
      wallAt: 600, count: 900, estimated: false,
    });
    expect(estimateViewersAtMedia(null, { pieces: PIECES }, 900)).toEqual({
      wallAt: 1500, count: null, estimated: false,
    });
  });
});

describe("formatting", () => {
  it("formats the hover tooltip as timecode and grouped count, plus gap line over a band", () => {
    expect(formatViewerTip(2280, 1658)).toBe("38:00 · 1,658 viewers");
    expect(formatViewerTip(3733, 1)).toBe("1:02:13 · 1 viewer");
    expect(formatViewerTip(2280, 1658, { kind: "unrecorded", seconds: 632 }))
      .toBe("38:00 · 1,658 viewers\nNot recorded · 10:32");
    expect(formatViewerTip(2280, 1658, { kind: "ad", seconds: 90 }))
      .toBe("38:00 · 1,658 viewers\nAd break · 1:30");
  });

  it("formats media gap durations and table descriptions", () => {
    expect(formatGapDuration(30)).toBe("30 s");
    expect(formatGapDuration(90)).toBe("1 min 30 s");
    expect(formatGapDuration(600)).toBe("10 min");
    expect(formatGapDuration(3600)).toBe("1 hr");
    expect(formatGapDuration(3900)).toBe("1 hr 5 min");
    expect(formatMediaGapTableValue({ kind: "unrecorded", seconds: 600 })).toBe("not recorded, 10 min");
    expect(formatMediaGapTableValue({ kind: "ad", seconds: 90 })).toBe("ad break, 1 min 30 s");
  });

  it("labels gridlines with compact numbers", () => {
    expect(formatCompactCount(0)).toBe("0");
    expect(formatCompactCount(500)).toBe("500");
    expect(formatCompactCount(1000)).toBe("1k");
    expect(formatCompactCount(2500)).toBe("2.5k");
    expect(formatCompactCount(2_000_000)).toBe("2M");
  });

  it("summarises the chart in one sentence for its img label, including media gaps", () => {
    expect(viewerChartLabel(SAMPLES, { live: true })).toBe(
      "Viewer count over the recording: from 380 at the start to a peak of 1,658 at 38:00, 1,492 now.");
    expect(viewerChartLabel(SAMPLES, { live: false })).toBe(
      "Viewer count over the recording: from 380 at the start to a peak of 1,658 at 38:00, 1,492 at the end.");
    expect(viewerChartLabel(SAMPLES, { live: false, mediaGaps: [{ kind: "unrecorded", wallStart: 600, mediaAt: 600, seconds: 600 }] })).toBe(
      "Viewer count over the recording: from 380 at the start to a peak of 1,658 at 38:00, 1,492 at the end, with 1 media gap.");
    expect(viewerChartLabel(SAMPLES, {
      live: true,
      mediaGaps: [
        { kind: "unrecorded", wallStart: 600, mediaAt: 600, seconds: 600 },
        { kind: "ad", wallStart: 1500, mediaAt: 900, seconds: 90 },
      ],
    })).toBe(
      "Viewer count over the recording: from 380 at the start to a peak of 1,658 at 38:00, 1,492 now, with 2 media gaps.");
    expect(viewerChartLabel([{ at: 0, count: 1 }], { live: false })).toBe(
      "Viewer count over the recording: 1 viewer at 0:00.");
    expect(viewerChartLabel([], { live: false })).toBe("No viewer data for this recording.");
  });
});

describe("viewerChartGeometry", () => {
  it("plots the whole recording timeline, with x as wall-clock time for <= 90 s sample spacing", () => {
    const geometry = viewerChartGeometry(
      [{ at: 0, count: 500 }, { at: 60, count: 1000 }],
      { durationSec: 60 });

    expect(geometry.domain).toBe(60);
    expect(geometry.top).toBe(1000);
    expect(geometry.linePath).toBe("M0 50 L1000 0");
    expect(geometry.areaPath).toBe("M0 50 L1000 0 L1000 100 L0 100 Z");
    expect(geometry.noSamplesPath).toBe("");
  });

  it("draws a dashed no-samples bridge when consecutive samples are more than 90 s apart", () => {
    expect(NO_SAMPLE_GAP_SEC).toBe(90);
    const geometry = viewerChartGeometry(
      [
        { at: 0, count: 500 },
        { at: 60, count: 600 },
        { at: 150, count: 700 }, // exactly 90 s apart -> solid
        { at: 300, count: 800 }, // 150 s apart -> bridge
        { at: 360, count: 1000 }, // 60 s apart -> solid
      ],
      { durationSec: 360 },
    );

    expect(geometry.bridges).toHaveLength(1);
    expect(geometry.bridges[0][0].at).toBe(150);
    expect(geometry.bridges[0][1].at).toBe(300);
    expect(geometry.noSamplesPath).toBe("M416.67 30 L833.33 20");
    expect(geometry.linePath).toBe("M0 50 L166.67 40 L416.67 30 M833.33 20 L1000 0");
    expect(geometry.areaPath).toContain("L416.67 100 L0 100 Z");
    expect(geometry.areaPath).toContain("M833.33 20 L1000 0 L1000 100 L833.33 100 Z");
  });

  it("derives no-media bands for explicit media gaps plus uncovered start and end", () => {
    const geometry = viewerChartGeometry(
      [{ at: 0, count: 100 }, { at: 60, count: 200 }, { at: 1000, count: 300 }],
      {
        durationSec: 1000,
        pieces: [
          { wallStart: 50, mediaStart: 0, seconds: 250 },
          { wallStart: 500, mediaStart: 250, seconds: 200 },
          { wallStart: 790, mediaStart: 450, seconds: 110 },
        ],
        mediaGaps: [
          { kind: "unrecorded", wallStart: 300, mediaAt: 250, seconds: 200 },
          { kind: "ad", wallStart: 700, mediaAt: 450, seconds: 90 },
        ],
      },
    );

    expect(geometry.noMediaBands).toEqual([
      { start: 0, end: 50, seconds: 50, kind: "unrecorded", mediaAt: 0, x: 0, width: 50 },
      { start: 300, end: 500, seconds: 200, kind: "unrecorded", mediaAt: 250, x: 300, width: 200 },
      { start: 700, end: 790, seconds: 90, kind: "ad", mediaAt: 450, x: 700, width: 90 },
      { start: 900, end: 1000, seconds: 100, kind: "unrecorded", mediaAt: 560, x: 900, width: 100 },
    ]);
  });

  it("enforces a 1 px minimum width for narrow bands at the chart's rendered pixel width", () => {
    // A 2 s gap in a 7200 s recording is 0.278 viewBox units naturally (< 1 px).
    const narrowGap = [{ kind: "ad", wallStart: 3600, mediaAt: 3600, seconds: 2 }];
    const at1000px = viewerChartGeometry([{ at: 0, count: 10 }], {
      durationSec: 7200,
      mediaGaps: narrowGap,
      widthPx: 1000,
    });
    expect(at1000px.noMediaBands).toHaveLength(1);
    expect(at1000px.noMediaBands[0].width).toBe(1);

    // At 500 px rendered width, 1 CSS px = 2 viewBox units.
    const at500px = viewerChartGeometry([{ at: 0, count: 10 }], {
      durationSec: 7200,
      mediaGaps: narrowGap,
      widthPx: 500,
    });
    expect(at500px.noMediaBands[0].width).toBe(2);
  });

  it("does not add a phantom uncovered band for sub-second duration rounding", () => {
    const geometry = viewerChartGeometry([{ at: 0, count: 10 }], {
      durationSec: 100,
      pieces: [{ wallStart: 0, mediaStart: 0, seconds: 99.6 }],
      mediaGaps: [],
    });
    expect(geometry.noMediaBands).toEqual([]);
  });

  it("leaves room after the last sample when the recording runs on", () => {
    const geometry = viewerChartGeometry(SAMPLES, { durationSec: 3733 });
    const peak = geometry.points[2];

    expect(peak.x).toBeCloseTo(610.77, 2);
    expect(peak.y).toBeCloseTo(17.1, 2);
    expect(geometry.points.at(-1).x).toBeLessThan(1000);
  });

  it("extends the domain to a sample past the reported duration", () => {
    expect(viewerChartGeometry(SAMPLES, { durationSec: 3000 }).domain).toBe(3720);
    expect(viewerChartGeometry([{ at: 0, count: 3 }], { durationSec: 0 }).domain).toBe(1);
  });

  it("has three gridlines at 0, half and a rounded maximum", () => {
    const labels = (samples) => viewerChartGeometry(samples, { durationSec: 60 })
      .yTicks.map((tick) => [tick.label, tick.fraction]);

    expect(labels(SAMPLES)).toEqual([["0", 0], ["1k", 0.5], ["2k", 1]]);
    expect(labels([{ at: 0, count: 380 }])).toEqual([["0", 0], ["250", 0.5], ["500", 1]]);
    expect(labels([{ at: 0, count: 0 }])).toEqual([["0", 0], ["5", 0.5], ["10", 1]]);
  });

  it("labels the x axis with four or five timecodes, ending at the duration", () => {
    const labels = (durationSec) => viewerChartGeometry(SAMPLES, { durationSec })
      .xTicks.map((tick) => tick.label);

    expect(labels(3733)).toEqual(["0:00", "15:00", "30:00", "45:00", "1:02:13"]);
    expect(labels(4400)).toEqual(["0:00", "20:00", "40:00", "1:00:00", "1:13:20"]);
    expect(viewerChartGeometry([{ at: 0, count: 1 }], { durationSec: 120 })
      .xTicks.map((tick) => tick.label)).toEqual(["0:00", "0:30", "1:00", "1:30", "2:00"]);

    // Durations between the round steps still get four labels, never three.
    const shortLabels = (durationSec) => viewerChartGeometry([{ at: 0, count: 1 }], { durationSec })
      .xTicks.map((tick) => tick.label);
    expect(shortLabels(290)).toEqual(["0:00", "1:30", "3:00", "4:50"]);
    expect(shortLabels(1450)).toEqual(["0:00", "6:00", "12:00", "18:00", "24:10"]);
    for (const durationSec of [45, 61, 290, 599, 1450, 2500, 7322, 20_000, 80_000])
      expect(shortLabels(durationSec).length, `${durationSec} s`).toBeGreaterThanOrEqual(4);

    const ticks = viewerChartGeometry(SAMPLES, { durationSec: 3733 }).xTicks;
    expect(ticks[0].fraction).toBe(0);
    expect(ticks[1].fraction).toBeCloseTo(900 / 3733, 6);
    expect(ticks.at(-1).fraction).toBe(1);

    // A session that outgrows the day-scale steps still gets four or five labels.
    const weeks = viewerChartGeometry([{ at: 0, count: 1 }], { durationSec: 1_515_012 })
      .xTicks.map((tick) => tick.label);
    expect(weeks).toHaveLength(5);
    expect(weeks.at(-1)).toBe("420:50:12");
  });
});

describe("chart pointer mapping", () => {
  const geometry = viewerChartGeometry(SAMPLES, {
    durationSec: 3733,
    mediaGaps: [
      { kind: "unrecorded", wallStart: 1000, mediaAt: 1000, seconds: 500 },
      { kind: "ad", wallStart: 2500, mediaAt: 2000, seconds: 90 },
    ],
  });

  it("maps a horizontal fraction to wall-clock time, clamped to the timeline", () => {
    expect(viewerChartTimeAt(geometry, 0.5)).toBeCloseTo(1866.5, 6);
    expect(viewerChartTimeAt(geometry, -1)).toBe(0);
    expect(viewerChartTimeAt(geometry, 2)).toBe(3733);
  });

  it("finds the nearest sample to a fraction", () => {
    expect(viewerChartPointAt(geometry, 2300 / 3733)).toMatchObject({ at: 2280, count: 1658 });
    expect(viewerChartPointAt(geometry, 1)).toMatchObject({ at: 3720, count: 1492 });
    expect(viewerChartPointAt(viewerChartGeometry([], { durationSec: 10 }), 0.5)).toBeNull();
  });

  it("finds the no-media band under a fraction, or null over recorded media", () => {
    expect(viewerChartBandAt(geometry, 500 / 3733)).toBeNull();
    expect(viewerChartBandAt(geometry, 1200 / 3733)).toMatchObject({ kind: "unrecorded", seconds: 500 });
    expect(viewerChartBandAt(geometry, 2545 / 3733)).toMatchObject({ kind: "ad", seconds: 90 });
  });
});

describe("drawViewerChart with media gaps and bridges", () => {
  it("draws no-media bands, dimmed warning signal, no-samples bridges, and wall-mapped chapters", () => {
    const chart = document.createElement("div");
    const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    chart.append(svg);

    const pieces = [
      { wallStart: 0, mediaStart: 0, seconds: 100 },
      { wallStart: 300, mediaStart: 100, seconds: 200 },
    ];
    const mediaGaps = [
      { kind: "unrecorded", wallStart: 100, mediaAt: 100, seconds: 200 },
    ];
    const samples = [
      { at: 0, count: 100 },
      { at: 60, count: 200 },
      { at: 200, count: 250 }, // inside gap, > 90 s from 60 -> bridge + drawn inside gap
      { at: 260, count: 300 }, // inside gap, 60 s from 200 -> solid inside gap
      { at: 320, count: 400 },
    ];
    const geometry = viewerChartGeometry(samples, { durationSec: 500, pieces, mediaGaps });
    drawViewerChart(chart, svg, geometry, { chapters: [150], pieces });

    const bands = [...svg.querySelectorAll('[data-series="no-media"]')];
    expect(bands).toHaveLength(1);
    expect(bands[0].getAttribute("data-gap-kind")).toBe("unrecorded");
    expect(bands[0].getAttribute("x")).toBe("200");
    expect(bands[0].getAttribute("width")).toBe("400");

    expect(svg.querySelectorAll('[data-series="line"]')).toHaveLength(1);
    expect(svg.querySelectorAll('[data-series="area"]')).toHaveLength(1);
    expect(svg.querySelectorAll('[data-series="no-samples"]')).toHaveLength(1);
    expect(svg.querySelectorAll(".no-media-signal .no-media-line")).toHaveLength(2);
    expect(svg.querySelectorAll(".no-media-signal .no-media-area")).toHaveLength(1);

    // Chapter at media 150 maps to wall 350 (70% of 500).
    const chapters = [...chart.querySelectorAll("[data-chapter]")];
    expect(chapters).toHaveLength(1);
    expect(chapters[0].style.left).toBe("70%");
  });
});
