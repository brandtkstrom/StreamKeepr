<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="branding/logo/streamkeepr-logo.svg">
    <source media="(prefers-color-scheme: light)" srcset="branding/logo/streamkeepr-logo-on-light.svg">
    <img alt="StreamKeepr" src="branding/logo/streamkeepr-logo-on-light.svg" width="328">
  </picture>
</p>

<p align="center">
  <strong>A self-hosted DVR for Twitch.</strong><br>
  Records the channels you watch to disk as HLS and plays them back, with chat, in your browser.
</p>

<p align="center">
  <a href="LICENSE">MIT License</a> ·
  <a href="SECURITY.md">Security and scope</a> ·
  <a href="deploy/README.md">Deploy with Docker</a> ·
  <a href="GLOSSARY.md">Glossary</a>
</p>

---

> [!WARNING]
> **Personal project, private home use only.** StreamKeepr is built for one operator on a trusted home network or LAN. It is not designed, tested, or supported for public hosting, multi-tenant use, or third-party distribution. The MIT license permits reuse, but the project comes with no warranty, no support commitment, and no security response process. Do not expose it to the public internet without your own hardening. See [`SECURITY.md`](SECURITY.md).

> [!IMPORTANT]
> **Not affiliated with Twitch.** StreamKeepr is an independent project and is not endorsed by, sponsored by, or affiliated with Twitch Interactive, Inc. "Twitch" and the Glitch logo are trademarks of Twitch Interactive, Inc. You are responsible for following Twitch's [Terms of Service](https://www.twitch.tv/p/legal/terms-of-service/), each creator's rights in their content, and the law where you live. Keep recordings for your own private viewing; do not redistribute them.

## Contents

