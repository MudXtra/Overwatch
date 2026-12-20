#!/bin/bash
# Behavioural proof of dashboard-healthcheck inside the real packaged image.
# A small Perl server stands in for the dashboard (PID 1 carries the DLL name the check looks for) and answers on the
# Ingress port the way the real server answers GET /healthz; each scenario changes one thing.
#
#   VerifyHealthcheck.sh <repository-root> <scenario> <pass|fail>
#
# scenarios: healthy | wrong-status | server-error | no-listener | stalled | no-database
set -euo pipefail
[[ $# -eq 3 ]] || exit 64
readonly root="$1"
readonly scenario="$2"
readonly expectation="$3"
case "$scenario" in healthy|wrong-status|server-error|no-listener|stalled|no-database) ;; *) exit 64 ;; esac
case "$expectation" in pass|fail) ;; *) exit 64 ;; esac

readonly evidence="${PACKAGE_EVIDENCE_DIRECTORY:-/tmp}"
mkdir -p "$evidence"
readonly proof="$(mktemp -d "$evidence/healthcheck-$scenario-XXXXXX")"
readonly context="$proof/source"
readonly tag="camera-security-dashboard:healthcheck-regression-$(basename "$proof" | tr A-Z a-z)"
readonly container="dashboard-harness-healthcheck-$$-$RANDOM"
exec > >(tee "$proof/receipt.log") 2>&1
trap 'status=$?; printf "exit=%s at=%s\n" "$status" "$(date -u +%FT%TZ)"; docker rm -f "$container" >/dev/null 2>&1 || true; docker rmi -f "$tag" >/dev/null 2>&1 || true; if [[ "$status" == 0 && -z "${PACKAGE_EVIDENCE_DIRECTORY:-}" ]]; then rm -rf "$proof"; fi; exit "$status"' EXIT
printf 'start=%s scenario=%s expect=%s evidence=%s\n' "$(date -u +%FT%TZ)" "$scenario" "$expectation" "$proof"

mkdir "$context"
tar -C "$root" -cf "$proof/inputs.tar" .dockerignore deploy/home-assistant-app/Dockerfile deploy/home-assistant-app/rootfs
tar -xf "$proof/inputs.tar" -C "$context"
mkdir -p "$context/artifacts/stage4-image/server"
printf 'healthcheck packaging regression\n' > "$context/artifacts/stage4-image/server/fixture.txt"
docker buildx build --platform linux/amd64 --provenance=false --sbom=false --load \
    --tag "$tag" --file "$context/deploy/home-assistant-app/Dockerfile" "$context" >/dev/null

fake_server="$(cat <<'PERL'
# CameraSecurityDashboard.Server.dll -- the health check looks for this name in PID 1's command line.
use strict; use warnings; use IO::Socket::INET;
$SIG{PIPE} = 'IGNORE';
my $mode = $ENV{SCENARIO} // 'healthy';
if ($mode ne 'no-database') { open(my $db, '>', '/data/dashboard.db') or die "db: $!"; print $db 'x'; close $db; }
if ($mode eq 'no-listener') { sleep 600; exit 0; }
my $server = IO::Socket::INET->new(LocalAddr => '127.0.0.1', LocalPort => 8099, Listen => 5, ReuseAddr => 1) or die "listen: $!";
while (my $client = $server->accept) {
    my $request = <$client> // '';
    while (defined(my $line = <$client>)) { last if $line =~ /^\r?\n$/; }
    if ($mode eq 'stalled') { sleep 30; close $client; next; }
    my ($status, $body) = ('200 OK', '{"status":"healthy"}');
    ($status, $body) = ('503 Service Unavailable', '') if $mode eq 'server-error';
    $body = '{"status":"degraded"}' if $mode eq 'wrong-status';
    ($status, $body) = ('404 Not Found', '') unless $request =~ m{^GET /healthz HTTP/1\.[01]\r?\n?$};
    print $client "HTTP/1.1 $status\r\nContent-Type: application/json\r\nContent-Length: " . length($body) . "\r\nConnection: close\r\n\r\n$body";
    close $client;
}
PERL
)"

readiness="$(cat <<'READY'
[[ "$SCENARIO" == no-database ]] || [[ -s /data/dashboard.db ]] || exit 1
[[ "$SCENARIO" == no-listener ]] && exit 0
awk '$4 == "0A" && $2 ~ /:1FA3$/ { found = 1 } END { exit found ? 0 : 1 }' /proc/net/tcp
READY
)"

docker run -d --name "$container" --network none --read-only --cap-drop ALL --security-opt no-new-privileges:true \
    --tmpfs /data:rw,nosuid,nodev,noexec,mode=0755 --env "SCENARIO=$scenario" --no-healthcheck \
    --entrypoint /usr/bin/perl "$tag" -e "$fake_server" >/dev/null
# The stand-in must be up (or deliberately absent) before the probe runs. Readiness is read from the kernel socket table
# so that no connection is made to the stand-in before the probe under test.
ready=0
for _ in $(seq 1 100); do
    [[ "$(docker inspect "$container" --format '{{.State.Running}}')" == true ]] || { docker logs "$container" >&2; exit 1; }
    if docker exec "$container" /bin/bash -c "$readiness"; then ready=1; break; fi
    sleep 0.2
done
[[ "$ready" == 1 ]] || { printf 'FAILED: the stand-in server did not come up\n' >&2; docker logs "$container" >&2; exit 1; }

# The probe is timed inside the container so that Docker's own exec overhead is not counted against its budget.
timed_probe="$(cat <<'TIMED'
start="$(date +%s.%N)"
status=0
/usr/local/bin/dashboard-healthcheck || status=$?
awk -v start="$start" -v end="$(date +%s.%N)" -v status="$status" 'BEGIN { printf "%d %.2f\n", status, end - start }'
TIMED
)"
read -r status elapsed < <(docker exec "$container" /bin/bash -c "$timed_probe")
printf 'healthcheck exit=%s elapsed=%ss\n' "$status" "$elapsed"

if [[ "$expectation" == pass ]]; then
    [[ "$status" == 0 ]] || { printf 'FAILED: the healthy dashboard was reported unhealthy (exit %s)\n' "$status" >&2; exit 1; }
else
    [[ "$status" != 0 ]] || { printf 'FAILED: scenario %s was reported healthy\n' "$scenario" >&2; exit 1; }
    # Docker allows the check three seconds; a stalled server must be cut off inside that bound.
    awk -v elapsed="$elapsed" 'BEGIN { exit (elapsed < 3.0) ? 0 : 1 }' || { printf 'FAILED: the check took %ss, beyond the 3s HEALTHCHECK timeout\n' "$elapsed" >&2; exit 1; }
fi
printf 'dashboard-healthcheck scenario %s: PASS\n' "$scenario"
