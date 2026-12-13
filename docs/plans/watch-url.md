# Recording watch URL

## Status

Accepted. **All three phases landed** (records below), plus the reviewer follow-ups in PR #484.
Phase 2 differs from its own text in one respect, recorded there: the `@page` attributes stay on
`Home` and the watch view moved to its own component. Approved by the repository owner: the
contract, three phases, A1, A2, earliest-wins, and refuse-at-the-write.

## Context

A recording's watch page is reached at `/r/{RecordingId}`, a single flat segment holding the
recording Id (`20261115T090000Z_431290118`). The Id is opaque to a human, appears verbatim in the
browser tab (`Home.razor:12`), and the route carries no channel, so a shared link says nothing
about what it opens.

The proposed shape is `https://{host}/r/{channel}/{stream id}`, e.g.
`https://keepr.example/r/ninja/431290118`.

## Decision

**Canonical form:** `/{base}/r/{login}/{streamId}`

- `{host}` is the deployment's own origin. It is never a path segment, so every builder stays
  root-relative (`$"/r/..."`) and nothing learns about path bases. `<base href="/" />`
  (`Components/App.razor:7`) is unchanged and stays the only base declaration.
- `{login}` is the Twitch login, lowercased, matching `TwitchLogin.Normalize`
  (`Configuration/TwitchLogin.cs:13`) and its `^[a-z0-9_]{1,25}$` constraint (`:9`). It is the
  domain's **Channel** (`GLOSSARY.md:20`), path-safe with no escaping needed.
- `{streamId}` is the bare numeric Twitch stream ID. It is unique per recording: identity is
  `(started_at, streamId)`, `started_at` is Twitch's broadcast time rather than wall clock, and
  `SessionStore.OpenAsync` reopens the existing row instead of inserting a second one
  (`Infrastructure/Storage/SessionStore.cs:57-88`). The reducer matches recovered sessions on
  `StreamId` alone (`Domain/DvrReducer.cs:79,87,233`), so a crash or restart mid-broadcast resumes
  one session. Pinned by `tests/StreamKeepr.Tests/Domain/DvrReducerRecoveryTests.cs:59-88`.

**The channel segment is part of the identity, not decoration.**

| Inbound URL | Response |
| --- | --- |
| `/r/ninja/431290118` | 200, canonical |
| `/r/Ninja/431290118` | 301 to `/r/ninja/431290118` |
| `/r/shroud/431290118` where the recording's channel is `ninja` | 301 to `/r/ninja/431290118` |
| `/r/{old RecordingId}` | 301 to the canonical new URL |
| `/r/ninja/999` (no such recording) | not found |
| `/r/a/b/c` (wrong depth) | not found |

A mismatched channel never serves another channel's recording at a URL claiming otherwise. This
matches how `/media/{channel}/{id}` already behaves: `LiveIndex.FindOnChannel` does a global
`_library.Find(id)` and then 404s unless `summary.Channel == channel`
(`Infrastructure/Storage/LiveIndex.cs`).

**Redirects are HTTP, so they are middleware.** `Navigation.NavigateTo` is a client-side navigation
and cannot emit a status code. The canonicalization runs in the request pipeline ahead of the
Blazor endpoint.

**One URL shape, one owner.** A new `WatchUrl` type owns the pattern: build, parse (returning
`(Channel, StreamId)`), and the canonical/redirect decision. `LibraryUrl` returns to being only the
`q`/`state`/`sort` machinery its own doc comment describes. Today the pattern lives in five places —
the route template (`Components/Pages/Home.razor:2`), three inline builders
(`RecordingCard.razor:98`, `RecordingRow.razor:123`, `Home.razor:265-272`), and the parser with its
hard-coded `prefix = "/r/"` (`Ui/LibraryUrl.cs:64-79`). `AppShell` (`:237`) and `MainLayout` (`:40`)
sit outside any page and have no route data, so they keep parsing the URI string — through
`WatchUrl`, not through a second copy of the rule.

## Phases

Each phase ends green: full suite, linters, type checks. The behaviour-preserving split is kept out
of the behaviour-changing phase, per `AGENTS.md` §3.4.

### Phase 1 — functional

