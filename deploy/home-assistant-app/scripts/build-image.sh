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
    --output "type=oci,dest=$stage/image.oci.tar,rewrite-timestamp=true,name=$tag" \
    --file "$root/deploy/home-assistant-app/Dockerfile" \
    "$root"

docker load --input "$stage/image.oci.tar" >/dev/null
docker image inspect "$tag" --format '{{.Id}}'
