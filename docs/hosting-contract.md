# Stream Keepr Hosting Contract

Status: accepted (2026-11-10)
Source: Implementation plan Part 1, Phase 6/8; ADR-0002; ADR-0003; ADR-0005; `docs/runtime-contract.md`; `docs/twitch-auth-contract.md`.
Binding: yes. Where this contract differs from the plan, this contract wins.

## 1. Scope

The hosting layer owns the ASP.NET Core pipeline, media serving, health checks, Data Protection, startup preflight, the Docker image, and Compose. It does not own recording, poller, session-store, or auth logic; those contracts are referenced.

**Support scope:** StreamKeepr is a personal project for private home use. Public hosting, multi-tenant deployment, and third-party distribution are outside the supported scope. The security model assumes a trusted operator and a private home or LAN environment; see `README.md` and `SECURITY.md`. The deployment examples are guidance for that posture, not a public-hosting commitment.

## 2. Host and middleware order

```text
UseForwardedHeaders          // only when a trusted reverse proxy is configured
Telemetry metrics filter    // anonymous app.Use, only when telemetry is enabled
UseSerilogRequestLogging     // one completion event per request (UseStreamKeeprRequestLogging)
UseExceptionHandler          // non-Development
UseAuthentication
UseAuthorization
UseAntiforgery
UseRecordingsMedia           // media allowlist + static files under /media
MapStaticAssets              // hashed wwwroot assets
MapRazorComponents<App>      // Interactive Server
MapRecordingIndex
MapHealthChecks
```

