#!/usr/bin/env bash
# Builds and exercises the Compose deployment against the hosting contract.
#
# Production phase: contract, health, non-root UID, the recordings and data
# volumes, the owner-only record store, secrets, logging, clean stop with a
# checkpointed write-ahead log, and restart. Mock phase: a real growing
# recording through the committed fake Streamlink, stop-mid-recording
# finalization, cookie continuity, a seeded deep link, and a
# per-process record store that a clean stop deletes.
#
# Everything is isolated: a temporary secrets directory, a unique project,
# container and image name, and a disposable volume. It never touches an
# operator's stack, recordings, or secrets.
set -euo pipefail

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd -- "$script_dir/.." && pwd)"
mock_override="$repo_root/scripts/compose-smoke.mock.yaml"

project="streamkeepr-smoke-$$"
suffix="$$"
port="${COMPOSE_SMOKE_PORT:-18080}"
container="streamkeepr-smoke-${suffix}"
image="streamkeepr-smoke:${suffix}"
temp_dir="$(mktemp -d "${TMPDIR:-/tmp}/streamkeepr-compose-smoke.XXXXXX")"
base_compose=(docker compose --project-name "$project" --file "$repo_root/compose.yaml")
mock_compose=(docker compose --project-name "$project" --file "$repo_root/compose.yaml" --file "$mock_override")
compose=("${base_compose[@]}")

fail() {
    echo "::error::$*" >&2
    "${compose[@]}" ps >&2 || true
    "${compose[@]}" logs --no-color --tail 200 >&2 || true
    exit 1
}

cleanup() {
    if [ "${COMPOSE_SMOKE_KEEP:-0}" = "1" ]; then
        echo "Keeping project $project, container $container, image $image, and $temp_dir"
        return
    fi

    # Both compose commands carry the unique smoke project name, so this cannot
    # touch an operator's real stack.
    "${base_compose[@]}" down --volumes --remove-orphans >/dev/null 2>&1 || true
    "${mock_compose[@]}" down --volumes --remove-orphans >/dev/null 2>&1 || true
    docker image rm --force "$image" >/dev/null 2>&1 || true
    rm -rf "$temp_dir"
}
trap cleanup EXIT

if ! docker info >/dev/null 2>&1; then
    echo "Docker is unavailable; the Compose smoke test needs a running daemon." >&2
    exit 1
fi

# These are the only values the smoke run overrides. The base file keeps the
# production defaults; validate those before applying the isolated values.
unset STREAMKEEP_IMAGE STREAMKEEP_CONTAINER_NAME STREAMKEEP_PORT
export STREAMKEEP_SECRETS_DIR="$temp_dir/secrets"

