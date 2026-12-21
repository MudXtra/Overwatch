#!/bin/bash
set -euo pipefail

[[ $# -eq 1 ]] || { printf 'usage: %s <local-image-tag>\n' "$0" >&2; exit 64; }
readonly tag="$1"
readonly root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd -P)"
readonly stage="$root/artifacts/stage4-image"

if [[ -n "${SOURCE_DATE_EPOCH:-}" ]]; then
    readonly epoch="$SOURCE_DATE_EPOCH"
elif epoch_value="$(git -C "$root" show -s --format=%ct HEAD 2>/dev/null)"; then
    readonly epoch="$epoch_value"
else
    printf 'SOURCE_DATE_EPOCH is required outside a Git checkout\n' >&2
    exit 69
fi
[[ "$epoch" =~ ^[0-9]+$ ]] || { printf 'SOURCE_DATE_EPOCH must be an integer\n' >&2; exit 69; }

# The OCI revision label is the commit being built (VCS_REVISION overrides it for Git-free source exports).
if [[ -n "${VCS_REVISION:-}" ]]; then
    readonly revision="$VCS_REVISION"
elif revision_value="$(git -C "$root" rev-parse HEAD 2>/dev/null)"; then
    readonly revision="$revision_value"
else
    readonly revision=unknown
fi
[[ "$revision" =~ ^([0-9a-f]{40}|unknown)$ ]] || { printf 'VCS_REVISION must be a 40-hex commit or unknown\n' >&2; exit 69; }

# The version and architecture the image claims must be the manifest's: overwatch/config.yaml is the one source.
readonly manifest="$root/overwatch/config.yaml"
readonly manifest_version="$(sed -n -E 's/^version:[[:space:]]*"?([^"#[:space:]]+)"?[[:space:]]*(#.*)?$/\1/p' "$manifest" | head -n1)"
[[ -n "$manifest_version" ]] || { printf 'no version in %s\n' "$manifest" >&2; exit 69; }
grep -qF "org.opencontainers.image.version=\"$manifest_version\"" "$root/deploy/home-assistant-app/Dockerfile" \
    || { printf 'Dockerfile image.version label does not match manifest version %s\n' "$manifest_version" >&2; exit 69; }
[[ "$(awk '/^arch:/ {a=1; next} a && /^[[:space:]]+- / {gsub(/[[:space:]]*- /, ""); printf "%s ", $0; next} a {exit}' "$manifest")" == 'amd64 ' ]] \
    || { printf 'manifest arch must be exactly amd64\n' >&2; exit 69; }

[[ "$(dotnet --version)" == 11.0.100 ]] || {
    printf 'exact SDK 11.0.100 is required\n' >&2
    exit 69
}

rm -rf "$stage"
mkdir -p "$stage/server" "$stage/client"
dotnet restore "$root/src/CameraSecurityDashboard.Server/CameraSecurityDashboard.Server.csproj" --locked-mode --nologo
dotnet restore "$root/src/CameraSecurityDashboard.Client/CameraSecurityDashboard.Client.csproj" --locked-mode --nologo
dotnet publish "$root/src/CameraSecurityDashboard.Server/CameraSecurityDashboard.Server.csproj" \
    --no-restore -c Release -o "$stage/server" --nologo \
    -p:ContinuousIntegrationBuild=true -p:PathMap="$root=/_/src"
dotnet publish "$root/src/CameraSecurityDashboard.Client/CameraSecurityDashboard.Client.csproj" \
    --no-restore -c Release -o "$stage/client" --nologo \
    -p:ContinuousIntegrationBuild=true -p:PathMap="$root=/_/src" \
    -p:DebugType=None -p:DebugSymbols=false
mkdir -p "$stage/server/wwwroot"
cp -a "$stage/client/wwwroot/." "$stage/server/wwwroot/"

bash "$root/deploy/home-assistant-app/scripts/normalize-publish.sh" "$stage/server"

docker buildx build \
    --platform linux/amd64 \
    --provenance=false \
    --sbom=false \
    --build-arg "SOURCE_DATE_EPOCH=$epoch" \
    --build-arg "VCS_REVISION=$revision" \
    --output "type=oci,dest=$stage/image.oci.tar,rewrite-timestamp=true,name=$tag" \
    --file "$root/deploy/home-assistant-app/Dockerfile" \
    "$root"

docker load --input "$stage/image.oci.tar" >/dev/null
[[ "$(docker image inspect "$tag" --format '{{.Os}}/{{.Architecture}}')" == linux/amd64 ]] \
    || { printf 'built image is not linux/amd64\n' >&2; exit 70; }
[[ "$(docker image inspect "$tag" --format '{{index .Config.Labels "org.opencontainers.image.version"}}')" == "$manifest_version" ]] \
    || { printf 'built image version label is not %s\n' "$manifest_version" >&2; exit 70; }
[[ "$(docker image inspect "$tag" --format '{{index .Config.Labels "org.opencontainers.image.revision"}}')" == "$revision" ]] \
    || { printf 'built image revision label is not %s\n' "$revision" >&2; exit 70; }
docker image inspect "$tag" --format '{{.Id}}'
