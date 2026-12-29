# Stream Keepr Backend-for-UI Contract

Status: accepted (2026-11-10)
Source: Implementation plan Part 2, backend surface and F10; `docs/session-store-contract.md`; `docs/runtime-contract.md`; `docs/twitch-auth-contract.md`; plan review B-05/C-01/C-02/C-04/C-05/C-06.
Binding: yes. Where this contract differs from the plan, this contract wins.

## 1. Scope

This contract defines the in-process services and HTTP endpoints the Blazor UI consumes: library view models, channel views, progress, export, recording administration, storage monitoring, and authorization seams. Components never read files, run processes, or call Twitch; they call these services.

## 2. Library view models

```csharp
namespace StreamKeepr.Ui;

public sealed record StreamerView(
    string Login, string DisplayName, string? AvatarUrl,
    bool IsRecording, bool IsPaused, bool IsWatched,
    int RecordingCount, DateTimeOffset? LastRecordedAt);

public enum RecordingState { Recording, Reconnecting, Partial, Saved }

public sealed record RecordingView(
    string Id, string StreamerLogin, string Title, string? Category,
    DateTimeOffset StartedAt, DateTimeOffset? EndedAt, double DurationSec,
    RecordingState State, int SegmentCount, int PartCount, long? SizeBytes,
    string? ThumbnailUrl, string PlaylistUrl, double? ResumeSec,
    IReadOnlyList<Chapter> Chapters, bool HasChat = false,
    DateTimeOffset? ExpiresAt = null, bool IsKept = false,
    bool IsKeptByChannel = false, string StreamId = "",
    bool IsSeen = false);

public sealed record UpNextView(RecordingView? Next, IReadOnlyList<RecordingView> Suggestions);

public sealed record StorageView(long FreeBytes, long TotalBytes);

public sealed record LibraryQuery(string? State = null, string? Search = null, string Sort = "newest");

public interface ILibraryView : IDisposable
{
    event Action? Changed;
    bool IsLoaded { get; }
    IReadOnlyList<StreamerView> Streamers(LibraryQuery query);
    IReadOnlyList<RecordingView> Recordings(string streamerLogin, LibraryQuery query);
    IReadOnlyList<RecordingView> AllRecordings(LibraryQuery query);
    RecordingView? Find(string id);
    UpNextView UpNext(string recordingId);
    StorageView Storage { get; }
}
```

