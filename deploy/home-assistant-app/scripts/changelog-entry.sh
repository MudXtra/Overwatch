#!/bin/bash
# Prints one version's changelog entry from the app's CHANGELOG.md.
# Usage: changelog-entry.sh <version> [changelog-path]. Exits 1 when the version has no non-empty entry.
set -euo pipefail
version="${1:?usage: changelog-entry.sh <version> [changelog-path]}"
file="${2:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." >/dev/null && pwd)/overwatch/CHANGELOG.md}"
entry="$(awk -v heading="## ${version}" '
    $0 == heading { capture = 1; next }
    capture && /^## / { exit }
    capture { print }
' "$file")"
if [[ -z "$(printf '%s' "$entry" | tr -d '[:space:]')" ]]; then
    printf 'no changelog entry for %s in %s\n' "$version" "$file" >&2
    exit 1
fi
printf '%s\n' "$entry" | sed -e '/./,$!d'