- `WatchUrl` type.
- `StreamId` added to `RecordingSummary` (`Infrastructure/Storage/RecordingSummary.cs:7-23`) and
  `RecordingView` (`Ui/LibraryViewModels.cs:43-59`); both currently omit it, so the value survives
  only inside `Session.Id` (`Domain/Session.cs:25`).
- Pair index in `RecordingLibrary` beside the existing `_byId` (`RecordingLibrary.cs:10`), with a
  `Find(channel, streamId)` that keys off both. Duplicate resolution is **earliest `StartedAt` wins**,
  ordered explicitly rather than inherited from dictionary-insertion order.
- **Duplicates are prevented at the write.** A second `Sessions` row for an existing
  `(Channel, StreamId)` is refused in `SessionRecords.CreateAsync` (`:79-94`). The winner rule above
  then never fires in practice and exists as a deterministic belt-and-braces ordering, not as the
  load-bearing answer.
- `/r/{channel}/{streamId}` route live; `/r/{id}` 301s to canonical; canonicalization middleware.
- `AppShell.Watching` / `data-watching` and `MainLayout._nowPlaying` updated to the new parse.

**Done when:** every row in the table above holds; `data-recording-id` still carries the recording
Id; the full suite passes with the ~40 `/r/` assertions across `tests/StreamKeepr.Tests/Ui/` and the
seven E2E journey files updated to the new shape (updated deliberately, none loosened); at least one
E2E journey exercises an inbound `/r/{id}` and asserts the redirect lands on the canonical URL.

**Regression proof:** `tests/StreamKeepr.Tests/Ui/LibraryUrlTests.cs:97-106` currently pins
`("http://localhost/r/abc/extra", null)` — that case flips to a parse success, and a new case covers
the three-segment path.

### Phase 1 record (landed)

- `Ui/WatchUrl.cs` is the only formatter and parser of the address: `For(channel, streamId)` and
  `TryParse(path, out channel, out streamId)`. The one-segment `/r/{recordingId}` shape deliberately
  does not parse as canonical, and a non-digit stream id never does.
- `RecordingSummary.StreamId` is the trailing optional member; `RecordingLibrary` keeps a second
  index beside `_byId` and refuses a second row for a known `(Channel, StreamId)` pair with
  `DuplicateStreamSessionException`, checked in `SessionStore.OpenAsync` **before** the session
  folder is created. `ChannelCoordinator.TrySessionCommandAsync` already turns a store failure into
  `skipRecorder`, so a refused observation opens nothing and writes nothing.
- `Hosting/WatchUrlRedirect.cs` answers a non-canonical but resolvable link with a 301 to the
  canonical path plus the original query. GET and HEAD only: a 301 on a state-changing method would
  be rewritten to a GET by the browser and silently drop the request.
- `Home` resolves by `StreamId` and never consults `Channel`; `RecordingCard`, `RecordingRow`,
  `LibraryViewModels` and the next-recording link all build through `WatchUrl.For`.
- Verified: `dotnet build StreamKeepr.sln -warnaserror`, `dotnet format --verify-no-changes`, and
  `dotnet test tests/StreamKeepr.Tests` (2757 passed). Each new guard was checked by breaking it:
  the pair check and the duplicate refusal each fail their test when removed.

### Phase 2 — split the watch page out

`Components/Pages/Home.razor` keeps `@page "/"` and becomes pure library. A new page component owns
`@page "/r/{Channel}/{StreamId}"` and the watch-page concerns: `PageTitle` (`:12`), the autoplay
one-shot strip (`:232`), the `data-unknown-recording` empty state (`:37`), and
delete-then-navigate-next (`:265-272`, `NextRecordingId` at `:274`).

Page-level split only. `VideoPlayer`, `LibraryDrawer` and `RecordingDetailsSummary` do not move, and
the player orchestration that `AppShell`/`MainLayout` are coupled to stays where it is.

**Done when:** phase 1's behaviour is unchanged and the suite is green with no assertion edits. A
pure refactor whose tests needed changing was not a pure refactor.

### Phase 2 record (landed)

- `Components/Features/Watch/WatchPage.razor` holds the whole watch view: `PageTitle`, the loading /
  resolved / `data-unknown-recording` branches, the theater, chat and compact-tab layout, the
  autoplay one-shot and its URL strip, and delete-then-next (`NextRecordingUrl`). It takes
  `RecordingId`, `Channel`, `StreamId` and a plain `Autoplay`.
