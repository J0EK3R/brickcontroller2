#!/bin/sh
# smoke-stick.sh: UI smoke test of the firmware panel (Settings, USB stick) with two fake sticks and a fake esptool, in a headless browser.
# Starts its own host with --simulate (the fake sticks have to exist before it starts); stores screenshots in the given folder.
#
# Usage: linux/scripts/smoke-stick.sh [screenshot-dir]
# Needs a built host (dotnet build linux/BrickController2.Linux.slnx -c Release) and python playwright
# (dev container: PLAYWRIGHT_PYTHON=~/tools/imgvenv/bin/python, LD_LIBRARY_PATH=$HOME/chromelibs/usr/lib/x86_64-linux-gnu).
set -eu

here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
shots=${1:-/tmp/bc2-stick-shots}
python=${PLAYWRIGHT_PYTHON:-python3}
dll="$root/linux/src/BrickController2.Host/bin/Release/net10.0/BrickController2.Host.dll"

cd "$root/linux/tests/ui" && "$python" m13_stick_firmware.py "$dll" "$shots"
