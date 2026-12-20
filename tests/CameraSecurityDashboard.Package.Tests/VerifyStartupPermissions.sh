#!/bin/bash
set -euo pipefail
[[ $# -eq 1 ]] || exit 64
readonly root="$1"
readonly evidence="${PACKAGE_EVIDENCE_DIRECTORY:-/tmp}"
mkdir -p "$evidence"
readonly proof="$(mktemp -d "$evidence/startup-XXXXXX")"
readonly tag="camera-security-dashboard:startup-regression-$(basename "$proof" | tr A-Z a-z)"
readonly container="dashboard-harness-startup-$$-$RANDOM"
exec > >(tee "$proof/receipt.log") 2>&1
image=
# The staged /data is root-owned: hand it back through the image before the evidence is kept or removed. Evidence is kept
# on failure, or always when a caller names an evidence directory.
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

# Build the real image from a commit export; packaging changes are already covered
# by VerifyRootfsPermissions.sh, so here the image must boot the published app.
# Build from the committed working tree via the real build script (publishes server+client).
cd "$root"
# The build writes to a file, never to this script's (tee'd) output: MSBuild node reuse leaves worker processes running after
# the build, and any that inherit the pipe would keep a caller that reads it waiting until they idle out, minutes later.
bash deploy/home-assistant-app/scripts/build-image.sh "$tag" >"$proof/build.log" 2>&1 \
    || { tail -n 60 "$proof/build.log" >&2; exit 1; }
image="$(docker image inspect "$tag" --format '{{.Id}}')"
printf 'image=%s\n' "$image"

# Stage /data exactly like a Home Assistant supervisor plane writes it: a file created
# by the HA admin (root) inside the add-on data folder, admin-only readable, then
# chowned to root through a container to reproduce host-root ownership deterministically.
# The Ingress package has no certificate, key or other file reference: options.json is the whole input.
mkdir -p "$proof/data"
/usr/bin/jq -n '{
  display_name:"Overwatch",
  audit_retention_days:90,
  storage_floor_bytes:1073741824,
  allow_ring_commands:false,
  ring_sample_camera_02_stream_entity:"",
  ring_sample_camera_04_stream_entity:"",
  ring_sample_camera_06_stream_entity:"",
  ring_sample_camera_08_stream_entity:""
}' > "$proof/data/options.json"
chmod 600 "$proof/data/options.json"
[[ "$(id -u)" == 0 ]] || docker run --rm --network none --user 0 --entrypoint /bin/chown \
    --mount "type=bind,src=$proof/data,dst=/data" "$image" -R 0:0 /data
docker run --rm --network none --user 0 --entrypoint /bin/bash \
    --mount "type=bind,src=$proof/data,dst=/data,readonly" "$image" -ceu \
    '[[ "$(stat -c %u:%g /data/options.json)" == "0:0" ]] && [[ "$(stat -c %a /data/options.json)" == "600" ]]'

# No port is published: Home Assistant Ingress is the only door, so the probes below run inside the container.
docker run -d --name "$container" \
    --read-only --tmpfs /tmp:rw,nosuid,nodev,noexec,size=64m \
    --cap-drop ALL --security-opt no-new-privileges:true \
    --mount "type=bind,src=$proof/data,dst=/data" \
    "$image" >/dev/null

healthy=0
for _ in $(seq 1 40); do
    [[ "$(docker inspect "$container" --format '{{if .State.Health}}{{.State.Health.Status}}{{end}}')" == healthy ]] && { healthy=1; break; }
    [[ "$(docker inspect "$container" --format '{{.State.Running}}')" == true ]] || { docker logs "$container" >&2; break; }
    sleep 1
done
[[ "$healthy" == 1 ]] || { docker logs "$container" >&2; exit 1; }
[[ "$(docker inspect "$container" --format '{{json .HostConfig.PortBindings}}')" == '{}' ]]
[[ "$(docker inspect "$container" --format '{{.HostConfig.PublishAllPorts}}')" == false ]]
health_response="$(docker exec "$container" /bin/bash -c 'exec 3<>/dev/tcp/127.0.0.1/8099; printf "GET /healthz HTTP/1.0\r\nHost: 127.0.0.1:8099\r\n\r\n" >&3; cat <&3')"
[[ "$health_response" == HTTP/1.?\ 200\ * ]]
/usr/bin/jq -e '.status == "healthy"' >/dev/null <<<"${health_response#*$'\r\n\r\n'}"
docker stop --time 10 "$container" >/dev/null
[[ "$(docker inspect "$container" --format '{{.State.ExitCode}}')" == 0 ]]
# Migrations finish asynchronously after the health endpoint goes green; allow a bounded settle.
db_seen=0
for _ in $(seq 1 30); do
    docker run --rm --network none --user 0 --entrypoint /bin/bash \
        --mount "type=bind,src=$proof/data,dst=/data,readonly" "$image" -ceu '[[ -s /data/dashboard.db ]]' && { db_seen=1; break; }
    sleep 2
done
[[ "$db_seen" == 1 ]] || { echo 'startup did not create the database from admin-written options' >&2; exit 1; }
printf 'startup with admin-written (root-owned 600) options.json: PASS\n'
