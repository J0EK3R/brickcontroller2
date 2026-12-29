#!/bin/sh
# run-tests-ext.sh: runs the Linux host tests, the MCP/MQTT glue tests and the core tests (incl. the MCP, MQTT and git storage block
# tests). Needs a tree where the blocks featureblock/mcp, featureblock/mqtt and featureblock/git-storage are present (the channel build/linux-web).
#
# Usage: linux/scripts/run-tests-ext.sh [extra dotnet test arguments]
# Env:   DOTNET=<path of dotnet> (default: dotnet from PATH)
set -eu

here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
dotnet=${DOTNET:-dotnet}

"$here/run-tests.sh" "$@"

echo "== extension glue tests (MCP, MQTT, git storage) =="
"$dotnet" test "$root/linux/tests/BrickController2.Linux.Ext.Tests" -c Release "$@"
