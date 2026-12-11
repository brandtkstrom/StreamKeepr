import { describe, expect, it, vi } from "vitest";
import { scrollRow } from "../../src/StreamKeepr/Components/Features/Home/HomeRows.razor.js";
import { boot, call, dispose } from "../../src/StreamKeepr/wwwroot/js/islands.js";

function row(clientWidth, reducedMotion = false) {
  return {
    clientWidth,
    scrollBy: vi.fn(),
    ownerDocument: {
      defaultView: { matchMedia: (query) => ({ matches: reducedMotion && query.includes("reduce") }) },
    },
  };
}

describe("HomeRows.razor.js", () => {
  it("scrolls a row by its visible width in either direction", () => {
    const element = row(800);

    scrollRow(element, 1);
    scrollRow(element, -1);

    expect(element.scrollBy.mock.calls).toEqual([
      [{ left: 800, behavior: "smooth" }],
      [{ left: -800, behavior: "smooth" }],
    ]);
  });

  it("jumps instead of gliding under reduced motion", () => {
    const element = row(500, true);

    scrollRow(element, 1);

    expect(element.scrollBy).toHaveBeenCalledWith({ left: 500, behavior: "auto" });
  });

  it("ignores a missing row", () => {
    expect(() => scrollRow(null, 1)).not.toThrow();
  });

  it("scrolls the Recent row from the rows container the island is rooted on", async () => {
    // HomeRows.razor renders the container before the library loads, so the island's root holds
    // the row that arrives later; the scroll verb looks it up rather than capturing an element.
    vi.stubGlobal("matchMedia", () => ({ matches: false }));

    const container = document.createElement("div");
    container.setAttribute("data-home-rows", "");
    document.body.append(container);

    const island = await boot("home-rows", container);
    expect(island).toBeDefined();
    try {
      // No row yet: a chevron pressed while the library loads is a no-op, not an error.
      await call("home-rows", container, "scroll", [1]);

      const recentRow = document.createElement("ul");
      recentRow.setAttribute("data-recent-row", "");
      recentRow.scrollBy = vi.fn();
      Object.defineProperty(recentRow, "clientWidth", { configurable: true, value: 700 });
      container.append(recentRow);

      await call("home-rows", container, "scroll", [-1]);

      expect(recentRow.scrollBy).toHaveBeenCalledWith({ left: -700, behavior: "smooth" });
    } finally {
      dispose("home-rows", container);
      document.body.replaceChildren();
      vi.unstubAllGlobals();
    }
  });
});
