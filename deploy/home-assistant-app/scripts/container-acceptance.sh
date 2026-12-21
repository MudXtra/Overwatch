#!/bin/bash
# Container acceptance for the Home Assistant Ingress package.
#
#   container-acceptance.sh <local-image-reference>          full acceptance run against one image
#   container-acceptance.sh --check-manifest <config.yaml>   static check that Ingress is the manifest's only door (no Docker)
#   container-acceptance.sh --list-parity-assets <web-root>  the served-bytes parity asset list for a web root (no Docker)
#
# The container is never given a published port: no `-p`/`-P` is used anywhere and the run asserts that Docker records no
# binding. It runs on a throwaway network that reproduces the Home Assistant `hassio` network (172.30.32.0/23). A helper at
# 172.30.32.2 plays the Supervisor and sends the Ingress header chain; a second helper at 172.30.32.9 is another add-on that
# sends identical headers and must be refused. Every Docker object the run creates is named dashboard-harness-* and is removed on exit.
set -euo pipefail
# The helper containers run as nobody (65534) and read files this script writes into bind-mounted scratch directories; the
# effective permissions must not depend on the caller's umask (the qualification gate runs under 077).
umask 022

readonly script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# The canonical discoverable add-on manifest lives at the repository root, in overwatch/.
readonly manifest_path="$(cd "$script_dir/../../.." && pwd -P)/overwatch/config.yaml"

readonly door_subnet=172.30.32.0/23
readonly door_gateway=172.30.32.1
readonly door_range=172.30.33.0/24
readonly supervisor_ip=172.30.32.2
readonly intruder_ip=172.30.32.9

# The header chain the Supervisor's Ingress proxy sends with every request it forwards (the prefix is already stripped
# from the path).
readonly chain=(
    "X-Ingress-Path: /api/hassio_ingress/tokentoken"
    "X-Remote-User-Id: 0123456789abcdef0123456789abcdef"
    "X-Remote-User-Name: dashboard-harness-user"
    "X-Remote-User-Display-Name: Forge Test User"
    "X-Forwarded-Proto: https"
    "X-Forwarded-Host: ha.example.test"
)

# The run's mutable state; main() fills it in.
image=
image_id=
run_prefix=
run_root=
data=
restored=
door_dir=
network=
network_created=0
supervisor=
intruder=
door_context=
door_status=

# HTTP client that runs inside a helper container (bash and coreutils only; the app image has no curl). Plain HTTP/1.0
# so the response is neither chunked nor kept alive. http_get <app-ip> <path> <out-base> [header...] leaves
# <out-base>.head (status line and headers, CR removed) and <out-base>.body (the exact body bytes).
IFS= read -r -d '' http_client <<'CLIENT' || true
http_get() {
    local ip="$1" path="$2" out="$3" request header blank
    shift 3
    request="GET $path HTTP/1.0"$'\r\n'"Host: ha.example.test"$'\r\n'
    for header in "$@"; do request+="$header"$'\r\n'; done
    request+=$'\r\n'
    { exec 3<>"/dev/tcp/$ip/8099"; } 2>/dev/null || { echo "cannot connect to $ip:8099" >&2; return 1; }
    printf '%s' "$request" >&3
    timeout 60 cat <&3 > "$out.raw"
    exec 3<&- 3>&-
    blank="$(grep -anxF -m1 $'\r' "$out.raw" | cut -d: -f1)"
    [[ -n "$blank" ]] || { echo "malformed response from $ip:8099 for $path" >&2; return 1; }
    head -n "$((blank - 1))" "$out.raw" | tr -d '\r' > "$out.head"
    tail -n +"$((blank + 1))" "$out.raw" > "$out.body"
    rm -f "$out.raw"
}
CLIENT
readonly http_client

fail() {
    printf 'container acceptance failed: %s\n' "$1" >&2
    exit 1
}

# ---- static checks (no Docker) -------------------------------------------------------------------------------------

