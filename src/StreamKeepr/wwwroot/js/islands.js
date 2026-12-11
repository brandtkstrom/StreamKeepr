// One registry for the JS islands Blazor drives (frontend foundation contract §11, ADR 0022).
// An island module owns its DOM and registers one factory; this module owns the per-root instance
// map and the four verbs Blazor calls — boot, update, call, dispose.
//
// Before this, every island hand-wrote the same router: a module-level WeakMap plus one exported
// function per verb. A new island now costs one `register(...)` call, and its verbs are a method
// list rather than an export list.
//
// Arguments arrive as one array because .NET hands them to a JS function that way; `call` therefore
// spreads nothing and a Razor call site reads as island, verb, root, arguments.

// Island name → module. Paths are app-root absolute, the same shape the browser resolves and the
// same shape Vitest maps onto the source tree, so no island path depends on where this file sits.
const MODULES = {
  player: "/Components/Features/Player/VideoPlayer.razor.js",
  chat: "/Components/Features/Chat/ChatPane.razor.js",
  "chat-prefs": "/Components/Features/Chat/ChatPreferencesPopover.razor.js",
  "chat-settings": "/Components/Features/Settings/ChatSettings.razor.js",
  stats: "/Components/Features/Player/StatsPanel.razor.js",
  "viewer-chart": "/Components/Features/Player/ViewerChart.razor.js",
  "viewer-count": "/Components/Features/Player/ViewerCountValue.razor.js",
  shell: "/Components/Layout/AppShell.razor.js",
  twitch: "/Components/Features/Auth/TwitchAccount.razor.js",
  details: "/Components/Features/Details/RecordingDetails.razor.js",
  "home-rows": "/Components/Features/Home/HomeRows.razor.js",
  "library-drawer": "/Components/Features/Library/LibraryDrawer.razor.js",
  search: "/Components/Features/Library/SearchField.razor.js",
  "settings-exit": "/Components/Features/Settings/SettingsExit.razor.js",
};

/** Registered factories, by island name. */
const factories = new Map();
/** Live islands, by root then name: one root can host more than one island. */
const instances = new WeakMap();
/** Boots in flight, by root then name, so two boots of one root cannot both create an island. */
const boots = new WeakMap();
/** Module loads, so concurrent calls import an island once. */
const loads = new Map();

/**
 * Declares an island. `create(root, ...args)` returns the island's instance; `dispose(root,
 * instance)` releases what the factory attached outside it.
 */
export function register(name, create, dispose) {
  if (typeof name !== "string" || !name) throw new TypeError("An island needs a name.");
  if (typeof create !== "function") throw new TypeError(`Island "${name}" needs a create function.`);
  if (dispose !== undefined && typeof dispose !== "function") {
    throw new TypeError(`Island "${name}" needs a dispose function or none.`);
  }
  factories.set(name, { create, dispose });
}

/** The instance a root currently holds for an island, or undefined before boot. */
export function instanceOf(name, root) {
  return root ? instances.get(root)?.get(name) : undefined;
}

/** Whether an island has registered its factory; a module registers itself when it loads. */
export function registered(name) {
  return factories.has(name);
}

/**
 * Creates (or replaces) an island for a root. A root that already holds one is disposed first, so a
 * re-render never leaves two islands attached to one element. A missing root is not an error:
 * Blazor can call before the element exists.
 */
export async function boot(name, root, args = []) {
  if (!root) return undefined;

  // A second boot on one root waits for the first: disposing and re-creating inside a create()
  // that has not resolved yet would leave two islands attached to the element. The loop re-reads
  // the map after every wait, so three concurrent boots still settle into one island.
  let pending;
  while ((pending = inFlight(root).get(name))) await pending.catch(() => undefined);

  const creating = createIsland(name, root, args);
  inFlight(root).set(name, creating);
  try {
    return await creating;
  } finally {
    inFlight(root).delete(name);
  }
}

async function createIsland(name, root, args) {
  if (!factories.has(name)) await load(name);
  const definition = factories.get(name);
  if (!definition) throw new Error(`Island "${name}" did not register while loading.`);
  // Release, not dispose: this boot is in flight, and disposing would cancel itself.
  release(name, root);
  const value = await definition.create(root, ...args);
  if (value == null) return undefined;
  if (!root.isConnected) {
    // The component went away while this boot was still creating: its element left the document,
    // so nothing owns this island. Tear it down here rather than leave it listening for a circuit
    // that is gone. A root that is still in the document belongs to whichever component renders it
    // now, so a dispose that arrives this late must not take the island with it.
    try {
      definition.dispose?.(root, value);
    } finally {
      value.dispose?.();
    }
    return undefined;
  }
  byName(root).set(name, value);
  return value;
}

/** A render, carrying the island's view. Separate from `call`, so a render never names a verb. */
export async function update(name, root, args = []) {
  return invoke(name, root, "update", args);
}

/** A command: the named method on the island's instance. */
export async function call(name, root, verb, args = []) {
  return invoke(name, root, verb, args);
}

/** Releases the island for a root, if it holds one. */
export function dispose(name, root) {
  if (!root) return;
  // A boot that is still creating cannot be stopped, and it decides for itself whether to keep what
  // it built: an island whose root left the document is torn down by createIsland. Recording the
  // dispose here instead would also cancel a successor's boot, because a late dispose from a
  // replaced component arrives while the new component is still creating.
  release(name, root);
}

/** Tears an attached island down. Separate from `dispose` so a boot replacing an island does not
 * cancel itself. */
function release(name, root) {
  const value = instanceOf(name, root);
  if (value === undefined) return;
  const holder = instances.get(root);
  holder?.delete(name);
  if (holder?.size === 0) instances.delete(root);
  try {
    factories.get(name)?.dispose?.(root, value);
  } finally {
    value.dispose?.();
  }
}

async function invoke(name, root, verb, args) {
  const value = instanceOf(name, root);
  if (value === undefined) return undefined;
  const method = value[verb];
  if (typeof method !== "function") {
    throw new TypeError(`Island "${name}" has no verb "${verb}".`);
  }
  return method.apply(value, args);
}

function byName(root) {
  let holder = instances.get(root);
  if (!holder) {
    holder = new Map();
    instances.set(root, holder);
  }
  return holder;
}

function inFlight(root) {
  let holder = boots.get(root);
  if (!holder) {
    holder = new Map();
    boots.set(root, holder);
  }
  return holder;
}

function load(name) {
  const pending = loads.get(name);
  if (pending) return pending;
  const specifier = MODULES[name];
  if (!specifier) return Promise.reject(new Error(`Unknown island "${name}".`));
  // A failed import is not cached: a transient network failure would otherwise reject every
  // later boot of that island for the life of the page.
  const loading = import(/* @vite-ignore */ specifier).catch((error) => {
    loads.delete(name);
    throw error;
  });
  loads.set(name, loading);
  return loading;
}
