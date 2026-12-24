#!/bin/sh
# smoke-simulate.sh: starts the built host with --simulate on a free-ish port in a temp data dir, checks /healthz and
# the login redirect, optionally runs the Playwright UI smoke test, and stops the host again.
#
# Usage: linux/scripts/smoke-simulate.sh [--ui] [screenshot-dir]
# Needs a built host (dotnet build linux/BrickController2.Linux.slnx -c Release) and curl.
# --ui additionally runs ui-smoke.py (python playwright; on the dev container use ~/tools/imgvenv/bin/python).
set -eu

here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
ui=0
if [ "${1:-}" = "--ui" ]; then ui=1; shift; fi
shots=${1:-/tmp/bc2-smoke-shots}
mkdir -p "$shots"

dotnet=${DOTNET:-dotnet}
port=${BC2_SMOKE_PORT:-8791}
data=$(mktemp -d)
log="$data/host.log"
dll="$root/linux/src/BrickController2.Host/bin/Release/net10.0/BrickController2.Host.dll"

"$dotnet" "$dll" --simulate --data-dir "$data" --url "http://127.0.0.1:$port" >"$log" 2>&1 &
pid=$!
trap 'kill "$pid" 2>/dev/null || true; rm -rf "$data"' EXIT

# wait for the host to answer
i=0
until curl -fsS "http://127.0.0.1:$port/healthz" >/dev/null 2>&1; do
    i=$((i + 1))
    if [ "$i" -gt 40 ]; then echo "host did not start"; cat "$log"; exit 1; fi
    sleep 0.5
done
echo "healthz ok"

code=$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$port/")
[ "$code" = "302" ] && echo "unauthenticated / redirects to login" || { echo "expected 302, got $code"; exit 1; }

if [ "$ui" = 1 ]; then
    token=$(cat "$data/token")
    python=${PLAYWRIGHT_PYTHON:-python3}
    "$python" "$here/ui-smoke.py" "http://127.0.0.1:$port" "$token" "$shots"
fi
echo "smoke ok"