# Ingress must be the manifest's only door: no published port, port description, mapped directory or webui link at any
# depth, the single Ingress listener on 8099, and no host networking.
check_manifest() {
    local manifest="$1" live key problems=0
    [[ -f "$manifest" ]] || { printf 'manifest not found: %s\n' "$manifest" >&2; return 1; }
    live="$(grep -v '^[[:space:]]*#' "$manifest" || true)"
    for key in ports ports_description webui map; do
        if grep -Eq "^[[:space:]]*${key}[[:space:]]*:" <<<"$live"; then
            printf 'manifest declares "%s": Ingress must be the only door\n' "$key" >&2
            problems=1
        fi
    done
    grep -Eq '^ingress: true[[:space:]]*$' <<<"$live" || { printf 'manifest must declare "ingress: true"\n' >&2; problems=1; }
    grep -Eq '^ingress_port: 8099[[:space:]]*$' <<<"$live" || { printf 'manifest must declare "ingress_port: 8099"\n' >&2; problems=1; }
    grep -Eq '^host_network: false[[:space:]]*$' <<<"$live" || { printf 'manifest must declare "host_network: false"\n' >&2; problems=1; }
    return "$problems"
}

# Reads the relative file paths of a published web root (one per line) and prints, sorted, every logical asset that has a
# precompressed sibling, followed by the sibling kinds that exist (tab separated). index.html and manifest.webmanifest are
# left out: the server rewrites them per request (document base, title, name) while their published siblings keep the
# unrewritten bytes, so raw/gzip/Brotli parity does not apply to them. A sibling without its raw file has nothing to compare.
parity_assets() {
    local -A files=() logical_assets=()
    local path logical kinds
    while IFS= read -r path; do files["$path"]=1; done
    for path in "${!files[@]}"; do
        case "$path" in
            *.gz) logical="${path%.gz}" ;;
            *.br) logical="${path%.br}" ;;
            *) continue ;;
        esac
        [[ -n "${files[$logical]:-}" ]] || continue
        case "$logical" in index.html|manifest.webmanifest) continue ;; esac
        logical_assets["$logical"]=1
    done
    for logical in "${!logical_assets[@]}"; do
        kinds=
        [[ -z "${files[$logical.gz]:-}" ]] || kinds+=$'\tgz'
        [[ -z "${files[$logical.br]:-}" ]] || kinds+=$'\tbr'
        printf '%s%s\n' "$logical" "$kinds"
    done | LC_ALL=C sort
}

