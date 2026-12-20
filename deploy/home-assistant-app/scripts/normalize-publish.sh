#!/bin/bash
set -euo pipefail
[[ $# -eq 1 && -d "$1" ]] || exit 64
readonly publish="$1"
# The Blazor publish worker is finalized after its original compressed siblings.
# Regenerate from final bytes, never serve a different compressed worker.
for worker in service-worker.js service-worker-assets.js; do
    [[ -f "$publish/wwwroot/$worker" ]] || continue
    gzip -n -9 -c "$publish/wwwroot/$worker" > "$publish/wwwroot/$worker.gz"
    brotli --quality=11 --stdout "$publish/wwwroot/$worker" > "$publish/wwwroot/$worker.br"
done
find "$publish" -type d -exec chmod 0755 {} +
find "$publish" -type f -exec chmod 0644 {} +
[[ ! -f "$publish/CameraSecurityDashboard.Server" ]] || chmod 0755 "$publish/CameraSecurityDashboard.Server"
