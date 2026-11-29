# .NET Aspire and the Aspire dashboard for StreamKeepr

Written against .NET 11 (`net11.0`, SDK `11.0.100`, ASP.NET runtime `11.0.0`) and Aspire **17.0.0**, the current Aspire release on 2026-11-28.

Status: research memo, 2026-11-28
Issue: [#235](https://github.com/brandtkstrom/StreamKeepr/issues/235) "Add the standalone Aspire dashboard as an opt-in Compose overlay for telemetry"
Binding: no. This memo changes no code, contract, or Compose file. An overlay, a collector change, or OTLP log export would each need owner approval; OTLP log export also changes the hosting contract (§8 of `docs/hosting-contract.md` says "no OTLP log export").

Scope: how Aspire fits an ASP.NET Core / Blazor Server app in 2026, what the dashboard gives for health, logs, metrics and traces, and the smallest way for StreamKeepr to get the dashboard. Implementation design is out of scope.

## 1. Method

Sources were the Aspire documentation at aspire.dev (fetched as Markdown with `curl https://aspire.dev/<page>.md`), the `microsoft/aspire` GitHub repository at tag `v17.0.0` (release notes, `src/Aspire.Hosting.Docker`, `src/Aspire.ProjectTemplates`, `src/Aspire.Dashboard`, `src/Aspire.Hosting/Dashboard/proto`), NuGet registration and flat-container metadata (`api.nuget.org`), the Microsoft Container Registry tag lists (`mcr.microsoft.com/v2/<repo>/tags/list`), the OpenTelemetry .NET exporter README at tag `core-1.21.0`, the OpenTelemetry Collector `configgrpc` and `otlpexporter` READMEs, and the Serilog repositories. All web sources were fetched on **2026-11-28**; links are in §12.

Repository facts were read at commit **`37f5fddf`** in this worktree. Serena's language server is bound to the main checkout, not this worktree, so repository files were read natively with `cat`, `sed` and `grep`; this is the native fallback reported per `AGENTS.md`. Issue #235 was read with `gh issue view`.

Nothing was run: no package was installed, no build, container or dashboard was started, and no code or Compose file was changed. The prototype numbers in issue #235 (traces arrived, 111 MiB idle) were measured on dashboard 13.6.5 and were **not** re-measured on 17.0.0. Items I could not verify are marked **UNKNOWN** with a verification step.

## 2. Summary and recommendation

**Current release.** Aspire **17.0.0** shipped on 2026-11-18 (the version jumped from 13.6.5). Its packages target `net10.0` and `net11.0`, its minimum supported .NET is 10, the dashboard itself is built for `net11.0`, and the dashboard image is `mcr.microsoft.com/aspire/dashboard:17.0.0` (multi-arch, amd64 and arm64v8). So Aspire supports .NET 11 today, and StreamKeepr's `net11.0` app is in range for every option below.

**Recommendation: standalone dashboard first; no AppHost and no ServiceDefaults in production; decide logs separately.** The dashboard only needs OTLP, which StreamKeepr already exports. Everything the dashboard adds on top of OTLP (resource health, console logs, start/stop, terminals) needs a live *resource service*, and the only implementation is a running AppHost, which Aspire says is not a production runtime. The Docker Compose publisher does produce a production Compose file, but the dashboard it adds is the same telemetry-only dashboard, so it gives StreamKeepr nothing the overlay doesn't.

| Phase | What | App change | Gives |
|---|---|---|---|
| 1 | Opt-in `compose.aspire.yaml` overlay: `mcr.microsoft.com/aspire/dashboard:17.0.0`, UI bound to `127.0.0.1`, OTLP ports on the Compose network only, OTLP API key, `ASPIRE_DASHBOARD_TELEMETRY_OPTOUT=true`, optional `Resume` persistence on a volume. App points `OTEL_EXPORTER_OTLP_ENDPOINT` at the dashboard. | None (environment only) | Traces, metrics |
| 2a (if the Grafana overlay is also used) | Add an `otlp_grpc/aspire` exporter to the existing collector so it fans out traces, metrics, the Serilog file logs, and the `http_check` health metrics to the dashboard as well as to Tempo, Prometheus and Loki. | None | Traces, metrics, structured logs, health probes as a metric |
| 2b (owner decision, issue #197) | Export logs from the app over OTLP: `Serilog.Sinks.OpenTelemetry` 4.3.0 as a Serilog sink, or the OpenTelemetry logging provider with Serilog `writeToProviders`. | Yes, plus a hosting-contract change | Structured logs, trace-correlated, without the collector |
| 3 (optional, dev only) | A single-file `apphost.cs` that runs the project locally with `WithHttpHealthCheck("/health/ready")`. | None to the app; adds a dev-only file and the Aspire CLI | Resources page, health, console logs, restart, in local development only |

Do **not** adopt the ServiceDefaults template: it duplicates StreamKeepr's OpenTelemetry setup, maps `/health` and `/alive` only in Development, and adds service discovery and resilience the app doesn't need or already has.

Why phase 1 alone is worth it even with the Grafana overlay present: the dashboard is a single ~100 MiB container with a trace waterfall and live metric charts and no configuration files; the Grafana stack is the durable, alerting-capable store. Aspire describes the dashboard as "designed for development and short-term diagnostics rather than production telemetry retention" [S1]. Treat it as a viewer, not a backend.

## 3. Current state in the repository

- **Telemetry.** `src/StreamKeepr/Program.cs:66-150` adds OpenTelemetry tracing and metrics only when `Telemetry:Enabled=true`. It uses `AddOtlpExporter` per signal (not `UseOtlpExporter`), reads standard `OTEL_*` settings, filters `/health`, `/media`, `/_blazor` via `TelemetryPaths`, disables SignalR and Razor-components spans, and refuses to start if URL-query redaction is disabled. The resource is `service.name=streamkeepr` with `deployment.environment.name`. Packages are OpenTelemetry `1.21.0` (`StreamKeepr.csproj`).
- **Logging.** Serilog is the only pipeline (`Hosting/StreamKeeprLogging.cs:72-90`): `ClearProviders()`, `AddSerilog(... ReadFrom.Services(services) ...)`, a console sink and a compact-JSON file sink; `writeToProviders` is true only in the Testing environment. No OTLP log export.
- **Health.** `/health/live` (DVR check) and `/health/ready` (DVR, disk, library, record store), anonymous, excluded from HTTP metrics (`Program.cs:354-358`, `:513-521`).
- **Compose.** `compose.yaml` runs one service with `Telemetry__Enabled` defaulting to false. `compose.observability.yaml` (added 2026-11-23, **after** issue #235 was written on 2026-11-19) layers an OpenTelemetry Collector `0.165.0`, Tempo, Loki, Prometheus and Grafana. The collector (`observability/otel-collector.yaml`) receives OTLP/gRPC, tails the Serilog JSON files with `file_log`, and probes both health endpoints with `http_check` every 15 s.

So the app already emits everything the dashboard can show except OTLP logs, and the collector already turns logs and health into OTLP.

## 4. Aspire architecture and support matrix

### 4.1 Pieces

| Piece | What it is | Runs where |
|---|---|---|
| AppHost | A C# (or TypeScript, Go preview) program that declares resources and runs them through the Developer Control Plane (DCP). C# AppHosts can be a project or a single file `apphost.cs` with `#:package Aspire.Hosting.AppHost@…` directives [S10, S11]. | Developer machine. "The AppHost isn't a production runtime. It's a development-time orchestration tool" [S9]. |
| Dashboard | Blazor web UI plus OTLP gRPC/HTTP receivers, a telemetry HTTP API, and an optional gRPC client to a *resource service* [S2, S3]. | Launched by the AppHost, by `aspire dashboard run`, or as a container. |
| ServiceDefaults | A source template (not a package) that the app references and calls `AddServiceDefaults()` / `MapDefaultEndpoints()` [S12]. | Inside each app. |
| Hosting integrations | `Aspire.Hosting.*` packages used by the AppHost to model resources (Docker Compose, Kubernetes, Redis…). | AppHost only. |
| Client integrations | `Aspire.*` packages used by apps to register clients with health checks and telemetry. | App. StreamKeepr has no dependency that one would cover (SQLite via EF Core, Twitch HTTP). |
| Aspire CLI | `aspire new/run/start/publish/deploy/dashboard run/otel/agent mcp`. Also runnable as `npx -y @microsoft/aspire-cli` [S1, S13]. 17.0: "C# AppHosts also require the Aspire CLI bundle" (ASPIRE013) [S4]. | Developer machine or CI. |

### 4.2 Versions (NuGet and MCR, 2026-11-28)

| Item | Current | Published | Target frameworks |
|---|---|---|---|
| `Aspire.Hosting.AppHost`, `Aspire.Hosting`, `Aspire.Hosting.Docker`, `Aspire.Cli`, `Aspire.ProjectTemplates` | 17.0.0 | 2026-11-18 | `net10.0`, `net11.0` (13.6.x was `net8.0`/`net9.0`/`net10.0`) [S14] |
| Previous line | 13.6.5 | 2026-11-10 | `net8.0`, `net9.0`, `net10.0` |
| `Aspire.Dashboard` project | 17.0.0 | | `<TargetFramework>net11.0</TargetFramework>` [S15] |
| `Microsoft.Extensions.ServiceDiscovery` | 11.0.1 | 2026-11-21 | includes `net11.0` |
| ServiceDefaults template | 17.0.0 | | `Framework` choices `net10.0` (default) and `net11.0` [S12] |
| Dashboard image, stable | `mcr.microsoft.com/aspire/dashboard:17.0.0` (also `17`, `17.0`, `latest`; `-amd64`, `-arm64v8`) | | [S16] |
| Dashboard image, legacy repo | `mcr.microsoft.com/dotnet/aspire-dashboard`: 13.x only (latest 13.6.5); its `latest` stays on 13.x; 17+ is not published there [S1, S16] | | |

17.0 breaking changes that matter here: minimum .NET is 10; `Aspire.AppHost.Sdk` and `AddProject` are deprecated in favour of `Microsoft.NET.Sdk` AppHosts and path-based `AddDotnetProject`; required parameters reject empty values; the OTLP exporter's default maximum request size drops to 64 MiB (OpenTelemetry 1.18) [S4, S5]. 17.0 also makes **every** dashboard, including standalone ones, send Microsoft usage telemetry unless `ASPIRE_DASHBOARD_TELEMETRY_OPTOUT=true`; in 13.x this happened only under Visual Studio / C# Dev Kit [S8]. Application telemetry is never forwarded to Microsoft [S8].

### 4.3 Publish and deploy

`aspire publish` writes `docker-compose.yaml` plus `.env` into `aspire-output/`; `aspire deploy` also builds images and runs `docker compose up -d --remove-orphans`; `aspire destroy` removes containers, networks **and volumes** [S6]. So Aspire can now produce and run a production Compose deployment from an AppHost.

What that deployment's dashboard is, from source at `v17.0.0` [S17]:

- `CreateDashboard` adds the dashboard image pinned to the app's Aspire major.minor, sets `ASPIRE_DASHBOARD_TELEMETRY_OPTOUT=true`, and exposes ports 18888 (UI), 18889 (OTLP/gRPC), 18890 (OTLP/HTTP).
- `ConfigureOtlp` sets `OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_EXPORTER_OTLP_PROTOCOL` and `OTEL_SERVICE_NAME=<resource name>` on each resource. It sets **no** OTLP API key and **no** resource-service URL.

So the published dashboard is a standalone dashboard: telemetry only, OTLP unauthenticated by default, no health or console logs. Probes declared with `WithHttpProbe` are applied for Kubernetes, Azure Container Apps, App Service and Front Door; Docker Compose isn't in that list [S18]. For StreamKeepr, moving to an AppHost-generated Compose file would replace a hand-written, contract-owned `compose.yaml` (secrets, `stop_grace_period: 50s`, `init`, volume ownership, log rotation) with generated output, for no new observability. Not recommended.

## 5. ServiceDefaults versus StreamKeepr's existing setup

The 17.0.0 template's `Extensions.cs` [S12] does the following:

| ServiceDefaults does | StreamKeepr today | Conflict |
|---|---|---|
| `builder.Logging.AddOpenTelemetry(IncludeFormattedMessage, IncludeScopes)` | Serilog with `ClearProviders()`, `writeToProviders` false outside Testing | The OpenTelemetry logger provider would get **nothing**: Serilog doesn't forward to providers. It only works with `writeToProviders: true`, which StreamKeepr deliberately avoids (duplicate Mock console lines). |
| `AddOpenTelemetry().WithMetrics(AspNetCore, HttpClient, Runtime).WithTracing(source = ApplicationName, AspNetCore filtered on /health,/alive, HttpClient)` | Same instrumentations behind `Telemetry:Enabled`, plus path filter, URL rewrite, SignalR/Razor spans off, custom `StreamKeepr` source and meter, redaction guard | Duplicate registration; the template's filter doesn't know `/media`, `/_blazor`, `/health/live`; source name `StreamKeepr` vs the app's own. |
| `UseOtlpExporter()` when `OTEL_EXPORTER_OTLP_ENDPOINT` is set | `AddOtlpExporter` per signal with tuned timeouts | Per the exporter README, `UseOtlpExporter` "cannot be called in addition to signal-specific `AddOtlpExporter` methods" [S19]; doing both throws. |
| `AddHealthChecks().AddCheck("self", ["live"])` | Four tagged checks | Additive, harmless. |
| `MapDefaultEndpoints()`: `/health` and `/alive`, **only in Development** | `/health/live`, `/health/ready` in all environments, anonymous, metrics disabled | Different paths, and nothing mapped in Production. The Docker `HEALTHCHECK` and the collector probe the existing paths. |
| `AddServiceDiscovery()`, `ConfigureHttpClientDefaults(AddStandardResilienceHandler, AddServiceDiscovery)` | `AddOutboundHttpClients()` with `Microsoft.Extensions.Http.Resilience` 11.0.1 | Would add a second resilience handler to every client; service discovery has nothing to discover (one app, external Twitch hosts). |

Conclusion: ServiceDefaults is a starting template, not a requirement. Neither the dashboard nor an AppHost needs it; an AppHost only injects `OTEL_*` environment variables, which StreamKeepr already honours. Issue #235's "conflicts" claim is right in substance but overstated as a blocker: you simply don't use the template.

## 6. Dashboard features

### 6.1 Feature matrix by option

| Feature | Standalone overlay (phase 1) | + collector fan-out (2a) | + app OTLP logs (2b) | AppHost, dev only (3) |
|---|---|---|---|---|
| Traces (waterfall, span details, filters, multi-resource combine) [S3] | Yes | Yes | Yes | Yes |
| Metrics (instrument charts, dimensions, exemplars) [S3] | Yes | Yes | Yes | Yes |
| Structured logs (filter, trace link) [S3] | **No**: the app exports none | Yes, from Serilog JSON files via `file_log` (already parsed with trace/span IDs) | Yes, natively | Only with 2a or 2b; ServiceDefaults' provider gets nothing under Serilog (§5) |
| Resource health on the Resources page | No | No; `httpcheck_status` shows as a **metric** on resource `streamkeepr-healthcheck` | No | Yes, via `WithHttpHealthCheck` [S18] |
| Console logs (stdout) | No | No | No | Yes |
| Start/stop/restart, resource commands, terminals | No | No | No | Yes [S1, S20] |
| Overview summary (request rate, error rate, p95), resource graph | No: verified 2026-11-29 (§11a), the standalone UI has no Overview page | same | same | Yes |
| GenAI visualizer | N/A (no GenAI telemetry) | | | |
| Export/import telemetry `.zip`, pause, clear [S3] | Yes | Yes | Yes | Yes |
| Persistence (SQLite) | Opt-in `Run`/`Resume` | same | same | `Run` default |
| `aspire otel …` CLI and `aspire agent mcp` against the dashboard [S1, S7] | Yes, with `--dashboard-url` and an API key | Yes | Yes | Yes |

"In standalone mode, the dashboard doesn't provide process health, console output capture, or start/stop/restart controls through the resources UI. To enable those resource features, configure a resource service" [S1].

### 6.2 The resource service

The dashboard is a gRPC client of `aspire.v1.DashboardService` (`src/Aspire.Hosting/Dashboard/proto/dashboard_service.proto`): `GetApplicationInformation`, `WatchResources`, `WatchResourceConsoleLogs`, `ExecuteResourceCommand`, `WatchInteractions`, `UploadFile`, `AttachTerminal`, `WatchTerminals`, `CloseTerminal` [S21]. It's configured with `Dashboard:ResourceServiceClient:Url` / `ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL` and `AuthMode` (`ApiKey`, `Certificate`, `Unsecured`) [S2]. The AppHost sets these when it launches the dashboard [S22].

Could StreamKeepr provide one itself (for example, report its own health checks as a resource)? Technically the proto is public and the client is configurable. **UNKNOWN** whether Microsoft supports third-party implementations or keeps the proto stable: the proto carries a `min_dashboard_version` field and lives in `Aspire.Hosting`, which suggests it's versioned with the AppHost, and I found no documentation of it as a public contract. Verify by asking on `microsoft/aspire` before building one. Not recommended: it would be a new gRPC endpoint in the app for a cosmetic gain over the collector's health metric.

### 6.3 Endpoints and ports

| Endpoint | Container port | Default when run by the CLI | Notes |
|---|---|---|---|
| UI (`ASPNETCORE_URLS`) | 18888 | `http://localhost:18888` | HTTP in standalone; HTTPS only when an AppHost launches it [S2] |
| OTLP/gRPC (`ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL`) | 18889 | `http://localhost:4317` | |
| OTLP/HTTP (`ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL`) | 18890 | `http://localhost:4318` | `http/protobuf` and `http/json` |
| Telemetry API `/api/telemetry/*` | same as UI | | Documentation conflicts: the configuration reference says it's "enabled by default and secured with API key authentication" with an auto-generated key [S2]; the security page says it is "disabled by default" [S7]. **UNKNOWN**; set `ASPIRE_DASHBOARD_API_DISABLED=true` explicitly unless MCP/CLI access is wanted. |

In Compose, the app would export to `http://aspire-dashboard:18889` (gRPC, matching the current `OTEL_EXPORTER_OTLP_PROTOCOL=grpc`).

### 6.4 CORS for browser telemetry

`Dashboard:Otlp:Cors:AllowedOrigins` and `AllowedHeaders` allow browser apps to POST OTLP/HTTP to the dashboard [S2, S23]. StreamKeepr has no browser OpenTelemetry SDK, and Blazor Server work happens on the server, so this isn't needed. Enabling it would also expose the OTLP/HTTP port to browsers on the LAN.

### 6.5 Storage, limits, footprint

- Storage is SQLite in every mode. `None` (standalone default) uses a temp database deleted on clean shutdown; `Run` keeps up to 10 unpinned runs; `Resume` reuses one database across restarts [S24]. The container needs a volume at `/home/app` (non-root user) plus `ASPIRE_DASHBOARD_APPLICATION_NAME`, `ASPIRE_DASHBOARD_DATA_DIRECTORY`, `ASPIRE_DASHBOARD_PERSISTENCE_MODE` [S1].
- Retention is count-based: 100,000 structured logs, 100,000 traces (both shared across resources), 50,000 metric points per dimension, 100,000 console lines, 128 attributes, 10,000 resources [S2, S24]. These aren't disk quotas; the database never shrinks (no `VACUUM`) [S24]. Persisted data has no encryption or database authentication; the security boundary is the file system [S7, S24].
- The Aspire telemetry page still says the dashboard stores telemetry "in memory" [S25]; the persistence page and configuration reference (SQLite) are more specific and newer. Treat SQLite as correct.
- Memory: 74–87 MiB idle on 17.0.0 (§11a; 13.6.5 measured about 111 MiB). Aspire documents no figure. A day-old `Resume` dashboard has not been measured.

## 7. Logs over OTLP

Three routes, in order of how little they change the app.

1. **Collector fan-out (no app change).** The collector already turns the Serilog compact-JSON files into OTLP logs with severity, body = message template, trace and span IDs, and `service.name=streamkeepr` (`observability/otel-collector.yaml:26-74`). Adding a second exporter (`otlp_grpc` with `endpoint: aspire-dashboard:18889`, `tls.insecure: true`, and `headers: {x-otlp-api-key: …}`; `headers` is a standard `configgrpc` option [S26]) to the `traces`, `metrics`, `metrics/health` and `logs` pipelines sends everything to both backends. Cost: it requires the whole Grafana overlay, and a dashboard that's down makes the collector retry and log export errors for that exporter. **UNKNOWN**: whether the dashboard renders the message-template body well (it shows the template, not the rendered message, unless the collector renders it). Verify in a prototype.
2. **`Serilog.Sinks.OpenTelemetry` 4.3.0** (published 2026-11-26). Assets: `net462`, `net471`, `net6.0`, `net8.0`, `net9.0`, `netstandard2.0`; **no `net11.0` asset**, so a `net11.0` app uses the `net9.0` build, which NuGet allows. Depends on `Google.Protobuf` 3.30.1, `Grpc.Net.Client` 2.71.0, `Serilog` 4.2.0 [S27]. It reads `OTEL_EXPORTER_OTLP_ENDPOINT`, `_PROTOCOL`, `_HEADERS`, `_COMPRESSION`, `OTEL_RESOURCE_ATTRIBUTES` and `OTEL_SERVICE_NAME`, and these **override** code settings unless `ignoreEnvironment: true` [S28]. It sends `TraceId`/`SpanId` from `Activity.Current` and the message template as `message_template.text` [S28]. This is the natural fit for a Serilog-only app: one more sink, gated on `Telemetry:Enabled`. Because StreamKeepr calls `ReadFrom.Services(services)`, the sink could also be registered in DI. Note the README misspells the variable prefix as `OTEL_OTLP_EXPORTER_*`; the source uses `OTEL_EXPORTER_OTLP_*` [S28].
3. **OpenTelemetry logging provider.** `OpenTelemetry.Extensions.Hosting` 1.21.0 (`net11.0` asset) with `builder.Logging.AddOpenTelemetry(...)` and `AddOtlpExporter`, the same path as ServiceDefaults. Under Serilog it receives events only if `AddSerilog(..., writeToProviders: true)`, whose documentation says that by default "Serilog does not write events to `ILoggerProvider`s registered through the Microsoft.Extensions.Logging API" [S29]. Turning it on outside Testing reverses a deliberate decision in `StreamKeeprLogging.cs` and still needs the OpenTelemetry exporter per signal (the app can't switch to `UseOtlpExporter` without dropping its per-signal options) [S19].

Any of routes 2 and 3 is the "runtime contract change" issue #235 mentions: `docs/hosting-contract.md` §8 and `observability/README.md` both say Serilog is the only logging pipeline with no OTLP log export, deferred to #197. Route 2 also adds two dependencies (`Grpc.Net.Client`, `Google.Protobuf`), which `AGENTS.md` treats as a high-impact decision.

## 8. Security for a home server

- **UI.** Keep the default `BrowserToken`. The token is printed to the container log on each start [S1]; to keep it stable, set `Dashboard__Frontend__BrowserToken` from a Compose secret via `ASPIRE_DASHBOARD_FILE_CONFIG_DIRECTORY=/run/secrets` (key-per-file configuration [S2]). `OpenIdConnect` needs an identity provider the home server doesn't have. Publish the port as `127.0.0.1:18888:18888`, matching Grafana's and Prometheus's loopback binding, and reach it by SSH tunnel; or front it with the existing HTTPS reverse proxy and set `Dashboard:Frontend:PublicUrl` and `ASPIRE_DASHBOARD_FORWARDEDHEADERS_ENABLED=true` [S2, S17].
- **OTLP.** Standalone defaults to **unsecured** OTLP [S7]. Don't publish 18889/18890 to the host at all; on the Compose network only the app (or collector) can reach them. Also set `Dashboard__Otlp__AuthMode=ApiKey` with a ≥128-bit `Dashboard__Otlp__PrimaryApiKey` from a secret, and give the app `OTEL_EXPORTER_OTLP_HEADERS=x-otlp-api-key=<key>` [S2, S7]. The OpenTelemetry .NET exporter reads its `OTEL_*` keys through `IConfiguration` [S19], and `Program.cs` adds `/run/secrets` with `AddKeyPerFile`, so a secret file named `OTEL_EXPORTER_OTLP_HEADERS` reaches the exporter without putting the key in the environment. Verified 2026-11-29 for traces, metrics and logs (§11a).
- **Telemetry API.** Disable it (`ASPIRE_DASHBOARD_API_DISABLED=true`) unless `aspire otel` or MCP access is wanted, because the docs disagree on its default (§6.3).
- **Microsoft usage telemetry.** Set `ASPIRE_DASHBOARD_TELEMETRY_OPTOUT=true`. Since 17.0 the standalone container reports usage, a hashed MAC address and a persisted device ID by default [S8].
- **Unsecured mode** (`ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS=true`) turns off UI, OTLP and API auth together. Anyone who can reach the port reads all telemetry; any sender can inject or spoof `service.name` data or flood it; and without the host-scoped auth cookie the UI is open to DNS rebinding unless `AllowedHosts` is restricted [S7]. Don't use it on the home server, even on loopback, because other local processes and browser pages could reach it.
- **Data at rest.** A persisted database holds whatever the app exports. StreamKeepr already keeps tokens, OAuth values and channel identifiers out of telemetry (`docs/research/opentelemetry.md` §5), which also protects the dashboard. Restrict the volume like the other telemetry volumes.

## 9. What changes in the app

- **Phase 1:** none. Only Compose environment: `Telemetry__Enabled=true`, `OTEL_EXPORTER_OTLP_ENDPOINT=http://aspire-dashboard:18889`, `OTEL_EXPORTER_OTLP_PROTOCOL=grpc`, and the headers secret. A new overlay file, its README section, and a hosting-contract paragraph next to the existing `compose.observability.yaml` one.
- **Phase 2a:** none in the app; one exporter and four pipeline edits in `observability/otel-collector.yaml`, and a decision about how the two overlays combine (the dashboard overlay must not also redirect the app away from the collector).
- **Phase 2b:** one sink or provider, a dependency approval, and edits to the hosting contract and `observability/README.md` (and probably removing the file-tail path for logs if OTLP replaces it).
- **Phase 3:** none in the app; a dev-only `apphost.cs` outside `src/StreamKeepr`, requiring the Aspire 17 CLI and .NET 10+ SDK. **Verified 2026-11-29 (#369)**: it does not. The AppHost injects `OTEL_SERVICE_NAME=<resource name>`; with `OTEL_SERVICE_NAME=impostor` and `OTEL_RESOURCE_ATTRIBUTES=probe=seen` in the environment, the host's tracer and meter providers reported `service.name=streamkeepr` while `probe=seen` was present, so the environment detectors ran and the explicit `AddService("streamkeepr")` still won. Logs withhold both variables from the Serilog sink (`OtlpLogExportTests`). `dev/apphost.cs` also names its resource `streamkeepr`, so the injected value matches anyway. The `Mock` environment forces `Telemetry:Enabled=false`, so a Mock run under the AppHost exports no telemetry.

## 10. Corrections to issue #235

| Issue claim | Status | Corrected fact | Source |
|---|---|---|---|
| Use `mcr.microsoft.com/aspire/dashboard:13.6.5` | Outdated | Current is **17.0.0** (2026-11-18), tags `17.0.0`, `17.0`, `17`, `latest`, amd64 and arm64v8. 13.6.5 is the last 13.x and is still published in both repositories for servicing, but 17.x is only in `mcr.microsoft.com/aspire/dashboard`. | [S1, S16] |
| "No code change and no new package or project" | Still true for traces and metrics | Unchanged. Add `ASPIRE_DASHBOARD_TELEMETRY_OPTOUT=true`: from 17.0 the standalone dashboard sends Microsoft usage telemetry by default, which 13.6.5 did not. | [S8] |
| "The AppHost is a local dev orchestrator, so it wouldn't cover the containerized recorder" | Partly outdated | The AppHost is still not a production runtime, but `aspire publish`/`deploy` now generates and runs a Docker Compose deployment. Its dashboard is telemetry-only, so it still gives no health or console logs in production. | [S6, S9, S17] |
| "It needs the Aspire CLI" | True, and stricter | In 17.0 C# AppHosts require the Aspire CLI bundle (ASPIRE013); `Aspire.AppHost.Sdk` is deprecated (ASPIRE012) in favour of `Microsoft.NET.Sdk` AppHosts or a single-file `apphost.cs`. The standalone container needs no CLI. | [S4, S11] |
| "Its ServiceDefaults template conflicts with the existing OpenTelemetry, Serilog and health setup" | True but not a blocker | ServiceDefaults is an optional source template; neither the dashboard nor an AppHost requires it. Concrete conflicts are listed in §5 (`UseOtlpExporter` vs `AddOtlpExporter`, Development-only `/health`+`/alive`, logging provider starved by Serilog). | [S12, S19] |
| "Logs don't appear because the app doesn't export them over OTLP" | True | Since 2026-11-23 the collector in `compose.observability.yaml` already converts the Serilog files to OTLP logs, so logs can reach the dashboard without an app change by adding an exporter to the collector. | repo, [S26] |
| "Health and console-log pages need an AppHost" | True, made precise | They need a resource service (`aspire.v1.DashboardService`), and the AppHost is the only documented implementation. Start/stop/restart, resource commands and terminals need it too. | [S1, S2, S21] |
| "Health checks weren't traced" | Still true | The app's own `TelemetryPaths` filter excludes `/health`; unrelated to the dashboard version. | repo |
| "The idle dashboard used about 111 MiB" | Unverified on 17.0 | Measured on 13.6.5; 17.0 adds SQLite storage and a new UI. **UNKNOWN** until re-measured. | — |
| Open question: "Persisting dashboard data" | Answered | SQLite persistence: `None` (standalone default), `Run`, `Resume`; container needs a volume at `/home/app` and three environment variables. Count-based limits, no disk quota, no encryption. | [S1, S24] |
| Open question: "OTLP API-key auth" | Answered | `Dashboard:Otlp:AuthMode=ApiKey` + `PrimaryApiKey`; senders send `x-otlp-api-key`, settable with `OTEL_EXPORTER_OTLP_HEADERS` (app) or `headers` (collector). | [S2, S7, S26] |
| Open question: "Where the UI listens" | Recommendation | `127.0.0.1` with an SSH tunnel, or behind the HTTPS proxy with `PublicUrl` and forwarded headers. Never anonymous. | [S2, S7] |
| (Implicit) the dashboard is in-memory | Outdated | Telemetry is stored in SQLite in all modes; one Aspire page still says "in memory". | [S24, S25] |

## 11. Open questions / owner decisions

1. Phase 1 alone, or phase 1 plus collector fan-out (2a)? 2a gives logs and health metrics with no app change but only when the Grafana overlay also runs.
2. OTLP log export from the app (#197, 2b): `Serilog.Sinks.OpenTelemetry` (new gRPC/Protobuf dependencies, no `net11.0` asset) or the OpenTelemetry provider with `writeToProviders` (reverses a logging decision)? Both change the hosting contract.
3. Persistence: `None` (simplest, lost on restart) or `Resume` on a volume (survives restarts; needs disk monitoring because the database never shrinks)?
4. UI access: loopback plus SSH tunnel, or reverse proxy?
5. Is a dev-only `apphost.cs` (phase 3) worth adding the Aspire CLI to the dev toolchain? Decided yes in triage on 2026-11-29; added in #369 as `dev/apphost.cs`.
6. Verify in a prototype: 17.0.0 idle memory; the Overview summary without a resource service; the telemetry API default; the key-per-file headers secret; how the dashboard shows message-template log bodies from the collector.

## 11a. Verified in the #235 prototype (2026-11-29)

`compose.aspire.yaml` was run on Docker Desktop (arm64) with the app built from this checkout, dummy Twitch credentials, and a throwaway Caddy proxy with an internal CA. These answer the §11 item 6 questions and the issue's prototype list:

- **Idle memory on 17.0.0:** 74 MiB just after start and 87 MiB after a few minutes with one app sending, measured with `docker stats`. The overlay sets `mem_limit: 384m`.
- **Overview page:** none without a resource service. The 17.0 standalone UI has only Structured logs, Traces and Metrics, and its home link redirects to Structured logs.
- **Usage telemetry and telemetry API:** `ASPIRE_DASHBOARD_TELEMETRY_OPTOUT=true` is set; sampling the container's TCP connections for a minute after a restart showed only peers on the Compose network. `ASPIRE_DASHBOARD_API_DISABLED=true` makes `/api/telemetry/traces` return 404. The image also sets `DOTNET_DASHBOARD_MCP_ENDPOINT_URL=http://+:18891`, but nothing listens there.
- **Key-per-file headers:** a secret mounted at `/run/secrets/OTEL_EXPORTER_OTLP_HEADERS` containing `x-otlp-api-key=<key>` reaches all three exporters (traces, metrics, and the Serilog OTLP sink for logs) through `AddKeyPerFile`; traces, the 11 `StreamKeepr` instruments and structured logs all arrived. The dashboard needs the bare key, so one file cannot serve both; the overlay uses two files written from one value. OTLP without the header, or with a wrong key, gets 401 on both 18889 (gRPC) and 18890 (HTTP). Neither the key nor the token appeared in `docker compose config`, `docker inspect`, or the app's container log.
- **Browser token:** a key-per-file secret `Dashboard__Frontend__BrowserToken` (trailing newline trimmed) works and survives restarts. The dashboard logs the full login URL, token included, at `Information` from `Aspire.Dashboard.DashboardWebApplication`; the overlay sets that category to `Warning`.
- **Reverse proxy:** `ASPIRE_DASHBOARD_FORWARDEDHEADERS_ENABLED=true` alone is not enough behind TLS. Sign-in sets the HTTPS-named auth cookie, but `WebApplication` runs authentication before the dashboard's own `UseForwardedHeaders()`, so later requests look for the plain-HTTP cookie name and redirect to the login page. Adding ASP.NET Core's `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`, which applies `X-Forwarded-Proto` ahead of the pipeline, fixes it: login, every page, Blazor negotiate and the WebSocket upgrade (101) all worked through the proxy.
- **Persistence:** `Resume` on a named volume at `/home/app` needs no init container (the image owns `/home/app` as 1654). Logs and the sign-in cookie survived a container recreate.
- **Not run:** a real browser through a trusted-certificate proxy (the proxy check used curl), and the collector's message-template log bodies (that is #368).

## 11b. Verified in the #368 prototype (2026-11-29)

The four-file stack (`compose.yaml`, both overlays, `compose.aspire-observability.yaml`) was run on Docker Desktop (arm64) with collector 0.165.0 and dashboard 17.0.0:

- **Collector to dashboard over OTLP/gRPC fails to start.** `bearertokenauth` on `otlp_grpc` stops the collector with "the credentials require transport level security", because the dashboard's 18889 is plain HTTP/2. The fan-out uses `otlp_http` to 18890 instead.
- **The dashboard rejects gzipped OTLP/HTTP.** The exporter's default `gzip` body made the dashboard throw `InvalidProtocolBufferException` and answer 500, so the exporter sets `compression: none`.
- **`${file:...}` keeps the trailing newline** of the key file (`print-config` shows `"<key>\n"`), which is why the key goes through `bearertokenauth` and its `filename`.
- **Both backends receive everything:** the dashboard listed `streamkeepr` and `streamkeepr-healthcheck`, structured logs, traces, the 11 `StreamKeepr` instruments and `httpcheck.status`/`httpcheck.duration`. Tempo, Loki and Prometheus (`streamkeepr_*`, `httpcheck_status`) had the same data.
- **Dashboard stopped:** the app stayed healthy; only `otlp_http/aspire` logged retries; Loki, Tempo and Prometheus kept getting fresh data.
- **Linux permissions** (checked on a Docker volume, since Docker Desktop maps bind-mount ownership): a 1654-owned key file at mode 440 is readable by UID 10001 with supplementary group 1654 and not without it.
- **Not checked:** how the dashboard renders message-template log bodies arriving through the collector (the entries arrived; their bodies were not inspected).

## 12. Sources

All fetched 2026-11-28.

### Aspire documentation (aspire.dev)

- S1. Standalone dashboard: https://aspire.dev/dashboard/standalone/
- S2. Dashboard configuration reference: https://aspire.dev/dashboard/configuration/
- S3. Explore the dashboard: https://aspire.dev/dashboard/explore/ ; overview: https://aspire.dev/dashboard/overview/
- S4. What's new in Aspire 17.0 (breaking changes): https://aspire.dev/whats-new/aspire-17/
- S5. Aspire 17.0.0 release notes: https://github.com/microsoft/aspire/releases/tag/v17.0.0
- S6. Deploy to Docker Compose: https://aspire.dev/deployment/docker-compose/ ; Docker integration: https://aspire.dev/integrations/compute/docker/
- S7. Dashboard security considerations: https://aspire.dev/dashboard/security-considerations/
- S8. Microsoft-collected dashboard telemetry: https://aspire.dev/dashboard/microsoft-collected-dashboard-telemetry/
- S9. Architecture overview (AppHost isn't a production runtime): https://aspire.dev/architecture/overview/
- S10. AppHost overview: https://aspire.dev/get-started/app-host/
- S11. Single-file AppHost template: https://github.com/microsoft/aspire/blob/v17.0.0/src/Aspire.ProjectTemplates/templates/aspire-apphost-singlefile/apphost.cs
- S13. `aspire dashboard run`: https://aspire.dev/reference/cli/commands/aspire-dashboard-run/ ; CLI overview: https://aspire.dev/reference/cli/overview/
- S18. Health checks (AppHost checks, `WithHttpHealthCheck`, `WithHttpProbe` targets): https://aspire.dev/fundamentals/health-checks/
- S20. Dashboard terminals: https://aspire.dev/dashboard/terminals/ ; AI coding agents and MCP: https://aspire.dev/dashboard/ai-coding-agents/
- S23. Browser telemetry: https://aspire.dev/dashboard/enable-browser-telemetry/
- S24. Data persistence: https://aspire.dev/dashboard/data-persistence/
- S25. OpenTelemetry in Aspire: https://aspire.dev/fundamentals/telemetry/
- Prerequisites (.NET 10 SDK for C# AppHosts): https://aspire.dev/get-started/prerequisites/

### Aspire source (microsoft/aspire @ v17.0.0)

- S12. ServiceDefaults template `Extensions.cs`, `.csproj`, `template.json`: https://github.com/microsoft/aspire/tree/v17.0.0/src/Aspire.ProjectTemplates/templates/aspire-servicedefaults ; service defaults docs: https://aspire.dev/get-started/csharp-service-defaults/
- S15. `Aspire.Dashboard.csproj`: https://github.com/microsoft/aspire/blob/v17.0.0/src/Aspire.Dashboard/Aspire.Dashboard.csproj
- S17. Compose dashboard and OTLP wiring: https://github.com/microsoft/aspire/blob/v17.0.0/src/Aspire.Hosting.Docker/DockerComposeAspireDashboardResourceBuilderExtensions.cs ; https://github.com/microsoft/aspire/blob/v17.0.0/src/Aspire.Hosting.Docker/DockerComposeEnvironmentResource.cs
- S21. Resource service proto: https://github.com/microsoft/aspire/blob/v17.0.0/src/Aspire.Hosting/Dashboard/proto/dashboard_service.proto
- S22. AppHost dashboard environment wiring: https://github.com/microsoft/aspire/blob/v17.0.0/src/Aspire.Hosting/Dashboard/DashboardEventHandlers.cs

### Registries

- S14. NuGet registration and flat container: https://api.nuget.org/v3/registration5-gz-semver2/aspire.hosting.apphost/index.json ; https://api.nuget.org/v3-flatcontainer/aspire.hosting.apphost/17.0.0/aspire.hosting.apphost.nuspec ; https://api.nuget.org/v3-flatcontainer/microsoft.extensions.servicediscovery/index.json
- S16. MCR tags: https://mcr.microsoft.com/v2/aspire/dashboard/tags/list ; https://mcr.microsoft.com/v2/dotnet/aspire-dashboard/tags/list
- S27. `Serilog.Sinks.OpenTelemetry` 4.3.0 nuspec: https://api.nuget.org/v3-flatcontainer/serilog.sinks.opentelemetry/4.3.0/serilog.sinks.opentelemetry.nuspec ; `Serilog.AspNetCore` 11.0.0 and `OpenTelemetry.Exporter.OpenTelemetryProtocol` 1.21.0 nuspecs (both include `net11.0`)

### OpenTelemetry

- S19. OTLP exporter README (`UseOtlpExporter` rules, `IConfiguration`, env vars) at `core-1.21.0`: https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.21.0/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/README.md
- S26. Collector gRPC client `headers`: https://github.com/open-telemetry/opentelemetry-collector/blob/main/config/configgrpc/README.md ; OTLP gRPC exporter: https://github.com/open-telemetry/opentelemetry-collector/tree/main/exporter/otlpexporter

### Serilog

- S28. `Serilog.Sinks.OpenTelemetry` README and `OpenTelemetryEnvironment.cs`: https://github.com/serilog/serilog-sinks-opentelemetry
- S29. `AddSerilog(writeToProviders)` documentation: https://github.com/serilog/serilog-extensions-hosting/blob/dev/src/Serilog.Extensions.Hosting/SerilogServiceCollectionExtensions.cs