# Percent-encodes every byte outside the RFC 3986 unreserved set (and '/').
urlencode_path() {
    local LC_ALL=C text="$1" encoded= character index
    for ((index = 0; index < ${#text}; index++)); do
        character="${text:index:1}"
        case "$character" in
            [A-Za-z0-9._~/-]) encoded+="$character" ;;
            *) encoded+="$(printf '%%%02X' "'$character")" ;;
        esac
    done
    printf '%s' "$encoded"
}

# ---- the production-faithful network -------------------------------------------------------------------------------

ipv4_to_int() {
    local a b c d
    IFS=. read -r a b c d <<<"$1"
    printf '%d' $(((a << 24) | (b << 16) | (c << 8) | d))
}

# <a.b.c.d[/len]> -> "<first address> <last address>" as integers
cidr_bounds() {
    local address="${1%%/*}" length=32 base mask
    [[ "$1" != */* ]] || length="${1#*/}"
    base="$(ipv4_to_int "$address")"
    mask=$(((0xFFFFFFFF << (32 - length)) & 0xFFFFFFFF))
    ((length > 0)) || mask=0
    printf '%d %d' $((base & mask)) $(((base & mask) | (~mask & 0xFFFFFFFF)))
}

# The run needs exactly 172.30.32.0/23 (the Supervisor's peer address is 172.30.32.2). Refuse, before creating anything,
# when a Docker network, a host route or an interface address already overlaps it.
assert_hassio_subnet_free() {
    local first last other_first other_last cidr owner
    read -r first last <<<"$(cidr_bounds "$door_subnet")"
    while IFS='|' read -r owner cidr; do
        [[ "$cidr" == *.*.*.* ]] || continue
        read -r other_first other_last <<<"$(cidr_bounds "$cidr")"
        if ((other_first <= last && first <= other_last)); then
            printf 'refusing to run: the Home Assistant hassio subnet %s is already in use by %s (%s).\n' "$door_subnet" "$owner" "$cidr" >&2
            printf 'The harness needs exactly that subnet to reproduce the Supervisor peer address %s. Free it; a dashboard-harness-* network left\n' "$supervisor_ip" >&2
            printf 'by an interrupted run can be removed with: docker network rm <name>\n' >&2
            exit 1
        fi
    done < <(
        docker network ls -q | xargs -r docker network inspect \
            --format '{{range .IPAM.Config}}docker network {{$.Name}}|{{.Subnet}}{{"\n"}}{{end}}'
        if command -v ip >/dev/null 2>&1; then
            ip -4 -o route show | awk '$1 != "default" { print "host route|" $1 }'
            ip -4 -o addr show | awk '{ print "host interface " $2 "|" $4 }'
        fi
    )
}

create_network() {
    docker network create --driver bridge --internal --subnet "$door_subnet" --gateway "$door_gateway" \
        --ip-range "$door_range" "$network" >/dev/null
    network_created=1
}

# <name> <ip>: an idle container from the image under test with a fixed address; requests are run inside it.
start_helper() {
    docker run -d --name "$1" --network "$network" --ip "$2" --no-healthcheck \
        --read-only --cap-drop ALL --security-opt no-new-privileges:true --user 65534:65534 \
        --mount "type=bind,src=$door_dir,dst=/proof" \
        --entrypoint /usr/bin/sleep "$image" infinity >/dev/null
}

container_ip() {
    docker inspect "$1" --format "{{(index .NetworkSettings.Networks \"$network\").IPAddress}}"
}

# <helper> <app-ip> <path> <name> [header...]: GET <path> from <helper>. Leaves $door_dir/<name>.head and .body and sets
# door_status.
door_request() {
    local helper="$1" ip="$2" path="$3" name="$4"
    shift 4
    rm -f "$door_dir/$name".*
    docker exec "$helper" /bin/bash -c "$http_client"$'\n''http_get "$@"' _ "$ip" "$path" "/proof/$name" "$@" \
        || door_fail "GET $path from ${helper##*-} did not complete"
    door_status="$(awk 'NR == 1 { print $2 }' "$door_dir/$name.head")"
}

door_fail() {
    printf 'DOOR ASSERTION FAILED [%s]: %s\n' "$door_context" "$1" >&2
    exit 1
}

expect_equal() {
    [[ "$2" == "$3" ]] || door_fail "$1: expected [$3] but got [$2]"
}

# <name> <header>: the first value of a response header (case-insensitive), empty when absent
response_header() {
    sed -n "s/^$2:[[:space:]]*//Ip" "$door_dir/$1.head" | head -n1
}

# ---- Docker objects ------------------------------------------------------------------------------------------------

cleanup() {
    local status=$? name
    trap - EXIT
    if ((status != 0)); then
        while IFS= read -r name; do
            case "$name" in *-supervisor|*-intruder) continue ;; esac
            printf -- '--- last log lines of %s ---\n' "$name" >&2
            docker logs --tail 60 "$name" >&2 2>&1 || true
        done < <(docker ps -a --filter "name=^/${run_prefix}-" --format '{{.Names}}' 2>/dev/null || true)
    fi
    docker ps -aq --filter "name=^/${run_prefix}-" 2>/dev/null | xargs -r docker rm -f >/dev/null 2>&1 || true
    if [[ "$network_created" == 1 ]]; then docker network rm "$network" >/dev/null 2>&1 || true; fi
    if [[ -d "$run_root" ]]; then
        docker run --rm --network none --user 0 --entrypoint /bin/chown \
            --mount "type=bind,src=$run_root,dst=/proof" "$image" \
            -R "$(id -u):$(id -g)" /proof >/dev/null 2>&1 || true
    fi
    rm -rf "$run_root"
    exit "$status"
}

own_runtime() {
    local volume="$1"
    docker run --rm --network none --user 0 --entrypoint /bin/chown \
        --mount "type=bind,src=$volume,dst=/data" "$image" -R 0:0 /data
}

own_operator() {
    local volume="$1"
    docker run --rm --network none --user 0 --entrypoint /bin/chown \
        --mount "type=bind,src=$volume,dst=/data" "$image" \
        -R "$(id -u):$(id -g)" /data
}

assert_runtime_tree() {
    local volume="$1"
    docker run --rm --network none --user 0 --entrypoint /bin/bash \
        --mount "type=bind,src=$volume,dst=/data,readonly" "$image" -ceu '
            [[ -z "$(find /data -xdev \( ! -uid 0 -o ! -gid 0 \) -print -quit)" ]]
            [[ -z "$(find /data -xdev \( -type l -o -type b -o -type c -o -type p -o -type s \) -print -quit)" ]]
        '
}

# <dir> <display_name>: the options.json the Supervisor would write for this configuration
write_options() {
    /usr/bin/jq -n --arg name "$2" '{
      display_name: $name,
      audit_retention_days: 90,
      storage_floor_bytes: 1073741824,
      allow_ring_commands: false,
      ring_sample_camera_02_stream_entity: "",
      ring_sample_camera_04_stream_entity: "",
      ring_sample_camera_06_stream_entity: "",
      ring_sample_camera_08_stream_entity: ""
    }' >"$1/options.json"
}