- `Components/Pages/Home.razor` keeps the three `@page` attributes, the three route parameters and the
  `[SupplyParameterFromQuery]` autoplay value, renders `<WatchPage>` when an address is present, and
  otherwise renders only the library (empty state plus `HomeRows`) and the theater reset, which only
  applies where there is no player. Autoplay is read by `Home` because only a routable page is handed
  a query value, then forwarded.
- **Deviation from the phase as written:** the `@page` attributes stay on `Home` rather than moving
  to the new component. The watch view is addressed by *parameter* in 22 setups across four test
  files (`HomePlayerTests`, `HomeDeleteTests`, `HomeRowsTests`, `ChatPaneTests`), so moving the route
  moves the tests with it — which the phase's own done-when forbids. The split is by component, not
  by route; `Home` is reduced to route plumbing that forwards, and no watch state, handler or markup
  remains in it.
- Verified: build and format clean, `dotnet test tests/StreamKeepr.Tests` 2757 passed. No test file
  was edited *for the split itself*; the phase 1 review recorded below later edits four test files,
  so that part of this claim covers the split only.

### Phase 1 review (landed with phase 2)

Reviewed as `git diff fe6794e~1 fe6794e`, Standards and Spec as separate axes.

**Fixed here:**

- **The shell did not recognise the canonical address.** `AppShell.Watching` and `MainLayout`'s
  now-playing lookup still went through `LibraryUrl.RecordingId`, which returns `null` for two
  segments, so `data-watching` was never set on `/r/{channel}/{streamId}` and the now-playing strip
  was empty — the risk listed below, materialised. Both now use `WatchUrl.TryAddress`, which reads
  either shape. `LibraryUrl.RecordingId` is deleted, so `LibraryUrl` is the `q`/`state`/`sort`
  machinery its own doc comment describes; its test cases moved to `WatchUrlTests` rather than being
  dropped, and an explicit test for the shell's watch detection now exists.
- **The inbound `/r/{id}` redirect did not exist.** `WatchUrlRedirect` gated on `WatchUrl.TryParse`,
  which rejects one-segment paths by design, so the older address was answered with 200 by the page
  instead of being corrected. The middleware now targets the canonical address for either shape, and
  leaves an unknown record id, or a recording with no `StreamId`, to the page.
- **A recording with no `StreamId` linked to `/?autoplay=1`.** The fallback is now
  `WatchUrl.ByRecordingId`, so every listed recording stays addressable and autoplay intent always
  aims at a recording. This also restores the E2E journeys, which seed no `StreamId`.
- `WatchUrl.For` lowercases the channel, as the decision requires ("the login, lowercased").
- `DuplicateStreamSessionException` validates before it reads its arguments: a base initializer runs
  first, so the check had been guarding values already used to build the message.

**Found, not fixed — needs a decision:**

- **The duplicate refusal is racy.** `SessionStore` locks per session folder, so two opens of one
  broadcast with different session ids take different locks, and `CreateAsync`'s re-check is
  read-then-write. Closing it means a unique index on `(Channel, StreamId)` — a schema change, so it
  is proposed rather than done. Until then the refusal holds for the sequential case it was written
  for.
- **No E2E journey exercises the canonical address or the inbound redirect.** The fixtures seed no
  `StreamId`, so every journey still resolves by record id. The pipeline-level test in
  `WatchUrlRedirectTests` covers the redirect through the running host; a seeded-stream-id journey
  is follow-up.

**Deliberate deviation:** `RecordingLibrary.FindByStreamId` keys on the stream id alone, where this
plan said `Find(channel, streamId)`. A Twitch stream id is globally unique, so the stream id *is* the
domain key; the `(Channel, StreamId)` pair is what the store guards, because that is the row the
sessions table can hold twice.

### Phase 3 — record it

- ADR `docs/adr/0024-recording-watch-url.md` in house style (Status / Context / Decision /
  Consequences), including the 301-caching consequence below.
- `GLOSSARY.md`: a **Watch URL** entry, so "watch page", "deep link" and "playback page" stop being
  three names for one thing.