mkdir -p "$STREAMKEEP_SECRETS_DIR"
printf '%s\n' 'dummy-client-id' > "$STREAMKEEP_SECRETS_DIR/twitch_client_id.txt"
printf '%s\n' 'dummy-client-secret' > "$STREAMKEEP_SECRETS_DIR/twitch_client_secret.txt"
chmod 600 "$STREAMKEEP_SECRETS_DIR"/*.txt

echo "Validating docker compose config against the hosting contract"
config_json="$("${compose[@]}" config --format json)"
printf '%s' "$config_json" | python3 -c '
import json
import sys

config = json.load(sys.stdin)
service = config["services"]["stream-keepr"]
errors = []


def check(condition, message):
    if not condition:
        errors.append(message)


check(service.get("image") == "stream-keepr:latest", "image must default to stream-keepr:latest")
check(service.get("container_name") == "stream-keepr", "container_name must be stream-keepr")
check(service.get("restart") == "unless-stopped", "restart must be unless-stopped")
check(service.get("init") is True, "init must be true")
check(str(service.get("stop_grace_period")) == "50s", "stop_grace_period must be 50s")

ports = service.get("ports", [])
check(
    any(
        str(entry.get("target")) == "8080"
        and str(entry.get("published")) == "8080"
        and entry.get("protocol") == "tcp"
        for entry in ports
    ),
    "ports must publish plain HTTP 8080:8080",
)
check("healthcheck" not in service, "Compose must inherit the image healthcheck")

environment = service.get("environment", {})
check(environment.get("ASPNETCORE_ENVIRONMENT") == "Production", "ASPNETCORE_ENVIRONMENT must be Production")
check(environment.get("Storage__RecordingsRoot") == "/recordings", "Storage__RecordingsRoot must be /recordings")
check(environment.get("Storage__DatabasePath") == "/data/streamkeepr.db", "Storage__DatabasePath must be /data/streamkeepr.db")
check("TZ" in environment, "TZ must be set")

service_secrets = {entry.get("source") for entry in service.get("secrets", [])}
check("Twitch__ClientId" in service_secrets, "Twitch__ClientId secret must be mounted")
check("Twitch__ClientSecret" in service_secrets, "Twitch__ClientSecret secret must be mounted")

volumes = service.get("volumes", [])
check(
    any(
        entry.get("type") == "volume"
        and entry.get("source") == "recordings"
        and entry.get("target") == "/recordings"
        for entry in volumes
    ),
    "recordings volume must mount at /recordings",
)
check(
    any(
        entry.get("type") == "volume"
        and entry.get("source") == "data"
        and entry.get("target") == "/data"
        for entry in volumes
    ),
    "data volume must mount at /data",
)
check({"recordings", "data"} <= set(config.get("volumes", {})), "recordings and data must be named volumes")

logging = service.get("logging", {})
check(logging.get("driver") == "json-file", "logging must use json-file")
log_options = logging.get("options", {})
check(str(log_options.get("max-size")) == "10m", "log max-size must be 10m")
check(str(log_options.get("max-file")) == "5", "log max-file must be 5")

top_level_secrets = config.get("secrets", {})
check("Twitch__ClientId" in top_level_secrets, "Twitch__ClientId must have a file source")
check("Twitch__ClientSecret" in top_level_secrets, "Twitch__ClientSecret must have a file source")

if errors:
    print("Compose contract check failed:", file=sys.stderr)
    for error in errors:
        print(f"  - {error}", file=sys.stderr)
    sys.exit(1)

print("Compose contract check passed")
'

# The Aspire dashboard overlay (compose.aspire.yaml) is checked as configuration
# only; nothing here pulls or runs the dashboard. Its secrets get unique dummy
# values so the check can prove none of them reaches the rendered config.
aspire_otlp_key="smoke-otlp-key-$$-$RANDOM"
aspire_browser_token="smoke-browser-token-$$-$RANDOM"
printf '%s\n' "$aspire_browser_token" > "$STREAMKEEP_SECRETS_DIR/aspire_dashboard_browser_token.txt"
printf '%s\n' "$aspire_otlp_key" > "$STREAMKEEP_SECRETS_DIR/aspire_dashboard_otlp_api_key.txt"
printf 'x-otlp-api-key=%s\n' "$aspire_otlp_key" > "$STREAMKEEP_SECRETS_DIR/aspire_dashboard_otlp_headers.txt"
chmod 600 "$STREAMKEEP_SECRETS_DIR"/*.txt
aspire_compose=("${base_compose[@]}" --file "$repo_root/compose.aspire.yaml")

check_aspire_config() {
    local expected_bind="$1"
    local config_json
    config_json="$("${aspire_compose[@]}" config --format json)" \
        || fail "docker compose config failed for compose.aspire.yaml"
    if [[ "$config_json" == *"$aspire_otlp_key"* || "$config_json" == *"$aspire_browser_token"* ]]; then
        fail "a dashboard secret value appears in docker compose config output"
    fi
    printf '%s' "$config_json" | python3 -c '
import json
import sys

config = json.load(sys.stdin)
expected_bind = sys.argv[1]
errors = []


def check(condition, message):
    if not condition:
        errors.append(message)


services = config["services"]
app = services["stream-keepr"]
dashboard = services.get("aspire-dashboard", {})
check(bool(dashboard), "the overlay must add an aspire-dashboard service")

check(dashboard.get("image") == "mcr.microsoft.com/aspire/dashboard:17.0.0", "dashboard image must be pinned to 17.0.0")
check(dashboard.get("restart") == "unless-stopped", "dashboard restart must be unless-stopped")
check("mem_limit" in dashboard, "dashboard must have a mem_limit")

ports = dashboard.get("ports", [])
check(
    [(p.get("host_ip"), str(p.get("target"))) for p in ports] == [(expected_bind, "18888")],
    f"dashboard must publish only the UI (18888) on {expected_bind}, got {ports}",
)
check(not dashboard.get("expose"), "dashboard must not expose extra ports")

env = dashboard.get("environment", {})
expected_env = {
    "ASPIRE_DASHBOARD_TELEMETRY_OPTOUT": "true",
    "ASPIRE_DASHBOARD_API_DISABLED": "true",
    "ASPIRE_DASHBOARD_FORWARDEDHEADERS_ENABLED": "true",
    "ASPNETCORE_FORWARDEDHEADERS_ENABLED": "true",
    "Dashboard__Frontend__AuthMode": "BrowserToken",
    "Dashboard__Otlp__AuthMode": "ApiKey",
    "ASPIRE_DASHBOARD_FILE_CONFIG_DIRECTORY": "/run/secrets",
    "ASPIRE_DASHBOARD_PERSISTENCE_MODE": "Resume",
    # The startup banner prints the login URL with the token in it.
    "Logging__LogLevel__Aspire.Dashboard.DashboardWebApplication": "Warning",
}
for name, value in expected_env.items():
    check(env.get(name) == value, f"dashboard {name} must be {value}, got {env.get(name)!r}")
check(env.get("ASPIRE_DASHBOARD_DATA_DIRECTORY", "").startswith("/home/app/"), "dashboard data must live under /home/app")
check(bool(env.get("ASPIRE_DASHBOARD_APPLICATION_NAME")), "dashboard application name must be set")
check(bool(env.get("Dashboard__Frontend__PublicUrl")), "dashboard public URL must be set")
check("ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS" not in env, "dashboard must never allow anonymous access")
for name in env:
    check("apikey" not in name.lower() and "browsertoken" not in name.lower(),
          f"dashboard credential {name} must come from a secret file, not the environment")

dashboard_secrets = {(s.get("source"), s.get("target")) for s in dashboard.get("secrets", [])}
check(("aspire_dashboard_browser_token", "Dashboard__Frontend__BrowserToken") in dashboard_secrets,
      "browser token must be mounted as Dashboard__Frontend__BrowserToken")
check(("aspire_dashboard_otlp_api_key", "Dashboard__Otlp__PrimaryApiKey") in dashboard_secrets,
      "OTLP API key must be mounted as Dashboard__Otlp__PrimaryApiKey")

volumes = dashboard.get("volumes", [])
check(
    any(v.get("type") == "volume" and v.get("source") == "aspire-dashboard-data" and v.get("target") == "/home/app"
        for v in volumes),
    "dashboard data must be the aspire-dashboard-data named volume at /home/app",
)
check(
    all(v.get("source") not in {"data", "recordings"} for v in volumes),
    "dashboard must not mount the app volumes",
)

app_env = app.get("environment", {})
check(app_env.get("Telemetry__Enabled") == "true", "overlay must enable app telemetry")
check(app_env.get("OTEL_EXPORTER_OTLP_ENDPOINT") == "http://aspire-dashboard:18889", "app must export to aspire-dashboard:18889")
check(app_env.get("OTEL_EXPORTER_OTLP_PROTOCOL") == "grpc", "app must export over gRPC")
check("OTEL_EXPORTER_OTLP_HEADERS" not in app_env, "the OTLP headers must come from a secret file")
app_secrets = {(s.get("source"), s.get("target")) for s in app.get("secrets", [])}
check(("aspire_dashboard_otlp_headers", "OTEL_EXPORTER_OTLP_HEADERS") in app_secrets,
      "app must mount the OTLP headers secret as OTEL_EXPORTER_OTLP_HEADERS")
check({"Twitch__ClientId", "Twitch__ClientSecret"} <= {s for s, _ in app_secrets},
      "the overlay must keep the base Twitch secrets")
dependency = app.get("depends_on", {}).get("aspire-dashboard", {})
check(dependency.get("required") is False, "the app must not require the dashboard to start")

for name in ("aspire_dashboard_browser_token", "aspire_dashboard_otlp_api_key", "aspire_dashboard_otlp_headers"):
    check("file" in config.get("secrets", {}).get(name, {}), f"secret {name} must have a file source")

if errors:
    print("Aspire overlay check failed:", file=sys.stderr)
    for error in errors:
        print(f"  - {error}", file=sys.stderr)
    sys.exit(1)
' "$expected_bind" || fail "compose.aspire.yaml does not match the hosting contract"
}

echo "Validating the Aspire dashboard overlay config"
unset ASPIRE_DASHBOARD_BIND ASPIRE_DASHBOARD_PORT ASPIRE_DASHBOARD_PUBLIC_URL
check_aspire_config 127.0.0.1
export ASPIRE_DASHBOARD_BIND=192.0.2.10
check_aspire_config 192.0.2.10
unset ASPIRE_DASHBOARD_BIND
echo "Aspire overlay check passed"

# The combo overlay (compose.aspire-observability.yaml) runs both stacks: the app
# exports to the collector, which fans out to the dashboard as well. Checked as
# configuration, in both orders of the two overlays it combines.
printf '%s\n' "smoke-grafana-password-$$" > "$STREAMKEEP_SECRETS_DIR/grafana_admin_password.txt"
chmod 600 "$STREAMKEEP_SECRETS_DIR/grafana_admin_password.txt"

check_combo_config() {
    local first="$1"
    local second="$2"
    local config_json
    config_json="$("${base_compose[@]}" --file "$repo_root/$first" --file "$repo_root/$second" \
        --file "$repo_root/compose.aspire-observability.yaml" config --format json)" \
        || fail "docker compose config failed for the combo overlay after $first and $second"
    if [[ "$config_json" == *"$aspire_otlp_key"* || "$config_json" == *"$aspire_browser_token"* ]]; then
        fail "a dashboard secret value appears in the combo overlay's docker compose config output"
    fi
    printf '%s' "$config_json" | python3 -c '
import json
import sys

config = json.load(sys.stdin)
errors = []


def check(condition, message):
    if not condition:
        errors.append(message)


services = config["services"]
app = services["stream-keepr"]
collector = services.get("otel-collector", {})
check(bool(collector) and "aspire-dashboard" in services and "grafana" in services,
      "the combo must run the collector, Grafana and the dashboard")

app_env = app.get("environment", {})
check(app_env.get("Telemetry__Enabled") == "true", "the combo must enable app telemetry")
endpoint = app_env.get("OTEL_EXPORTER_OTLP_ENDPOINT")
check(endpoint == "http://otel-collector:4317", f"the app must export to the collector, got {endpoint!r}")
check(app_env.get("OTEL_EXPORTER_OTLP_PROTOCOL") == "grpc", "the app must export over gRPC")
check({"Twitch__ClientId", "Twitch__ClientSecret"} <= {s.get("source") for s in app.get("secrets", [])},
      "the combo must keep the base Twitch secrets")
# The app still mounts the headers secret (Compose cannot drop a list entry from an
# earlier file), so the combo must point that secret at a file with no key in it.
headers_file = config.get("secrets", {}).get("aspire_dashboard_otlp_headers", {}).get("file", "")
check(headers_file.endswith("/observability/no-otlp-headers.txt"),
      f"the app must not send the dashboard key to the collector, headers file is {headers_file!r}")

command = collector.get("command", [])
check(command == ["--config=/etc/otelcol/config.yaml", "--config=/etc/otelcol/aspire.yaml"],
      f"the collector must load the base config, then the fan-out config, got {command}")
check(
    any(v.get("source", "").endswith("/observability/otel-collector.aspire.yaml")
        and v.get("target") == "/etc/otelcol/aspire.yaml" and v.get("read_only") for v in collector.get("volumes", [])),
    "the fan-out config must be mounted read-only at /etc/otelcol/aspire.yaml",
)
collector_secrets = {(s.get("source"), s.get("target")) for s in collector.get("secrets", [])}
check(("aspire_dashboard_otlp_api_key", "/run/secrets/aspire_dashboard_otlp_api_key") in collector_secrets,
      f"the collector must mount the dashboard OTLP key secret, got {collector_secrets}")
check("1654" in [str(g) for g in collector.get("group_add", [])],
      "the collector must join group 1654 to read the key file on Linux")
check(not collector.get("ports"), "the collector must not publish ports")
check(collector.get("depends_on", {}).get("aspire-dashboard", {}).get("required") is False,
      "the collector must not require the dashboard")

if errors:
    print("Combo overlay check failed:", file=sys.stderr)
    for error in errors:
        print(f"  - {error}", file=sys.stderr)
    sys.exit(1)
' || fail "compose.aspire-observability.yaml is wrong after $first and $second"
}

echo "Validating the combo overlay config"
if [ -s "$repo_root/observability/no-otlp-headers.txt" ]; then
    fail "observability/no-otlp-headers.txt must stay empty; the app would send its content as OTLP headers"
fi
check_combo_config compose.observability.yaml compose.aspire.yaml
check_combo_config compose.aspire.yaml compose.observability.yaml

# The collector merges its --config files, replacing lists, so the fan-out file
# restates each pipeline's exporters. Resolve the merge with the pinned collector
# and check every base exporter survives next to the dashboard exporter.
collector_image="$(docker compose --project-name "$project" --file "$repo_root/compose.yaml" \
    --file "$repo_root/compose.observability.yaml" config --format json \
    | python3 -c 'import json, sys; print(json.load(sys.stdin)["services"]["otel-collector"]["image"])')"
merged_collector_json="$(docker run --rm \
    --mount "type=bind,source=$repo_root/observability/otel-collector.yaml,target=/etc/otelcol/config.yaml,readonly" \
    --mount "type=bind,source=$repo_root/observability/otel-collector.aspire.yaml,target=/etc/otelcol/aspire.yaml,readonly" \
    "$collector_image" print-config --format=json \
    --config=/etc/otelcol/config.yaml --config=/etc/otelcol/aspire.yaml)" \
    || fail "the collector rejected its base config merged with the fan-out config"
base_collector_json="$(docker run --rm \
    --mount "type=bind,source=$repo_root/observability/otel-collector.yaml,target=/etc/otelcol/config.yaml,readonly" \
    "$collector_image" print-config --format=json --config=/etc/otelcol/config.yaml)" \
    || fail "the collector rejected its base config"
python3 -c '
import json
import sys

base = json.loads(sys.argv[1])["service"]["pipelines"]
merged_config = json.loads(sys.argv[2])
merged = merged_config["service"]["pipelines"]
errors = []
for name, pipeline in base.items():
    exporters = merged.get(name, {}).get("exporters", [])
    base_exporters = pipeline["exporters"]
    if not set(base_exporters) <= set(exporters):
        errors.append(f"pipeline {name} lost a base exporter: {base_exporters} -> {exporters}")
    if "otlp_http/aspire" not in exporters:
        errors.append(f"pipeline {name} does not export to the dashboard")
    for key in ("receivers", "processors"):
        if pipeline.get(key) != merged.get(name, {}).get(key):
            errors.append(f"pipeline {name} {key} changed")
if set(merged) != set(base):
    errors.append(f"the fan-out config must not add or drop pipelines: {sorted(base)} -> {sorted(merged)}")
if "aspire" in json.dumps(json.loads(sys.argv[1])):
    errors.append("the base collector config must not name the dashboard")
if errors:
    print("Collector fan-out check failed:", file=sys.stderr)
    for error in errors:
        print(f"  - {error}", file=sys.stderr)
    sys.exit(1)
' "$base_collector_json" "$merged_collector_json" || fail "observability/otel-collector.aspire.yaml does not fan out cleanly"
echo "Combo overlay check passed"

export STREAMKEEP_IMAGE="$image"
export STREAMKEEP_CONTAINER_NAME="$container"
export STREAMKEEP_PORT="$port"
export COMPOSE_SMOKE_FIXTURES="$repo_root/tests/fixtures"
base_compose=(docker compose --project-name "$project" --file "$repo_root/compose.yaml")
mock_compose=(docker compose --project-name "$project" --file "$repo_root/compose.yaml" --file "$mock_override")
compose=("${base_compose[@]}")

wait_for_url() {
    local url="$1"
    local label="$2"
    local attempts="${3:-90}"

    for _ in $(seq 1 "$attempts"); do
        if curl --fail --silent --show-error --max-time 5 "$url" >/dev/null 2>&1; then
            return 0
        fi
        sleep 2
    done
    fail "$label ($url) did not become available"
}

assert_status() {
    local url="$1"
    local expected="$2"
    local actual
    actual="$(curl --silent --show-error --output /dev/null --write-out '%{http_code}' --max-time 10 "$url")"
    if [ "$actual" != "$expected" ]; then
        fail "$url returned HTTP $actual, expected $expected"
    fi
}

echo "Building $image"
"${compose[@]}" build

# Compose file secrets are bind mounts on Linux. The container runs as UID 1654,
# so make the disposable dummy files readable by that UID without making them
# world-readable. A one-shot root container performs the chown on host files.
echo "Making disposable secrets readable by UID 1654"
docker run --rm --user 0:0 --volume "$STREAMKEEP_SECRETS_DIR:/secrets" \
    --entrypoint sh "$image" -c 'chown 1654:1654 /secrets/*.txt && chmod 400 /secrets/*.txt'

# Read the exact file-to-target mapping a Compose secret mount produces, as the
# same UID the app uses. This is the check that a 0600 file owned by the runner
# would fail on Linux; Docker Desktop on macOS maps ownership, so the Linux CI
# job is the real bind-mount permission check.
docker run --rm --user 1654:1654 \
    --mount "type=bind,source=$STREAMKEEP_SECRETS_DIR/twitch_client_id.txt,target=/run/secrets/Twitch__ClientId,readonly" \
    --mount "type=bind,source=$STREAMKEEP_SECRETS_DIR/twitch_client_secret.txt,target=/run/secrets/Twitch__ClientSecret,readonly" \
    --entrypoint sh "$image" \
    -c 'test "$(cat /run/secrets/Twitch__ClientId)" = "dummy-client-id" && test "$(cat /run/secrets/Twitch__ClientSecret)" = "dummy-client-secret"'
echo "UID 1654 can read the mounted secrets"

echo "Starting the production Compose service"
"${compose[@]}" up --detach --no-build

wait_for_url "http://127.0.0.1:$port/health/live" "/health/live"
assert_status "http://127.0.0.1:$port/" 200
echo "Home page and /health/live are healthy"

uid="$(docker exec "$container" id -u)"
[ "$uid" = "1654" ] || fail "container runs as UID $uid, expected 1654"
recordings_uid="$(docker exec "$container" stat -c '%u' /recordings)"
[ "$recordings_uid" = "1654" ] || fail "/recordings is owned by UID $recordings_uid, expected 1654"
data_uid="$(docker exec "$container" stat -c '%u' /data)"
[ "$data_uid" = "1654" ] || fail "/data is owned by UID $data_uid, expected 1654"
echo "Container UID: $uid; /recordings UID: $recordings_uid; /data UID: $data_uid"

# Startup options require Twitch:ClientId and Twitch:ClientSecret, and neither
# is present as an environment variable or in appsettings.json. A healthy host
# therefore proves AddKeyPerFile loaded /run/secrets.
docker exec "$container" test -s /run/secrets/Twitch__ClientId \
    || fail "Twitch__ClientId is not mounted at /run/secrets"
docker exec "$container" test -s /run/secrets/Twitch__ClientSecret \
    || fail "Twitch__ClientSecret is not mounted at /run/secrets"
[ "$(docker exec "$container" cat /run/secrets/Twitch__ClientId)" = "dummy-client-id" ] \
    || fail "Twitch__ClientId secret content does not match"
docker exec "$container" sh -c 'test -z "${Twitch__ClientId:-}"' \
    || fail "Twitch credentials must come from secrets, not the environment"
echo "Secrets are mounted and were used to pass startup options validation"

healthcheck="$(docker inspect --format '{{json .Config.Healthcheck}}' "$container")"
[[ "$healthcheck" == *"/health/live"* ]] || fail "image healthcheck does not probe /health/live"
log_config="$(docker inspect --format '{{json .HostConfig.LogConfig}}' "$container")"
python3 -c '
import json
import sys

logging = json.loads(sys.argv[1])
options = logging.get("Config") or {}
assert logging.get("Type") == "json-file", logging
assert options.get("max-size") == "10m", logging
assert options.get("max-file") == "5", logging
' "$log_config" || fail "container json-file logging rotation is not configured"
echo "Image healthcheck and json-file log rotation are inherited"

volume="$(docker inspect --format '{{range .Mounts}}{{if eq .Destination "/recordings"}}{{.Name}}{{end}}{{end}}' "$container")"
[ -n "$volume" ] || fail "could not resolve the recordings volume"
data_volume="$(docker inspect --format '{{range .Mounts}}{{if eq .Destination "/data"}}{{.Name}}{{end}}{{end}}' "$container")"
[ -n "$data_volume" ] || fail "could not resolve the data volume"
[ "$data_volume" != "$volume" ] || fail "/data and /recordings must be separate volumes"

# The record store is created and migrated on the data volume, never on the
# recordings volume.
docker exec "$container" test -s /data/streamkeepr.db \
    || fail "the record store was not created at /data/streamkeepr.db"
docker exec "$container" sh -c 'test -z "$(find /recordings -name "*.db" -print -quit)"' \
    || fail "a database file was written to the recordings volume"
database_inode="$(docker exec "$container" stat -c '%i' /data/streamkeepr.db)"
database_mode="$(docker exec "$container" stat -c '%u %a' /data/streamkeepr.db)"
[ "$database_mode" = "1654 600" ] \
    || fail "the record store is '$database_mode' (UID and mode), expected '1654 600'"
echo "Record store created on the data volume, owner-only for UID 1654"

keys_before="$(docker exec "$container" sh -c 'cd /data/keys && ls -1 | sort')"
[ -n "$keys_before" ] || fail "Data Protection keys were not created on the data volume"
docker exec "$container" sh -c 'test "$(stat -c %a /data/keys)" = 700' \
    || fail "Data Protection key directory is not mode 0700"
docker exec "$container" test ! -e /recordings/.streamkeepr/keys \
    || fail "Data Protection keys were written to the recordings volume"
echo "Data Protection keys exist on the data volume"

echo "Stopping the production service"
started_at="$(date +%s)"
"${compose[@]}" stop
stopped_after=$(( $(date +%s) - started_at ))
exit_code="$(docker inspect --format '{{.State.ExitCode}}' "$container")"
[ "$exit_code" = "0" ] || fail "container did not stop cleanly (exit $exit_code)"
[ "$stopped_after" -le 55 ] || fail "container took ${stopped_after}s to stop"
echo "Stopped cleanly in ${stopped_after}s (exit 0)"

# A clean stop checkpoints the write-ahead log, so the database file alone holds
# every record. Read the stopped data volume from a one-shot container.
docker run --rm --volume "$data_volume:/data" --entrypoint sh "$image" \
    -c 'test -s /data/streamkeepr.db && test ! -s /data/streamkeepr.db-wal' \
    || fail "a clean stop left records in the write-ahead log"
echo "The write-ahead log was checkpointed at shutdown"

echo "Restarting the production service"
"${compose[@]}" start
wait_for_url "http://127.0.0.1:$port/health/live" "/health/live after restart"
assert_status "http://127.0.0.1:$port/" 200
keys_after="$(docker exec "$container" sh -c 'cd /data/keys && ls -1 | sort')"
[ "$keys_before" = "$keys_after" ] || fail "Data Protection keys changed across restart"
[ "$(docker exec "$container" stat -c '%i' /data/streamkeepr.db)" = "$database_inode" ] \
    || fail "the record store was replaced across restart"
docker exec "$container" test ! -e /data/backups \
    || fail "a restart of a current record store must not write a backup"
echo "Production phase passed; keys and the record store survived the restart"

"${compose[@]}" down --volumes --remove-orphans

echo "Starting the test-only Mock Compose service"
compose=("${mock_compose[@]}")
"${compose[@]}" up --detach --no-build
wait_for_url "http://127.0.0.1:$port/health/ready" "Mock /health/ready" 120

cookie_jar="$temp_dir/mock-sk-auth.cookies"
headers_before="$temp_dir/mock-headers-before.txt"
curl --fail --silent --show-error --cookie-jar "$cookie_jar" \
    --dump-header "$headers_before" "http://127.0.0.1:$port/" --output /dev/null
cookie_before="$(awk '$6 == "sk-auth" { print $7 }' "$cookie_jar" | tail -1)"
[ -n "$cookie_before" ] || fail "the Mock profile did not issue an sk-auth cookie"

mock_root="/tmp/streamkeepr-mock/recordings"
active_part=""
for _ in $(seq 1 120); do
    active_part="$(docker exec "$container" sh -c '
        root="$1"
        latest=$(ls -1 "$root"/mock_rain/*/p[0-9][0-9][0-9].m3u8 2>/dev/null | sort | tail -1)
        [ -n "$latest" ] || exit 1
        grep -q "^#EXT-X-ENDLIST$" "$latest" && exit 1
        printf "%s\n" "$latest"
    ' sh "$mock_root" 2>/dev/null)" || active_part=""
    if [ -n "$active_part" ]; then
        break
    fi
    sleep 2
