#!/bin/sh
# smoke-simulate.sh: starts the built host with --simulate on a free-ish port in a temp data dir, checks /healthz and
# the login redirect, optionally runs the Playwright UI tests, and stops the host again.
#
# Usage: linux/scripts/smoke-simulate.sh [--ui] [screenshot-dir]
# Needs a built host (dotnet build linux/BrickController2.Linux.slnx -c Release) and curl.
# --ui additionally runs ui-smoke.py and the specs in linux/tests/ui, each against a freshly started host (they change
# the saved devices). Needs python playwright; on the dev container use PLAYWRIGHT_PYTHON=~/tools/imgvenv/bin/python.
# m2_integrations.py and m12_git_storage.py only run when the extension (MCP + MQTT + git storage) is built next to the host.
set -eu

here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
ui=0
if [ "${1:-}" = "--ui" ]; then ui=1; shift; fi
shots=${1:-/tmp/bc2-smoke-shots}
mkdir -p "$shots"

dotnet=${DOTNET:-dotnet}
port=${BC2_SMOKE_PORT:-8791}
python=${PLAYWRIGHT_PYTHON:-python3}
dll="$root/linux/src/BrickController2.Host/bin/Release/net11.0/BrickController2.Host.dll"
data=""
pid=""

# stops the running host (if any) and removes its data folder
stop_host() {
    if [ -n "$pid" ]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi
    if [ -n "$data" ]; then rm -rf "$data"; fi
    pid=""
    data=""
}
trap stop_host EXIT

# starts a fresh host in a new data folder and waits until it answers; the first argument (optional) is an extra option
# (the login specs start with --require-token, the access spec with the default: login off)
start_host() {
    data=$(mktemp -d)
    "$dotnet" "$dll" --simulate ${1:-} --data-dir "$data" --url "http://127.0.0.1:$port" >"$data/host.log" 2>&1 &
    pid=$!
    i=0
    until curl -fsS "http://127.0.0.1:$port/healthz" >/dev/null 2>&1; do
        i=$((i + 1))
        if [ "$i" -gt 40 ]; then echo "host did not start"; cat "$data/host.log"; exit 1; fi
        sleep 0.5
    done
}

start_host --require-token
echo "healthz ok"
code=$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$port/")
[ "$code" = "302" ] && echo "unauthenticated / redirects to login" || { echo "expected 302, got $code"; exit 1; }
stop_host

# default: no login
start_host
code=$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$port/")
[ "$code" = "200" ] && echo "default host needs no login" || { echo "expected 200, got $code"; exit 1; }
stop_host

if [ "$ui" = 1 ]; then
    for spec in ui-smoke.py m1_shell.py m3_devices.py m4_device_detail.py m5_creations.py m6_sequences.py m7_help_status.py m9_views.py m10_settings_tree.py m11_input.py m2_integrations.py m12_git_storage.py; do
        # the integrations spec needs the extension assembly next to the host
        if { [ "$spec" = m2_integrations.py ] || [ "$spec" = m12_git_storage.py ]; } && ! ls "$(dirname "$dll")"/BrickController2.Linux.Ext*.dll >/dev/null 2>&1; then continue; fi
        start_host --require-token
        path="$here/$spec"
        [ -f "$path" ] || path="$root/linux/tests/ui/$spec"
        (cd "$(dirname "$path")" && "$python" "$path" "http://127.0.0.1:$port" "$(cat "$data/token")" "$shots")
        stop_host
    done
    # the access token is off by default: this spec switches it on and off again
    start_host
    (cd "$root/linux/tests/ui" && "$python" m8_access.py "http://127.0.0.1:$port" "$(cat "$data/token")" "$shots")
    stop_host
fi
echo "smoke ok"