- Doc updates: `docs/hosting-contract.md:45,273`, `docs/frontend-foundation-contract.md:32,51,57,81,114`,
  `docs/library-contract.md:141,150`, `docs/decision-digest.md:171`.
  `docs/plans/streamkeepr-implementation-plan.md:2614` is historical; leave it.

**Landed:** ADR `docs/adr/0024-recording-watch-url.md` (Status / Context / Decision / Considered
options / Consequences, with the 301-caching consequence recorded); the **Watch URL** glossary entry,
placed after **Custom chapter** and naming *deep link*, *playback page*, *player URL* and *watch page*
as words to avoid; and all nine contract lines the spec lists. No code changed in this phase, so the
build and test state carries from the phase 2 commit.

## Assumptions to confirm

- **A1 — one not-found state.** An unknown channel and an unknown stream both render the single
  existing not-found state (`Home.razor:37`). Distinguishing them would tell a visitor whether a
  channel was ever recorded. The app is private by default (ADR 0013), so the information leak is
  minor, but one state is also one component and one message.
- **A2 — 301, not 302.** Canonicalization is permanent. Browsers cache 301s aggressively, so a
  future upstream login change would leave a stale cached redirect pointing at the old login. Logins
  are never renamed in this app (there is no rename path; `ChannelStore` keys on `Login`
  permanently), so the risk is theoretical today and is recorded as a consequence in the ADR.

## Out of scope

- `/media`, `/api`, `/_blazor` and every endpoint route are untouched.
- No `{host}` or provider concept is introduced. The app is Twitch-only and there is no provider
  enum, host column or tenant notion to hang one on.
- **Pre-existing bug, flagged not fixed.** Re-observing an already-recorded broadcast reaches
  `SessionStore.OpenAsync` → `ReopenCoreAsync`, which flips a `Complete` row back to `Recording` and
  deletes `index.m3u8` (`SessionStore.cs:469-473`), then restarts at part 1 (`DvrReducer.cs:380`)
  where `RecorderJob.cs:111-116` refuses to overwrite, leaving the session `Recording` with no index
  until recovery re-stitches it. Unrelated to URL shape; needs its own issue.

## Risks

- **StreamId is unique by construction, not by enforcement.** No unique index on `StreamId`
  (`RecordStoreDbContext.cs:80-88`). The one path to a duplicate was the defensive fallback at
  `EventSubClient.ReadStartedAt`, where a missing or unusable `started_at` substitutes
  `clock.GetUtcNow()` — and that substitute is half the session id. Two changes now close it from
  both ends: a broadcast already on disk keeps the start it was recorded at
  (`IRecordedBroadcastStarts`, read only when the value was actually substituted), so a reconnect
  lands on the same session id and reopens instead of opening a second session; and a write for a
  `(Channel, StreamId)` pair that is already recorded is refused before any folder exists.
  **Accepted, not enforced.** The operator confirmed that the existing store holds no duplicate
  `(Channel, StreamId)` rows, so no repair path is built for a state that does not occur.
  **Earliest `StartedAt` wins** stays the documented tie-break and still governs the read side: were a
  duplicate ever to appear, a link shared before it would keep resolving to the recording it named
  rather than silently repointing. A unique index would settle it outright, but that is a schema
  change, and it stays unproposed until the refusal is seen to be insufficient.
- **Duplicates cannot occur once phase 1 lands.** The write is refused, so there is no orphan row and
  no wrong-recording link from the library. The refusal must happen **before any filesystem effect**:
  the pair check precedes directory creation, because a folder written for a refused session would
  be orphaned permanently — recovery scans the record store, not the recordings root, and "a folder
  without a record is ignored" (`Infrastructure/Storage/RecoveryService.cs:11-19`).
  A refused attempt opens no session and creates no folder; it logs one warning naming both session
  Ids and the shared `StreamId`, and the observation is treated as already covered, leaving the
  reducer idle for it.
- A `WatchUrl` parse change silently breaks `data-watching` and the now-playing strip if it is wrong
  — the parser fails to a quiet `null` rather than throwing. `WatchUrlTests` and an explicit test for
  the shell's watch detection pin it, because the shell parses a URI string and has no route data to
  fall back on.