done
[ -n "$active_part" ] || fail "no active Mock part playlist without ENDLIST appeared"
growing_session="$(basename "$(dirname "$active_part")")"
echo "Active Mock part: $active_part (session $growing_session)"

echo "Stopping the Mock service mid-recording"
started_at="$(date +%s)"
"${compose[@]}" stop
stopped_after=$(( $(date +%s) - started_at ))
exit_code="$(docker inspect --format '{{.State.ExitCode}}' "$container")"
[ "$exit_code" = "0" ] || fail "Mock container did not stop cleanly (exit $exit_code)"
[ "$stopped_after" -le 55 ] || fail "Mock container took ${stopped_after}s to stop"
echo "Mock service stopped cleanly in ${stopped_after}s (exit 0)"

mkdir -p "$temp_dir/mock-recordings"
docker cp "$container:$mock_root/." "$temp_dir/mock-recordings/"
python3 - "$temp_dir/mock-recordings" <<'PY'
import pathlib
import sys

root = pathlib.Path(sys.argv[1])
parts = sorted(root.glob("*/[0-9]*/p[0-9][0-9][0-9].m3u8"))
if not parts:
    print("No part playlists were copied from the Mock recordings root.", file=sys.stderr)
    sys.exit(1)

failures = []
for part in parts:
    lines = [line.strip() for line in part.read_text().splitlines() if line.strip()]
    endlist_count = lines.count("#EXT-X-ENDLIST")
    if endlist_count != 1 or lines[-1] != "#EXT-X-ENDLIST":
        failures.append(
            f"{part.relative_to(root)}: {endlist_count} ENDLIST marker(s), "
            f"last line {lines[-1] if lines else '<empty>'!r}"
        )

