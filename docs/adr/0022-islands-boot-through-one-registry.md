# JS islands boot through one registry

## Status

Accepted (2026-12-10).

## Context

Fourteen collocated `.razor.js` modules drive DOM that Blazor owns: the player, the chat pane, the stats panels, the app shell, the details summary, the search field and the rest. Each one hand-wrote the same plumbing on both sides. In JS, a module-level `WeakMap` keyed by root, one exported function per verb, and its own idea of what to do when the root is missing or has been replaced. In C#, every component resolved its own module document with `InvokeAsync<IJSObjectReference>("import", …)` and held it in a field for the component's lifetime, so a module path was spelled again in every component and an `IJSObjectReference` leaked into every component that needed `DisposeAsync` handling.

The cost was not the repeated lines but the missing seam: a test that wanted to know "did this component ask its island to do the thing" had to know which module path and which exported function name that component used, so a rename in the JS moved a test in C#, and a component that forgot to dispose its reference failed only in the browser.

## Decision

Every island boots through `wwwroot/js/islands.js`.

- The registry maps an island name to its module (`MODULES`, app-root absolute), imports that module once per page, and keeps the module's instances in a `WeakMap` keyed by root and then by island, so one element can host more than one island and a disposed component's element is still collectible.
- A module registers a factory: `register(name, create, dispose?)`, where `create(root, ...args)` returns the instance whose methods are the island's verbs. Registrations and instances live per page and per root; the registry keeps no mutable state of its own beyond those maps. A module may keep a module-level cache when one observer must serve every instance (the stats poll asks once for all players), but that cache is keyed by root so an island's state still belongs to its element.
- The verbs are `boot`, `update` (a render carrying the island's view), `call` (a named command) and `dispose`. Booting a root that already holds that island disposes it first, so a re-render never leaves two islands on one element, and a second boot that lands while the first is still creating waits for it instead of racing; a missing root is a no-op, because Blazor can call before the element exists; an unknown island rejects; a failed module import is not cached, so a transient network error does not disable that island for the rest of the page; a verb the instance does not have throws. Registering a name twice replaces the first registration, which is what lets a test stand in for a module.
- **The document decides who owns a boot, not a dispose.** A boot that is still creating cannot be stopped, so when it resolves it keeps its island only if the root is still in the document, and tears it down otherwise. Recording a dispose to cancel a pending boot looks equivalent and is not: the dispose of a *replaced* component arrives after its successor has started booting the same element under the same island name, so a recorded cancel takes down the live island and leaves the page with a root that has no island behind it — a hidden readout, dead shortcuts, a player that ignores its keys.
- `Components/Islands.cs` is the one C# seam: `BootAsync`, `UpdateAsync`, `CallAsync`, `CallAsync<T>` and `DisposeAsync` take an `IJSRuntime`, an island name, a root and arguments. Component code names an island and a verb and never holds an `IJSObjectReference` for one.
- `island-icons.js`, `prefs.js`, `circuit.js` and the shared data modules have no component root and are imported, not booted.
- `Pages/SignIn.razor` renders without a circuit, so it cannot call the C# seam: its module `<script>` imports the registry and calls `boot("twitch", …)` by hand. It is the one page that does, and it still goes through the registry rather than importing the island directly.
- The registry also exposes `instanceOf` and `registered` for tests. They read the same maps the verbs use; nothing in the app calls them.

## Considered options

- **Keep per-component module imports and only standardise the JS side.** Rejected: it fixes the duplicated WeakMap but leaves every component owning a module document, which is the half that leaks.
- **Register islands from C# with a name-to-path table in .NET.** Rejected: the module path is a JS fact, and a second table would need to stay in step with the files.
- **One global instance map keyed by island name.** Rejected: two player instances (the dialogs and the theater) would then fight over one entry; the root is the identity, and a `WeakMap` keeps it from being a leak.
- **Have the registry swallow an unknown verb.** Rejected: a typo in a verb name would then be silent. A call after teardown returns quietly because the instance is gone; a verb that does not exist on a live instance is a programming error and says so.

## Consequences

- A new island costs one `register` call and one `MODULES` entry; its component calls `Islands.BootAsync` and names verbs.
- **Call the registry on a module reference, not on its path.** `InvokeVoidAsync("./js/islands.js", "boot", …)` looks like a module call and is not one: Blazor evaluates the identifier as a JS expression, and `"./js/islands.js".split(".")` fails on its empty first segment, so every island call dies with `Could not find './js/islands.js' ('' was undefined)`. The seam imports the registry once with `import` and calls on the returned `IJSObjectReference`, kept in a `ConditionalWeakTable` keyed by the circuit's `IJSRuntime` so one import serves the circuit and a failed import is not remembered.
- **A release reports nothing.** `DisposeAsync` returns without importing the registry when this circuit never booted an island, and reports nothing when the circuit is already gone: a release has no recovery decision behind it, and the island, its root and often the whole circuit are going away together. Note that `JSDisconnectedException` is not a `JSException`, so the release has to name it, and so does anything that means "the circuit died" rather than "the island broke". Boots, renders and commands still surface their failures, because each of those has a caller with something to decide.
- Tests assert through the seam. `tests/StreamKeepr.Tests/Ui/IslandCalls.cs` imports the registry for the test and reads `context.JSInterop.Invocations` back as `IslandCall`s, keyed by the registry function the component invoked (`boot`, `update`, `call`, `dispose`) plus the island verb, so a test asks "did the component ask its island for this verb" rather than which module path a component imported, and can still tell a render from a command. A JS rename no longer moves a C# test. `IslandRegistryTests` closes the other direction of that gap: the island names components declare and the registry's `MODULES` keys must be the same set, and the path the seam imports must exist on disk, because a name that drifts on one side fails only in the browser.
- Disposal is uniform: the registry disposes an island when a component boots a new one on the same root or calls `DisposeAsync`, and the factory's own `dispose` returns the view to a pristine state for a later test render.
- The islands' JS tests keep using the factories directly with fixture elements, which is what lets the production registry stay thin.
- Not covered here: nothing checks that a verb a Razor file names exists on the island's instance. The registry throws on an unknown verb, but every component catches `JSException`, so a renamed verb is a logged no-op; the verb literals in `.razor` files and the method list a module returns are two lists with no shared source of truth. A Vitest test that boots each island on a fixture and asserts every verb literal the matching `.razor` names would close it.