# The app container: on the hassio network, never with a published port.
start_container() {
    local name="$1"
    local volume="$2"
    docker run -d --name "$name" --network "$network" \
        --read-only --tmpfs /tmp:rw,nosuid,nodev,noexec,size=64m \
        --cap-drop ALL --security-opt no-new-privileges:true \
        --user 0:0 \
        --mount "type=bind,src=$volume,dst=/data" \
        "$image" >/dev/null
}

wait_healthy() {
    local name="$1"
    for _ in $(seq 1 40); do
        [[ "$(docker inspect "$name" --format '{{if .State.Health}}{{.State.Health.Status}}{{end}}')" == healthy ]] && return 0
        [[ "$(docker inspect "$name" --format '{{.State.Running}}')" == true ]] || {
            docker logs "$name" >&2
            return 1
        }
        sleep 1
    done
    docker inspect "$name" --format '{{json .State.Health}}' >&2
    return 1
}

# No host binding of any kind: not at creation, not in the runtime view, and none requested with -P.
assert_unpublished() {
    local name="$1" bindings
    bindings="$(docker inspect "$name" --format '{{json .HostConfig.PortBindings}}')"
    [[ "$bindings" == '{}' || "$bindings" == null ]] || fail "$name has port bindings: $bindings"
    [[ "$(docker inspect "$name" --format '{{.HostConfig.PublishAllPorts}}')" == false ]] || fail "$name publishes all exposed ports"
    [[ -z "$(docker port "$name")" ]] || fail "$name has published ports: $(docker port "$name")"
    [[ "$(docker inspect "$name" --format '{{json .NetworkSettings.Ports}}')" != *HostPort* ]] || fail "$name has a host port in its network settings"
    [[ "$(docker inspect "$name" --format '{{.HostConfig.NetworkMode}}')" == "$network" ]] || fail "$name is not on the hassio network"
}

# Ingress (8099) is the container's only reachable TCP listener: no LAN or TLS listener, not even the base image's default
# port. Loopback-only sockets are not reachable from the network and are ignored; on a user-defined network Docker itself
# listens on 127.0.0.11 for its embedded DNS.
assert_single_listener() {
    local listeners
    listeners="$(docker exec "$1" awk '
        $4 == "0A" {
            split($2, address, ":")
            if (address[1] ~ /^......7F$/ || address[1] == "00000000000000000000000001000000") next
            print address[2]
        }' /proc/net/tcp /proc/net/tcp6 | sort -u)"
    [[ "$listeners" == 1FA3 ]] || fail "$1 listens on TCP ports (hex) [$(tr '\n' ' ' <<<"$listeners")], expected only 1FA3 (8099)"
}

# ---- served-bytes parity -------------------------------------------------------------------------------------------

