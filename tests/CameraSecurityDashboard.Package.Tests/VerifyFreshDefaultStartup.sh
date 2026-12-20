#!/bin/bash
# C1 regression: the real image, a fresh /data and the options Home Assistant ships in config.yaml must reach an
# offline-safe Demo boot. Demo's durable signature is asserted directly: the database is migrated, the
# Configurations table exists and holds no row (live seeds one; setup requires the exit marker), and no
# demo-exit.marker was written.
#
#   VerifyFreshDefaultStartup.sh <repository-root>
set -euo pipefail
[[ $# -eq 1 ]] || exit 64
readonly root="$1"
readonly evidence="${PACKAGE_EVIDENCE_DIRECTORY:-/tmp}"
mkdir -p "$evidence"
readonly proof="$(mktemp -d "$evidence/fresh-default-XXXXXX")"
readonly tag="camera-security-dashboard:fresh-default-regression-$(basename "$proof" | tr A-Z a-z)"
readonly container="dashboard-fresh-default-$$-$RANDOM"
exec > >(tee "$proof/receipt.log") 2>&1
image=
finish() {
    local status=$?
    trap - EXIT
    printf 'exit=%s at=%s\n' "$status" "$(date -u +%FT%TZ)"
    docker rm -f "$container" >/dev/null 2>&1 || true
    if [[ -n "$image" ]]; then
        docker run --rm --network none --user 0 --entrypoint /bin/chown --mount "type=bind,src=$proof,dst=/proof" \
            "$image" -R "$(id -u):$(id -g)" /proof >/dev/null 2>&1 || true
    fi
    docker rmi -f "$tag" >/dev/null 2>&1 || true
    if [[ "$status" == 0 && -z "${PACKAGE_EVIDENCE_DIRECTORY:-}" ]]; then rm -rf "$proof"; fi
    exit "$status"
}
trap finish EXIT
printf 'start=%s evidence=%s\n' "$(date -u +%FT%TZ)" "$proof"

cd "$root"
bash deploy/home-assistant-app/scripts/build-image.sh "$tag" >"$proof/build.log" 2>&1 \
    || { tail -n 60 "$proof/build.log" >&2; exit 1; }
image="$(docker image inspect "$tag" --format '{{.Id}}')"
printf 'image=%s\n' "$image"

# The exact shipped defaults, byte-translated from config.yaml's options block the way the Supervisor writes
# options.json on a fresh install the user never touched.
options_json="$(awk '/^options:$/{active=1; next} /^[^ ]/{active=0} active && /^  [A-Za-z_]+:/ {
    key=$1; sub(/:$/, "", key)
    value=$0; sub(/^  [A-Za-z_]+: */, "", value)
    print key "\t" value
}' "$root/deploy/home-assistant-app/config.yaml" | /usr/bin/jq -Rn '[inputs | split("\t") | {(.[0]): (.[1] |
    if . == "\"\"" then ""
    elif . == "true" then true
    elif . == "false" then false
    elif test("^-?[0-9]+$") then tonumber
    else . end)}] | add')"
printf 'shipped-defaults=%s\n' "$options_json"

mkdir -p "$proof/data"
printf '%s' "$options_json" > "$proof/data/options.json"
chmod 600 "$proof/data/options.json"
[[ "$(id -u)" == 0 ]] || docker run --rm --network none --user 0 --entrypoint /bin/chown \
    --mount "type=bind,src=$proof/data,dst=/data" "$image" -R 0:0 /data

docker run -d --name "$container" --network none \
    --read-only --tmpfs /tmp:rw,nosuid,nodev,noexec,size=64m \
    --cap-drop ALL --security-opt no-new-privileges:true \
    --mount "type=bind,src=$proof/data,dst=/data" \
    "$image" >/dev/null
# The isolation is part of the regression's claim, so the receipt records the inspected NetworkMode before cleanup.
network_mode="$(docker inspect "$container" --format '{{.HostConfig.NetworkMode}}')"
printf 'network-mode=%s\n' "$network_mode"
[[ "$network_mode" == none ]] || { echo 'the main container must run with --network none' >&2; exit 1; }

healthy=0
for _ in $(seq 1 40); do
    [[ "$(docker inspect "$container" --format '{{if .State.Health}}{{.State.Health.Status}}{{end}}')" == healthy ]] && { healthy=1; break; }
    [[ "$(docker inspect "$container" --format '{{.State.Running}}')" == true ]] || { docker logs "$container" >&2; break; }
    sleep 1
done
docker logs "$container" > "$proof/container.log" 2>&1 || true
[[ "$healthy" == 1 ]] || { cat "$proof/container.log" >&2; exit 1; }
! grep -q 'configuration rejected' "$proof/container.log" || { echo 'the entrypoint rejected the shipped defaults' >&2; exit 1; }

health_response="$(docker exec "$container" /bin/bash -c 'exec 3<>/dev/tcp/127.0.0.1/8099; printf "GET /healthz HTTP/1.0\r\nHost: 127.0.0.1:8099\r\n\r\n" >&3; cat <&3')"
[[ "$health_response" == HTTP/1.?\ 200\ * ]]
/usr/bin/jq -e '.status == "healthy"' >/dev/null <<<"${health_response#*$'\r\n\r\n'}"

# Migrations finish asynchronously after health goes green; allow a bounded settle before reading the database.
db_seen=0
for _ in $(seq 1 30); do
    docker run --rm --network none --user 0 --entrypoint /bin/bash \
        --mount "type=bind,src=$proof/data,dst=/data,readonly" "$image" -ceu '[[ -s /data/dashboard.db ]]' && { db_seen=1; break; }
    sleep 2
done
[[ "$db_seen" == 1 ]] || { echo 'the database was never created' >&2; exit 1; }

docker stop --time 10 "$container" >/dev/null
[[ "$(docker inspect "$container" --format '{{.State.ExitCode}}')" == 0 ]]

# Hand the root-owned /data back before the host reads it.
docker run --rm --network none --user 0 --entrypoint /bin/chown --mount "type=bind,src=$proof,dst=/proof" \
    "$image" -R "$(id -u):$(id -g)" /proof >/dev/null

[[ ! -e "$proof/data/demo-exit.marker" ]] || { echo 'a fresh boot must not write the demo-exit marker' >&2; exit 1; }
python3 - "$proof/data/dashboard.db" <<'PY'
import sqlite3, sys
db = sqlite3.connect(sys.argv[1])
tables = {row[0] for row in db.execute("SELECT name FROM sqlite_master WHERE type='table'")}
assert "Configurations" in tables, f"migrations did not run: {sorted(tables)}"
rows = db.execute("SELECT COUNT(*) FROM Configurations").fetchone()[0]
assert rows == 0, f"a fresh demo boot must not seed the durable configuration, found {rows} row(s)"
print(f"tables={len(tables)} configurations-rows={rows}")
PY
printf 'fresh shipped defaults reach demo (migrated database, empty Configurations, no exit marker): PASS\n'
