# Deploying Stream Keepr with Docker Compose

> **Private home use only.** These instructions are for a trusted private home or LAN deployment. StreamKeepr is a personal project, not a hosted service. Public reverse-proxy exposure, multi-tenant use, and third-party distribution are unsupported; use your own hardening if you expose it. The image is published for the owner's convenience, not as a supported distribution channel. See [`../SECURITY.md`](../SECURITY.md).

This folder holds what you need to run the image from `ghcr.io/brandtkstrom/streamkeepr` on your own private host. You don't need the source code or a build.

| File | Purpose |
| --- | --- |
| `compose.yaml` | The service, with the common settings explained inline |
| `.env.example` | Optional overrides: image tag, host port, time zone |
| `secrets/*.txt.example` | Empty templates for the Twitch credentials |

The image runs on `linux/amd64` and `linux/arm64`. It includes Streamlink and FFmpeg, runs as a non-root user (UID 1654), and has a built-in health check.

## 1. Register a Twitch application

1. Open the [Twitch developer console](https://dev.twitch.tv/console/apps) and choose **Register Your Application**.
2. Add an **OAuth Redirect URL** that matches the address you'll sign in from exactly, followed by `/signin-twitch`:
   - `https://streamkeepr.home.example/signin-twitch` behind a private HTTPS reverse proxy on your home network;
   - `http://localhost:8080/signin-twitch` if you only sign in on the host itself.
3. Set the category to **Application Integration** and create the app.
4. Copy the **Client ID**, then choose **New Secret** and copy the **Client Secret**.

## 2. Fill in the secrets

Copy this folder to the host. Then, inside it, create the real secret files from the empty templates:

```sh
cp secrets/twitch_client_id.txt.example     secrets/twitch_client_id.txt
cp secrets/twitch_client_secret.txt.example secrets/twitch_client_secret.txt
```

Put each value on a single line in its file: the client ID in `twitch_client_id.txt` and the client secret in `twitch_client_secret.txt`. Surrounding whitespace is trimmed.

On Linux, Compose bind-mounts these files, so the container user must be able to read them:

```sh
sudo chown 1654:1654 secrets/*.txt
sudo chmod 400 secrets/*.txt
```

On Docker Desktop for macOS or Windows, file ownership is mapped for you, and the `chown` is harmless.

`secrets/.gitignore` ignores everything except the templates, so the filled-in files can't be committed by accident. Never put the values in `compose.yaml` or `.env`.

### Optional: subscriber-only streams

Streamlink needs your own twitch.tv login token to record streams that are only for subscribers. This is the browser's `auth-token` cookie on twitch.tv, not the app secret.

1. Copy `secrets/recorder_twitch_user_oauth_token.txt.example` to `secrets/recorder_twitch_user_oauth_token.txt`.
2. Paste the token into it.
3. Apply the same `chown` and `chmod`.
4. Uncomment both `Recorder__TwitchUserOAuthToken` entries in `compose.yaml`.

Rotating the token is manual. If subscriber recordings start failing, get a fresh token, replace the file, and restart the service.

## 3. Choose settings (optional)

```sh
cp .env.example .env
```

`.env` sets the image tag (`STREAMKEEP_VERSION`, default `1.1.0`), the host port (`STREAMKEEP_PORT`, default `8080`) and the time zone for logs (`TZ`).

> **Upgrading from `1.0.0`** starts with an empty library, because that version had no record store. See [Stopping and data](#stopping-and-data).

The other common settings are commented out under `environment:` in `compose.yaml`:

| Setting | When to set it |
| --- | --- |
| `Auth__AllowedTwitchLogins__0` | Whenever other people can reach the app. Without it, any Twitch account that signs in is an admin, and startup logs a warning. Add `__1`, `__2` and so on for more logins. |
| `Twitch__Channels__0` | To watch a first channel on a fresh deployment. After that, add and remove channels in **Settings**. |
| `Storage__MinFreeGb` | To change when recording stops for low disk space (default 10 GB). |
| `Storage__DatabaseMinFreeGb` | To change the free space the data volume needs for startup and for each new recording part (default 1 GB). |
| `Retention__Days` | To start with a retention period (1–365 days) on a fresh install. Used only on the first start; afterwards change it in **Settings › Recordings**. Absent means Off. |
| `Chat__Enabled` | To record chat with each stream. Off by default; streams recorded while it is off have no chat. |
| `Recorder__Quality` | To record something other than Streamlink's `best`. |
| `Twitch__EventSubTransport` | To try `Conduit` push: it uses the app credentials, keeps working without an admin signed in, and covers far more than five channels. The default `WebSocket` needs a signed-in admin. Setting it back to `WebSocket` deletes the conduit on the next start. |
| `Telemetry__Enabled`, `OTEL_EXPORTER_OTLP_ENDPOINT` | To export metrics, traces and logs to an OpenTelemetry collector. Set both together. |
| `Hosting__ForwardedHeaders__…` | When the app runs behind an HTTPS reverse proxy. See the next section. |

Uncomment a setting to use it; don't leave one set to an empty value, because empty values fail validation at startup.

## 4. Start it

```sh
docker compose up -d
docker compose logs -f stream-keepr
```

Then open `http://<host>:8080`. Viewing and playback work from machines on your trusted home network that can reach the port. When the service has started, `docker compose ps` shows it as `healthy`.

## HTTPS reverse proxy

Twitch sign-in needs HTTPS, except from `localhost`, so use a TLS-terminating reverse proxy (Caddy, Traefik, nginx and so on) for private remote administration on your home network:

1. Point the proxy at `http://<host>:8080`, and use the proxy's `https://` address (the one you registered with Twitch) as the redirect URL.
2. Tell the app to trust the proxy's `X-Forwarded-*` headers by uncommenting one of these and setting it to the proxy's address or network:

   ```yaml
   Hosting__ForwardedHeaders__KnownProxies__0: 172.18.0.1
   Hosting__ForwardedHeaders__KnownNetworks__0: 172.18.0.0/16
   ```

Only trust the proxy. If you trust a wider network, any client on it can claim to be HTTPS. If sign-in returns `authError=httpsRequired`, the app isn't trusting the proxy yet.

## Updating

To update, set a new tag (`STREAMKEEP_VERSION` in `.env`, or the `image:` line), then run:

```sh
docker compose pull
docker compose up -d
```

Compose stops the old container gracefully. Active recordings finalize, and the new container resumes any session that is still live.

## Stopping and data

- `docker compose stop` stops the service, and active recordings finalize within the 50 s grace period.
- `docker compose down` removes the container but keeps both volumes: `recordings` holds the recordings, and `data` holds the record store (the channel list, recordings' details, chat, resume positions, the encrypted admin sign-in token, and the EventSub conduit) and the sign-in keys under `/data/keys`.
- **`docker compose down --volumes` deletes every recording and the record store.** Only use it to start over.
- Before an upgrade changes the record store, the app writes a backup to `/data/backups` and keeps the three newest. A damaged or newer-than-the-app database stops startup with an error naming the file; the app never resets it.
- Upgrading from a version that kept its records as JSON files beside the recordings (before the record store) starts clean: the library is empty until new recordings are made, the channel list comes from `Twitch__Channels__0`, and the admin signs in again. Old recordings stay on the `recordings` volume untouched, to manage by hand; the startup log says once that the old files were found and ignored.
- Keep `/data` on a local disk used by this one container. Network shares (NFS, SMB) and two containers on the same `data` volume are not supported.

To back up, copy both volumes' contents while the app is stopped; one without the other is incomplete. `docker volume inspect stream-keepr_recordings` (or `stream-keepr_data`) shows where a volume lives on the host.
To keep the data in ordinary folders instead, replace the two volumes in `compose.yaml` with `./recordings:/recordings` and `./data:/data`, and give the container user ownership:

```sh
mkdir -p recordings data
sudo chown -R 1654:1654 ./recordings ./data
```

Startup fails with this instruction when either folder isn't writable. Recording pauses when the recordings volume falls below `Storage__MinFreeGb` or the data volume below `Storage__DatabaseMinFreeGb`, and `/health/ready` reports both.

## Log levels

Logs go to the console, so `docker compose logs stream-keepr` shows them, and Docker's `json-file` settings in `compose.yaml` decide how much is kept. Each line has a timestamp, level, source, message and any structured properties, for example `{"Channel":"somechannel"}`.

The default level is `Information`. Framework (`Microsoft.*`) and HTTP-client logs show only `Warning` and above, except `Microsoft.Hosting.Lifetime`, which stays at `Information` so startup and shutdown are visible. To change a level, uncomment a `Serilog__MinimumLevel__…` line under `environment:` in `compose.yaml`, then run `docker compose up -d`. No rebuild is needed.

```yaml
Serilog__MinimumLevel__Default: Information
Serilog__MinimumLevel__Override__StreamKeepr: Debug
```

`Debug` is noisy; switch it back once you've found what you need.

The app also writes the same events as compact JSON under `/recordings/.streamkeepr/logs/`, one object per line. Files roll daily, are capped at 50 MB, and the newest seven are kept. The logs live on the recordings volume, so `docker compose down --volumes` deletes them; set `Serilog__File__Path` to a writable mounted directory (for example `/logs/log-.json`) to keep them elsewhere. An unwritable log directory fails startup, like an unwritable recordings root. Read a file with `jq`, for example `jq 'select(.Channel == "somechannel")' log-<date>.json`; `@t` is the timestamp, `@mt` the message template, `@x` an exception, and properties such as `Channel` appear at the top level. To turn the files off, set `Serilog__File__Enabled: "false"` under `environment:`. Override the per-file and retention limits with `Serilog__File__FileSizeLimitBytes` and `Serilog__File__RetainedFileCountLimit`. Failures before the configured pipeline is built, such as malformed `appsettings.json`, appear only on the console; the JSON files start with the host.

Older `Logging__LogLevel__…` settings no longer have any effect. Replace them with the matching `Serilog__MinimumLevel__…` setting.

## Health

| Endpoint | Meaning |
| --- | --- |
| `/health/live` | The process is up. The image's health check uses this. |
| `/health/ready` | Recording can work: there's enough disk space, and Twitch polling or push notifications are current. |