- [Why StreamKeepr](#why-streamkeepr)
- [Features](#features)
- [How it works](#how-it-works)
- [Quick start with Docker](#quick-start-with-docker)
- [Using StreamKeepr](#using-streamkeepr)
- [Configuration](#configuration)
- [Running from source](#running-from-source)
- [Optional features](#optional-features)
- [Mock profile (no Twitch credentials)](#mock-profile-no-twitch-credentials)
- [Tests](#tests)
- [Compose and the container image](#compose-and-the-container-image)
- [Project documentation](#project-documentation)
- [License](#license)

## Why StreamKeepr

Streams are live, and VODs on Twitch can expire, be muted, or be deleted. StreamKeepr watches a list of channels and, whenever one goes live, records the stream to your own disk. Afterward you browse and watch the recordings in a web UI that feels like a small personal VOD library, chat replay included.

It runs as one container on a home server or NAS: no cloud services and no external database.

## Features

**Recording**

- Watches any number of Twitch channels and starts recording automatically when one goes live, using Helix polling for every channel and Twitch EventSub push for faster starts. The default WebSocket push needs a signed-in admin and covers about five channels; Conduit push has neither limit.
- Records with Streamlink and FFmpeg to fragmented-MP4 HLS on disk, at the quality you choose (Streamlink's `best` by default).
- Recovers from interruptions: a dropped recorder starts a new *part* of the same session, retries back off with a cooldown, and unfinished sessions are repaired and finalized on the next start.
- Optional subscriber-only recording with your own Twitch login token.
- A disk guard stops recording before free space falls below a threshold (10 GB by default).
- Graceful shutdown finalizes active recordings within a fixed budget.

**Library**

- Recordings grouped by channel, with search, sorting, and All, Recording, and Saved filters.
- Seen marks and resume positions for each signed-in person; everyone who is signed out shares one set.
- Optional automatic deletion after a set number of days, with **Keep** for single recordings or whole channels (see [Keeping and deleting recordings](#keeping-and-deleting-recordings)).
- Export a finished recording as a single MP4, or delete it, from the UI.
- Pause a channel without removing it, or remove it along with its recordings.

**Playback**

- An hls.js player with live-edge following, a seamless switch from live to VOD when a stream ends, picture-in-picture, theater mode, saved volume and speed, and a statistics overlay.
- Autoplay of the next newer unseen recording on the same channel.
- Audio-only mode, which keeps playing when an iPhone is locked, and lock-screen controls. Recordings made before this feature was added don't offer audio-only mode.
- Automatic chapters from title and game changes, plus custom chapters added by an admin.
- Stretches the recording is missing, such as ad breaks and interruptions, marked on the seek bar.

**Chat**

- Optional chat capture over Twitch IRC (anonymous read-only by default), replayed in sync with the video.
- Chat beside the video, in fullscreen too, with a filter for one chatter's messages. Mentions, first-time chatters, and highlighted messages stand out.
- Display preferences for text size and weight, badges, smooth scrolling, and chat sync.
- Twitch emotes, global and channel chat badges, and optional BetterTTV, 7TV, and FrankerFaceZ emotes.
- Gaps from disconnects or dropped events are shown honestly, and deleted messages can be purged when a recording finalizes.

**Operations**

- Twitch sign-in for administration, with an optional login allowlist that makes the whole app private.
- A non-root multi-arch image (`linux/amd64`, `linux/arm64`) with health checks, Docker secrets, and log rotation.
- Structured JSON logs and optional OpenTelemetry metrics and traces, with a ready-made Grafana stack.
- A Mock profile that runs the whole app with fake channels and no Twitch credentials.

## How it works

```mermaid
flowchart LR
    subgraph Twitch
        ES[EventSub<br>push]
        HX[Helix API<br>polling]
        IRC[IRC chat]
        HLS[Live HLS]
    end

    subgraph StreamKeepr["StreamKeepr (one ASP.NET Core process)"]
        OBS[Stream observer]
        DVR[Per-channel coordinator<br>pure DVR reducer]
        REC[Recorder<br>Streamlink → FFmpeg]
        CHAT[Chat capture]
        STORE[Session store<br>session records, stitching, recovery]
        WEB[Blazor UI + media endpoints]
    end

    DISK[(Recordings volume<br>HLS parts, playlists,<br>thumbnails)]
    DB[(Data volume<br>SQLite record store:<br>sessions, chat, positions,<br>admin token, conduit)]
    BROWSER[Browser<br>hls.js player]

    ES --> OBS
    HX --> OBS
    OBS -->|online / offline| DVR
    DVR -->|start / stop part| REC
    HLS --> REC
    REC --> DISK
    IRC --> CHAT --> DB
    DVR --> STORE --> DISK
    STORE --> DB
    DISK --> WEB --> BROWSER
    DB --> WEB
```

- **One web project.** Everything runs in a single ASP.NET Core (.NET 11) app at [`src/StreamKeepr`](src/StreamKeepr): the recorder, Twitch integration, storage, and the Blazor Interactive Server UI built with MudBlazor.
- **A pure state machine per channel.** Each watched channel has its own coordinator that feeds events (live, offline, recorder exited, timer fired) into a pure reducer ([`Domain/DvrReducer.cs`](src/StreamKeepr/Domain/DvrReducer.cs)). The reducer returns commands, and the coordinator runs them one at a time. States are `Idle`, `Recording`, `WaitingToRetry`, `CoolingDown`, and `Paused`.
- **Sessions and parts.** A *session* is one continuous recording of a stream. Each recorder run writes one *part*: Streamlink pipes the stream into FFmpeg, which writes a part playlist and fMP4 segments. While a stream is live, the app serves a stitched *live index*; when it ends, the parts are stitched into one *session index* closed with `#EXT-X-ENDLIST`.
- **Storage.** Media (parts, playlists, thumbnails) lives under the recordings root; exports, thumbnail scratch files, and logs go under its private `.streamkeepr/` folder, which the media endpoint never serves. Durable records (channels, sessions, chat, viewer samples, resume positions, the encrypted admin token, and EventSub conduit state) live in one SQLite database on the data volume (ADR-0014), with the Data Protection keys beside it in `keys/`.
- **Twitch.** An app access token drives Helix lookups and EventSub; Twitch OAuth signs in the administrator. Push-aware polling keeps coverage when EventSub is unavailable.

The terms above are defined in [`GLOSSARY.md`](GLOSSARY.md). The binding design lives in the contracts under [`docs/`](docs) and the decisions in [`docs/adr/`](docs/adr); [`docs/decision-digest.md`](docs/decision-digest.md) is the entry point.

## Quick start with Docker

You need Docker with Compose and a Twitch application.

### 1. Register a Twitch application

In the [Twitch developer console](https://dev.twitch.tv/console/apps), register an application with the category **Application Integration** and an OAuth redirect URL of `http://localhost:8080/signin-twitch` (or your HTTPS proxy address followed by `/signin-twitch`). Copy the **Client ID** and create a **Client Secret**.

### 2a. Run the published image (no source needed)

The [`deploy/`](deploy/README.md) folder is a self-contained Compose setup for `ghcr.io/brandtkstrom/streamkeepr`. Copy it to your host, then, inside it:

```bash
cp secrets/twitch_client_id.txt.example     secrets/twitch_client_id.txt
cp secrets/twitch_client_secret.txt.example secrets/twitch_client_secret.txt
# Put the client ID and secret in the two files, one value per file.
```

> [!NOTE]
> This runs release `1.1.0`. To choose another image tag, port, or time zone, copy `.env.example` to `.env` and edit it. Upgrading from `1.0.0` starts with an empty library (see [Stopping and data](deploy/README.md#stopping-and-data)).

On Linux, let the container user read the secret files, then start the service:

```bash
sudo chown 1654:1654 secrets/*.txt && sudo chmod 400 secrets/*.txt
docker compose up -d
```

### 2b. Build from this repository

From the repository root, create and protect the same two secret files as in step 2a, then build and start:

```bash
docker compose up --build --detach
```

### 3. Open the app

Open <http://localhost:8080>, sign in with Twitch, and add channels under **Settings**. `docker compose ps` shows the service as `healthy` once it has started. Viewing works over plain HTTP from your LAN; signing in from another machine needs HTTPS (see [HTTPS reverse proxy](deploy/README.md#https-reverse-proxy)).

> [!TIP]
> If other people can reach the app, set `Auth__AllowedTwitchLogins__0` to your Twitch login. With an empty allowlist, any Twitch account that signs in is an admin, and startup logs a warning. With a non-empty list, the whole app, viewing included, requires an allowed sign-in.

## Using StreamKeepr

### Channels

A signed-in admin manages channels in **Settings › Channels**:

- **Add** a channel by its Twitch login. Recording starts the next time it is seen live.
- **Pause** stops watching a channel until you resume it. While it is recording, the button reads **Stop**: it finalizes the recording and then pauses the channel.
- **Keep all** protects every recording of the channel, present and future, from automatic deletion.
- **Remove** stops watching the channel. Its recordings stay unless you also choose to delete them.

### Keeping and deleting recordings

Automatic deletion is off by default. An admin sets how long finished recordings are kept (1–365 days) in **Settings › Recordings**. While it is on:

- Details shows when each recording expires, and Home lists those expiring within 24 hours under **Expiring soon**.
- Expired recordings are deleted once after startup and then every hour. This can't be undone. A recording that is being exported is skipped until the next run.
- **Keep**, under More actions on a recording, protects it. A kept recording never expires, but an admin can still delete it by hand.

`Retention__Days` sets the first value on a fresh install only; after that, the value in Settings applies.

### Autoplay and viewing history

When a recording ends, autoplay counts down 10 seconds and then opens the nearest newer unseen recording on the same channel. It is on by default; the switch is in the player. It stops after 4 hours without input.

A recording counts as seen once you have played to within 30 seconds of its end, or when you mark it as seen under More actions. Seen marks and resume positions are stored per Twitch account. Other viewers never see yours, but anyone with access to the server's database can read them.

### Keyboard shortcuts

| Key | Action |
| --- | --- |
| `Space` or `K` | Play or pause |
| `←` / `→` | Seek 5 seconds |
| `J` / `L` | Seek 10 seconds |
| `Shift` + `←` / `→` | Previous or next missing stretch (when the seek bar has focus) |
| `M` | Mute |
| `F` | Fullscreen |
| `T` | Theater mode (wide screens) |
| `C` | Show or hide chat |
| `I` | Show or hide statistics |
| `B` | Add a chapter (admins) |
| `/` | Search the library |

## Configuration

Settings come from environment variables, where `__` separates sections, or from secret files. Uncomment the ones you need in `compose.yaml`; an optional setting left empty can stop the app from starting.

| Setting | Default | Purpose |
| --- | --- | --- |
| `Auth__AllowedTwitchLogins__0` | none | Twitch logins allowed to use the app (`__1`, `__2` for more) |
| `Chat__Enabled` | `false` | Record chat |
| `Recorder__Quality` | `best` | Streamlink quality |
| `Retention__Days` | off | First automatic-deletion period, 1–365 days |
| `Storage__MinFreeGb` | `10` | Free space on the recordings volume below which recording stops |
| `Twitch__EventSubTransport` | `WebSocket` | Push transport; `Conduit` works without a signed-in admin |
| `Telemetry__Enabled` | `false` | Export OpenTelemetry data |

[`deploy/README.md`](deploy/README.md#3-choose-settings-optional) explains the deployment settings, and [`docs/runtime-contract.md`](docs/runtime-contract.md) has the full runtime reference.

## Running from source

Requirements:

- the [.NET 11 SDK](https://dotnet.microsoft.com/download);
- `ffmpeg` and `ffprobe` on `PATH`;
- [Streamlink](https://streamlink.github.io/) on `PATH` (the container image pins 8.6.3).

The app validates its configuration at startup, so it needs Twitch app credentials, a writable recordings root, and a writable folder for the record store (the SQLite database; it defaults to `/data/streamkeepr.db`). For local development, keep them in user secrets:

```bash
dotnet user-secrets --project src/StreamKeepr set "Twitch:ClientId" "<client-id>"
dotnet user-secrets --project src/StreamKeepr set "Twitch:ClientSecret" "<client-secret>"
dotnet user-secrets --project src/StreamKeepr set "Storage:RecordingsRoot" "$PWD/recordings"
dotnet user-secrets --project src/StreamKeepr set "Storage:DatabasePath" "$PWD/data/streamkeepr.db"
```

```bash
dotnet run --project src/StreamKeepr
```

Then open <http://localhost:5080>. Local runs use the `Development` profile, which logs at `Debug`.

### Running under the Aspire AppHost (dev only)

`dev/apphost.cs` is a single-file [Aspire](https://aspire.dev/) AppHost that runs the app and opens the Aspire dashboard with its resources, health, console-log and restart pages. It is for local development only and is never a production runtime; production runs from `compose.yaml`. It is not part of `StreamKeepr.sln`, and CI does not build it.

Extra requirements:

- the Aspire 17 CLI bundle (`aspire --version` shows `17.x`; see [Aspire's install guide](https://aspire.dev/get-started/install-cli/));
- a .NET 10 or later SDK, which the .NET 11 SDK above already covers.

```bash
cd dev
aspire run
```

The CLI prints the dashboard link. The `streamkeepr` resource turns healthy once `/health/ready` answers.

The setting `AppHost:Environment` picks the app environment (case-sensitive):

- `Mock` (default): the [Mock profile](#mock-profile-no-twitch-credentials) on <http://localhost:5187>, with its usual requirements. Mock always turns telemetry off, so the dashboard shows the resource, health and console logs but no traces, metrics or structured logs.
- `Development`: the `http` profile on <http://localhost:5080>, using the user secrets above. The AppHost holds no Twitch credentials or other secrets. Telemetry is on, so the dashboard also shows traces, metrics and structured logs under the service name `streamkeepr`.

```bash
aspire run -- --AppHost:Environment=Development
# or, in bash or zsh: AppHost__Environment=Development aspire run
```

Any other value stops the AppHost at startup with an error. Development uses port 5080 and the same record store as a plain `dotnet run`, so stop any other local instance first.

## Optional features

### Chat capture

Chat capture is off by default. To read chat over Twitch IRC while a session records, set `Chat__Enabled: "true"` under `environment:` in `compose.yaml` (`Chat:Enabled` in user secrets when running from source). Streams recorded while it is off have no chat. It uses anonymous read-only access by default. To use a known identity instead, configure a dedicated user token with `chat:read`:

```bash
dotnet user-secrets --project src/StreamKeepr set "Chat:TwitchUserOAuthToken" "<oauth-token>"
dotnet user-secrets --project src/StreamKeepr set "Chat:TwitchLogin" "<twitch-login>"
```

Chat is a best-effort live tap, not a complete history: disconnects, dropped events, and a full log appear as gaps. `Chat:PurgeDeletedText=OnFinalize` opts in to physically removing deleted text when a recording finalizes; it is off by default, and backups of the `/data` volume taken before the purge still hold the text. Third-party emotes are off by default too. Which providers are enabled is an app setting kept in the record store: a signed-in admin turns BetterTTV, 7TV and FrankerFaceZ on or off in Settings › Chat. `Chat:Emotes:Bttv:Enabled`, `Chat:Emotes:SevenTv:Enabled` and `Chat:Emotes:Ffz:Enabled` only seed each provider's first value; the database is authoritative afterwards. Animated emotes always play. Chat failures never stop recording. The other `Chat:` settings are listed in [`docs/runtime-contract.md`](docs/runtime-contract.md).

### Telemetry

OpenTelemetry metrics, traces, and logs are off by default. To export them, set `Telemetry__Enabled=true` and point `OTEL_EXPORTER_OTLP_ENDPOINT` at a collector; the standard `OTEL_EXPORTER_OTLP_*` protocol, timeout, and header settings apply. Without an endpoint, the app starts with telemetry enabled but exports nothing and logs a warning.

- Traces cover ASP.NET Core, HttpClient, and one Twitch poll span.
- Metrics cover DVR state, recorder parts, polling, EventSub, chat drops, storage, and exports, plus the framework and runtime meters.
- Logs go out through a Serilog OTLP sink (ADR-0015) to the same endpoint, with trace and span ids, the message template, and every event property. Serilog remains the only logging pipeline, and the console and JSON file sinks keep writing whether or not the endpoint is reachable.
- The app filters the OAuth callback, media, Blazor WebSocket, and health paths. Nothing exported carries tokens, OAuth codes or state, or chat text. Traces and metrics carry no channel logins; logs do (channel and admin logins), so point the endpoint only at a backend you control.

See [`docs/runtime-contract.md`](docs/runtime-contract.md) for the full contract.

For a ready-made backend, `compose.observability.yaml` adds an OpenTelemetry Collector, Prometheus, Loki, Tempo, and Grafana to the Compose deployment, with structured logs, health probes, metrics, and traces wired together and a provisioned dashboard. It needs a Grafana admin password in `secrets/grafana_admin_password.txt` (copy the `.example` file):

```bash
docker compose -f compose.yaml -f compose.observability.yaml up -d --build
```

See [`observability/README.md`](observability/README.md).

For a lighter viewer, `compose.aspire.yaml` runs the standalone Aspire dashboard instead: traces, metrics, and structured logs in one container, with browser-token sign-in and an OTLP API key. It needs three secret files (a browser token and the OTLP key in two forms); see [Aspire dashboard](observability/README.md#aspire-dashboard-composeaspireyaml):

```bash
docker compose -f compose.yaml -f compose.aspire.yaml up -d --build
```

To run both, add `compose.aspire-observability.yaml` after the two overlays; the collector then sends everything to the dashboard as well. See [Grafana and the dashboard together](observability/README.md#grafana-and-the-dashboard-together-composeaspire-observabilityyaml).

## Mock profile (no Twitch credentials)

The `Mock` launch profile runs the whole app without Twitch, OAuth, or production data. It is a development and E2E environment only: it registers a fake admin login, so never set `ASPNETCORE_ENVIRONMENT=Mock` on a production host.

```bash
dotnet run --project src/StreamKeepr --launch-profile Mock
# or: dotnet watch --project src/StreamKeepr --launch-profile Mock
```

Open <http://localhost:5187>. The profile starts with four fake channels and eight recordings. To exercise live updates, it reopens one finished recording after about 30 seconds and deletes another after about 90. The data includes:

- finished VODs, including two-part sessions and thumbnails;
- chapters derived from title and game changes;
- a growing EVENT capture recorded through `tests/fixtures/fake-live-streamlink`.

`MockStreamPoller` supplies deterministic observations, `MockEventSubClient` accepts test-controlled pushes, and the fake cookie auth signs in as `mock_admin` by default. None of these touch Twitch or construct the real HTTP or EventSub clients. The startup tool preflight still runs, so `ffmpeg` and `ffprobe` must be on `PATH`; Streamlink is always the committed fake fixture. On Windows that fixture runs through bash, so `bash.exe` (Git for Windows) must be on `PATH` or under `%ProgramFiles%\Git`.

Mock data lives under the system temp directory (`.../streamkeepr-mock/recordings`), is reset on each start, and is never read from user secrets. Each Mock process also gets its own record store under `.../streamkeepr-mock/records-<id>/`, deleted on a clean shutdown; its channels are re-seeded every start. Its Data Protection keys stay in one fixed folder, `.../streamkeepr-mock/keys`, so the Mock sign-in cookie survives a restart. `Mock:RecordingsRoot` must be a directory below the system temp directory; the host rejects any other path. A non-empty custom root without the mock-seeded marker is refused rather than deleted. To keep the previous run:

```bash
Mock__Seed__ResetOnStart=false dotnet run --project src/StreamKeepr --launch-profile Mock
```

### Fake auth toggle

The fake auth is signed in by default. To launch signed out for E2E or manual checks:

```bash
Mock__Auth__SignedIn=false dotnet run --project src/StreamKeepr --launch-profile Mock
```

The same setting can be changed in `appsettings.Mock.json` under `Mock:Auth:SignedIn`. Signed-out runs have no admin cookie; signing in through Twitch is not mapped in the Mock profile.

## Tests

```bash
dotnet build StreamKeepr.sln -warnaserror
dotnet format StreamKeepr.sln --verify-no-changes
dotnet test tests/StreamKeepr.Tests
dotnet test StreamKeepr.sln --filter "Category!=E2E"
```

CI also lints and tests the browser modules. This needs Node.js 20.12.2 or later (CI uses 24):

```bash
cd tests/js
npm ci
npm run lint
npm test
```

`StreamKeepr.E2E` is the Playwright for .NET suite. It launches the Mock profile on a free local port, waits for `/health/ready`, runs branded Chrome, and checks the shell with axe. It needs ffmpeg and Google Chrome. Install the Playwright browser dependencies first:

```bash
dotnet build tests/StreamKeepr.E2E
pwsh tests/StreamKeepr.E2E/bin/Debug/net11.0/playwright.ps1 install --with-deps chrome
dotnet test tests/StreamKeepr.E2E
```

Every test records a Playwright trace. A passing test discards it; a failed test writes the trace with a `<test>.failure.txt` (browser state and the last Mock app log lines). Screenshots, axe results, a small `report.html` index, and the Mock app log are written to a unique directory under the system temp directory. Set `STREAMKEEPR_E2E_ARTIFACTS` to keep them at a known path; CI sets it and, when the run fails, uploads the directory as `playwright-results`. E2E has no automatic retries; a failure is fixed or quarantined explicitly.

### Compose smoke test

The smoke test builds an isolated image and first checks the production contract: health, non-root UID, ownership of the separate `/recordings` and `/data` volumes, the record store on `/data`, secret availability as UID 1654, log rotation, clean stop, and restart. It then starts the test-only Mock override with `./tests/fixtures` mounted read-only, records the growing Mock capture through the fake Streamlink, stops the service, and verifies every part playlist has exactly one `ENDLIST`. It restarts the same container to prove the `sk-auth` cookie and Data Protection keys survive, a seeded deep link still renders, and the stopped process deleted its Mock record store.

```bash
./scripts/compose-smoke.sh
```

The smoke test uses a unique Compose project, container, image tag, and temporary secret directory. It never touches an operator's stack, recordings, or secrets.

## Compose and the container image

The repository's `compose.yaml` builds the image from this checkout and runs one `stream-keepr` service with Streamlink, FFmpeg, and ffprobe inside. It behaves like the published-image setup, so [`deploy/README.md`](deploy/README.md) is the operating guide for both:

- [Secret files and permissions](deploy/README.md#2-fill-in-the-secrets), including the [subscriber-only token](deploy/README.md#optional-subscriber-only-streams)
- [HTTPS reverse proxy](deploy/README.md#https-reverse-proxy)
- [Stopping, volumes, and backups](deploy/README.md#stopping-and-data)
- [Logs](deploy/README.md#log-levels) and [health endpoints](deploy/README.md#health)

To update a source build, pull the new commits and run `docker compose up --build --detach` again.

### Running the image without Compose

A named volume inherits the image's ownership; a host folder needs the `chown` described in [Stopping and data](deploy/README.md#stopping-and-data). Mount secret files rather than passing credentials in `docker run --env` arguments:

```bash
docker build -t streamkeepr .
docker run --rm -p 8080:8080 \
  -v streamkeepr-recordings:/recordings \
  -v streamkeepr-data:/data \
  --mount type=bind,source="$PWD/secrets/twitch_client_id.txt",target=/run/secrets/Twitch__ClientId,readonly \
  --mount type=bind,source="$PWD/secrets/twitch_client_secret.txt",target=/run/secrets/Twitch__ClientSecret,readonly \
  streamkeepr
```

The two files need the ownership and mode from the quick start. Streamlink is pinned at 8.6.3 and can be bumped with `--build-arg STREAMLINK_VERSION=<version>`.

## Project documentation

| Document | What it covers |
| --- | --- |
| [`GLOSSARY.md`](GLOSSARY.md) | The domain vocabulary: session, part, live index, and so on |
| [`docs/decision-digest.md`](docs/decision-digest.md) | Entry point to every design decision and contract |
| [`docs/adr/`](docs/adr) | Architecture decision records |
| [`docs/domain-model.md`](docs/domain-model.md), [`docs/recorder-contract.md`](docs/recorder-contract.md), [`docs/session-store-contract.md`](docs/session-store-contract.md) | The DVR reducer, recorder processes, and session storage |
| [`docs/runtime-contract.md`](docs/runtime-contract.md), [`docs/hosting-contract.md`](docs/hosting-contract.md), [`docs/twitch-auth-contract.md`](docs/twitch-auth-contract.md) | Runtime settings, hosting and media security, Twitch and auth |
| [`docs/testing-contract.md`](docs/testing-contract.md) | Test layers, the fake harness, and CI gates |
| [`deploy/README.md`](deploy/README.md) | Running the published image with Compose |
| [`observability/README.md`](observability/README.md) | The optional Grafana stack and Aspire dashboard |
| [`branding/`](branding) | Logo, mark, and favicon set, with usage rules |

## License

StreamKeepr is released under the [MIT License](LICENSE) and is provided "as is", without warranty of any kind. The StreamKeepr logo and icons in [`branding/`](branding) are original project artwork. Bundled third-party assets keep their own licenses; see [`docs/design-assets.md`](docs/design-assets.md).
