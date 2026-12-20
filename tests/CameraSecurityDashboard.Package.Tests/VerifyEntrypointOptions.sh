#!/bin/bash
# Behavioural proof of dashboard-entrypoint option handling inside the real packaged image.
# The server is replaced by a stub `dotnet` that prints its environment, so no application starts.
#
#   VerifyEntrypointOptions.sh <repository-root> accept <expected-display-name> <options-json>
#   VerifyEntrypointOptions.sh <repository-root> reject <options-json> [expected-error]
#   VerifyEntrypointOptions.sh <repository-root> legacy
#   VerifyEntrypointOptions.sh <repository-root> defaults    the shipped config.yaml option defaults, byte-translated
set -euo pipefail
[[ $# -ge 2 ]] || exit 64
readonly root="$1"
readonly mode="$2"
expected_error='display_name must be one of Overwatch|Porch Patrol|Night Owl|Security'
case "$mode" in
    accept) [[ $# -eq 4 ]] || exit 64; expected_name="$3"; options_json="$4" ;;
    reject) [[ $# -eq 3 || $# -eq 4 ]] || exit 64; expected_name=""; options_json="$3"; [[ $# -lt 4 ]] || expected_error="$4" ;;
    legacy) [[ $# -eq 2 ]] || exit 64; expected_name="Night Owl"; options_json="" ;;
    defaults) [[ $# -eq 2 ]] || exit 64; expected_name="Overwatch"; options_json="" ;;
    *) exit 64 ;;
esac

readonly evidence="${PACKAGE_EVIDENCE_DIRECTORY:-/tmp}"
mkdir -p "$evidence"
readonly proof="$(mktemp -d "$evidence/entrypoint-$mode-XXXXXX")"
readonly context="$proof/source"
readonly tag="camera-security-dashboard:entrypoint-regression-$(basename "$proof" | tr A-Z a-z)"
exec > >(tee "$proof/receipt.log") 2>&1
# Evidence is kept on failure, or always when a caller names an evidence directory.
trap 'status=$?; printf "exit=%s at=%s\n" "$status" "$(date -u +%FT%TZ)"; docker rmi -f "$tag" >/dev/null 2>&1 || true; if [[ "$status" == 0 && -z "${PACKAGE_EVIDENCE_DIRECTORY:-}" ]]; then rm -rf "$proof"; fi; exit "$status"' EXIT
printf 'start=%s mode=%s evidence=%s\n' "$(date -u +%FT%TZ)" "$mode" "$proof"

if [[ "$mode" == defaults ]]; then
    # The exact shipped defaults: every flat scalar in config.yaml's options block, translated the way the
    # Supervisor writes options.json (numbers and booleans stay typed, everything else is a string).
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
fi

if [[ "$mode" == legacy ]]; then
    # The stage-4 option names, with values the stage-4 entrypoint would have rejected, plus names that must never
    # become switches. A sentinel proves none of the values is read or forwarded.
    options_json="$(/usr/bin/jq -nc '{
      display_name:"Night Owl",
      audit_retention_days:90, storage_floor_bytes:1073741824, allow_ring_commands:false,
      ring_sample_camera_02_stream_entity:"", ring_sample_camera_04_stream_entity:"", ring_sample_camera_06_stream_entity:"", ring_sample_camera_08_stream_entity:"",
      allowed_host:"LEGACY-SENTINEL host with spaces",
      allowed_origin_port:"LEGACY-SENTINEL",
      allowed_origin:"LEGACY-SENTINEL",
      lan_certificate_path:"/etc/LEGACY-SENTINEL.pem",
      lan_certificate_key_path:"/etc/LEGACY-SENTINEL.key",
      home_assistant_authority_endpoint:"LEGACY-SENTINEL",
      cloudflare_issuer:"LEGACY-SENTINEL",
      cloudflare_audience:"LEGACY-SENTINEL",
      cloudflare_public_key_path:"/data/secrets/LEGACY-SENTINEL.pem",
      ingress_only:false, display_icon:"LEGACY-SENTINEL"
    }')"
fi

# Only packaging is under test: the image is built from the working-tree packaging inputs with a fixture server directory.
mkdir "$context"
tar -C "$root" -cf "$proof/inputs.tar" .dockerignore deploy/home-assistant-app/Dockerfile deploy/home-assistant-app/rootfs
tar -xf "$proof/inputs.tar" -C "$context"
mkdir -p "$context/artifacts/stage4-image/server"
printf 'entrypoint packaging regression\n' > "$context/artifacts/stage4-image/server/fixture.txt"
docker buildx build --platform linux/amd64 --provenance=false --sbom=false --load \
    --tag "$tag" --file "$context/deploy/home-assistant-app/Dockerfile" "$context" >/dev/null
printf 'image=%s\n' "$(docker image inspect "$tag" --format '{{.Id}}')"

# /data and the stub directory are in-memory mounts: nothing from the host is bound and nothing persists.
# The entrypoint runs as a child so the wrapper can report what it left behind in /data.
status=0
docker run --rm --network none --read-only --cap-drop ALL --security-opt no-new-privileges:true \
    --tmpfs /data:rw,nosuid,nodev,noexec,mode=0755 --tmpfs /stub:rw,exec,nosuid,nodev,mode=0755 \
    --env "OPTIONS_JSON=$options_json" --entrypoint /bin/bash "$tag" -c '
        printf "%s" "$OPTIONS_JSON" > /data/options.json
        unset OPTIONS_JSON
        cat > /stub/dotnet <<"STUB"
#!/bin/bash
echo "STUB_DOTNET_ARGS=$*"
env | sort
STUB
        chmod 0755 /stub/dotnet
        export PATH="/stub:$PATH"
        status=0
        /usr/local/bin/dashboard-entrypoint || status=$?
        echo "ENTRYPOINT_STATUS=$status"
        echo "DATA_AFTER=$(ls -A /data | tr "\n" " ")"
        exit "$status"
    ' > "$proof/stdout" 2> "$proof/stderr" || status=$?
sed 's/^/stdout: /' "$proof/stdout"
sed 's/^/stderr: /' "$proof/stderr"

fail() {
    printf 'FAILED (%s): %s\n' "$mode" "$1" >&2
    exit 1
}
has_line() { grep -qxF -- "$1" "$proof/stdout"; }

# Names that must never reach the server: the icon is derived server-side, the door gate has no switch,
# and nothing from the stage-4 LAN/Cloudflare option set exists any more.
forbidden_environment='^(Dashboard__DisplayIcon|Dashboard__IngressOnly|Dashboard__RemotePort|Dashboard__AllowedHost|Dashboard__AllowedOrigin|Dashboard__Cloudflare__|Dashboard__HomeAssistant__AuthorityEndpoint|Kestrel__Endpoints__(LanHttps|TunnelOrigin)__)'

if [[ "$mode" == reject ]]; then
    [[ "$status" == 78 ]] || fail "expected exit 78 (configuration rejected), got $status"
    grep -qF "$expected_error" "$proof/stderr" || fail "the refusal does not say: $expected_error"
    has_line "ENTRYPOINT_STATUS=78" || fail 'entrypoint status not reported'
    ! grep -q '^STUB_DOTNET_ARGS=' "$proof/stdout" || fail 'the server was started despite the refusal'
    has_line 'DATA_AFTER=options.json ' || fail 'a refused configuration must leave /data untouched'
    printf 'entrypoint refuses (%s): PASS\n' "$expected_error"
    exit 0
fi

[[ "$status" == 0 ]] || fail "expected exit 0, got $status"
has_line "Dashboard__DisplayName=$expected_name" || fail "Dashboard__DisplayName=$expected_name was not exported"
has_line 'STUB_DOTNET_ARGS=/opt/dashboard/CameraSecurityDashboard.Server.dll' || fail 'the server DLL was not executed'
has_line 'Dashboard__DataDirectory=/data' || fail 'Dashboard__DataDirectory is not /data'
# Zero is the documented "server default" sentinel: it must validate and then stay unexported, so the server's own
# behavior applies. Any positive value must be exported exactly.
audit_value="$(/usr/bin/jq -r .audit_retention_days <<<"$options_json")"
storage_value="$(/usr/bin/jq -r .storage_floor_bytes <<<"$options_json")"
if [[ "$audit_value" == 0 ]]; then
    ! grep -q '^Dashboard__AuditRetentionDays=' "$proof/stdout" || fail 'a zero audit retention must not be exported'
else
    has_line "Dashboard__AuditRetentionDays=$audit_value" || fail 'audit retention not exported'
fi
if [[ "$storage_value" == 0 ]]; then
    ! grep -q '^Dashboard__StorageFloorBytes=' "$proof/stdout" || fail 'a zero storage floor must not be exported'
else
    has_line "Dashboard__StorageFloorBytes=$storage_value" || fail 'storage floor not exported'
fi
has_line 'Dashboard__HomeAssistant__AllowRingCommands=false' || fail 'ring opt-in not exported'
has_line 'Kestrel__Endpoints__Ingress__Url=http://0.0.0.0:8099' || fail 'the single Ingress listener is not configured'
! grep -Eq "$forbidden_environment" "$proof/stdout" || fail "a removed setting is exported: $(grep -E "$forbidden_environment" "$proof/stdout" | head -n1)"
! grep -q 'LEGACY-SENTINEL' "$proof/stdout" || fail 'a removed option value was read and forwarded'
[[ "$(grep -c '^Kestrel__Endpoints__' "$proof/stdout")" == 1 ]] || fail 'more than one Kestrel endpoint is configured'
has_line 'DATA_AFTER=options.json snapshots ' || fail '/data holds anything but options.json and snapshots (no secrets directory any more)'
printf 'entrypoint accepts and exports display_name %s: PASS\n' "$expected_name"
