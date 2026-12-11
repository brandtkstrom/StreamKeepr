import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  boot,
  call,
  dispose,
  instanceOf,
  register,
  registered,
  update,
} from "../../src/StreamKeepr/wwwroot/js/islands.js";

function makeRoot() {
  // An island's root is rendered by Blazor, so it is in the document; a test that detaches it is
  // modelling a component that went away mid-boot.
  const root = document.createElement("div");
  document.body.append(root);
  return root;
}

describe("islands registry", () => {
  let created;

  beforeEach(() => {
    created = [];
    // Every test registers its own island name: the registry is module state, like the routers it
    // replaces, so a shared name would carry an instance between tests.
    register(
      "island-under-test",
      (root, options) => {
        const instance = {
          root,
          options,
          views: [],
          rendered: 0,
          update(view) {
            this.views.push(view);
          },
          bump(by = 1) {
            this.rendered += by;
            return this.rendered;
          },
          dispose: vi.fn(),
        };
        created.push(instance);
        return instance;
      },
      vi.fn(),
    );
  });

  it("creates one instance per root and answers it back", async () => {
    const root = makeRoot();
    const first = await boot("island-under-test", root, [{ start: 1 }]);

    expect(first.options).toEqual({ start: 1 });
    expect(instanceOf("island-under-test", root)).toBe(first);
  });

  it("does nothing without a root", async () => {
    expect(await boot("island-under-test", null, [])).toBeUndefined();
    expect(created).toHaveLength(0);
  });

  it("routes update through the island's own verb", async () => {
    const root = makeRoot();
    const instance = await boot("island-under-test", root, []);

    await update("island-under-test", root, [{ recordingId: "r1" }]);

    expect(instance.views).toEqual([{ recordingId: "r1" }]);
  });

  it("returns what a command returns", async () => {
    const root = makeRoot();
    await boot("island-under-test", root, []);

    expect(await call("island-under-test", root, "bump", [2])).toBe(2);
    expect(await call("island-under-test", root, "bump", [])).toBe(3);
  });

  it("ignores commands a root without an island did not receive", async () => {
    expect(await call("island-under-test", makeRoot(), "bump", [1])).toBeUndefined();
    expect(await update("island-under-test", makeRoot(), [{}])).toBeUndefined();
  });

  it("rejects a verb the island does not have", async () => {
    const root = makeRoot();
    await boot("island-under-test", root, []);

    await expect(call("island-under-test", root, "setTheater", [])).rejects.toThrow(
      'Island "island-under-test" has no verb "setTheater"',
    );
  });

  it("disposes the old instance and the factory's attachments when a root boots again", async () => {
    const root = makeRoot();
    const first = await boot("island-under-test", root, []);
    const second = await boot("island-under-test", root, []);

    expect(first.dispose).toHaveBeenCalled();
    expect(instanceOf("island-under-test", root)).toBe(second);
  });

  it("releases the instance on dispose and leaves a second dispose harmless", async () => {
    const root = makeRoot();
    const instance = await boot("island-under-test", root, []);

    dispose("island-under-test", root);
    dispose("island-under-test", root);

    expect(instance.dispose).toHaveBeenCalledTimes(1);
    expect(instanceOf("island-under-test", root)).toBeUndefined();
  });

  it("keeps two islands on one root apart", async () => {
    const root = makeRoot();
    register("second-island", (element) => ({ element, dispose: vi.fn() }));

    const first = await boot("island-under-test", root, []);
    const second = await boot("second-island", root, []);
    dispose("island-under-test", root);

    expect(instanceOf("second-island", root)).toBe(second);
    expect(instanceOf("island-under-test", root)).toBeUndefined();
    expect(second.element).toBe(root);
    expect(first.dispose).toHaveBeenCalled();
  });

  it("settles two boots of one root into one island", async () => {
    // The factories that own a subscription or an observer are async, so a second boot that does
    // not wait for the first would create two islands on the element and leak the earlier one.
    const root = makeRoot();
    let resolveFirst;
    const slow = new Promise((resolve) => {
      resolveFirst = resolve;
    });
    register("slow-island", async (element) => {
      await slow;
      const instance = { element, dispose: vi.fn() };
      created.push(instance);
      return instance;
    });

    const first = boot("slow-island", root, []);
    const second = boot("slow-island", root, []);
    resolveFirst();

    const [one, two] = await Promise.all([first, second]);

    expect(created).toHaveLength(2);
    expect(one.dispose).toHaveBeenCalled();
    expect(instanceOf("slow-island", root)).toBe(two);
  });

  it("settles three boots of one root into one island", async () => {
    // The wait re-reads the in-flight map, so a boot that resumed after the first one finished
    // does not start a second create of its own.
    const root = makeRoot();
    let resolveFirst;
    const first = new Promise((resolve) => {
      resolveFirst = resolve;
    });
    let gate = 0;
    register("slower-island", async (element) => {
      gate += 1;
      if (gate === 1) await first;
      const instance = { element, dispose: vi.fn() };
      created.push(instance);
      return instance;
    });

    const boots3 = [boot("slower-island", root, []), boot("slower-island", root, []), boot("slower-island", root, [])];
    resolveFirst();
    const settled = await Promise.all(boots3);

    // Each create disposes what it replaces, so only the last instance stays attached.
    expect(created).toHaveLength(3);
    expect(settled[0].dispose).toHaveBeenCalled();
    expect(settled[1].dispose).toHaveBeenCalled();
    expect(instanceOf("slower-island", root)).toBe(settled[2]);
  });

  it("tears down an island whose component disposed before its boot finished", async () => {
    // A slow factory (the player awaits its media) gives the component time to dispose first; the
    // boot must not leave an island nobody owns listening for a circuit that is gone.
    const root = makeRoot();
    let finish;
    const slow = new Promise((resolve) => {
      finish = resolve;
    });
    register("slow-boot-island", async (element) => {
      await slow;
      const instance = { element, dispose: vi.fn() };
      created.push(instance);
      return instance;
    });

    const booting = boot("slow-boot-island", root, []);
    // The component was replaced, so Blazor took its element out of the document before disposing.
    root.remove();
    dispose("slow-boot-island", root);
    finish();

    await expect(booting).resolves.toBeUndefined();
    expect(created).toHaveLength(1);
    expect(created[0].dispose).toHaveBeenCalled();
    expect(instanceOf("slow-boot-island", root)).toBeUndefined();
  });

  it("keeps an island whose late dispose lands after a new boot started", async () => {
    // A replaced component's dispose reaches the browser while its successor is still creating, on
    // the same element and with the same island name. The successor's island must survive: taking
    // it down here is how a live panel ends up with no island behind it.
    const root = makeRoot();
    let finish;
    const slow = new Promise((resolve) => {
      finish = resolve;
    });
    register("hand-over-island", async (element) => {
      await slow;
      const instance = { element, dispose: vi.fn() };
      created.push(instance);
      return instance;
    });

    const booting = boot("hand-over-island", root, []);
    dispose("hand-over-island", root);
    finish();

    const instance = await booting;
    expect(instance).toBeDefined();
    expect(instanceOf("hand-over-island", root)).toBe(instance);
  });

  it("refuses a registration without a factory", () => {
    expect(() => register("broken", null)).toThrow('Island "broken" needs a create function.');
    expect(() => register("broken", () => ({}), "nope")).toThrow(
      'Island "broken" needs a dispose function or none.',
    );
  });
});

describe("islands registry with a module island", () => {
  it("registers the player island when its module loads", async () => {
    expect(registered("player")).toBe(false);

    await import("/Components/Features/Player/VideoPlayer.razor.js");

    expect(registered("player")).toBe(true);
  });

  it("attaches the island on the first boot of a module that still has to load", async () => {
    // The first boot awaits the module import, which puts the boot in flight before the factory
    // runs; treating that moment as a cancel would tear down the island it just created.
    document.body.innerHTML = '<input type="search" data-search value="" />';
    const root = document.querySelector("[data-search]");

    const instance = await boot("search", root, [{ invokeMethodAsync: vi.fn() }]);

    expect(instance).toBeDefined();
    expect(instanceOf("search", root)).toBe(instance);
    dispose("search", root);
    document.body.innerHTML = "";
  });

  it("reports an island name it has no module for", async () => {
    await expect(boot("nope", makeRoot(), [])).rejects.toThrow('Unknown island "nope".');
  });
});
