#!/bin/sh
# install-linux.sh: installs BrickController2 (web host) as a systemd service.
#
# Run from the unpacked release tarball (brickcontroller2-linux-arm64/install/install-linux.sh) as root:
#   sudo ./install/install-linux.sh [--enable] [--no-lan] [--uninstall [--purge]] [--dest-root DIR]
#
#   --enable       enable + start the service and print the access token
#   --with-stick-tools  prepare the optional USB advertiser stick: udev rule, esptool in /opt/brickcontroller2-tools/venv (needs python3-venv + network)
#   --no-lan       listen on 127.0.0.1 only (default: all interfaces, port 8790)
#   --uninstall    remove service, program and link (data in /var/lib/brickcontroller2 is kept)
#   --purge        with --uninstall: also delete the data folder and the service user
#   --dest-root D  install below D instead of / (dry run for tests; no user, no systemctl)
set -eu

enable=0; lan=1; uninstall=0; purge=0; stick=0; root=""
while [ $# -gt 0 ]; do
    case "$1" in
        --enable) enable=1 ;;
        --no-lan) lan=0 ;;
        --with-stick-tools) stick=1 ;;
        --uninstall) uninstall=1 ;;
        --purge) purge=1 ;;
        --dest-root) shift; root=${1:?--dest-root needs a directory} ;;
        -h|--help) sed -n '2,13p' "$0"; exit 0 ;;
        *) echo "unknown option: $1" >&2; exit 2 ;;
    esac
    shift
done

here=$(cd "$(dirname "$0")" && pwd)
src=$(cd "$here/.." && pwd)                   # unpacked tarball root
opt="$root/opt/brickcontroller2"
link="$root/usr/local/bin/brickcontroller2"
unit="$root/etc/systemd/system/brickcontroller2.service"
data="$root/var/lib/brickcontroller2"
svcuser=brickcontroller2

# Real install: root and systemd are required; a dry run (--dest-root) touches neither.
if [ -z "$root" ] && [ "$(id -u)" -ne 0 ]; then echo "run as root (sudo)" >&2; exit 1; fi

run_systemctl() { [ -n "$root" ] || systemctl "$@"; }

if [ "$uninstall" = 1 ]; then
    run_systemctl disable --now brickcontroller2.service 2>/dev/null || true
    rm -f "$unit" "$link"
    rm -rf "$opt"
    run_systemctl daemon-reload
    if [ "$purge" = 1 ]; then
        rm -rf "$data"
        [ -n "$root" ] || userdel "$svcuser" 2>/dev/null || true
    fi
    echo "BrickController2 removed (data kept: $([ "$purge" = 1 ] && echo no || echo yes))"
    exit 0
fi

[ -x "$src/brickcontroller2" ] || { echo "brickcontroller2 not found next to install/ - run from the unpacked tarball" >&2; exit 1; }

# Warnings only: the service can be installed first and Bluetooth fixed later.
if [ -z "$root" ]; then
    systemctl is-active --quiet bluetooth 2>/dev/null || echo "WARNING: bluetoothd is not active (apt install bluez; systemctl enable --now bluetooth)" >&2
    ldconfig -p 2>/dev/null | grep -q libicu || echo "WARNING: libicu not found (apt install libicu-dev or libicu72)" >&2
    # Service user: system account, member of "bluetooth" for the org.bluez D-Bus policy.
    id "$svcuser" >/dev/null 2>&1 || useradd --system --home-dir /var/lib/brickcontroller2 --shell /usr/sbin/nologin "$svcuser"
    getent group bluetooth >/dev/null || groupadd --system bluetooth
    usermod -aG bluetooth "$svcuser"
    # Fresh Raspberry Pi OS images ship with the Bluetooth radio soft-blocked (adapter DOWN); BlueZ refuses to power
    # it on while rfkill blocks it, so release the block once (systemd-rfkill remembers it across reboots).
    command -v rfkill >/dev/null 2>&1 && rfkill unblock bluetooth || true
fi

# Program files (replace the previous version completely).
rm -rf "$opt"
mkdir -p "$opt" "$(dirname "$link")" "$(dirname "$unit")" "$data"
cp -a "$src/." "$opt/"
rm -rf "$opt/install"
# The firmware image of the stick must be readable by the service user (it runs with ProtectHome and writes only below its data folder).
[ -d "$opt/firmware" ] && chmod -R a+rX "$opt/firmware"
ln -sfn /opt/brickcontroller2/brickcontroller2 "$link"

# Unit; --no-lan restricts the listen address.
cp "$here/brickcontroller2.service" "$unit"
[ "$lan" = 1 ] || sed -i 's|http://0.0.0.0:8790|http://127.0.0.1:8790|' "$unit"
chmod 644 "$unit"
if [ -z "$root" ]; then chown -R "$svcuser:$svcuser" "$data"; chmod 750 "$data"; fi

# Optional: the USB advertiser stick. The udev rule gives the group "dialout" (the unit adds it to the service) the device; esptool
# lives outside /opt/brickcontroller2 because that folder is replaced by every install.
if [ "$stick" = 1 ]; then
    mkdir -p "$root/etc/udev/rules.d"
    cp "$here/99-brickcontroller2-usb-stick.rules" "$root/etc/udev/rules.d/"
    if [ -z "$root" ]; then
        udevadm control --reload-rules 2>/dev/null && udevadm trigger --subsystem-match=tty 2>/dev/null || true
        tools=/opt/brickcontroller2-tools
        mkdir -p "$tools"
        if [ ! -x "$tools/venv/bin/esptool" ]; then
            python3 -m venv "$tools/venv" && "$tools/venv/bin/pip" install --quiet esptool \
                || echo "WARNING: esptool could not be installed (apt install python3-venv; needs network). Flashing the stick stays unavailable." >&2
        fi
    fi
    echo "USB stick: udev rule installed, esptool in /opt/brickcontroller2-tools/venv (switch the stick on in Settings -> USB stick)"
fi

run_systemctl daemon-reload
echo "installed to $opt (link $link, unit $unit)"

if [ "$enable" = 1 ]; then
    run_systemctl enable brickcontroller2.service
    run_systemctl restart brickcontroller2.service   # also picks up a new version when already running
    if [ -z "$root" ]; then
        # The token file is created at first start; wait briefly for it.
        i=0; while [ ! -s "$data/token" ] && [ $i -lt 30 ]; do sleep 1; i=$((i + 1)); done
        echo "Web UI:   http://$(hostname -f 2>/dev/null || hostname):8790"
        echo "Token:    $(cat "$data/token" 2>/dev/null || echo '(not created yet)')"
        echo "Token file: $data/token (readable by root and $svcuser only)"
    fi
else
    echo "not started; run: systemctl enable --now brickcontroller2   (token: $data/token)"
fi
