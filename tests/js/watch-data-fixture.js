import { vi } from "vitest";
import { createWatchDataStore } from "/js/watch-data.js";

async function flush() {
  for (let index = 0; index < 10; index++) await Promise.resolve();
}

/**
 * A real watch-data store fed by a fake fetch, for islands that only observe it. `publish` makes
 * the store load the given bodies, as the Viewers chart would; `fetch` counts what the islands
 * themselves request (passive observers must request nothing).
 */
export function createFedWatchData() {
  const bodies = new Map();
  const fetch = vi.fn(async (url) => {
    const [, id, resource] = /\/api\/recordings\/([^/]+)\/(timeline|viewers)$/.exec(url);
    const body = bodies.get(`${decodeURIComponent(id)}/${resource}`);
    if (!body) return { ok: false, status: 404, json: async () => ({}) };
    return { ok: true, status: 200, json: async () => body };
  });
  const store = createWatchDataStore({ fetch });
  const subscriptions = new Map();

  /**
   * @param {string} recordingId
   * @param {{ viewers?: object, timeline?: object }} data payloads without `recordingId`
   */
  async function publish(recordingId, data) {
    for (const [resource, body] of Object.entries(data)) {
      bodies.set(`${recordingId}/${resource}`, { recordingId, ...body });
      const key = `${recordingId}/${resource}`;
      const existing = subscriptions.get(key);
      if (existing) existing.refresh();
      else subscriptions.set(key, store.acquire(recordingId, { resources: [resource] }));
    }
    await flush();
  }

  return { store, fetch, publish };
}
