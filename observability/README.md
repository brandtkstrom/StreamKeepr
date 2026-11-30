# Observability stack

`compose.observability.yaml` at the repository root layers an OpenTelemetry Collector,
Prometheus, Loki, Tempo, and Grafana onto the regular build-from-checkout deployment in
`compose.yaml`. The base file keeps every production setting (secrets, volumes, ports);
the overlay switches telemetry on and adds the observability services. The binding rules
are in [`docs/hosting-contract.md`](../docs/hosting-contract.md) ("Observability overlay").
For the lighter Aspire dashboard overlay, see [Aspire dashboard](#aspire-dashboard-composeaspireyaml).

## Start

1. Create the Grafana admin password file next to the Twitch secrets. See the main README
   for those.

   ```bash
   cp secrets/grafana_admin_password.txt.example secrets/grafana_admin_password.txt
   ```

   Replace its contents with a password. On Linux, Grafana (UID 472) must be able to read it:
   `sudo chown 472:472 secrets/grafana_admin_password.txt && sudo chmod 400 secrets/grafana_admin_password.txt`.
   Grafana reads it once, when it first creates its database. To change it later, change it
   in Grafana.

2. Start the app with the overlay:

   ```bash
   docker compose -f compose.yaml -f compose.observability.yaml up -d --build
   ```

   To skip the `-f` flags, put `COMPOSE_FILE=compose.yaml:compose.observability.yaml` in `.env`.
   Passing the overlay is the opt-in. It has no Compose profile, and it sets
   `Telemetry__Enabled=true` whatever `STREAMKEEP_TELEMETRY` says.

| What | Where |
| --- | --- |
| Stream Keepr | http://localhost:8080 (`STREAMKEEP_PORT`) |
| Grafana | http://localhost:3000 (`GRAFANA_PORT`), user `admin` (`GRAFANA_ADMIN_USER`) |
| Prometheus | http://localhost:9090 (`PROMETHEUS_PORT`) |

Grafana and Prometheus listen on 127.0.0.1 only. Loki, Tempo, and the collector have no
published ports.

## What goes where

| Signal | Source | Path | Retention set in |
| --- | --- | --- | --- |
| Traces | ASP.NET Core, HttpClient, and `StreamKeepr` spans | OTLP/gRPC → collector → Tempo | `tempo.yaml` (`block_retention`) |
| Metrics | `StreamKeepr` meter, ASP.NET Core, HttpClient, `System.Runtime` | OTLP/gRPC → collector → Prometheus OTLP receiver | `OBSERVABILITY_METRICS_RETENTION` (default in `compose.observability.yaml`) |
| Structured logs | Serilog OTLP sink (ADR-0015) | OTLP/gRPC → collector → Loki | `loki.yaml` (`retention_period`) |
| Health checks | collector `http_check` probes of `/health/live` and `/health/ready` every 15 s | → Prometheus as `httpcheck_status` | as metrics |

**Logs travel over OTLP.** Serilog stays the app's only logging pipeline; its OTLP sink
(ADR-0015) sends each event with its severity and the active trace and span ids. The app's
compact-JSON files still land under `<recordings>/.streamkeepr/logs/`, but nothing here
reads them.

Every event property, `SourceContext` included, becomes Loki structured metadata, so you can
filter on it, for example `{service_name="streamkeepr"} | SourceContext=~"StreamKeepr.Infrastructure.Media.*"`.
The log line body is the rendered message, with values filled in; the template is in
`message_template_text` and each value is also its own field.

**Metrics are pushed, not scraped.** The collector pushes to Prometheus's OTLP receiver
(`--web.enable-otlp-receiver`) instead of exposing a Prometheus exporter for Prometheus to
scrape, so the collector has no metrics port. Only `service.name` becomes a label.
`service.version` stays on `target_info`, so a deploy does not start new series.

The image's own Docker `HEALTHCHECK` still runs; `docker compose ps` shows it.

## Grafana

- **Dashboards → Stream Keepr → Stream Keepr** has these panels:
  - Health: liveness and readiness (`NO DATA` when no probe result arrived in 5 minutes),
    free recording space (orange below 2 × `MinFreeGb`, red below `MinFreeGb`), Twitch poll
    age, degraded or unhealthy health checks (from logs, because `/health/ready` stays 200
    while a check is Degraded), probe latency.
  - Twitch: EventSub push coverage, connection state, reconnects, EventSub and chat
    connection events (logs).
  - Recorder: channels by DVR state, part, stall and force-kill counts, part duration and
    size percentiles, chat drops, export jobs, per-channel state changes and recorder part
    starts and finishes (logs).
  - HTTP: request rate and latency (static assets excluded), outbound HTTP calls (the
    collector exports excluded), Blazor circuits and connections.
  - .NET runtime: memory, CPU, exceptions by type.
  - Logs and traces: warnings and errors by logger, a log panel with a level filter, errored
    traces, recent traces.
  - Annotations mark each app start and stop.
- The Prometheus data source sets `timeInterval: 30s`, the app's metric export interval, so
  `$__rate_interval` always spans several samples. Change it if `OTEL_METRIC_EXPORT_INTERVAL`
  changes.
- **Explore → Loki**: expand a log line and use its **Trace** link to open the trace.
- **Explore → Tempo**: a span's **Logs for this span** link opens its log lines.

The data sources and dashboard come from `grafana/provisioning` and `grafana/dashboards`.
The dashboard is read-only in the UI: edit `grafana/dashboards/stream-keepr.json` and
Grafana reloads it within about 10 seconds.

The event counters (recorder parts, stalls and force kills, chat drops, export jobs, and
EventSub reconnects) start at 0 for every known label value once the app has started
(`StreamKeeprTelemetry.InitializeCounters`). `increase()` ignores a new series' first sample,
so without that zero the first event after a start would not show. Their panels read 0 until
something happens. The part duration and size percentiles have no zero to start from: they
stay empty until the second part of each exit kind finishes after a start. The "Recorder parts"
log panel lists every part regardless.

## Resources

Each long-running service has a `mem_limit` in `compose.observability.yaml`, and the
collector's `memory_limiter` refuses data before it reaches its limit. The limits come from
`docker stats` on an idle stack plus headroom. Raise them, and the collector's
`limit_mib` with its `mem_limit`, if a service is OOM-killed (`docker compose ps` shows
exit code 137).

## If something is down

- **Collector down:** the app keeps running and serving. Trace, metric, and log exports time
  out after 3 s and are dropped, so Loki has a gap. The JSON files under `<recordings>/.streamkeepr/logs/` still hold every line.
- **`volume-init` failed:** Tempo does not start. `docker compose logs volume-init` shows why.

## Files

| File | Purpose |
| --- | --- |
| `otel-collector.yaml` | Receivers (OTLP, health probes), memory limiter, exporters |
| `otel-collector.aspire.yaml` | Fan-out to the Aspire dashboard, loaded only by the combo overlay |
| `no-otlp-headers.txt` | Empty on purpose: the combo overlay's stand-in for the app's OTLP headers secret |
| `prometheus.yml` | OTLP resource-attribute promotion, out-of-order window |
| `loki.yaml` | Single-binary Loki, filesystem storage, retention |
| `tempo.yaml` | Single-binary Tempo 3, local storage, retention |
| `grafana/` | Data sources (with trace and log links) and the dashboard |

The `volume-init` service runs once per `up`. It hands the fresh `tempo-data` volume to
10001, the user Tempo runs as.

Stacks started before logs moved to OTLP still have `app-logs` and `otel-collector-data`
volumes. Nothing uses them; remove them by name (`docker volume ls` shows the project
prefix).

The service name `streamkeepr` appears in `otel-collector.yaml`, the Grafana Tempo data
source, and the dashboard's hidden `service` variable. It is `StreamKeeprTelemetry.ServiceName`,
so change them together.

## Stopping and resetting

```bash
docker compose -f compose.yaml -f compose.observability.yaml down
```

`down -v` also deletes the volumes. That removes the **recordings volume as well** as the
telemetry data. To clear only telemetry, remove the stack's `tempo-data`, `loki-data`,
`prometheus-data`, and `grafana-data` volumes by name.

## Differences from the research memo

[`docs/research/opentelemetry.md`](../docs/research/opentelemetry.md) §7 is advisory. This
overlay differs from it on purpose in four places:

- **No `observability` profile.** Passing the second `-f` file already opts in.
- **Metrics are pushed, not scraped.** OTLP push instead of a collector Prometheus exporter
  on `:8889`.
- **Loki and health probes are added.** The deployment request asked for structured logs
  and health checks as well as metrics and traces. Logs first reached Loki by tailing the
  JSON files; they now arrive over OTLP (ADR-0015).
- **No `mem_limit` values from the memo.** The memo's resource use was unknown; these limits
  were measured.

## Aspire dashboard (`compose.aspire.yaml`)

`compose.aspire.yaml` is a second, separate overlay. It runs the standalone
[Aspire dashboard](https://aspire.dev/dashboard/standalone/) 17.0 as the app's OTLP backend:
a trace waterfall, live metric charts, and structured logs in one container with no
configuration files. It is a viewer for recent telemetry; the Grafana stack above is the
long-term, alerting-capable store. The binding rules are in
[`docs/hosting-contract.md`](../docs/hosting-contract.md) ("Aspire dashboard overlay"), and the
background is in [`docs/research/dotnet-aspire.md`](../docs/research/dotnet-aspire.md).

To run it next to the Grafana stack, add the combo overlay as well; see
[Grafana and the dashboard together](#grafana-and-the-dashboard-together-composeaspire-observabilityyaml).
Passing the two overlays without it sends the app's telemetry to whichever comes last, and with
`compose.observability.yaml` last the app still sends the dashboard's OTLP key, now to the
collector.

### Start

1. Create the three secret files next to the Twitch secrets. The OTLP key goes in two files:
   `aspire_dashboard_otlp_api_key.txt` holds the key itself and is the source of truth;
   `aspire_dashboard_otlp_headers.txt` is the header the app sends, derived from it. The
   dashboard image has no shell to derive it at startup, so write both from one value:

   ```bash
   openssl rand -hex 32 > secrets/aspire_dashboard_browser_token.txt
   key=$(openssl rand -hex 32)
   printf '%s\n' "$key" > secrets/aspire_dashboard_otlp_api_key.txt
   printf 'x-otlp-api-key=%s\n' "$key" > secrets/aspire_dashboard_otlp_headers.txt
   unset key
   ```

   On Linux, the dashboard and the app both run as UID 1654:
   `sudo chown 1654:1654 secrets/aspire_dashboard_*.txt && sudo chmod 400 secrets/aspire_dashboard_*.txt`.
   The `.example` files show each format. `STREAMKEEP_SECRETS_DIR` moves all of them, as it does
   the Twitch secrets.

2. Start the app with the overlay:

   ```bash
   docker compose -f compose.yaml -f compose.aspire.yaml up -d --build
   ```

   Or put `COMPOSE_FILE=compose.yaml:compose.aspire.yaml` in `.env`. Passing the overlay is the
   opt-in; it sets `Telemetry__Enabled=true` whatever `STREAMKEEP_TELEMETRY` says.

3. Open http://localhost:18888 and paste the contents of
   `secrets/aspire_dashboard_browser_token.txt`. The token stays the same across restarts, and
   the sign-in cookie lasts three days.

| Setting (`.env`) | Default | Purpose |
| --- | --- | --- |
| `ASPIRE_DASHBOARD_BIND` | `127.0.0.1` | Host address the UI binds to |
| `ASPIRE_DASHBOARD_PORT` | `18888` | Host port of the UI |
| `ASPIRE_DASHBOARD_PUBLIC_URL` | `http://localhost:<port>` | The address browsers use, for links the dashboard builds |

The dashboard prints no token at startup: its startup logger is held at `Warning` so the login
URL, which carries the token, stays out of `docker logs`. To recover the token, read the
secret file.

### What it shows

- **Traces** and **Metrics**, including every `StreamKeepr` instrument, from the app's OTLP
  export.
- **Structured logs** from the Serilog OTLP sink (ADR-0015), with their trace links.
- **Not available:** resource health, console logs, start/stop/restart, and the resources
  graph. Those need a resource service, which only a running Aspire AppHost provides, so the
  standalone dashboard has no Resources or Overview page; its home link opens Structured
  logs. For those pages in local development, use the dev-only AppHost in `dev/` (#369).
  The image healthcheck still runs (`docker compose ps`).

### Security

- **UI.** Browser-token sign-in only. Port 18888 is the one published port, on `127.0.0.1`
  unless `ASPIRE_DASHBOARD_BIND` says otherwise. Never set
  `ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS`.
- **OTLP intake.** Ports 18889 (gRPC) and 18890 (HTTP) are not published; only containers on
  the Compose network reach them, and every request needs the `x-otlp-api-key` header. A
  request without it, or with a wrong key, gets 401. The app reads the header from the
  `OTEL_EXPORTER_OTLP_HEADERS` secret file through its key-per-file configuration, so the key
  is in neither the environment nor `docker compose config`.
- **The two key files must match.** If they don't, the dashboard rejects every export and
  stays empty, while the app keeps running and logs nothing about it. Rewrite both from one
  value (step 1) and restart both services.
- **Off:** Microsoft usage telemetry (`ASPIRE_DASHBOARD_TELEMETRY_OPTOUT=true`; on by
  default since 17.0) and the telemetry HTTP API (`ASPIRE_DASHBOARD_API_DISABLED=true`, so
  `/api/telemetry/*` returns 404). Application telemetry never leaves the host either way.
- **Data at rest.** The database is unencrypted SQLite on the `aspire-dashboard-data` volume.
  It holds what the app exports, which includes channel and admin logins in log lines (see
  the main README, "Telemetry"). Restrict access to the volume like the other telemetry
  volumes.

### Behind the HTTPS reverse proxy

Give the dashboard its own hostname, for example `aspire.home.example`; it does not work
under a sub-path of the app. Point the proxy at the dashboard UI, then set the public URL:

```bash
# .env
ASPIRE_DASHBOARD_PUBLIC_URL=https://aspire.home.example
```

- **Proxy on the same host:** keep `ASPIRE_DASHBOARD_BIND` at `127.0.0.1` and proxy to
  `http://127.0.0.1:18888`.
- **Proxy on another machine:** set `ASPIRE_DASHBOARD_BIND` to this host's LAN address and
  firewall the port to the proxy, because the dashboard trusts `X-Forwarded-*` headers from
  whoever reaches it.
- The proxy must pass WebSocket upgrades (the UI is Blazor Server) and set
  `X-Forwarded-Proto` and `X-Forwarded-Host`. Caddy's `reverse_proxy` does all of this by
  default.

The overlay turns on both `ASPIRE_DASHBOARD_FORWARDEDHEADERS_ENABLED` and ASP.NET Core's
`ASPNETCORE_FORWARDEDHEADERS_ENABLED`. With only the first, sign-in succeeds behind TLS but
every page then redirects back to the login page, because authentication runs before the
dashboard applies the forwarded scheme.

### Storage

`Resume` persistence keeps one SQLite database (`dashboard.db`) on the `aspire-dashboard-data`
volume, separate from the app's `data` volume, so telemetry and sign-in cookies survive a
restart. Limits count items (100,000 logs, 100,000 traces, 50,000 points per
metric dimension), not bytes, and **the file never shrinks**: deleted rows are reused but the
database is not vacuumed. Watch the volume's disk use (`docker system df -v`). To start
afresh, stop the dashboard and remove only that volume:

```bash
docker compose -f compose.yaml -f compose.aspire.yaml rm -sf aspire-dashboard
docker volume rm <project>_aspire-dashboard-data
```

Don't use `down -v`; it deletes the recordings and data volumes too.

### Resources and failure

- `mem_limit: 384m`. The dashboard used 74–87 MiB idle with one app sending (Docker Desktop,
  arm64, 2026-11-29). Raise it if `docker compose ps` shows exit code 137.
- **Dashboard down:** the app keeps running and stays healthy. Exports of every signal time
  out after 3 s and are dropped, so the dashboard has a gap; the JSON log files under
  `<recordings>/.streamkeepr/logs/` still hold every line.

## Grafana and the dashboard together (`compose.aspire-observability.yaml`)

The combo overlay runs both stacks from one telemetry stream. The app exports to the collector
as with the Grafana overlay alone, and the collector also sends traces, metrics (the
`StreamKeepr` meter and the health-probe metrics) and logs to the dashboard. Pass it after the
other two overlays, which may come in either order:

```bash
docker compose -f compose.yaml -f compose.observability.yaml -f compose.aspire.yaml \
  -f compose.aspire-observability.yaml up -d --build
```

Or put this in `.env`:

```bash
COMPOSE_FILE=compose.yaml:compose.observability.yaml:compose.aspire.yaml:compose.aspire-observability.yaml
```

Setup is the two overlays' own: the Grafana password and the three dashboard secret files.
One change on Linux: the collector (UID 10001) reads the OTLP key file too. The overlay adds
it to group 1654, so make the key file, already owned by 1654:1654, group-readable (under
`STREAMKEEP_SECRETS_DIR` if you moved the secrets). This replaces the dashboard setup's mode 400
for that one file, and only the combo needs it:

```bash
sudo chmod 440 secrets/aspire_dashboard_otlp_api_key.txt
```

How it works:

- **App:** exports to `otel-collector:4317` whatever the order of the other two files. It
  sends no key: `compose.aspire.yaml` still mounts the headers secret, so the combo points that
  secret at the empty `observability/no-otlp-headers.txt`.
- **Collector:** loads `otel-collector.yaml` and then `otel-collector.aspire.yaml`. The second
  file adds an `otlp_http/aspire` exporter to every pipeline. It reads the key from the
  `aspire_dashboard_otlp_api_key` secret and sends it as `x-otlp-api-key`, so the base config
  never names the dashboard and the key never sits in a tracked file.
- **Why OTLP/HTTP (18890), uncompressed:** gRPC will not send the key header over the
  dashboard's plain-text port, and the dashboard rejects gzipped OTLP/HTTP bodies. Both ports
  stay on the Compose network.
- **Pipeline lists:** the collector replaces lists when it merges config files rather than
  appending to them, so `otel-collector.aspire.yaml` repeats each pipeline's base exporters. When
  you add an exporter to `otel-collector.yaml`, add it there too; `scripts/compose-smoke.sh`
  fails if one goes missing.
- **Dashboard down:** the app and Grafana carry on. Only `otlp_http/aspire` logs failed
  exports; it retries each batch for up to five minutes, then drops it. Those batches wait in
  the collector's memory, under the same 256m limit as the Grafana pipelines. That was no
  problem at this app's volume. If a long outage ever pushes the collector against its memory
  limiter, stop or remove the combo overlay until the dashboard is back.
- **Key rotation:** rewrite both key files (step 1 of the dashboard setup), then restart the
  dashboard and the collector.