- Scoped: one per circuit; subscribes to `RecordingLibrary.Changed`, `ChannelStore.Changed`, `DvrStatus.Changed`, `StorageMonitor.Changed`, and `IViewingStore.Changed`; throttles `Changed` to at most every 500 ms; unsubscribes on dispose.
- `AllRecordings` merges every streamer's recordings that match the query, in the query's recording order (ties by `Id`); the Home rows read the Recording and Saved sets from it (#182, `docs/library-contract.md` §10). This is additive.
- `ILibraryView` also exposes `bool IsLoaded` so the drawer can gate its skeleton rows without reading `RecordingLibrary` directly. This is additive to the view-model contract.
- `Streamers` includes streamers with at least one recording. A watched channel with zero recordings appears in `ChannelsView`, not the library. `LastRecordedAt` is nullable for safety.
- `RecordingView.DurationSec`: complete sessions use the manifest/index duration; recording/reconnecting sessions use elapsed time since `StartedAt` (non-negative).
- `SizeBytes` is null while recording; otherwise media bytes.
- `PlaylistUrl` is `/media/{channel}/{id}/index.m3u8`.
- `UpNext` returns what follows a recording for the page's viewer: `Next` is the unseen recording on the same channel with the earliest later start, open or complete. Without one, `Suggestions` holds up to three unseen recordings from any channel, those with a resume position first, newest first in each group. Search, filter and sort never apply.
- `IsSeen` is whether the page's viewer has seen the recording; a change counts as a change of the view.
- `ResumeSec` is the page's viewer's resume position, or null when it has none. Recording/reconnecting sessions have one once a viewer leaves the live edge; complete sessions never hold one within 30 s of the end.
- `HasChat` is true when the session has a chat row in the record store; it gates the chat pane.

### State derivation

| State | Rule |
|---|---|
| Recording | Manifest is `Recording` and `DvrStatus.ActiveJob.SessionId == RecordingView.Id` |
| Reconnecting | Manifest is `Recording` and no active job belongs to the session |
| Partial | Complete with more than one part |
| Saved | Complete with one part |

### Query, sort, and search

- `Sort`: `newest` (default), `oldest`, `az`. Invalid values fall back to `newest`.
- Streamers: recording streamers first, then `LastRecordedAt` desc for `newest`, asc for `oldest`, and `DisplayName`/`Login` ordinal for `az`. Tie-break `Login` ordinal.
- Recordings: `StartedAt` desc for `newest`, asc for `oldest`; `az` keeps newest-first inside a streamer. Tie-break `Id` ordinal.
- `State` filter: `recording`, `reconnecting`, `partial`, `saved`; case-insensitive; invalid means no filter. `recording` matches Recording and Reconnecting; `saved` matches Saved and Partial.
- Search: case-insensitive over title, category, streamer login, and display name; trimmed; empty means no filter.

## 3. Channel view models

```csharp
public enum ChannelRuntimeState { Recording, Reconnecting, Watching, Paused, CoolingDown }

public sealed record ChannelView(
    string Login, string DisplayName, string? AvatarUrl,
    bool IsWatched, bool IsPaused, ChannelRuntimeState State,
    bool PushConnected, string PushReason, bool Kept = false);

public interface IChannelsView : IDisposable
{
    event Action? Changed;
    IReadOnlyList<ChannelView> All { get; }
    Task AddAsync(string login, CancellationToken ct);
    Task RemoveAsync(string login, CancellationToken ct);
    Task SetKeptAsync(string login, bool kept, CancellationToken ct);
    int CountExpiredIfUnkept(string login);
    Task StopAsync(string login, CancellationToken ct);
    Task ResumeAsync(string login, CancellationToken ct);
}
```

- Scoped and signed-in. `All` and every method throw `UnauthorizedAccessException` when the circuit has no authenticated admin. Components use `AuthorizeView`/`RequiresTwitch` for display; the service enforces.
- `All` lists watched channels.
- `State`: Recording when the active job is running; Reconnecting when the manifest is Recording without a job; Paused when the pause flag is set; CoolingDown when the reducer is cooling down; Watching otherwise.
- `PushConnected` is per channel: true when `PushStatus.Covers(login)` (this channel has both `stream.online` and `stream.offline`). It does not mean the poller uses the 300 s interval; that still needs every channel covered.
- `PushReason`: `EventSub connected` for a covered channel. With a live session (`Connected`/`Partial coverage`), an uncovered channel reads `User ID not resolved yet` when it has no `UserId`, otherwise `Not subscribed: refused or over capacity`. Without a session every channel shares the session reason: `No admin token` (WebSocket transport only, ADR-0007), `EventSub reconnecting`, or `Polling only`.
- `AddAsync` delegates to `IChannelControl.AddChannelAsync`, which validates the login through Helix and resolves the profile. Unknown/invalid logins throw `ArgumentException`/`InvalidOperationException` with a user-safe message.
- `SetKeptAsync` marks a channel Kept or not (ADR-0018); `Kept` on the view is that flag. `CountExpiredIfUnkept` is how many of the channel's complete, not individually kept sessions retention would delete at once if the channel were un-kept; the UI confirms an un-keep with it. `RecordingView.IsKept` is true when the session or its channel is kept, and `IsKeptByChannel` says the channel is why (the Keep action is then disabled).
- `RemoveAsync` finalizes the open session and keeps recordings; first, for a Kept channel, it marks each of the channel's sessions individually Kept (a failure stops the removal). `StopAsync` persists `Paused` and routes `StopRequested`. `ResumeAsync` clears `Paused`, routes `ResumeRequested`, and nudges the poller.
- `Changed` fires on `ChannelStore.Changed`, `DvrStatus.Changed`, and push-status changes; throttle to 500 ms.

## 3a. Connection status view

```csharp
public enum EventSubConnection { Connected, Reconnecting, WaitingForAdmin, Off }

public sealed record ConnectionStatus(
    string Transport, EventSubConnection Connection, int Covered, int Watched,
    HealthStatus Health, string? HealthDescription, DateTimeOffset Now,
    DateTimeOffset? LastMessageAt, DateTimeOffset LastPollAt, DateTimeOffset? LastSuccessfulPollAt,
    TimeSpan? ApiRoundTrip, TimeSpan? PollInterval, TimeSpan UncoveredPollInterval);

public interface IConnectionStatusView : IDisposable
{
    event Action? Changed;
    Task<ConnectionStatus> GetAsync(CancellationToken ct);
}
```

- Scoped and signed-in; `GetAsync` throws `UnauthorizedAccessException` without an authenticated admin.
- `Transport` is `IEventSubClient.Transport`. `Connection`: `Connected` for push state Connected or Partial coverage, `Reconnecting`, `WaitingForAdmin` for No admin token, `Off` for Polling only.
- `Covered`/`Watched` come from `PushStatus`. Health is the `dvr` health check (`DvrHealthCheck.Name`) through `HealthCheckService`; a throwing check reports Unhealthy, “Health check failed.”
- Liveness comes from `PollSchedule`: `LastEventSubMessageAt`, `LastPollAt` (any attempt), `LastSuccessfulPollAt` (the same instant as `LastPollAt` when that poll succeeded) and `LastApiRoundTrip` (Helix time of the last successful poll that made requests), and `CurrentInterval` (the last wait's choice).
- `Changed` fires on push-status changes (500 ms throttle) and immediately on sign-in changes. Liveness values never raise it; the panel re-reads every 5 s.

## 3b. Chat replay

- `GET /api/recordings/{id}/chat?fromSec=&toSec=&limit=&syncOffsetSec=&tail=` is public and read-only. It returns a bounded media-time window from the session's chat log; `Cache-Control: no-store`.
- Non-tail requests (`tail` absent or `false`) are unchanged: `fromSec` is required and non-negative; `toSec` defaults to `fromSec + 120` and the window is capped at 600 s; the oldest `limit` messages are returned. `hasMoreBefore` and `hasMoreAfter` report whether a visible message exists before or after the window (`hasMoreAfter` also when `limit` cut the window short).
- `tail=true` selects the newest `limit` messages at or before the playhead. `toSec` is required and is the playhead; `fromSec` is ignored. The query scans backward until it fills the tail, reaches the recording start, or hits its safety cap of 30 minutes. The resulting `fromSec` echoes the oldest returned message (or the clamped playhead when empty), `hasMoreBefore` reports whether a visible older message exists beyond the returned tail, and `hasMoreAfter` is always `false`.
- In both modes `limit` defaults to 300 and is capped at 1000; `syncOffsetSec` must be within ±30 s (out of range is 400). Timeline mapping, tombstones, redactions, deduplication, gaps, part boundaries, and clamping are shared by both modes.
- The response envelope is `v`, `recordingId`, `state` (`recording` | `complete` | `starting` | `unavailable`), `hasChat`, `source` (`irc-anonymous` | `irc-token` | `mock` | `none`), `leadInSec`, `fromSec`, `toSec`, `syncOffsetSec`, `messages`, `gaps`, `hasMoreBefore`, `hasMoreAfter`. Messages carry `id`, `mt`, `at`, user fields, badges, text, emote ranges, bits, reply, and the action flag.
- Each gap is `{from, to, seconds}`: `from`/`to` in media seconds clipped to the window, `seconds` the wall-clock length for the divider. Gaps come from IRC outages (last message to rejoin), queue overflow (`dropped`), a truncated log (from the cap to the window end), and media gaps derived by `RecordingTimeline` (session-store contract §7.4) — both unrecorded stretches between parts and skipped ad breaks inside a part — each of which is a single media point (`from == to`) because the stitched timeline is contiguous. Messages sent during an unrecorded stretch or a skipped ad break are omitted, and messages after an ad break shift by its announced length so chat stays synchronized with the post-ad media.
- Deleted and cleared messages are hidden, and a surviving reply's `reply` is `null` when it quotes removed text, whether or not purge ran.
- Unknown recordings are 404; malformed or out-of-range queries are 400; a recording without chat is 200 with `hasChat:false`.
- The pane receives the endpoint's `limit` and sync range in its load payload. It keeps one fetch in flight; after a failure it waits 1 s, doubling to 30 s, before trying again. Seeks and sync changes replace the request in flight.

## 3c. Emote catalogs

- `GET /api/recordings/{id}/emotes` is public and read-only. It returns the third-party emote catalog for the recording's channel; `Cache-Control: no-store`.
- The response envelope is `v`, `available`, `stale`, `fetchedAt`, `entries`. Each entry is `{provider, id, code, animated, src, srcset}`, where `provider` is `bttv`, `7tv`, or `ffz`. Providers are ordered by registration, so BetterTTV precedes 7TV and 7TV precedes FFZ. Entries are ordered by that precedence and deduped by exact, case-sensitive `code`; the pane takes the first entry for a code. Entries never include modifier/zero-width emotes. Animation is always on: an emote that has an animated asset gets `src`/`srcset` pointing at it, and a static-only emote gets its static image. `animated` is the emote's intrinsic flag. Image URLs are provider-specific: BetterTTV serves `/emote/{id}/{1x,2x,3x}.webp`, 7TV serves `/emote/{id}/{size}.webp`, and FFZ serves `/emote/{id}/{1|2|4}` for a static emote and `/emote/{id}/animated/{1|2|4}` for an animated one; its density descriptors are 1x/2x/4x, and there is no 3x asset.
- `available` is true when at least one enabled provider returned a catalog (including an empty one) or served a stale cache. `stale` is true when any served catalog is stale. `fetchedAt` is the earliest successful catalog fetch time among the catalogs used to build the response, or `null` when `available` is false.
- Unknown recordings are 404. A disabled feature or a provider failure with no catalog in either scope is 200 with `available:false` and an empty `entries` array; provider errors never block chat.
- The endpoint resolves the channel's numeric Twitch user ID at replay (`ChannelStore`, then Helix). If unresolved, it returns global entries only. No session field is stored.
- The endpoint caches global catalogs per provider and channel catalogs per provider and channel ID for five minutes. Each cache key has its own single-flight refresh, stale fallback, and failure boundary, so one scope's failure never discards the other's catalog; provider work is bounded to three seconds.
- Which providers are enabled is an **app setting** (ADR-0011 addendum), one flag per provider ID in the record store's `EmoteProviderSettings` table (`ProviderId` primary key, `Enabled`). `IEmoteProviderSettings` reads and writes it; `EmoteCatalogService` calls only providers whose stored flag is true, so a disabled provider makes no catalog or channel request. At startup, after the record store's migrations, each registered provider with no row is written once from `Chat:Emotes:{Bttv|SevenTv|Ffz}:Enabled` (`false` when absent); existing rows are never overwritten and the config key is not read again for that provider, so a provider added later is seeded on the first start after the upgrade. A leftover `Chat:Emotes:Animated` key is ignored.
- Only a signed-in admin can write the setting: `IEmoteSettingsView.SetEnabledAsync` throws `UnauthorizedAccessException` without one (the same guard as `IChannelsView`), whatever the UI shows. Anyone can read it. A write that changes a flag raises `Changed`, which every circuit's view and open chat pane observe.
- The pane's load payload carries `emotesEnabled` (true when any registered provider is enabled). The pane fetches the catalog once per recording load only when open and enabled; a failed fetch leaves text rendering. When the enabled providers change, `ChatPane` calls the module's `refreshEmotes(enabled)`: the pane aborts any fetch in flight, fetches the catalog again and redraws without reloading the log, or drops its emotes at once when no provider remains. A pane in another circuit picks the change up on its next fetch at the latest.
- Third-party entries are optional decoration. Chat text and Twitch emotes never depend on them.

## 3d. Badge catalogs

- `GET /api/recordings/{id}/badges` is public and read-only. It returns Twitch's global and channel chat badge catalogs for the recording; `Cache-Control: no-store`. The recording is validated so an unknown id is 404.
- The response envelope is `v`, `available`, `stale`, `fetchedAt`, `global`, `channel`. Each entry is `{set, version, title, src, srcset}`. The scopes stay separate lists; the pane applies precedence.
- The endpoint resolves the recording channel's numeric broadcaster ID through `ITwitchUserIdResolver` (`ChannelStore` first, then Helix), reusing its five-minute memo. An unresolved ID is not an error: the response carries the global list with `channel: []`.
- `global` and `channel` are each ordered as Twitch publishes them. `src` is `image_url_1x` and `srcset` is the supplied 1x/2x/4x URLs with those descriptors (Twitch's 4x URL ends in `/3`). URLs are used verbatim after validation.
- `available` is true when at least one scope served a catalog, including an empty one, or served the last good cache. `stale` is true when any served scope is older than the 60-minute TTL. `fetchedAt` is the earliest fetch time among the scopes served, or `null` when `available` is false.
- The scopes fail independently. A scope's fetch failure never returns a non-2xx status and never discards the other scope: it serves that scope's stale catalog when one exists, otherwise leaves it empty. Badge failures never affect chat text, emotes, capture, recording, or `/health/*`.
- The server fetches `GET https://api.twitch.tv/helix/chat/badges/global` and `GET https://api.twitch.tv/helix/chat/badges?broadcaster_id={id}` through the Helix client with an app access token from `TwitchTokenProvider` and the configured `Client-Id`. A 401 invalidates that token once and retries; a token failure is an ordinary failed fetch. Neither the token nor the response body is logged or sent to the browser.
- Both payloads use the same limits: the body is capped at 4 MiB, the catalog at 500 sets and 100 versions per set. Set and version IDs are 1–64 characters of `[a-z0-9_-]`; titles are capped at 128 characters. Every version must publish valid absolute `https:` 1x/2x/4x URLs on `static-cdn.jtvnw.net`; otherwise it is dropped. `description`, `click_action`, and `click_url` are ignored.
- The global badge catalog is cached once and channel badge catalogs per broadcaster ID for 60 minutes. Each cache key has its own single-flight refresh, stale fallback, and failure boundary; the global refresh, channel-ID resolution, and each channel refresh each have their own three-second bound. The channel badge cache is capped at 256 broadcasters, trimming expired entries first and then arbitrary completed ones. An in-flight refresh is never evicted, so single-flight survives eviction pressure; when every slot is in flight, a new channel is fetched without being cached. The Mock profile registers a fixed global and channel source with `.invalid` image URLs and makes no network calls.
- The pane's load payload carries `badgesEnabled` (true when a badge source is registered) and `showBadges`. The pane fetches the catalog once per recording load, on its first open, in parallel with the emote fetch; not per message, reload, or poll.
- For each stored badge the pane looks up an exact `set` + `version` match in `channel`, then in `global`, then falls back to the text chip. It never borrows a different version: `subscriber/12` uses a channel or global `subscriber/12`, or the chip. A matching entry renders an 18 px-high `<img>` in the chip's slot with `srcset`, `loading="lazy"`, `decoding="async"`, `referrerpolicy="no-referrer"`, and that entry's title as `alt` and `title` (with `info` appended to `title`). An image error swaps that badge to its chip once and is not retried. A failed catalog fetch logs at `console.debug` and leaves the chips.
- "Show badges" (Settings › Chat) hides both scopes' images and the text chips live; it is not a refetch or log rebuild.

## 3e. Recording timeline (ADR-0019)

- `GET /api/recordings/{id}/timeline` is public like media, chat and viewers, sends `Cache-Control: no-store`, and returns 404 for an unknown recording.
- Body: `{"v":1,"recordingId":"…","state":"recording"|"complete","mediaDurationSec":…,"wallDurationSec":…,"pieces":[{"wallStart":0,"mediaStart":0,"seconds":…}, …],"mediaGaps":[{"kind":"unrecorded"|"ad","wallStart":…,"mediaAt":…,"seconds":…}, …]}`. Seconds are rounded to 0.1 s; `wallDurationSec` matches `/viewers`' `durationSec`. Both arrays are in media order and empty for a recording without media. It is never called `gaps`, which is chat replay's field.
- The body is `RecordingTimeline` (session-store contract §7.4) serialized; the endpoint adds no rules of its own.

## 4. Viewing state

```csharp
public sealed record ProgressRequest(double PositionSec, string Viewer);

public interface IViewingStore
{
    event Action? Changed;
    double? ResumePosition(Viewer viewer, string recordingId);
    bool IsSeen(Viewer viewer, string recordingId);
    Task SavePositionAsync(Viewer viewer, string recordingId, double positionSec);
    Task ClearPositionAsync(Viewer viewer, string recordingId);
    Task ReachedEndAsync(Viewer viewer, string recordingId, double positionSec);
    Task SetSeenAsync(Viewer viewer, string recordingId, bool seen);
    Task ForgetAsync(string recordingId);
    Task ClaimAsync(Viewer viewer);
}
```

- `IViewingStore` is the only writer of resume positions and seen recordings, and every read and write names the viewer (ADR-0025). A `Viewer` is a signed-in person, by Twitch user ID and never by login, or everyone who is signed out as one viewer. A sign-in without a user ID reads and writes nothing.
- `CurrentViewer` (scoped) settles the page's viewer from the first sign-in state its circuit receives. A lapsed sign-in or a reconnect never changes it. Its key is persisted component state (`RegisterPersistentService`), encrypted by the server, so a page resumed on a new circuit keeps its viewer whoever is signed in by then. It is for viewing state only, never authorization.
- Storage: the record store's `ResumePositions` and `SeenRecordings` tables, one row per viewer and session. `progress.json` is neither read nor written; a leftover one is logged once at startup as ignored.
- Load at startup into an in-memory projection; positions that are negative or not finite are skipped, and an unreadable store logs and starts empty.
- Reads are synchronous from the projection. Each change updates the projection, raises `Changed`, then writes its rows through, one write at a time in change order. A failed write logs a warning and never throws: the projection keeps the change and playback and recording carry on (ADR-0014's write-failure policy). Viewer keys and viewing history are never logged.
- **The 30 s rule.** `SavePositionAsync` clamps a finished recording's position to `[0, duration]`; one within 30 s of the end is dropped and the recording marked seen. A position of 0 never counts as the end. While the capture is open only the lower bound is clamped, and the rule runs when it finishes. Unknown ids are a no-op for in-process callers; the HTTP endpoint returns 404.
- `ReachedEndAsync` marks the recording seen; on an open session it keeps the position and the 30 s rule decides once it finishes. `ClearPositionAsync` (replay, back at the live edge) never marks it seen.
- `SetSeenAsync` is the manual action, for open sessions too. Seen drops the resume position; unseen leaves any position alone. Rewatching never removes a mark.
- A complete session that is reopened becomes unseen for every viewer; positions are kept. `ForgetAsync` and the session record's cascade remove every viewer's state for a deleted recording.
- `ClaimAsync` gives the positions stored before viewing state was per person to the first signed-in person, once, in one transaction. A position they already have wins.
- `PUT /api/recordings/{id}/progress` is public while viewing is open (empty allowlist); in private mode it requires an allowed sign-in and answers `401` otherwise (ADR-0013). Body `{ positionSec, viewer }`, where `viewer` is who the page was opened as; it is only compared with the request's own sign-in. 204 on success; 400 for a missing viewer or a non-finite or negative position; 404 for an unknown recording; 409, with nothing written, when the request's sign-in is another viewer. `Cache-Control: no-store`.

## 5. Export service

```csharp
public enum ExportState { Queued, Running, Succeeded, Failed, Cancelled }

public sealed record ExportJob(
    string Id, string RecordingId, ExportState State, double Progress,
    string? FileName, string? Error);

public interface IExportService
{
    event Action? Changed;
    ExportJob Start(string recordingId, ClaimsPrincipal user, CancellationToken ct);
    ExportJob? Find(string exportId);
    ExportJob? FindByRecording(string recordingId);
    void Cancel(string exportId, ClaimsPrincipal user);
}
```

- **Always one MP4.** No ZIP fallback.
- `Start` requires an authenticated admin. The recording must be Complete; Recording/Reconnecting throws `InvalidOperationException`. Unknown id throws `KeyNotFoundException`.
- `FindByRecording` returns the most recent job for the recording: the active job while Queued/Running, otherwise the latest result. It returns null when no job exists or a Succeeded job's file has been cleaned up, so the details card can rehydrate after navigation or reload. `Find(exportId)` and the download endpoint keep their 404 semantics.
- `ffprobe` checks every part's video parameters before enqueueing. Incompatible parts produce a `Failed` job with `ExportIncompatibleParts`; no file is produced. The error value is the stable code the UI uses to suppress Retry; other error values are user-safe messages.
- One export at a time; FIFO queue. FFmpeg runs `-i <index> -c copy -movflags +faststart -progress pipe:1` into `.streamkeepr/exports/{exportId}.mp4`, writes a temp file, and renames atomically.
- `Progress` is 0..1 from `out_time_us` / recording duration; `Changed` fires at most every 500 ms.
- A lease (`IExportLeaseRegistry`) is held from start through success/failure/cancel. Delete refuses while the recording is leased.
- Cleanup removes export files older than 24 hours on startup and periodically; job entries whose file is gone return 404 on download.
- `GET /api/exports/{exportId}/download` requires sign-in. 200 returns the MP4 with `Content-Disposition: attachment` and range support; 404 unknown; 409 not succeeded; 401/403 unauthenticated.
- `Cancel` cancels a running FFmpeg or removes a queued job, releases the lease, deletes the partial file, and sets `Cancelled`.
- Expected failures throw `InvalidOperationException`/`KeyNotFoundException` with user-safe messages; incompatible parts are a failed job, not an exception.

## 6. Recording administration and storage

```csharp
public interface IRecordingAdmin
{
    Task DeleteAsync(string recordingId, ClaimsPrincipal user, CancellationToken ct);
    Task<bool> TryDeleteAsync(string recordingId, ClaimsPrincipal user, CancellationToken ct);
    Task SetKeptAsync(string recordingId, bool kept, ClaimsPrincipal user, CancellationToken ct);
    Task<Chapter> AddChapterAsync(string recordingId, double positionSeconds, string title,
        ClaimsPrincipal user, CancellationToken ct);
    Task RenameChapterAsync(string recordingId, long chapterId, string title,
        ClaimsPrincipal user, CancellationToken ct);
    Task DeleteChapterAsync(string recordingId, long chapterId, ClaimsPrincipal user, CancellationToken ct);
}

// The delete core with no authorization check, for callers that act without a user (the
// retention sweep). Only the sweep injects it.
public interface IRecordingDeleter
{
    Task<bool> TryDeleteAsync(string recordingId, CancellationToken ct,
        Func<RecordingSummary, bool>? stillEligible = null);
}

public interface IStorageMonitor
{
    StorageView Current { get; }
    event Action? Changed;
    void Refresh();
}
```

- `DeleteAsync` requires an authenticated admin, only Complete sessions, takes `SessionStore.LockFor`, refuses while an export lease exists, removes the library entry, deletes the session record (its rows cascade; see the session-store contract §7), deletes the folder (best effort; an orphan is logged), drops every viewer's viewing state, and releases the lease entry. A failed record delete restores the library entry and rethrows; viewing state was not touched. Recording/Reconnecting throws `InvalidOperationException`; unknown id throws `KeyNotFoundException`.
- `DeleteAsync` authorizes, then runs `IRecordingDeleter.TryDeleteAsync`, which returns false (deleting nothing) while an export or another delete holds the recording, or when `stillEligible` says no; `DeleteAsync` turns that false into the same `InvalidOperationException`. `stillEligible` sees the library entry with the kept flag read from the stored record under the session lock.
- `SetKeptAsync` requires an authenticated caller, accepts any session in the library (open or complete), is a no-op when the flag already has that value, and updates the library entry so every circuit sees it through `ILibraryView.Changed`. Unknown id throws `KeyNotFoundException`. `RecordingView.ExpiresAt` is the session's expiry (null while retention is Off, for open sessions and for kept ones); `IsKept` drives the Kept badge.
- `AddChapterAsync`, `RenameChapterAsync`, and `DeleteChapterAsync` (#461) require an authenticated caller and accept any session in the library (open or complete); they never change Kept. Add floors the position to whole seconds and rejects a negative, non-finite, or out-of-`int`-range one (`ArgumentOutOfRangeException`); add and rename trim the title and require 1–120 characters (`ArgumentException`). `chapterId` is `Chapter.CustomId`; an automatic chapter, another recording's chapter, or an unknown id throws `KeyNotFoundException`, as does an unknown recording (including one deleted while the call waits for the session lock). Each success updates the library entry, so the chapter list, chapter count, and player chapters refresh through `ILibraryView.Changed` without reloading playback. See the session-store contract §7.5.
- `StorageMonitor` samples `DiskGuard` every 60 s and after finalize/delete/export. `StorageView` is `(FreeBytes, TotalBytes)`; add `TotalBytes` to `DiskGuard` from `DriveInfo.TotalSize`. `Current` returns the latest successful sample, while `Changed` fires only when free space moves by more than 1% of total (or the total changes); sub-threshold samples still update `Current`. `IStorageMonitor.Refresh()` is an additive public method for post-finalize/delete/export sampling. Sampling and commit are serialized under one lock. Each sample is also judged against `Storage:MinFreeGb` with `DiskGuard.HasRoom`: crossing below logs one `Warning` and recovering logs one `Information`, each with `FreeGb`, `MinFreeGb` and `TotalGb` (#203). The state starts as "has room", so a first sample that is already low logs the warning once; repeated low samples log nothing.
- `ILibraryView.Storage` reads `StorageMonitor.Current`.

## 7. Authorization seams

| Service | Authorization |
|---|---|
| `ILibraryView` | Public read |
| `IViewingStore` | Public write while viewing is open; allowed sign-in in private mode (ADR-0013) |
| `IChannelsView` | Signed-in for read and mutation |
| `IExportService.Start/Cancel` | Signed-in; `ClaimsPrincipal` parameter |
| `IExportService.Find/FindByRecording` | Public read of job metadata; the download itself stays signed-in |
| `IChannelAdmin.RemoveAsync` | Signed-in; `ClaimsPrincipal` parameter |
| `IRecordingAdmin.DeleteAsync` / `TryDeleteAsync` / `SetKeptAsync` / `AddChapterAsync` / `RenameChapterAsync` / `DeleteChapterAsync` | Signed-in; `ClaimsPrincipal` parameter |
| `IRecordingDeleter.TryDeleteAsync` | No user: internal, injected only by the retention sweep |
| Export download endpoint | Signed-in |
| Media/health/static assets | Public |
| Settings page/components | Signed-in via `AuthorizeView`/`RequiresTwitch` |

Singletons never resolve scoped `AuthenticationState`; the scoped view or component passes the authenticated `ClaimsPrincipal` into the service. A disabled button is never the only guard.

## 8. F10 reshaping and dependency corrections

- **F10-T1 is absorbed into Part 1.** `PartCount`, `SegmentCount`, and `EndedAt` belong to `RecordingSummary`; profile/`UserId` resolution belongs to `ChannelStore` at add/seed. Delete or reduce F10-T1 to UI wiring.
- **F10-T7 is a prerequisite of F6-T1.** The admin token store and Data Protection keys precede sign-in; F6-T1 depends on F10-T7. F10-T7 does not depend on F6-T1.
- Remaining F10 tasks: T2 progress, T3 export, T4 recording admin, T5 storage monitor, T6 channels view.
- Corrected edges:
  - `F0-T3` → backend summary fields + `F10-T2` + `F10-T5` (no `F10-T1`).
  - `F1-T2` → `F0-T3`.
  - `F2-T3`, `F2-T4` → `F10-T2`.
  - `F9-T1` → `F10-T2`, `F10-T3`, `F6-T1`.
  - `F9-T2` → `F7-T1`/`T2`/`T3`, `F5-T4`.
  - `F10-T4` → `F10-T3` (lease registry).
  - `F9-T5` is split per the testing contract.
- Recompute the Part 2 waves from these edges; do not hand-edit only the wave table.

## 9. Test matrix

Library:

- State derivation for Recording/Reconnecting/Partial/Saved; active-job match.
- Null `LastRecordedAt`/`SizeBytes`; zero-recording channels only in Settings.
- Sort newest/oldest/az with deterministic ties; state filter; search; invalid query fallback.
- `Changed` throttling, unsubscribe on dispose, storage updates.

Channels:

- Unauthorized read/mutation throws; signed-in works.
- Add Helix validation success/unknown; remove/stop/resume; push reason variants.
- `Changed` on channel/status/push events.

Progress:

- Load/corrupt file; atomic write throttle; clamp; 30 s clear; delete clears; 204/400/404 endpoint.

Export:

- Queue one at a time; progress; incompatible parts fail; recording rejected; lease blocks delete; cancel; cleanup; download auth/range/404/409.
- `FindByRecording` rehydration for Queued/Running/Succeeded/Failed/Cancelled; latest job wins; null after file cleanup.

Admin/storage:

- Complete-only delete; lock; lease refusal; library and viewing-state cleanup.
- Storage monitor 60 s/after-event sampling; >1% threshold; `TotalBytes`.

Graph/integration:

- No F6/F10 cycle; F0-T3/F1-T2/F2/F9 edges.
- bUnit library/channels components; WebApplicationFactory endpoints; Playwright export/delete/settings journeys.

## 10. Binding versus implementation freedom

Binding: view-model shapes and derivation, query/sort/state rules, `ILibraryView`/`IChannelsView` scoping and 500 ms throttle, progress file/endpoint semantics, export always-MP4/queue/lease/cleanup/download/`FindByRecording` contract, delete rules, storage threshold, authorization seams, and corrected F10 graph.

Freedom: service internals, FFmpeg process wiring, JSON serialization, timer implementation, error message wording, and test framework.

## 11. Related

- `docs/session-store-contract.md` for `RecordingSummary` and locks.
- `docs/runtime-contract.md` for `IChannelControl`/`DvrStatus`.
- `docs/twitch-auth-contract.md` for the admin token store.
- `docs/hosting-contract.md` for endpoints and auth.
- `docs/testing-contract.md` for test layers.
- `docs/reviews/implementation-plan-amendments.md` (B-05, C-01, C-02, C-04, C-05, C-06).
