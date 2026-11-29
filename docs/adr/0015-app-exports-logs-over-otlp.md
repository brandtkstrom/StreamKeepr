# The app exports its logs over OTLP

## Status

Accepted (2026-11-29, triage of #235). Amends `docs/hosting-contract.md` §8 ("no OTLP log export") once implemented.

## Context

Traces and metrics already leave the app over OTLP when `Telemetry:Enabled` is on, but logs only reach a backend when the Grafana overlay's collector tails the compact-JSON Serilog files. That ties structured logs to the whole Grafana stack, so the standalone Aspire dashboard (#235) would show none.

## Decision

- When `Telemetry:Enabled` is on, the app exports logs over OTLP through `Serilog.Sinks.OpenTelemetry` (one more Serilog sink), using the same `OTEL_EXPORTER_OTLP_*` settings as traces and metrics. Serilog stays the only logging pipeline.
- The Grafana overlay feeds Loki from these OTLP logs. Its collector no longer tails the JSON files, so each log line reaches Loki once.
- The default Serilog file sink stays: logs remain on disk whether or not a collector or dashboard is reachable.

## Considered Options

- **OpenTelemetry logging provider with `writeToProviders: true`.** Rejected: it reverses the deliberate `writeToProviders`-only-in-Testing choice in `StreamKeeprLogging.cs` and brings back duplicate Mock console lines.
- **Collector-only route (keep tailing files).** Rejected: logs would reach the dashboard only when the full Grafana stack runs.

## Consequences

- New dependency with gRPC/Protobuf transitive packages and no `net11.0` asset (the `net9.0` build is used).
- Exported logs carry the same properties as the console and file sinks, channel and admin logins included (owner decision, 2026-11-29). Traces and metrics still carry no logins; tokens, OAuth codes and chat text are never logged.
- Log events emitted before the sink is built, or while the endpoint is down, reach OTLP backends late or not at all; the file sink is the record of last resort.