if failures:
    print("Part playlists did not finalize:", file=sys.stderr)
    for failure in failures:
        print(f"  - {failure}", file=sys.stderr)
    sys.exit(1)

print(f"{len(parts)} part playlists end with exactly one ENDLIST")
PY

echo "Restarting the same Mock container"
"${compose[@]}" start
wait_for_url "http://127.0.0.1:$port/health/ready" "Mock /health/ready after restart" 120

# The Mock record store is per process and deleted on a clean shutdown, so only
# the restarted process's database exists.
mock_stores="$(docker exec "$container" sh -c 'ls -1d /tmp/streamkeepr-mock/records-* 2>/dev/null | wc -l')"
[ "$mock_stores" = "1" ] || fail "expected one Mock record store after restart, found $mock_stores"
echo "The stopped Mock process deleted its record store"

headers_after="$temp_dir/mock-headers-after.txt"
assert_status "http://127.0.0.1:$port/" 200
curl --fail --silent --show-error --cookie "$cookie_jar" \
    --dump-header "$headers_after" "http://127.0.0.1:$port/" --output /dev/null
if grep -Eqi '^set-cookie:[[:space:]]*sk-auth=' "$headers_after"; then
    fail "the Mock profile issued a new sk-auth cookie after restart"
fi
cookie_after="$(awk '$6 == "sk-auth" { print $7 }' "$cookie_jar" | tail -1)"
[ "$cookie_before" = "$cookie_after" ] || fail "the sk-auth cookie value changed across restart"
echo "sk-auth cookie survived the restart unchanged"

# The legacy address is a permanent redirect now, so the shell follows it the way a browser
# would. Asserting 200 on the old form would pass only while the redirect was broken.
legacy_link="http://127.0.0.1:$port/r/20261108T180000Z_9100001"
assert_status "$legacy_link" 301
redirect_headers="$(mktemp)"
curl --silent --show-error --max-time 10 --dump-header "$redirect_headers" --output /dev/null "$legacy_link"
canonical="$(awk 'BEGIN { IGNORECASE = 1 } /^location:/ { print $2 }' "$redirect_headers" | tr -d '\r' | tail -1)"
rm -f "$redirect_headers"
[ -n "$canonical" ] || fail "the legacy deep link answered 301 with no Location"
case "$canonical" in
    /*) canonical="http://127.0.0.1:$port$canonical" ;;
esac
assert_status "$canonical" 200
page="$(curl --fail --silent --show-error "$canonical")"
[[ "$page" == *'data-selected-recording="20261108T180000Z_9100001"'* ]] \
    || fail "the seeded Mock deep link did not render"
assert_status "http://127.0.0.1:$port/media/mock_nova/20261108T180000Z_9100001/index.m3u8" 200
echo "Seeded deep link and media survived the restart"

echo "Compose smoke test passed"
