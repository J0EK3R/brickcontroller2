#!/bin/sh
# publish-linux-ext-arm64.sh: the linux-arm64 tarball INCLUDING the MCP + MQTT extension. The host project references
# the glue project when it exists, so the normal publish already contains it; this wrapper only checks that and
# reports what ended up in the tarball.
# Usage: linux/scripts/publish-linux-ext-arm64.sh   (env DOTNET selects the dotnet executable)
set -eu

here=$(cd "$(dirname "$0")" && pwd)
linux=$(cd "$here/.." && pwd)

[ -f "$linux/src/BrickController2.Linux.Ext/BrickController2.Linux.Ext.csproj" ] || {
    echo "the glue project is missing: build this from the channel build/linux-web" >&2
    exit 1
}

"$here/publish-linux-arm64.sh"
tar -tzf "$linux/artifacts/brickcontroller2-linux-arm64.tar.gz" | grep -E 'BrickController2\.(Linux\.Ext|McpServer|Mqtt)\.dll' \
    || { echo "extension assemblies are missing from the tarball" >&2; exit 1; }
