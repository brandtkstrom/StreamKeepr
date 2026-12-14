# Separating the web frontend from the backend

## Status

Proposed (2026-12-14). Not yet approved. This plan would supersede part of ADR-0001 ("one Web SDK
project … do not split the app") and amend ADR-0012, ADR-0013 and ADR-0022. Section 9 lists the
decisions that need the owner's answer before Phase 1 starts.

## 1. Summary

StreamKeepr runs as one ASP.NET Core process. The recorder, the record store, the Twitch clients
and the Blazor Interactive Server UI all share one DI container, and Razor components read backend
singletons in-process. A separate frontend needs three things that do not exist yet:

1. **A sealed seam.** Today 18 Razor components and 11 `Ui/` files import `Infrastructure`,
   `Configuration` or `Hosting` types. Every type the UI uses must come from a contracts assembly
   that depends on nothing in the backend.
2. **A UI API.** The data plane (media, chat, viewers, timeline, emotes, badges, progress, export
   download) is already HTTP. The control plane is not: the library, channels, settings, delete,
   keep, chapters and export start are circuit calls into scoped C# services, and change
   notifications are C# `event Action? Changed`. These need REST endpoints and a push channel
   (Server-Sent Events).
3. **A deploy topology.** One origin: an edge proxy sends `/api`, `/media`, `/signin-twitch` and
   `/health` to the backend and everything else to a static frontend. The browser's cookie, the
   CSRF model and private mode all keep working on one origin.

**On scaling, the honest answer is asymmetric.** The backend is a singleton by design (§3): one DVR
supervisor, one EventSub session, one IRC connection, recorder child processes, and SQLite on a
local volume. It scales vertically only. The frontend becomes static files that scale out freely
(replicas, a CDN). Media can scale apart from the control plane (Phase 7). For a single-operator
home DVR, the bigger win is **independent deploys**: today any UI change restarts the process,
which finalizes active recordings, so the next start opens a new part with a media gap. After the
split, a frontend deploy never touches the recorder.

**Recommended sequence.** Seal the seam in-process (Phase 1), build the UI API and event stream
(Phase 2), then make today's Blazor UI a client of that API behind a config switch (Phase 3), so
every E2E journey proves the API before anything moves. Then split the projects and deployment
(Phases 4–6). Frontend framework choice (§6) is a separate track that starts after Phase 2. It runs
as a bake-off against the same API, using the existing E2E journeys as the parity check. Top
candidates: **Svelte 5 (SvelteKit, static adapter)**, then **Blazor WebAssembly** as the low-risk
"stay in C#" option, then **React + MUI** for ecosystem breadth.

## 2. Where things stand

### 2.1 Shape

| Area | Location | Size (approx.) |
| --- | --- | --- |
| Domain (pure DVR reducer) | `src/StreamKeepr/Domain/` | small, pure |
| Backend infrastructure | `Infrastructure/{Storage,Runtime,Twitch,Media,Records,Emotes,Badges,Retention,Telemetry,…}` | ~26k lines C# incl. `Hosting/`, `Configuration/`, `Mock/` |
| HTTP endpoints | `Hosting/*Endpoint.cs`, `Hosting/RecordingsMedia.cs` | 9 routes + media |
| UI facades | `Ui/` (`LibraryView`, `ChannelsView`, `UiPreferences`, …) | ~3.4k lines C# (with `Components/*.cs`) |
| Razor components | `Components/{Pages,Layout,Features,Primitives}` | ~8.7k lines |
| JS islands and modules | `wwwroot/js/`, `Components/**/*.razor.js` | ~9.3k lines |
| CSS | `wwwroot/css/{tokens,components,fonts}.css` | ~2k lines; `tokens.css` generated from `design-system/tokens.json` |

`Program.cs` (597 lines) registers backend singletons, hosted services, auth, scoped UI services and
`MapRazorComponents<App>().AddInteractiveServerRenderMode()` in one host.

### 2.2 How the UI reaches the backend today

There are four channels:

1. **Scoped C# facades (the intended seam).** `docs/backend-ui-contract.md` defines
   `ILibraryView`, `IChannelsView`, `IConnectionStatusView`, `IEmoteSettingsView`,
   `IRetentionSettingsView`, plus `IRecordingAdmin`, `IExportService` and `IProgressStore`. These are
   synchronous reads from in-memory projections, with a `Changed` event throttled to 500 ms. One
   instance exists per circuit.
2. **Direct infrastructure injection (leaks).** Components inject backend types directly:

   | Component | Leaked dependency |
   | --- | --- |
   | `Features/Chat/ChatPane.razor` | `IEnumerable<IEmoteProvider>`, `IEnumerable<IBadgeSource>`, `IEmoteProviderSettings` (Infrastructure) |
   | `Features/Player/VideoPlayer.razor` | `IAudioOnlyAvailability`, `IProgressStore` (Infrastructure.Storage) |
   | `Features/Details/*`, `Home/HomeRows`, `Library/LibraryDrawer` | `IRecordingAdmin`, `Chapter`, `RecordingSummary`-shaped types (Infrastructure.Storage) |
   | `Features/Settings/ChannelSettings.razor` | `Infrastructure.Runtime` |
   | `Features/Settings/RecordingsSettings.razor` | `Infrastructure.Retention` |
   | `Pages/SignIn.razor`, `Auth/TwitchAccount.razor`, `Settings/AccountSettings.razor`, `SettingsSections.razor`, `HttpsNote.razor` | `AdminAuth` constants, `IOptions<AuthOptions>`, `PrivateMode` (Infrastructure.Twitch, Hosting, Configuration) |
   | `Watch/WatchPage.razor` | `IOptions<ChatOptions>` |
   | `Ui/LibraryViewModels.cs` | `RecordingView.Chapters` is `IReadOnlyList<Infrastructure.Storage.Chapter>` |

3. **HTTP data plane (already separable).** `/media/**` (static files with a path guard),
   `/media/{channel}/{id}/index.m3u8` and `/audio/index.m3u8` (computed by `LiveIndex`),
   `/api/recordings/{id}/{chat,viewers,timeline,emotes,badges}` (GET),
   `/api/recordings/{id}/progress` (PUT), `/api/exports/{id}/download`,
   `/api/auth/twitch/login`, `/api/auth/logout`, `/health/{live,ready}`.
4. **JS islands.** Fourteen islands boot through one registry (`wwwroot/js/islands.js`, ADR-0022).
   They own their DOM after first render and already `fetch` the data-plane endpoints. They are
   framework-agnostic ES modules: the most portable code in the UI.

### 2.3 Circuit-bound behaviour that must be redesigned

- **`UiPreferences` and `ClientStateStore`** read cookies during prerender and carry state across
  the prerender/circuit boundary with `PersistentComponentState`. A static client reads
  `localStorage` or cookies directly. `prefs.js` already exists.
- **`AdminSessionState` and `AdminAuthenticationStateProvider`** re-check the admin's Twitch token
  every 30 minutes per circuit. This moves to a server check on each API call, or a periodic
  `/api/auth/session` poll.
- **`ReconnectModal`, `ReconnectNotice`, `circuit.js`, `reconnect.js`, `CircuitRetention`.** All
  exist because of the SignalR circuit, and all go away with a static client. The iPhone lock and
  background case (`docs/research/background-playback-on-lock.md`) is where circuits hurt most.
- **Prerendering.** Today's first paint is server-rendered. A static client paints a shell and
  skeletons (`RecordingCardSkeletons` already exists), then fetches.

### 2.4 Auth and private mode

- Admin sign-in is Twitch OAuth into the `sk-auth` cookie (HttpOnly, SameSite=Lax, 7-day sliding).
  Data Protection keys sit beside the record store (`Hosting/DataProtectionKeyRing.cs`).
- Private mode (ADR-0013) sets a fallback authorization policy, so every page, media file, API
  route and the circuit need an allowed sign-in. Static assets are `AllowAnonymous` so the sign-in
  page can load.
- Mutations today are circuit actions, not HTTP requests, so CSRF never applied to them. Only
  logout validates antiforgery. A cookie-authenticated JSON API needs a CSRF defence (§4.4).

### 2.5 Tests are an asset for this migration

- **E2E journeys** (`tests/StreamKeepr.E2E`, 25 `*JourneyTests.cs`, Playwright + axe) target roles
  and `data-*` hooks, never styling classes (ADR-0012). They are a framework-neutral parity check:
  any frontend that keeps the hooks in `docs/testing-contract.md` can run them.
- **bUnit** (41 files under `tests/StreamKeepr.Tests/Ui`) is tied to Blazor.
- **Vitest** (38 files under `tests/js`) covers the island modules and moves with them.
- **WebApplicationFactory host tests** (`tests/StreamKeepr.Tests/Hosting`) are the pattern for API
  contract tests.

## 3. What "independent" can and cannot mean here

| Concern | Frontend | Backend control plane | Media plane |
| --- | --- | --- | --- |
| Runs independently | Yes: static files, or a stateless host | Yes | Yes (Phase 7) |
| Deploys independently | Yes: no recorder restart | Restart finalizes active parts (unchanged) | Yes, if offloaded |
| Scales horizontally | Yes: N replicas or a CDN, no affinity once static | **No** (see below) | Yes: read-only file serving |
| Scales vertically | Rarely needed | Yes: CPU for FFmpeg, disk I/O | Yes |

**Why the backend stays a single instance.** These are deliberate, documented properties, not
accidents:

- `DvrSupervisor` runs one `ChannelCoordinator` per channel. Two instances would record every
  stream twice into the same session folders.
- The EventSub session (WebSocket or Conduit shard) and its subscriptions belong to one process.
  A second process would compete for or duplicate subscriptions. The IRC chat client is one
  connection, and a second would capture every message twice.
- SQLite at `/data` is one writer on a local filesystem used by one container (ADR-0014). The
  README says network shares are not supported.
- `RecordingLibrary`, `LiveIndex`, `DvrStatus`, `ProgressStore` and the catalog caches are
  in-memory projections whose `Changed` events drive the UI.

Scaling the backend out would mean splitting a recorder worker from a read API, moving to a
server database, and adding a cross-process event bus. That is a different project and is out of
scope (§8, "Future"). The plan keeps that door open: the UI API from Phase 2 is the read API's
future shape.

## 4. Target architecture

```mermaid
flowchart LR
    B[Browser] -->|one origin, HTTPS| E[Edge proxy<br>Caddy or YARP]
    E -->|"/, /r/*, /settings, /signin, assets"| W[web<br>static frontend<br>N replicas]
    E -->|"/api/*, /signin-twitch, /health/*"| A[api<br>StreamKeepr backend<br>exactly 1]
    E -->|"/media/* (Phase 7: direct)"| M[(recordings volume<br>read-only mount)]
    A --> M
    A --> D[(data volume<br>SQLite, keys)]
    A -->|EventSub, Helix, IRC| T[Twitch]
    A -.->|SSE /api/events| B
```

### 4.1 Processes

- **edge**: TLS termination (today a user-supplied proxy does this; `ForwardedHeadersPipeline`
  already supports it), path routing, HTTP/2 (which removes the six-connection limit that SSE would
  otherwise strain). Caddy is the default because it is small, has static `file_server` and
  `forward_auth`, and runs Node-free. YARP is the all-.NET alternative.
- **web**: the frontend build output. Static files are served by the edge itself or a tiny nginx or
  Caddy container. Stateless, cacheable, any number of replicas.
- **api**: today's `src/StreamKeepr` without `Components/` and `Ui/`. It keeps the recorder,
  record store, Twitch, auth, the data plane, the new UI API and health.

### 4.2 Two deployment shapes from one set of artifacts

The README promises "one container". Keep that as the default:

- **All-in-one (default):** the api image also contains the frontend build in `wwwroot/` and serves
  it with `MapStaticAssets` plus `MapFallbackToFile("index.html")`. Same origin, no edge needed.
  Compose stays one service.
- **Split:** `deploy/compose.split.yaml` with `edge`, `web` and `api`. Used when the frontend
  should deploy or scale on its own.

### 4.3 The UI API

All routes go under `/api`, JSON, `Cache-Control: no-store`, with a `v` field in each envelope (the
convention already used by chat, timeline and emotes). Routes marked "existing" are unchanged.

| Capability | Today (in-process) | Route |
| --- | --- | --- |
| Library snapshot (streamers, recordings, storage, loaded flag) | `ILibraryView` | `GET /api/library?state=&search=&sort=` (ETag) |
| One recording | `ILibraryView.Find` | `GET /api/recordings/{id}` |
| Resolve a watch URL | `WatchUrl`, `WatchUrlRedirect` | `GET /api/recordings/by-stream/{login}/{streamId}` |
| Delete | `IRecordingAdmin.DeleteAsync` | `DELETE /api/recordings/{id}` |
| Keep / unkeep | `IRecordingAdmin.SetKeptAsync` | `PUT /api/recordings/{id}/kept` `{kept}` |
| Custom chapters | `IRecordingAdmin.*ChapterAsync` | `POST /api/recordings/{id}/chapters`, `PATCH`/`DELETE …/chapters/{chapterId}` |
| Export start, cancel, status | `IExportService` | `POST /api/recordings/{id}/exports`, `DELETE /api/exports/{id}`, `GET /api/recordings/{id}/exports/latest` |
| Export download | existing | `GET /api/exports/{id}/download` |
| Audio-only availability | `IAudioOnlyAvailability` | field on `RecordingDto` |
| Progress | existing | `PUT /api/recordings/{id}/progress` |
| Channels list, add, remove, stop, resume, keep | `IChannelsView` | `GET/POST /api/channels`, `DELETE /api/channels/{login}`, `POST …/{login}/stop`, `POST …/{login}/resume`, `PUT …/{login}/kept`, `GET …/{login}/expired-if-unkept` |
| Connection status | `IConnectionStatusView` | `GET /api/status/connection` |
| Emote provider settings | `IEmoteSettingsView` | `GET/PUT /api/settings/emotes` |
| Retention | `IRetentionSettingsView` | `GET/PUT /api/settings/retention` |
| Client config (chat sync range, links, private mode, Twitch configured, HTTPS note) | `IOptions<ChatOptions/LinksOptions/AuthOptions>` in components | `GET /api/config` (public, non-secret fields only) |
| Who am I | `AuthenticationState`, `AdminSessionState` | `GET /api/auth/session` |
| Chat, viewers, timeline, emotes, badges | existing | unchanged |
| Live index, media | existing | unchanged |

**Filtering, sorting and search stay on the server.** The query rules in
`backend-ui-contract.md` §2 keep one authoritative implementation (AGENTS.md §2.2). The library
endpoint takes the query; the client never re-derives state, order or search.

### 4.4 Cross-cutting rules

- **Change notifications:** `GET /api/events` is an SSE stream of invalidation signals, not
  payloads: `event: library|channels|connection|settings|export`, with `data: {version}`. The
  backend publishes from the same sources `LibraryView` subscribes to today, keeps the 500 ms
  throttle, and sends a heartbeat every 15 s. Clients refetch the affected resource with its ETag.
  Reconnect uses `Last-Event-ID`. Use SSE over SignalR: it is plain HTTP, works through any proxy,
  needs no client library in a JS frontend, and .NET 10+ has `TypedResults.ServerSentEvents`.
- **CSRF for cookie-authenticated mutations:** every unsafe method under `/api` must carry
  `X-StreamKeepr-Request: 1` and `Content-Type: application/json`, and must pass an
  `Origin`/`Sec-Fetch-Site: same-origin` check. One middleware enforces this. SameSite=Lax alone is
  not enough: another app on the same site (e.g. the same home domain) could POST. Login and logout
  keep the antiforgery token.
- **Errors:** RFC 9457 problem details. The contract already uses `UnauthorizedAccessException`,
  `KeyNotFoundException`, `InvalidOperationException` and `ArgumentException`; these map to 401,
  404, 409 and 400. User-safe messages pass through; incompatible export parts stay a failed job
  with a stable code.
- **Authorization:** unchanged seams (`backend-ui-contract.md` §7). The endpoint passes
  `HttpContext.User` where the circuit passed the scoped principal. A disabled button is still
  never the only guard.
- **Private mode with a static shell:** the app shell (JS, CSS, `index.html`) is public, as static
  assets already are. Every byte of data stays behind the fallback policy. The client calls
  `/api/auth/session` and routes to `/signin` when signed out. This changes ADR-0013's "every page"
  to "every page's data". If that is not acceptable, the edge can `forward_auth` page routes to
  `/api/auth/check` (decision D2).
- **Compatibility across independent deploys:** the API changes additively only. Fields are never
  removed or repurposed without a `v` bump. The backend serves the current and previous `v` for one
  release. An OpenAPI document generated with `Microsoft.AspNetCore.OpenApi` is committed, and CI
  fails on an unreviewed diff (a snapshot test, the same pattern as the `tokens.css` drift test).
- **Telemetry:** the frontend gets its own `service.name` if it ever emits. The edge propagates
  `traceparent`. API spans reuse `TelemetryPaths` filtering, with the SSE route excluded from HTTP
  metrics like health.

### 4.5 Solution layout

```
src/
  StreamKeepr/                 backend (name kept to avoid churn: Docker, CI, InternalsVisibleTo, namespaces)
    Api/                       new: UI API endpoints + SSE publisher (Hosting/ keeps host plumbing)
  StreamKeepr.Contracts/       new: DTOs, enums, route constants, JSON source-gen context; no dependencies
  StreamKeepr.Web/             new: the frontend (Blazor WASM project, or a Vite app with its own package.json)
tests/
  StreamKeepr.Tests/           backend unit + host tests; new Api/ contract tests
  StreamKeepr.Web.Tests/       bUnit (Blazor) or Vitest component tests (JS)
  StreamKeepr.E2E/             unchanged journeys; fixture starts api (Mock) + serves web
  js/                          island tests (move beside the islands if the frontend becomes a JS app)
deploy/
  compose.yaml                 all-in-one (default)
  compose.split.yaml           edge + web + api
  Caddyfile
```

Do not split the backend into `Domain`/`Infrastructure` class libraries. Nothing in this plan needs
it, and ADR-0001's reasoning for one backend project still holds.

## 5. Migration phases

Each phase ships on its own, keeps `main` releasable, and keeps every E2E journey green.

### Phase 0: Decide and record (no code)

- Get answers to §9.
- Write ADR-0025, "Separate frontend over a UI API". It supersedes ADR-0001's "do not split" for
  the UI only, and records the single-instance backend, SSE and the CSRF rule.
- Amend ADR-0013 for the public shell (or record the `forward_auth` choice).
- Add a `docs/ui-api-contract.md` skeleton. It becomes the binding successor to
  `backend-ui-contract.md` §2–§7.

**Done when:** the ADRs are merged and the decisions are recorded.

### Phase 1: Seal the seam in-process

Goal: the UI depends only on contracts and `Ui/` facades, enforced by a test. The UI is still
Blazor Server, in one process.

1. Create `src/StreamKeepr.Contracts` (no package references). Move the view models into it
   (`StreamerView`, `RecordingView`, `ChannelView`, `ConnectionStatus`, `StorageView`,
   `LibraryQuery`, the enums, `ExportJob`). Add a contracts-side `ChapterDto` so `RecordingView`
   stops exposing `Infrastructure.Storage.Chapter`. Mapping lives in the backend.
2. Replace each leak in §2.2:
   - `ChatPane`: a scoped `IChatFeatures` facade (emotes enabled, badges enabled, `Changed`)
     instead of providers, sources and settings.
   - `VideoPlayer`: audio-only availability becomes a `RecordingView` field. Progress writes go
     through the existing HTTP endpoint the island already uses, or a facade.
   - Settings and auth components: an `IClientConfig` facade (chat sync range, links, private
     mode, sign-in paths as contract constants) instead of `IOptions<…>`, `AdminAuth` and
     `PrivateMode`.
   - Details, Home and Library: only contracts types.
3. Add an architecture test in `tests/StreamKeepr.Tests` that reflects over the assembly: no type in
   `StreamKeepr.Components.*` or `StreamKeepr.Ui.*` may reference `StreamKeepr.Infrastructure.*`,
   `StreamKeepr.Hosting.*`, `StreamKeepr.Configuration.*` or `StreamKeepr.Domain.*`. The facade
   implementations move to `StreamKeepr.Api.UiFacades` (backend side) so the rule can hold. Confirm
   the test fails on a deliberately reintroduced leak (AGENTS.md §6).
4. Amend `backend-ui-contract.md` for the moved types.

**Done when:** the architecture test is green, and the unit, bUnit and E2E suites pass unchanged.
This is a mechanical, behaviour-preserving refactor. Keep it in its own PRs, one per feature area.

### Phase 2: UI API and event stream

Goal: everything the UI can do is reachable over HTTP. Blazor does not use it yet.

1. Map the endpoints in §4.3 under `Api/`. They call the same services the facades call, so no rule
   is duplicated. The library endpoint wraps the `LibraryView` query logic, which becomes a
   singleton-friendly query service shared by the facade and the endpoint.
2. Add `/api/events` with a singleton `UiEventHub` that subscribes to `RecordingLibrary`,
   `ChannelStore`, `DvrStatus`, `StorageMonitor`, `ProgressStore`, `RetentionStore`,
   `EmoteProviderSettingsStore`, `ExportService` and the push status, throttles to 500 ms, and fans
   out to subscribers with bounded channels. A slow client is dropped and reconnects; it never
   blocks publishers.
3. Add the CSRF middleware (§4.4) and the problem-details mapping.
4. Add `/api/auth/session` and `/api/config`.
5. Generate OpenAPI and commit `docs/ui-api.openapi.json` with a snapshot test.
6. Add WebApplicationFactory contract tests per endpoint: auth matrix (anonymous, signed-in,
   private mode), 400/404/409 mapping, ETag/304, SSE event after a mutation, CSRF rejection
   without the header or with a cross-site `Origin`.

**Done when:** the contract tests pass, the API covers every row of §4.3, and the UI is unchanged.

### Phase 3: Blazor becomes an API client (strangler switch)

Goal: prove the API with the real UI before moving anything.

1. In the UI, add HTTP implementations of the facades: `HttpLibraryView`, `HttpChannelsView`, and
   so on. Each keeps the interface's synchronous read shape by holding the last fetched snapshot,
   refetching on SSE invalidation, and raising `Changed`. One `UiApiClient` (typed `HttpClient`)
   owns calls, the CSRF header and problem-details parsing.
2. Add a config switch `Ui:Backend = InProcess | Http` (default `InProcess`). In `Http` mode, inside
   one process, the Blazor server calls its own API over loopback and forwards the user's cookie.
   This mode is a temporary migration aid; mark it with its removal condition (end of Phase 6).
3. Run the full E2E suite in both modes in CI (a matrix leg).

**Done when:** all journeys pass with `Ui:Backend=Http`. Any gap found here is an API gap, fixed in
Phase 2's contract.

### Phase 4: Physical split

Goal: the frontend is its own project and artifact.

Two routes, depending on decision D1:

- **4a, Blazor stays (WASM).** Create `src/StreamKeepr.Web` (`Microsoft.NET.Sdk.BlazorWebAssembly`,
  standalone) and move `Components/`, `Ui/` (HTTP facades only), the island JS and CSS into it. It
  references `StreamKeepr.Contracts` only. Replace `UiPreferences`' prerender cookie path with
  `localStorage` through `prefs.js`. Remove the reconnect and circuit UI. bUnit tests move to
  `tests/StreamKeepr.Web.Tests`. MudBlazor stays (ADR-0012 unchanged). Watch for download size:
  enable trimming, consider `InvariantGlobalization`, and measure first load on an iPhone over
  Wi-Fi.
- **4b, a JS framework.** The new frontend reaches parity route by route (§6.4), while the Blazor
  UI keeps serving the routes not yet ported. The edge routes each finished path to the new
  frontend; the shell is ported first so navigation stays consistent.

Either way:

- The backend drops `AddRazorComponents`, `AddInteractiveServerComponents`, `AddMudServices`,
  `CircuitRetention`, the scoped UI services and the `MudBlazor` package. It gains the optional
  `MapFallbackToFile` for the all-in-one image.
- `WatchUrlRedirect` (a middleware today) becomes a client-side canonicalisation using
  `/api/recordings/by-stream/…`, or the backend keeps answering the redirect for `/r/*` page
  requests in all-in-one mode. Pick one and keep `WatchUrlJourneyTests` green.
- `/Error` becomes a static error page in the frontend.

**Done when:** the backend builds and tests without any Razor component; the frontend builds
alone; the E2E suite passes against the split processes.

### Phase 5: Deployment, CI, dev loop

1. **Images:** the Dockerfile gains a frontend build stage (`dotnet publish` for WASM, or
   `node:…-slim` then `npm ci && npm run build` for JS; Node stays a build-only stage, so the runtime
   image is still Node-free, as ADR-0012 requires). The final `api` image copies the frontend build
   into `wwwroot` (all-in-one). A second target, `web`, is a Caddy image with only the static build.
   Both are multi-arch.
2. **Compose:** `compose.yaml` stays one service. Add `deploy/compose.split.yaml` and a
   `deploy/Caddyfile`, plus a smoke script variant (`scripts/compose-smoke.sh --split`).
3. **CI** (`.github/workflows/ci.yml`): add frontend lint, unit and build jobs; build both image
   targets; run the E2E matrix (all-in-one, split); add the OpenAPI drift check. `publish.yml`
   publishes both images with the same version tag.
4. **Dev loop:** `dev/apphost.cs` (Aspire) runs the api (Mock profile) and the frontend dev server
   (Aspire's JavaScript hosting integration, or the WASM project) with the proxy wired. A JS frontend's Vite dev server proxies
   `/api` and `/media` to the Mock api, so the frontend runs with hot reload and no Twitch
   credentials.
5. **Health:** the web container's health is a static file. `/health/*` stays on the api. Edge
   health checks both.

### Phase 6: Remove the strangler and update documents

- Delete `Ui:Backend=InProcess`, the in-process facades and any leftover circuit code.
- Update the README ("How it works" diagram, "Running from source", "Compose deployment"),
  `docs/hosting-contract.md`, `docs/frontend-foundation-contract.md`, `docs/testing-contract.md`,
  `docs/backend-ui-contract.md` (retire it in favour of `ui-api-contract.md`), `GLOSSARY.md` (UI API,
  invalidation event) and ADR-0022 (islands now boot from the new frontend's lifecycle, not
  Blazor's).

### Phase 7 (optional): Offload media

- Mount `/recordings` read-only into the edge. Serve `/media/**/*.{m4s,mp4,jpg,png}` with
  `file_server`. The extension allowlist, dot-segment and traversal rules of `RecordingsMedia.cs`
  move into the Caddyfile and get a parity test that runs the same cases against both.
- Playlists stay on the api: `index.m3u8` is composed by `LiveIndex`, and part playlists change
  while recording.
- In private mode the edge uses `forward_auth` to a cheap `/api/auth/check`.
- This takes segment bytes, the heaviest traffic, off the recorder's process.

## 6. Frontend framework options

### 6.1 What matters for this app

1. **Playback and islands.** About 9k lines of vanilla ES modules (hls.js engine, chat rows and
   scroll, seek gaps, viewer chart, media session, shortcuts) already own their DOM. A framework
   that mounts and unmounts plain modules cleanly keeps them almost unchanged.
2. **iPhone Safari.** Background audio on lock (`docs/research/background-playback-on-lock.md`,
   `docs/manual/iphone-safari-checklist.md`), fast first load on a phone, and no connection that
   dies when the screen locks.
3. **Live updates.** Recording state, viewer counts and export progress, all driven by SSE.
4. **Design system.** `design-system/tokens.json` is authoritative. `tokens.css` and
   `components.css` (`sk-*`) are framework-neutral; `StreamKeeprTheme.cs` is MudBlazor-only.
5. **One maintainer, fluent in C#.** Cost of the ecosystem, upgrade churn, and test tooling.
6. **Runtime stays Node-free** (ADR-0012): any framework must build to static files.
7. **Tests.** Must keep the roles and `data-*` hooks so the E2E journeys stay the parity check.

### 6.2 Comparison

| Option | Bundle and first load | Island fit | Live updates | Design system path | Language and tests | Migration cost | Notes |
| --- | --- | --- | --- | --- | --- | --- | --- |
| **Blazor WebAssembly** | Heavy (runtime + MudBlazor; multi-MB even trimmed); slow cold start on phones | Same JS interop as today | `EventSource` via JS interop or `HttpClient` streaming | Keep MudBlazor and the theme | C#, bUnit reused | **Lowest**: components move mostly as-is | Removes the circuit; keeps one language. Cold start is the risk to measure. |
| **Blazor Server, own host** | Light first paint (prerender) | Same as today | Circuit | Keep MudBlazor | C#, bUnit | Low | Still has the circuit and iPhone reconnects; replicas need sticky sessions. Good **interim** only. |
| **Svelte 5 + SvelteKit (static)** | Very small; compiled | Excellent: `onMount` + `use:` actions wrap modules directly | Runes + `EventSource` store | `tokens.css` + `components.css` reused; write own components | TS, Vitest + Testing Library | Medium: rewrite ~8.7k Razor lines, keep the JS | **Recommended to try first.** Smallest runtime, closest to the islands style. |
| **React + Vite (TanStack Router/Query) + MUI** | Medium–heavy | Good: `useEffect` + refs | TanStack Query invalidation from SSE maps directly onto §4.4 | MUI is Material: closest look to MudBlazor; theme from `tokens.json` | TS, Vitest + RTL | Medium–high | Largest ecosystem and hiring pool. Most churn and boilerplate. |
| **Vue 3 + Vite + Vuetify** | Medium | Good: `onMounted` + template refs | Composables + `EventSource` | Vuetify is Material, a near-analogue of MudBlazor | TS, Vitest | Medium | Middle ground. Vuetify's component model resembles MudBlazor's. |
| **SolidJS** | Very small | Excellent | Signals | Own components | TS, Vitest | Medium | Like Svelte with JSX; smaller ecosystem. |
| **Lit (web components)** | Small | Excellent: islands can become elements | Reactive controllers | `sk-*` as Shadow-DOM components, framework-neutral | TS, Web Test Runner | Medium–high | Builds a portable component library, but you write your own app plumbing (router, data). |
| **Server HTML + htmx (Razor Pages host)** | Tiny JS; server-rendered | Good: islands as today | SSE extension | Keep CSS; no MudBlazor | C# | Medium | No circuit, C#-only. A stateless separate host that scales with no affinity. Less app-like on mobile. |
| **Angular** | Heavy | Fair | RxJS | Angular Material | TS | High | Too much framework for a one-person app; listed for completeness. |

### 6.3 Recommendation

1. Do Phases 1–3 first. They are framework-neutral and pay off whatever is chosen: a clean seam,
   an API and a proven event stream.
2. Run a **two-candidate bake-off** on the API: **Svelte 5 (SvelteKit, `adapter-static`)** against
   **Blazor WebAssembly**. Add **React + MUI** as the third only if Material component parity matters
   more than bundle size.
3. Each candidate builds the same vertical slice: the app shell, Home rows, and the watch page with
   the player and chat islands, live recording state over SSE, and the keep and delete actions.
4. Score each with a scorecard:

   | Measure | How |
   | --- | --- |
   | Parity | The slice's journeys from `HomeJourneyTests`, `PlayerJourneyTests`, `ChatJourneyTests`, `KeepJourneyTests` and `DeleteJourneyTests` pass unmodified |
   | First load on iPhone | Transfer size and time to the first Home card over LAN Wi-Fi, cold cache |
   | Lock-screen audio | Run `docs/manual/iphone-safari-checklist.md` |
   | Island port effort | Lines changed in island modules (target: near zero) |
   | Accessibility | axe checks already in the E2E harness |
   | Maintainability | Lines of app code for the slice; test effort; dependency count |

5. Pick one, record it in an ADR (it amends ADR-0012 if MudBlazor goes), and run Phase 4 for it.

The spike code is a prototype (AGENTS.md §3.1): label it disposable, keep it on a branch, and
rebuild the chosen one properly.

### 6.4 Moving to a JS framework route by route

The pages are few: `/`, `/r/{RecordingId}`, `/r/{Channel}/{StreamId}`, `/settings`, `/signin`.

1. **Shell, sign-in and Settings first.** These are forms and lists with no islands, which proves
   auth, CSRF and SSE.
2. **Home and the library drawer next.**
3. **The watch page last.** It is the island-heavy page: the islands carry over, and the framework
   only hosts them. Each island's `create(root, …args)` and `dispose` map one-to-one onto a
   component's mount and unmount, so `islands.js` becomes a small adapter instead of a Blazor
   interop surface.

While both UIs serve routes, the edge sends ported paths to the new frontend. Both share
`tokens.css`/`components.css`, so the look stays consistent.

### 6.5 What carries over whatever is chosen

- `design-system/tokens.json` → `tokens.css` (generated), `components.css` and fonts. For a
  Material library (MUI or Vuetify), generate its theme from `tokens.json` with the existing
  `scripts/build-tokens.mjs` pattern and add a drift test like `tokens.test.js`.
- All island modules and their Vitest tests.
- The E2E journeys, the axe checks and the `data-*` hook contract.
- The UI API, OpenAPI and contract tests. A TypeScript client can be generated from the OpenAPI
  document (e.g. `openapi-typescript`), so the DTOs keep one source (C# contracts → OpenAPI → TS
  types) and are not hand-copied.

## 7. Testing strategy across the split

| Layer | Today | After |
| --- | --- | --- |
| Domain and infrastructure units | `StreamKeepr.Tests` | Unchanged |
| Host and endpoint tests | WebApplicationFactory | Plus `Api/` contract tests, SSE, CSRF, OpenAPI snapshot |
| Seam enforcement | none | Architecture test (Phase 1) |
| UI components | bUnit (41 files) | bUnit in `StreamKeepr.Web.Tests` (Blazor) or Vitest + Testing Library (JS) |
| Island modules | Vitest (38 files) | Unchanged, moved beside the islands |
| E2E | Playwright against one Mock host | Same journeys; the fixture starts the Mock api plus the frontend (all-in-one in the default leg, split in a matrix leg) |
| Compose smoke | `scripts/compose-smoke.sh` | Plus a `--split` variant |

No test is deleted to make a phase pass. bUnit tests are retired only when their component is
deleted in favour of a ported one that has an equivalent test (AGENTS.md §6).

## 8. Risks

| Risk | Impact | Mitigation |
| --- | --- | --- |
| API drift between independently deployed halves | Broken UI after a backend-only deploy | Additive-only rule, `v` envelopes, OpenAPI snapshot in CI, all-in-one default ships both halves together |
| CSRF exposure once mutations become HTTP | Cross-site admin actions | Required header + `Origin`/`Sec-Fetch-Site` check, contract tests for rejection |
| Private mode semantics change (public shell) | Shell reveals the app exists | Decision D2; `forward_auth` option |
| WASM cold start on iPhone | Slow first load | Measured in the bake-off; trimming; or choose a JS framework |
| SSE connection limits on HTTP/1.1 | Starved fetches with many tabs | One `EventSource` per tab shared by all stores; HTTP/2 at the edge |
| Library snapshot size grows | Slow `/api/library` | ETag/304, server-side query; paging added additively if a library passes ~5k recordings |
| Loss of prerender | Blank first paint | Skeleton shell; `/api/library` is small and on LAN |
| Strangler mode lingers | Two code paths to maintain | `Ui:Backend` carries a removal condition; Phase 6 is scheduled, not optional |
| Scope creep into backend scale-out | Months of distributed-systems work | Out of scope (§3); recorded as future work only |

**Future (not in this plan):** splitting a recorder worker from a stateless read API. That needs a
server database or SQLite read replicas, a cross-process event bus replacing the in-memory
`Changed` events, and leader election for the DVR supervisor.

## 9. Decisions for the owner

- **D1: Framework direction.** Run the bake-off (recommended), or commit now to Blazor WASM (lowest
  cost) or a named JS framework?
- **D2: Private mode shell.** Accept a public static shell with every byte of data guarded, or keep
  pages private through edge `forward_auth`?
- **D3: Deployment default.** Keep all-in-one as the default image, with split as an option
  (recommended), or make split the default?
- **D4: Edge proxy.** Caddy (recommended: small, `file_server`, `forward_auth`) or YARP (all .NET)?
- **D5: Push transport.** SSE invalidation signals (recommended) or SignalR hubs?
- **D6: Phase 7.** Plan media offload now, or defer?

## 10. Order of work at a glance

| Phase | Ships | Rough size | Depends on |
| --- | --- | --- | --- |
| 0 | ADR-0025, ADR-0013 amendment, contract skeleton | docs | — |
| 1 | Contracts project, leaks removed, architecture test | ~6–8 small PRs, mechanical | 0 |
| 2 | UI API, SSE, CSRF, OpenAPI, contract tests | ~6 PRs | 1 |
| 3 | HTTP facades, `Ui:Backend` switch, E2E matrix | ~3 PRs | 2 |
| Bake-off | Two disposable slices, scorecard, ADR | spike branches | 2 |
| 4 | `StreamKeepr.Web`, backend without Razor | one large refactor (needs confirmation, AGENTS.md §7) | 3, bake-off |
| 5 | Images, compose split, CI, Aspire dev loop | ~3 PRs | 4 |
| 6 | Strangler removed, docs updated | ~2 PRs | 5 |
| 7 | Media offload (optional) | ~2 PRs | 5 |
