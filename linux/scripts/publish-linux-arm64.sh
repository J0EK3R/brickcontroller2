#!/bin/sh
# publish-linux-arm64.sh: builds the self-contained linux-arm64 release tarball
# (linux/artifacts/brickcontroller2-linux-arm64.tar.gz) containing the host, install-linux.sh and the systemd unit.
# Usage: linux/scripts/publish-linux-arm64.sh   (env DOTNET selects the dotnet executable)
set -eu

here=$(cd "$(dirname "$0")" && pwd)
linux=$(cd "$here/.." && pwd)
dotnet=${DOTNET:-dotnet}
out="$linux/artifacts/brickcontroller2-linux-arm64"
tarball="$linux/artifacts/brickcontroller2-linux-arm64.tar.gz"

rm -rf "$out" "$tarball"
# No trimming: Blazor, Autofac and the core use reflection.
"$dotnet" publish "$linux/src/BrickController2.Host" -c Release -r linux-arm64 --self-contained \
    -p:PublishSingleFile=false -p:DebugType=none -o "$out"

# Installer + unit travel inside the tarball next to the application files.
mkdir -p "$out/install"
cp "$here/install-linux.sh" "$linux/packaging/brickcontroller2.service" "$linux/packaging/99-brickcontroller2-usb-stick.rules" "$out/install/"
# The assembly cannot be called "brickcontroller2" (clashes with the core project name), so the executable the
# service and the /usr/local/bin link use is a tiny launcher for the real apphost.
cat > "$out/brickcontroller2" <<'LAUNCHER'
#!/bin/sh
# Launcher: resolves its own (symlinked) location and starts the host executable next to it.
self=$(readlink -f "$0")
exec "$(dirname "$self")/BrickController2.Host" "$@"
LAUNCHER
chmod +x "$out/install/install-linux.sh" "$out/brickcontroller2" "$out/BrickController2.Host"

tar -C "$linux/artifacts" -czf "$tarball" brickcontroller2-linux-arm64
echo "created $tarball"