- `AddAuthentication` registers the Twitch OAuth handler and the `sk-auth` cookie; `AddAuthorization` and `AddCascadingAuthenticationState` are required for Blazor.
- `UseForwardedHeaders` trusts only configured proxies/networks. Never accept forwarded headers from arbitrary clients.
- No `UseHttpsRedirection`: TLS terminates at the reverse proxy. Localhost HTTP remains usable.
- `UseRecordingsMedia` runs before static assets so `/media` is governed by its allowlist.
- The exception handler uses the `/Error` page outside Development. Development registers no exception handler by contract: the live index endpoint and the chat read (`ChatEndpoint`, whose superseded reads the pane aborts) handle expected request aborts themselves (499 with no body), and an unexpected exception remains a 500 there. Do not add `UseExceptionHandler` to Development to hide aborts.
- Request logging (#199) sits after forwarded headers, so the request carries the public scheme and client, and before the exception handler and authentication, so handled 500s log at `Error` and 401/403 stay visible. It is outside media and static assets, so their 404s are logged. New middleware that should be covered by the request event (and its elapsed time) goes after it; middleware whose effect the request event must reflect, but which should not be timed, goes between forwarded headers and request logging.
- Request events log method, path without the query string, status, elapsed time, and `RequestId` (`TraceIdentifier`). Never log the query: `/signin-twitch` carries the OAuth `code` and `state`. Levels: 5xx or an unhandled exception `Error`; 4xx `Warning`, except a 499 on `/media` or on a chat read (`/api/recordings/{id}/chat`), which is `Debug` because a player or pane abort is normal; any status below 400 (including 3xx) on `/health`, `/media`, `/_blazor`, `/_framework`, `/_content`, `/api/recordings`, and static-asset extensions `Verbose` (dropped at the shipped minimum); everything else `Information`.
- `AddRazorComponents().AddInteractiveServerComponents()` and `MapStaticAssets()` are registered as in the plan.

## 3. Endpoint map

The Auth column is for an empty `Auth:AllowedTwitchLogins`. With a non-empty list the app is private (ADR-0013): every row marked Public, except the Twitch login, the callback, health, static assets and the new `/signin` page, requires an allowed signed-in login; pages redirect to `/signin?returnUrl=` and everything else answers `401`.

| Surface | Path | Auth |
|---|---|---|
| Library/player pages | `/`, `/r/{channel}/{streamId}`, and `/r/{id}` (redirected) | Public |
| Recording media | `/media/{channel}/{id}/...` | Public |
| Live/final index | `/media/{channel}/{id}/index.m3u8` | Public |
| Audio-only live/final index (ADR-0023) | `/media/{channel}/{id}/audio/index.m3u8` | Public |
| Progress write | `PUT /api/recordings/{id}/progress` | Public (viewing is open) |
| Chat read | `GET /api/recordings/{id}/chat` | Public (viewing is open) |
| Emote catalog read | `GET /api/recordings/{id}/emotes` | Public (viewing is open) |
| Badge catalog read | `GET /api/recordings/{id}/badges` | Public (viewing is open) |
| Viewer samples read | `GET /api/recordings/{id}/viewers` | Public (viewing is open) |
| Export download | `GET /api/exports/{exportId}/download` | Signed-in |
| Sign-in page | `/signin` | Public (private mode only) |
| Twitch login | `GET /api/auth/twitch/login?returnUrl=` | Public |
| Twitch callback | `/signin-twitch` | Public |
| Logout | `POST /api/auth/logout` | Signed-in, antiforgery |
| Settings and channel changes | Blazor circuit actions | Signed-in via `ChannelsView`/`AuthenticationState` |
| Health | `/health/live`, `/health/ready` | Public |
| Static assets | hashed `wwwroot` | Public |

The Blazor circuit actions (delete, export start, settings, stop/resume) enforce authorization in the scoped service layer as well as the UI; a disabled button is never the only guard.

Chat badge rendering adds one server dependency on `https://api.twitch.tv` (Helix `chat/badges/global` and `chat/badges?broadcaster_id={id}` with an app access token, a 60-minute cache for the global badge catalog and per broadcaster ID, and independent three-second fetch bounds) and one browser dependency on `https://static-cdn.jtvnw.net` for the badge images, loaded with `referrerpolicy="no-referrer"`. Twitch sees the viewer's IP and user agent for those image requests; no image proxy was added. Badge failures never affect media, chat, or health.

Third-party emote rendering adds two runtime dependencies for each enabled provider. With BetterTTV enabled, the server fetches `https://api.betterttv.net` over HTTPS (unauthenticated, five-minute cache, three-second bound), and the browser loads images from `https://cdn.betterttv.net` with `referrerpolicy="no-referrer"`. With 7TV enabled, the server fetches `https://api.7tv.app` the same way (v3 emote-set and user routes, unauthenticated, same cache and bound) and the browser loads images from `https://cdn.7tv.app`. Those images are the animated asset whenever the emote has one, and the static image otherwise. With FFZ enabled, the server fetches `https://api.frankerfacez.com` the same way (v1 set and room routes, unauthenticated, same cache and bound) and the browser loads images from `https://cdn.frankerfacez.com`; FFZ images are 1x/2x/4x, animated when the emote has an animated map. None of these changes the media allowlist; `chat/` remains unserved.

## 4. Media surface

ADR-0002 applies.

- Only `.m3u8`, `.m4s`, `.mp4`, `.jpg`, and `.png` are served. Any other extension returns 404.
- Any decoded path segment starting with `.` returns 404. Reject `..` and encoded traversal before touching the filesystem.
- `session.json`, `admin-tokens.json`, `progress.json`, `.streamkeepr`, `chat/`, exports, and `.tmp` files are never served. Chat is served only by the bounded `/api/recordings/{id}/chat` endpoint, and viewer samples (record-store rows) only by `/api/recordings/{id}/viewers`.
- `ServeUnknownFileTypes = false`; the explicit content type map supplies:
  - `.m3u8` → `application/vnd.apple.mpegurl`
  - `.m4s` → `video/iso.segment`
  - `.mp4` → `video/mp4`
  - `.jpg` → `image/jpeg`
  - `.png` → `image/png`
- Cache headers: `.m3u8` → `no-cache`; segments, init files, and thumbnails → `public, max-age=31536000, immutable`.
- Static files handle GET/HEAD and Range requests. No directory listing; a missing file is 404, never a 500.
- `index.m3u8`: `LiveIndex.Lookup` decides what to serve and the endpoint maps it to HTTP. A Complete session serves the physical finalized file with HEAD and Range. A Recording session serves the immutable snapshot published by `LiveIndex`; the request performs no session-folder I/O and takes neither the session manifest lock nor the live refresh gate. `RecordingLibrary` is the authority for Recording/Complete/removed: finalize, reopen, and delete do not invalidate the cache, so a finalized session switches to the index immediately and a deleted session returns 404 immediately; the background refresher prunes on its next tick.
- `audio/index.m3u8` (ADR-0023) follows the same rules through `LiveIndex.Lookup(channel, id, PlaylistRendition.AudioOnly)`, with one difference: a session that does not offer audio-only mode (no `audio/index.m3u8` when Complete, no published audio-only body when Recording) is `404`. A Recording session without a published audio-only body is not a cold cache, so it is `404` rather than `503`; only an unloaded library is `503`. Its segments and init files under `audio/` are ordinary media files.
- Live index status policy:
  - Warm Recording snapshot: `200` with the cached body and `Cache-Control: no-cache`.
  - Last-known-good (LKG): the cached snapshot is the LKG. When `TimeProvider.GetUtcNow() - LiveIndexSnapshot.PublishedAt` (when the current body was first published) is at or above `LivePlaylist:StaleAfterSeconds` (validated 1–3600, default 10), the response is still `200` with `no-cache` plus `X-StreamKeepr-Stale: true`; a fresh snapshot omits the header. The request never waits on a refresh or rebuild for LKG.
  - Cold cache or an unloaded library: `503` with `Retry-After: 1` and `Cache-Control: no-store`. There is no request-time rebuild or disk fallback.
  - A client already aborted: `499` (or no response if the transport has closed) with no body; the request event is `Debug`, never `500`/`Error`.
  - Unknown session or channel mismatch: `404`.
- A live or LKG body never contains `#EXT-X-ENDLIST`; a Complete session must return a playlist with exactly one. `200` and `404` index responses set `Cache-Control: no-cache`, and HEAD reports the same `Content-Length` as GET for fresh and LKG bodies.
- The request path has no I/O, so there is no per-request deadline middleware. The server deadline is the background `LivePlaylist:RefreshTimeoutSeconds` bound on each `LiveIndex` refresh; a timed-out refresh keeps the LKG while the endpoint keeps serving from the cache without waiting.
- The chat endpoint is public, returns `Cache-Control: no-store`, bounds its window and result limit, and returns 400/404/200-with-`hasChat:false` as defined in `docs/backend-ui-contract.md`.
- The media root is created at startup. An unwritable root fails startup with the UID 1654 guidance.
- Deletion races return 404/410, never a 500.

## 5. Health checks

### `/health/live`

Runs only `DvrHealthCheck`, tagged `live`.

- Push-aware poll budget: `IsPushConnected ? 3 × PollIntervalWithEventSubSeconds : 3 × PollIntervalSeconds` (900 s vs 90 s with defaults).
- Unhealthy: stale poll, a channel loop not processing events, or a recording without media progress for `2 × StallTimeoutSeconds`.
- Degraded: cooling down, waiting to retry, or last observation `Unknown`.
- No disk or library-loaded check.

### `/health/ready`

Runs all checks: DVR, disk, a `LibraryLoadedHealthCheck` that requires `RecordingLibrary.IsLoaded`, and a `RecordStoreHealthCheck` that requires the record store to open with no pending migrations. `/health/live` never depends on the record store.

- False until startup recovery has scanned the disk. Recovery runs after the server starts listening (runtime contract §7), so `/health/live` and the UI answer during the scan.
- Disk: covers both volumes. The recordings volume is judged against `MinFreeGb` and the database volume against `DatabaseMinFreeGb`; either below its minimum is unhealthy (no new part starts), either below twice its minimum is degraded. The description names each volume's free space.
- Readiness is for monitoring and orchestration; Docker’s image healthcheck uses `/health/live`.

Docker healthcheck: `/health/live`, interval 30 s, timeout 5 s, start period 60 s, retries 3. Docker does not restart unhealthy containers by default; the check is informational.

## 6. Data Protection

- Keys persist to a `keys` directory beside the record store (`<directory of Storage:DatabasePath>/keys`, `/data/keys` in the container) with `SetApplicationName("StreamKeepr")`. The folder comes from one `DataProtectionKeyLocation` service, which both preflight and the key ring read; it is not configurable. The Mock profile registers a fixed `<temp>/streamkeepr-mock/keys` instead, because its record store is per process and deleted on shutdown, and its sign-in cookie must survive a restart.
- Directory `0700`, files `0600`; create before auth or token use. The database directory itself is operator-owned and keeps its permissions.
- Keys live on the data volume with the admin token ciphertext they protect, survive restarts, and are never on the media volume. Moving them there (#319) invalidated earlier cookies and tokens by design; the admin signs in again.
- Losing the key ring invalidates cookies, antiforgery tokens, and the encrypted admin token; log it and require re-authentication.
- An unwritable key directory fails startup with a clear message.
- No keys are baked into the image or committed.

## 7. Startup preflight

`ToolPreflight` is the first application hosted service and runs before the supervisor.
When telemetry is enabled, OpenTelemetry inserts its own hosted service at index 0 so it can capture
early telemetry; `ToolPreflight` remains the first application service after it. The metrics-filter
middleware runs before authentication and after forwarded headers, and opts sensitive or
long-lived routes out of HTTP metrics.

- `ffmpeg -version`, `ffprobe -version`, `streamlink --version`; log the first line of each. Missing tools throw a clear `InvalidOperationException` naming the tool.
- Recordings root: create it, write and delete `.write-probe`, and fail with the UID 1654 / named-volume-or-chown message on `UnauthorizedAccessException` or `IOException`.
- Database directory (`Storage:DatabasePath`): create and probe, and check `Storage:DatabaseMinFreeGb`.
- Data Protection key directory (inside the database directory): create `0700` and probe; fail with the same ownership guidance for the data volume.
- Any failure stops startup; no partial channel start.

## 8. Container

### Dockerfile

- Build stage: `mcr.microsoft.com/dotnet/sdk:11.0.100` (the newest published 11.0.1xx tag); copy only `src/StreamKeepr/StreamKeepr.csproj`, restore, copy `src/`, publish Release.
- Runtime stage: `mcr.microsoft.com/dotnet/aspnet:11.0.0`; install `python3`, `python3-venv`, `curl`; create `/opt/streamlink` venv and install the pinned Streamlink; copy static `ffmpeg` and `ffprobe`.
- `ENV PATH="/opt/streamlink/bin:${PATH}"`, `Storage__RecordingsRoot=/recordings`, `Storage__DatabasePath=/data/streamkeepr.db`.
- Create `/recordings` and `/data`, `chown "$APP_UID:$APP_UID"` both, `USER $APP_UID`, `EXPOSE 8080`.
- `HEALTHCHECK` as above; `ENTRYPOINT ["dotnet", "StreamKeepr.dll"]`.
- Only `src/` enters the build; tests, secrets, recordings, and docs never enter an image layer.

Pinned versions: .NET SDK `11.0.100`, ASP.NET runtime `11.0.0`, Streamlink `8.6.3`, static FFmpeg/ffprobe `9.0.2-1`, CliWrap `3.10.5`, OAuth `11.0.0`, Serilog.AspNetCore `11.0.0`, EF Core `11.0.0` (`Microsoft.EntityFrameworkCore.Sqlite`; `Microsoft.EntityFrameworkCore.Design` for `dotnet ef` only, private assets), OpenTelemetry `1.21.0` (`Extensions.Hosting`, `Exporter.OpenTelemetryProtocol`, `Instrumentation.AspNetCore`, `Instrumentation.Http`), Serilog.Sinks.OpenTelemetry `4.3.0` (no `net11.0` asset; the `net9.0` build is used). Test-only: `OpenTelemetry.Exporter.InMemory` `1.21.0`, `Microsoft.Extensions.Diagnostics.Testing` `11.0.1`, and `Microsoft.Extensions.TimeProvider.Testing` `11.0.1`. Update deliberately; Streamlink is the one to watch and the build arg allows a bump.

### `.dockerignore`

`**/bin/`, `**/obj/`, `.git/`, `.vs/`, `.idea/`, `.agents/`, `.claude/`, `.serena/`, `.github/`, `**/secrets/`, `**/.env`, `recordings/`, `tests/`, `observability/`, `*.md`, `docs/`, `AGENTS.md`, `GLOSSARY.md`, `*.sln.DotSettings.user`.

### Compose

- One service `stream-keepr`; build; image; `container_name`; `restart: unless-stopped`; `init: true`; `stop_grace_period: 50s`.
- Port `8080:8080` (plain HTTP). **HTTPS is an external reverse-proxy requirement** (E-15); without it, sign-in works only from `localhost`.
- Environment: `ASPNETCORE_ENVIRONMENT=Production`, `TZ`, optional `Twitch__Channels__0` seed, optional `Telemetry__Enabled` and `OTEL_EXPORTER_OTLP_ENDPOINT` (both default to disabled/empty).
- Secrets: `Twitch__ClientId`, `Twitch__ClientSecret`; optional `Recorder__TwitchUserOAuthToken`. Mounted as `/run/secrets` and loaded by `AddKeyPerFile`.
- Volumes: `recordings:/recordings` (media) and `data:/data` (the record store, ADR-0014); a bind mount of either requires `chown -R 1654:1654`. Back up both together, with the app stopped; one without the other is incomplete. `/data` must be a local filesystem used by one app process: SQLite's write-ahead log needs shared-memory locking that network filesystems (NFS, SMB) do not provide, and two containers on one database are not supported.
- Logging: `json-file`, `max-size: 10m`, `max-file: 5`. The app writes through Serilog's console sink, configured by the `Serilog` section; outside Testing and Mock it also writes the same events as compact JSON to `<recordings>/.streamkeepr/logs/`, rolling daily with a 50 MB per-file cap and seven retained files. `Serilog__MinimumLevel__…` environment variables change levels on restart; `Serilog__File__Enabled=false` disables the JSON files and `Serilog__File__Path` relocates them. An unwritable log directory fails startup like an unwritable recordings root.
- The image healthcheck is inherited; no Compose override.

### Observability overlay

`compose.observability.yaml` is optional and applies only when passed with `-f` after `compose.yaml`. Passing the file is the opt-in, so it has no Compose profile and sets `Telemetry__Enabled=true` itself. `compose.yaml` stays unchanged. Configuration lives in `observability/`; usage is in `observability/README.md`.

- Services: `otel-collector`, `tempo`, `loki`, `prometheus`, `grafana`, and a one-off `volume-init`. Images are pinned by exact tag. Each long-running service has a `mem_limit`, and the collector runs `memory_limiter` first in every pipeline.
- The app exports traces, metrics, and logs over OTLP/gRPC to `otel-collector:4317`. The collector pushes metrics to Prometheus's OTLP receiver, which promotes only `service.name` to a label, so deploys do not start new series. Traces go to Tempo, logs to Loki.
- Logs: the app exports them over OTLP through Serilog's OTLP sink (ADR-0015), and the collector forwards them to Loki. The JSON files stay under `<recordings>/.streamkeepr/logs/` as in the base deployment; nothing reads them. Serilog remains the only logging pipeline.
- Health: the collector probes `/health/live` and `/health/ready` every 15 s and records `httpcheck_status` in Prometheus. The image healthcheck is unchanged.
- `volume-init` runs as root only to `chown` the fresh `tempo-data` volume to 10001, then exits. Every long-running service keeps its image's non-root user. The app does not need the collector: exports of every signal, logs included, time out after 3 s and are dropped.
- Ports: Grafana `3000` and Prometheus `9090` bind to `127.0.0.1` only. Tempo, Loki, and the collector publish nothing. Grafana's admin password comes from the `grafana_admin_password` secret file.

### Aspire dashboard overlay

`compose.aspire.yaml` is optional and applies only when passed with `-f` after `compose.yaml`, like the observability overlay: no Compose profile, and it sets `Telemetry__Enabled=true` itself. `compose.yaml` and `compose.observability.yaml` stay unchanged. It is an alternative to the observability overlay, not an addition: passing both sends the app's telemetry to whichever file is last, unless the combo overlay below follows them. Usage is in `observability/README.md` ("Aspire dashboard"); `scripts/compose-smoke.sh` checks the rendered configuration for the image, ports, authentication, privacy, secret, forwarded-header, log-level, persistence, and dependency rules below.

- Service: `aspire-dashboard`, image `mcr.microsoft.com/aspire/dashboard:17.0.0` pinned by exact tag, its image's non-root user (UID 1654), `mem_limit: 384m`. No app code change.
- The app exports traces, metrics, and logs over OTLP/gRPC to `aspire-dashboard:18889` and does not depend on the dashboard: `depends_on` is start order only (`required: false`), and exports time out after 3 s and are dropped.
- Ports: only the UI, `${ASPIRE_DASHBOARD_BIND:-127.0.0.1}:${ASPIRE_DASHBOARD_PORT:-18888}:18888`. OTLP/gRPC `18889` and OTLP/HTTP `18890` are not published.
- UI sign-in: `Dashboard:Frontend:AuthMode=BrowserToken` with a fixed token. Anonymous mode is never used. The startup log category that prints the login URL is held at `Warning`.
- OTLP intake: `Dashboard:Otlp:AuthMode=ApiKey`; every request needs `x-otlp-api-key`.
- Secrets, all under `${STREAMKEEP_SECRETS_DIR:-./secrets}` and read by key-per-file configuration from `/run/secrets`, so none is in the environment or `docker compose config`:
  - `aspire_dashboard_browser_token` → dashboard `Dashboard__Frontend__BrowserToken`;
  - `aspire_dashboard_otlp_api_key` (the bare key, the source of truth) → dashboard `Dashboard__Otlp__PrimaryApiKey`; also read by the collector under the combo overlay;
  - `aspire_dashboard_otlp_headers` (`x-otlp-api-key=<that key>`, derived by the operator from the key file because the dashboard image has no shell) → app `OTEL_EXPORTER_OTLP_HEADERS`, read by the trace, metric, and log exporters.
- Reverse proxy: served on its own hostname, never a sub-path of the app. `ASPIRE_DASHBOARD_FORWARDEDHEADERS_ENABLED` and `ASPNETCORE_FORWARDEDHEADERS_ENABLED` are both `true` (the second applies the forwarded scheme before authentication), and `Dashboard:Frontend:PublicUrl` comes from `ASPIRE_DASHBOARD_PUBLIC_URL`, defaulting to the loopback address.
- Privacy: `ASPIRE_DASHBOARD_TELEMETRY_OPTOUT=true` and `ASPIRE_DASHBOARD_API_DISABLED=true`.
- Persistence: `Resume` mode on the `aspire-dashboard-data` named volume at `/home/app`, separate from the app's `data` and `recordings` volumes. The image owns `/home/app` as 1654, so the fresh volume needs no init container. The database never shrinks; operators monitor its disk use.

### Combo overlay (Grafana and the Aspire dashboard)

`compose.aspire-observability.yaml` is optional and applies only when passed with `-f` after both `compose.observability.yaml` and `compose.aspire.yaml`, in either order. Without it, each of those overlays behaves as described above. Usage is in `observability/README.md` ("Grafana and the dashboard together"); `scripts/compose-smoke.sh` checks the rendered configuration in both orders and the merged collector config.

- The app exports to `http://otel-collector:4317` over gRPC, whatever the order of the two overlays. No app code change.
- The app sends no dashboard key: the combo points the `aspire_dashboard_otlp_headers` secret at the tracked, empty `observability/no-otlp-headers.txt`, because Compose cannot remove the secret entry `compose.aspire.yaml` adds.
- The collector loads `observability/otel-collector.yaml` and then `observability/otel-collector.aspire.yaml`. The second adds `otlp_http/aspire` (`http://aspire-dashboard:18890`, `compression: none`) to every pipeline, restating each base exporter, because the collector replaces lists on merge. The base config never names the dashboard.
- The collector mounts `aspire_dashboard_otlp_api_key` and sends it as `x-otlp-api-key` through the `bearertokenauth` extension. On Linux the key file is mode 440, owned by 1654, and the collector joins group 1654 (`group_add`).
- The collector does not depend on the dashboard (`required: false`). With the dashboard down, only its exporter retries and drops; Tempo, Prometheus and Loki keep receiving. No port is published beyond the two overlays' UIs.

## 9. Shutdown

- Docker sends SIGTERM to the app (tini forwards to the main process, not the process group).
- The app cancels channel loops; each recorder stops gracefully within its stop budget (35 s by default, 40 s at the 15 s finalize cap); the host timeout is that budget plus 5 s (40 s by default, 45 s at the cap); Compose grace is 50 s.
- If the host timeout fires, the container kills the children and recovery repairs the parts on the next start.
- `stop_grace_period` must remain above the host timeout.
- Lifecycle breadcrumbs (#198, `HostLifecycleLog`): once the host has started it logs one `Information` summary (environment, watched-channel count, recordings root, EventSub transport, chat capture on/off); when shutdown begins (SIGTERM, `docker compose stop`) it logs one `Information` stopping line. The summary names safe values only and never an options object, so the Twitch client secret and chat token cannot appear. The Critical supervisor/fatal-host logs and the Data Protection key-ring logs keep their own levels.

## 10. Failure modes

| Scenario | Behaviour |
|---|---|
| Unsupported media extension | 404 |
| Dot segment / traversal | 404 |
| Missing media file | 404 |
| Unknown session/channel | 404 |
| Live index with an unloaded library or cold cache | 503 + `Retry-After: 1`, `Cache-Control: no-store` |
| Live snapshot older than `StaleAfterSeconds` | 200 last-known-good body + `X-StreamKeepr-Stale: true`, `no-cache` |
| Live index client abort | 499 (or no response); `Debug` request event; never 500/`Error` |
| Unexpected exception in Development | 500; Development intentionally registers no exception handler |
| Live playlist refresh failure | Last-known-good snapshot keeps serving; host stays up; a failed read publishes nothing; one `Warning` per failure window |
| Refresh/finalize race | The library becomes Complete; the refresher publishes nothing and the endpoint serves the finalized index |
| Delete/live-request race | 404/410 immediately; the library entry is removed first; the refresher prunes later |
| Stuck poller | `/health/live` unhealthy after the push-aware budget |
| Stuck channel loop or stalled media | `/health/live` unhealthy |
| Recordings volume below `MinFreeGb`, or database volume below `DatabaseMinFreeGb` | `/health/ready` unhealthy; no new part starts |
| Library still recovering | `/health/ready` false; the UI shows skeletons |
| Missing ffmpeg/ffprobe/streamlink | Startup fails with a clear message |
| Unwritable recordings/keys | Startup fails with UID 1654 guidance |
| Unwritable database directory, or free space below `DatabaseMinFreeGb` | Preflight fails startup naming the directory |
| Record store unopenable, corrupt (`quick_check`), newer than the app, or failing backup/migration | Startup fails naming the path and the reason; never reset |
| Record store lost at runtime | `/health/ready` unhealthy; `/health/live` unaffected |
| Missing secrets | Options validation fails startup |
| Missing reverse proxy / HTTP sign-in | Clear configuration error; admin unavailable |
| Proxy headers not trusted | Callback/cookie origin wrong; sign-in fails |
| Volume permissions wrong | Preflight fails with chown guidance |
| Container killed at grace expiry | Recovery repairs on restart |

## 11. Test matrix

Host and media:

- Middleware order, auth challenge, antiforgery, forwarded headers.
- Allowed media types served with correct content types and cache headers.
- `.json`, `.tmp`, dot-folders, encoded traversal, unknown sessions/channels → 404.
- GET/HEAD and Range; finalized index has exactly one ENDLIST; live index serves the cached snapshot with no session I/O and no session lock; finalize switches to the index immediately; a deleted session is 404 immediately; cold cache is 503 + `Retry-After: 1` + `no-store`; a snapshot at the staleness threshold is 200 with `X-StreamKeepr-Stale: true` and a fresh one omits it; HEAD matches GET's content length for fresh and LKG bodies; a client abort is 499/empty and never a 500 or an `Error` request event; 320 concurrent warm requests return 200/503 only.
- `RequestLogPolicy`: a 499 on `/media` or a chat read is `Debug`; other 4xx are `Warning`; 5xx and unhandled exceptions are `Error`. `LiveIndex` logs one `Warning` per failure window and `Debug` after that, resetting on success.
- Export download requires sign-in; progress is public; delete/settings require sign-in.
- `Circuit:DisconnectedRetentionMinutes` (`docs/runtime-contract.md`) defaults to 60, sets `CircuitOptions.DisconnectedCircuitRetentionPeriod`, and fails startup outside 1–1440 (`CircuitRetentionTests`, `OptionsStartupTests`).

Health:

- Live healthy with a recent poll; unhealthy with a stale poll, stuck loop, or stalled media.
- Live push-aware budget (90 s vs 900 s).
- Ready false until `IsLoaded`; disk thresholds; DVR degradation.

Data Protection and preflight:

- Keys persist across app restart; cookie/antiforgery/admin token survive.
- Lost key ring forces re-auth and clears tokens.
- Missing tools and unwritable root/keys fail startup with clear messages.

Container:

- Image builds with pinned versions; runs as UID 1654.
- `/recordings` and `/data` volumes, both owned by UID 1654; secrets not in image; `.dockerignore` excludes secrets/tests/recordings/tooling.
- Healthcheck passes after startup; watch URLs `/r/{channel}/{streamId}` render after restart, and the older `/r/{id}` redirects to them.
- `docker stop` finalizes within the grace period; restart recovers.
- One startup summary and one stopping breadcrumb, with no secrets (`HostLifecycleLogHostTests`).

Integration:

- Build, compose up, sign in via HTTPS proxy, play a recording, export, delete, restart, verify keys and tokens.
- Direct HTTP 8080: viewing works; sign-in fails with a clear message.

## 12. Binding versus implementation freedom

Binding: middleware order, media allowlist and exclusions, content types and cache policy, health tags/budgets/readiness, Data Protection path/application name/permissions, preflight checks, container non-root/pins/Compose posture, endpoint auth map, forwarded-header trust, and shutdown budgets.

Freedom: minimal API style, static-file provider implementation, middleware mechanics, Docker layer organization, logging, and test harness.

## 13. Related

- ADR-0002: media exposure allowlist.
- ADR-0003: admin-only Twitch sign-in and token storage.
- ADR-0005: minimal Blazor shell in the backend foundation.
- `docs/twitch-auth-contract.md`, `docs/runtime-contract.md`, `docs/session-store-contract.md`.
- `docs/reviews/implementation-plan-amendments.md` (A-02, A-06, A-10, C-03, E-15).
