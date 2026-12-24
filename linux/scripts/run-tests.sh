#!/bin/sh
# run-tests.sh: runs the Linux host tests and the existing core tests (proof that nothing upstream was touched).
#
# Usage: linux/scripts/run-tests.sh [extra dotnet test arguments]
# Env:   DOTNET=<path of dotnet> (default: dotnet from PATH)
set -eu

here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
dotnet=${DOTNET:-dotnet}

echo "== Linux host tests =="
"$dotnet" test "$root/linux/tests/BrickController2.Linux.Tests" -c Release "$@"

echo "== core tests (BrickController2.Tests) =="
"$dotnet" test "$root/BrickController2/BrickController2.Tests" -c Release "$@"
