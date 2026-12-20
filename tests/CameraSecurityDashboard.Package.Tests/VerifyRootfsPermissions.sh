#!/bin/bash
set -euo pipefail
[[ $# -eq 2 && ( "$2" == 077 || "$2" == 022 ) ]] || exit 64
readonly root="$1"
readonly export_umask="$2"
readonly evidence="${PACKAGE_EVIDENCE_DIRECTORY:-/tmp}"
mkdir -p "$evidence"
readonly proof="$(mktemp -d "$evidence/rootfs-$export_umask-XXXXXX")"
readonly context="$proof/source"
readonly tag="camera-security-dashboard:rootfs-regression-$(basename "$proof" | tr A-Z a-z)"
exec > >(tee "$proof/receipt.log") 2>&1
trap 'status=$?; printf "exit=%s at=%s\n" "$status" "$(date -u +%FT%TZ)"; docker rmi -f "$tag" >/dev/null 2>&1 || true; exit "$status"' EXIT
printf 'start=%s umask=%s evidence=%s\n' "$(date -u +%FT%TZ)" "$export_umask" "$proof"
mkdir "$context"
tar -C "$root" -cf "$proof/inputs.tar" .dockerignore deploy/home-assistant-app/Dockerfile deploy/home-assistant-app/rootfs
(umask "$export_umask"; tar -xf "$proof/inputs.tar" -C "$context")
# Only packaging is under test: no app publish, credentials, service or live endpoint.
mkdir -p "$context/artifacts/stage4-image/server"
printf 'rootfs packaging regression\n' > "$context/artifacts/stage4-image/server/fixture.txt"
sha256sum "$proof/inputs.tar" "$context/deploy/home-assistant-app/Dockerfile"
find "$context/deploy/home-assistant-app/rootfs" -printf '%m %P\n' | sort
expected=755; [[ "$export_umask" != 077 ]] || expected=700
[[ "$(stat -c %a "$context/deploy/home-assistant-app/rootfs/usr")" == "$expected" ]]
docker buildx build --platform linux/amd64 --provenance=false --sbom=false --load \
    --tag "$tag" --file "$context/deploy/home-assistant-app/Dockerfile" "$context"
readonly image="$(docker image inspect "$tag" --format '{{.Id}}')"
printf 'image=%s\n' "$image"
[[ "$(docker image inspect "$image" --format '{{.Config.User}}')" == 0:0 ]]
run_image() {
    docker run --rm --network none --read-only --cap-drop ALL --security-opt no-new-privileges:true \
        --entrypoint "$1" "$image" "${@:2}"
}
# No --user override: these commands must actually run as the image default UID/GID.
# dpkg-query dynamically loads libmd through /usr, reproducing the original failure.
run_image dpkg-query -W openssl libssl3t64 libmd0
run_image /bin/bash -ceu '
    [[ "$(id -u):$(id -g)" == 0:0 ]]
    for path in /usr /usr/local /usr/local/bin; do
        [[ "$(stat -c %a:%u:%g "$path")" == 755:0:0 ]]
        [[ -r "$path" && -x "$path" && ! -w "$path" ]]
        stat -c "%a %u:%g %n" "$path"
    done
    for path in /usr/local/bin/jq /usr/local/bin/dashboard-entrypoint /usr/local/bin/dashboard-healthcheck; do
        [[ "$(stat -c %a:%u:%g "$path")" == 555:0:0 ]]
        [[ -r "$path" && -x "$path" && ! -w "$path" ]]
        stat -c "%a %u:%g %n" "$path"
    done
    library="$(readlink -f /usr/lib/x86_64-linux-gnu/libmd.so.0)"
    [[ "$(stat -c %a:%u:%g "$library")" == 644:0:0 ]]
    [[ -r "$library" && ! -w "$library" ]]
    stat -c "%a %u:%g %n" "$library"
'
run_image dotnet --list-runtimes
run_image /usr/local/bin/jq --version
status=0; run_image /usr/local/bin/dashboard-entrypoint || status=$?
[[ "$status" == 78 ]] # Executed and rejected missing options, not permission denied.
status=0; run_image /usr/local/bin/dashboard-healthcheck || status=$?
[[ "$status" == 1 ]] # Executed and rejected the intentionally absent application.
printf 'rootfs export umask %s: default non-root traversal and deterministic metadata PASS\n' "$export_umask"