# <app-ip>: for every asset of the image's web root that has precompressed siblings, the bytes served for the raw file,
# for <asset>.gz and for <asset>.br must decode to the same content. Everything is fetched by the Supervisor helper
# (172.30.32.2): no other peer is served. The dynamic shell files are covered by the door matrix instead.
parity_gate() {
    local ip="$1" listing="$run_root/parity-assets.tsv" requests="$run_root/parity-requests.tsv"
    local parity_dir="$door_dir/parity" asset kinds kind index=0 required checked=0 failures=0 raw_index= status=
    mkdir -p "$parity_dir"
    chmod 0777 "$parity_dir"
    docker run --rm --network none --entrypoint /usr/bin/find "$image" /opt/dashboard/wwwroot -type f -printf '%P\n' \
        | parity_assets >"$listing"
    for required in service-worker.js service-worker-assets.js; do
        awk -F'\t' -v wanted="$required" '$1 == wanted { found = 1 } END { exit found ? 0 : 1 }' "$listing" \
            || fail "$required and its .gz/.br siblings are missing from the image web root"
    done
    : >"$parity_dir/paths.txt"
    : >"$requests"
    while IFS=$'\t' read -r asset kinds; do
        for kind in raw ${kinds//$'\t'/ }; do
            if [[ "$kind" == raw ]]; then
                printf '/%s\n' "$(urlencode_path "$asset")" >>"$parity_dir/paths.txt"
            else
                printf '/%s.%s\n' "$(urlencode_path "$asset")" "$kind" >>"$parity_dir/paths.txt"
            fi
            printf '%s\t%s\t%s\n' "$index" "$asset" "$kind" >>"$requests"
            index=$((index + 1))
        done
    done <"$listing"
    printf 'served-bytes parity: %s assets, %s requests, all fetched from %s\n' "$(wc -l <"$listing")" "$index" "$supervisor_ip"
    docker exec "$supervisor" /bin/bash -c "$http_client"$'\n''
        i=0
        while IFS= read -r path; do
            http_get "$1" "$path" "/proof/parity/$i" "${@:2}" || echo "request $i ($path) failed" >&2
            i=$((i + 1))
        done </proof/parity/paths.txt' _ "$ip" "${chain[@]}" || fail 'the parity fetch did not complete'

    while IFS=$'\t' read -r index asset kind; do
        status="$(awk 'NR == 1 { print $2 }' "$parity_dir/$index.head" 2>/dev/null || true)"
        if [[ "$kind" == raw ]]; then
            raw_index="$index"
            checked=$((checked + 1))
            [[ "$status" == 200 ]] || { printf 'PARITY FAILED: %s raw is not served (HTTP %s)\n' "$asset" "${status:-none}" >&2; failures=$((failures + 1)); raw_index=; }
            continue
        fi
        [[ -n "$raw_index" ]] || continue
        if [[ "$status" != 200 ]]; then
            printf 'PARITY FAILED: %s.%s is not served (HTTP %s)\n' "$asset" "$kind" "${status:-none}" >&2
            failures=$((failures + 1))
        elif [[ "$kind" == gz ]]; then
            gzip -dc <"$parity_dir/$index.body" 2>/dev/null | cmp -s - "$parity_dir/$raw_index.body" \
                || { printf 'PARITY FAILED: %s.gz does not decode to the served raw bytes\n' "$asset" >&2; failures=$((failures + 1)); }
        else
            brotli --decompress --stdout <"$parity_dir/$index.body" 2>/dev/null | cmp -s - "$parity_dir/$raw_index.body" \
                || { printf 'PARITY FAILED: %s.br does not decode to the served raw bytes\n' "$asset" >&2; failures=$((failures + 1)); }
        fi
    done <"$requests"
    ((failures == 0)) || fail "$failures of $checked assets failed served-bytes parity (listed above)"
    while IFS=$'\t' read -r index asset kind; do
        [[ "$kind" == raw && ( "$asset" == service-worker.js || "$asset" == service-worker-assets.js ) ]] || continue
        printf 'actual served %s raw/gzip/Brotli parity: sha256 %s\n' "$asset" "$(sha256sum <"$parity_dir/$index.body" | cut -d' ' -f1)"
    done <"$requests"
}

# ---- the door ------------------------------------------------------------------------------------------------------

# <app-ip> <display_name> <icon>: what the Supervisor peer and an impostor add-on get from one running app.
door_matrix() {
    local ip="$1" name="$2" icon="$3" path set_cookie
    local prefixed_base='<base href="/api/hassio_ingress/tokentoken/" />'
    local root_base='<base href="/" />'
    door_context="display_name=$name"

    # The shell, from the Supervisor peer with the chain: document base from X-Ingress-Path, title from display_name.
    for path in / /index.html /deep/link/for/the/client/router; do
        door_request "$supervisor" "$ip" "$path" shell "${chain[@]}"
        expect_equal "GET $path status" "$door_status" 200
        expect_equal "GET $path content type" "$(response_header shell Content-Type | cut -d';' -f1)" text/html
        expect_equal "GET $path Cache-Control" "$(response_header shell Cache-Control)" no-store
        expect_equal "GET $path prefixed <base> count" "$(grep -oF "$prefixed_base" "$door_dir/shell.body" | wc -l)" 1
        expect_equal "GET $path <base> elements" "$(grep -o '<base ' "$door_dir/shell.body" | wc -l)" 1
        expect_equal "GET $path <title>" "$(grep -o '<title>[^<]*</title>' "$door_dir/shell.body")" "<title>$name</title>"
    done

    # Without X-Ingress-Path the document base is the root; the title is unchanged.
    door_request "$supervisor" "$ip" /index.html shell
    expect_equal 'GET /index.html without X-Ingress-Path status' "$door_status" 200
    expect_equal 'GET /index.html without X-Ingress-Path Cache-Control' "$(response_header shell Cache-Control)" no-store
    expect_equal 'GET /index.html without X-Ingress-Path root <base> count' "$(grep -oF "$root_base" "$door_dir/shell.body" | wc -l)" 1
    expect_equal 'GET /index.html without X-Ingress-Path <base> elements' "$(grep -o '<base ' "$door_dir/shell.body" | wc -l)" 1
    expect_equal 'GET /index.html without X-Ingress-Path <title>' "$(grep -o '<title>[^<]*</title>' "$door_dir/shell.body")" "<title>$name</title>"

    # The manifest carries the display name too.
    door_request "$supervisor" "$ip" /manifest.webmanifest manifest "${chain[@]}"
    expect_equal 'GET /manifest.webmanifest status' "$door_status" 200
    /usr/bin/jq -e --arg name "$name" '.name == $name and .short_name == $name' "$door_dir/manifest.body" >/dev/null \
        || door_fail "manifest name/short_name is not [$name]"

    # The API, with the chain: display name and icon from the option, and no admin without Home Assistant behind it.
    door_request "$supervisor" "$ip" /api/v1/bootstrap bootstrap "${chain[@]}"
    expect_equal 'GET /api/v1/bootstrap status' "$door_status" 200
    expect_equal 'bootstrap display.name' "$(/usr/bin/jq -er '.display.name' "$door_dir/bootstrap.body")" "$name"
    expect_equal 'bootstrap display.icon' "$(/usr/bin/jq -er '.display.icon' "$door_dir/bootstrap.body")" "$icon"
    expect_equal 'bootstrap identity.role' "$(/usr/bin/jq -er '.identity.role' "$door_dir/bootstrap.body")" user
    set_cookie="$(grep -i '^Set-Cookie: dashboard_csrf=' "$door_dir/bootstrap.head" | head -n1 || true)"
    [[ -n "$set_cookie" ]] || door_fail 'the first GET /api request did not issue the dashboard_csrf cookie'
    [[ "${set_cookie,,}" == *'path=/api/hassio_ingress/tokentoken/'* ]] || door_fail "dashboard_csrf is not scoped to the Ingress prefix: $set_cookie"
    [[ "${set_cookie,,}" == *'samesite=lax'* ]] || door_fail "dashboard_csrf is not SameSite=Lax: $set_cookie"
    [[ "${set_cookie,,}" != *httponly* ]] || door_fail "dashboard_csrf must be readable by the page (not HttpOnly): $set_cookie"

    # The API without the full chain is unauthenticated.
    door_request "$supervisor" "$ip" /api/v1/bootstrap noheaders
    expect_equal 'GET /api/v1/bootstrap without the headers' "$door_status" 401
    door_request "$supervisor" "$ip" /api/v1/bootstrap partial "${chain[0]}"
    expect_equal 'GET /api/v1/bootstrap with X-Ingress-Path only' "$door_status" 401
    door_request "$supervisor" "$ip" /api/v1/bootstrap partial "${chain[1]}"
    expect_equal 'GET /api/v1/bootstrap with X-Remote-User-Id only' "$door_status" 401

    # Health is answered for the Supervisor peer too.
    door_request "$supervisor" "$ip" /healthz health "${chain[@]}"
    expect_equal 'GET /healthz from the Supervisor' "$door_status" 200

    # Another add-on on the same network, with identical headers: refused with an empty body, except /healthz.
    door_request "$intruder" "$ip" /api/v1/bootstrap intruder "${chain[@]}"
    expect_equal 'GET /api/v1/bootstrap from another add-on' "$door_status" 403
    [[ ! -s "$door_dir/intruder.body" ]] || door_fail 'the refusal of GET /api/v1/bootstrap from another add-on has a body'
    for path in / /index.html /manifest.webmanifest /service-worker.js; do
        door_request "$intruder" "$ip" "$path" intruder "${chain[@]}"
        expect_equal "GET $path from another add-on" "$door_status" 403
        [[ ! -s "$door_dir/intruder.body" ]] || door_fail "the refusal of GET $path from another add-on has a body"
    done
    door_request "$intruder" "$ip" /healthz intruder "${chain[@]}"
    expect_equal 'GET /healthz from another add-on' "$door_status" 200
    expect_equal 'GET /healthz from another add-on body' "$(/usr/bin/jq -er '.status' "$door_dir/intruder.body")" healthy
}

# <display_name> <icon>: a fresh app configured with this display_name, put through the door matrix, then stopped.
door_for_display_name() {
    local name="$1" icon="$2" label="${1// /-}" volume container ip
    volume="$run_root/door-$label"
    container="$run_prefix-door-$label"
    mkdir -p "$volume"
    write_options "$volume" "$name"
    own_runtime "$volume"
    start_container "$container" "$volume"
    wait_healthy "$container"
    ip="$(container_ip "$container")"
    door_matrix "$ip" "$name" "$icon"
    docker stop --time 10 "$container" >/dev/null
    [[ "$(docker inspect "$container" --format '{{.State.ExitCode}}')" == 0 ]]
    docker rm "$container" >/dev/null
    printf 'door matrix passed for display_name %s (%s)\n' "$name" "$icon"
}

# ---- the run -------------------------------------------------------------------------------------------------------

main() {
    if [[ "${1:-}" == --check-manifest ]]; then
        [[ $# -eq 2 ]] || { printf 'usage: %s --check-manifest <config.yaml>\n' "$0" >&2; return 64; }
        check_manifest "$2" || return 1
        printf 'manifest ok: Ingress is the only door\n'
        return 0
    fi
    if [[ "${1:-}" == --list-parity-assets ]]; then
        [[ $# -eq 2 && -d "$2" ]] || { printf 'usage: %s --list-parity-assets <web-root>\n' "$0" >&2; return 64; }
        (cd "$2" && find . -type f -printf '%P\n') | parity_assets
        return 0
    fi
    [[ $# -eq 1 ]] || { printf 'usage: %s <local-image-reference>\n' "$0" >&2; return 64; }

    check_manifest "$manifest_path" || return 1
    image="$1"
    readonly image_id="$(docker image inspect "$image" --format '{{.Id}}')"
    printf 'image=%s\n' "$image_id"
    assert_hassio_subnet_free

    run_prefix="dashboard-harness-$$-$RANDOM"
    run_root="$(mktemp -d /tmp/dashboard-harness-container-XXXXXX)"
    data="$run_root/data"
    restored="$run_root/restored"
    door_dir="$run_root/door"
    network="$run_prefix-hassio"
    supervisor="$run_prefix-supervisor"
    intruder="$run_prefix-intruder"
    local container="$run_prefix-app"
    local restored_container="$run_prefix-restore"
    trap cleanup EXIT
    trap 'exit 130' INT
    trap 'exit 143' TERM

    mkdir -p "$data" "$restored" "$door_dir"
    chmod 0777 "$door_dir"
    write_options "$data" Overwatch
    own_runtime "$data"
    create_network
    start_helper "$supervisor" "$supervisor_ip"
    start_helper "$intruder" "$intruder_ip"
    [[ "$(container_ip "$supervisor")" == "$supervisor_ip" && "$(container_ip "$intruder")" == "$intruder_ip" ]] \
        || fail 'the helpers did not get their fixed hassio addresses'
    assert_unpublished "$supervisor"
    assert_unpublished "$intruder"

    start_container "$container" "$data"
    wait_healthy "$container"
    [[ "$(docker inspect "$container" --format '{{.Image}}')" == "$image_id" ]]

    local app_ip
    app_ip="$(container_ip "$container")"
    assert_unpublished "$container"
    assert_single_listener "$container"
    door_context=startup
    door_request "$supervisor" "$app_ip" /healthz health "${chain[@]}"
    expect_equal 'GET /healthz through the Supervisor peer' "$door_status" 200
    expect_equal 'GET /healthz status' "$(/usr/bin/jq -er '.status' "$door_dir/health.body")" healthy
    # Exercise the bytes actually served by the exact image, including the precompressed siblings.
    parity_gate "$app_ip"
    docker exec "$container" /bin/bash -c 'exec 3<>/dev/tcp/127.0.0.1/8099; printf "GET /healthz HTTP/1.0\r\nHost: 127.0.0.1:8099\r\n\r\n" >&3; grep -q "200 OK" <&3'
    [[ "$(docker inspect "$container" --format '{{.Config.User}}')" == '0:0' ]]
    [[ "$(docker inspect "$container" --format '{{.HostConfig.ReadonlyRootfs}}')" == true ]]
    [[ "$(docker inspect "$container" --format '{{json .HostConfig.CapDrop}}')" == '["ALL"]' ]]
    [[ "$(docker inspect "$container" --format '{{json .HostConfig.SecurityOpt}}')" == *no-new-privileges* ]]
    docker stop --time 10 "$container" >/dev/null
    [[ "$(docker inspect "$container" --format '{{.State.ExitCode}}')" == 0 ]]
    docker rm "$container" >/dev/null
    own_operator "$data"
    [[ -s "$data/dashboard.db" && -s "$data/push-protection.key" ]]
    [[ "$(sqlite3 "$data/dashboard.db" 'SELECT COUNT(*) FROM __EFMigrationsHistory;')" -ge 3 ]]

    local session_id=11111111-1111-1111-1111-111111111111
    # A demo-mode first boot seeds no durable configuration, so a bare restart would stay Demo and skip alarm recovery.
    # The saved row below (revision 1, the shipped default set) is what a configured install carries, making this boot Live.
    sqlite3 "$data/dashboard.db" "INSERT INTO Configurations (Id,Revision,Json) VALUES (1,1,'{\"EnabledCameras\":[\"sample-camera-01\",\"sample-camera-02\",\"sample-camera-03\",\"sample-camera-04\",\"sample-camera-05\",\"sample-camera-06\",\"sample-camera-07\",\"sample-camera-08\"],\"EnabledSirens\":[]}');"
    sqlite3 "$data/dashboard.db" "INSERT INTO AlarmSessions (Id,Phase,SirenIdsJson,UpdatedAt) VALUES ('$session_id','On','[\"sample-camera-04\"]','2026-08-31T00:00:00+00:00');"
    own_runtime "$data"
    start_container "$container" "$data"
    wait_healthy "$container"
    docker stop --time 10 "$container" >/dev/null
    [[ "$(docker inspect "$container" --format '{{.Image}}')" == "$image_id" ]]
    assert_runtime_tree "$data"
    own_operator "$data"
    [[ "$(sqlite3 "$data/dashboard.db" "SELECT Phase FROM AlarmSessions WHERE Id='$session_id';")" == Unknown ]]
    [[ "$(sqlite3 "$data/dashboard.db" "SELECT COUNT(*) FROM AlarmCommands WHERE SessionId='$session_id' AND Enabled=0;")" -ge 1 ]]
    [[ "$(sqlite3 "$data/dashboard.db" 'PRAGMA integrity_check;')" == ok ]]

    local entry
    while IFS= read -r entry; do
        case "$entry" in
            alarm-safety.jsonl|alarm-safety.jsonl.reserve|dashboard.db|options.json|push-protection.key|snapshots) ;;
            *) printf 'unexpected /data entry: %s\n' "$entry" >&2; exit 1 ;;
        esac
    done < <(find "$data" -xdev -mindepth 1 -maxdepth 1 -printf '%f\n' | sort)

    own_runtime "$data"
    docker run --rm --network none --user 0 --entrypoint /bin/tar \
        --mount "type=bind,src=$data,dst=/data,readonly" \
        --mount "type=bind,src=$run_root,dst=/proof" \
        "$image" --numeric-owner --sort=name --mtime='@0' -C /data -cf /proof/data-backup.tar .
    docker run --rm --network none --user 0 --entrypoint /bin/tar \
        --mount "type=bind,src=$restored,dst=/data" \
        --mount "type=bind,src=$run_root,dst=/proof,readonly" \
        "$image" --same-owner -C /data -xf /proof/data-backup.tar
    assert_runtime_tree "$restored"
    start_container "$restored_container" "$restored"
    wait_healthy "$restored_container"
    docker stop --time 10 "$restored_container" >/dev/null
    [[ "$(docker inspect "$restored_container" --format '{{.Image}}')" == "$image_id" ]]
    own_operator "$restored"
    [[ "$(sqlite3 "$restored/dashboard.db" "SELECT Phase FROM AlarmSessions WHERE Id='$session_id';")" == Unknown ]]
    [[ "$(sqlite3 "$restored/dashboard.db" 'PRAGMA integrity_check;')" == ok ]]

    door_for_display_name Overwatch mdi:eye-circle
    door_for_display_name 'Porch Patrol' mdi:doorbell-video
    door_for_display_name 'Night Owl' mdi:owl
    door_for_display_name Security mdi:shield-home

    printf 'container acceptance passed: health, Ingress-only door (no published port, single listener, Supervisor-peer gate, shell/bootstrap per display_name), /data migration, byte parity, clean shutdown, alarm recovery, backup restore\n'
}

# Sourced (for a harness self-test) the functions are defined and nothing runs.
if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    main "$@"
fi
