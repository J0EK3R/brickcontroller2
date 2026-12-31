#!/bin/sh
# make-stick-firmware.sh: builds the merged image of the BC2 USB advertiser stick firmware that the host ships in linux/firmware/stick
# (image + manifest.json). The image is merged from the parts of an ESP-IDF build of the firmware repository, with the esptool that is
# installed here (esptool 5 spells options with hyphens, esptool 4 with underscores).
#
# Usage: linux/scripts/make-stick-firmware.sh --source <firmware checkout> [--build <build dir>] [--out <folder>] [--esptool <path>]
#   --source   checkout of ble-usb-advertiser at the commit to ship (must be clean, so the recorded commit is the truth)
#   --build    ESP-IDF build directory of that checkout (default <source>/build); must be newer than every source file
#   --out      target folder (default linux/firmware/stick)
#   --esptool  esptool executable (default: BC2_ESPTOOL, else esptool / esptool.py from the PATH)
# Output: bc2-usb-advertiser-<version>-merged.bin and manifest.json (version, protocol, chip, flashSize, sha256, file, sourceCommit).
# The version comes from the BC2_FW_* constants of the sources (the firmware reports them in HELLO), NOT from the git describe text
# inside the application descriptor.
set -eu

here=$(cd "$(dirname "$0")" && pwd)
source_dir=""; build_dir=""; out="$here/../firmware/stick"; esptool="${BC2_ESPTOOL:-}"
while [ $# -gt 0 ]; do
    case "$1" in
        --source) source_dir="$2"; shift ;;
        --build) build_dir="$2"; shift ;;
        --out) out="$2"; shift ;;
        --esptool) esptool="$2"; shift ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
    shift
done
[ -n "$source_dir" ] || { echo "--source is required" >&2; exit 2; }
build_dir=${build_dir:-$source_dir/build}
if [ -z "$esptool" ]; then
    esptool=$(command -v esptool 2>/dev/null || command -v esptool.py 2>/dev/null || true)
fi
[ -n "$esptool" ] || { echo "esptool not found (set BC2_ESPTOOL or --esptool)" >&2; exit 1; }

header="$source_dir/components/bc2_protocol/include/bc2_protocol.h"
[ -f "$header" ] && [ -f "$build_dir/flash_args" ] || { echo "not a firmware checkout with a build: $source_dir / $build_dir" >&2; exit 1; }

# The commit must be the real source of the build: clean tree, build newer than every source file.
[ -z "$(git -C "$source_dir" status --porcelain --untracked-files=no)" ] || { echo "the checkout has uncommitted changes" >&2; exit 1; }
app="$build_dir/bc2-usb-advertiser.bin"
[ -f "$app" ] || { echo "$app is missing: build the firmware first" >&2; exit 1; }
stale=$(find "$source_dir/components" "$source_dir/main" "$source_dir/CMakeLists.txt" "$source_dir/sdkconfig.defaults" -type f -newer "$app" 2>/dev/null | head -1)
[ -z "$stale" ] || { echo "the build is older than the sources ($stale): rebuild it" >&2; exit 1; }
commit=$(git -C "$source_dir" rev-parse --short=7 HEAD)

# Version and protocol of the sources.
define() { sed -n "s/^#define $1 \([0-9]*\).*/\1/p" "$header" | head -1; }
version="$(define BC2_FW_MAJOR).$(define BC2_FW_MINOR).$(define BC2_FW_PATCH)"
protocol="$(define BC2_PROTO_MAJOR).$(define BC2_PROTO_MINOR)"

# Dialect of this esptool: "esptool v5.x" prints hyphenated options, esptool 4 wants underscores.
major=$("$esptool" version 2>/dev/null | sed -n 's/.*v\([0-9][0-9]*\)\..*/\1/p' | head -1)
if [ "${major:-4}" -ge 5 ]; then merge=merge-bin; sep=-; else merge=merge_bin; sep=_; fi

# flash_args: first line the flash options, then "<address> <file>" pairs. The pairs are given by address.
options=$(head -1 "$build_dir/flash_args")
flash_mode=$(echo "$options" | sed -n 's/.*--flash[_-]mode \([a-z]*\).*/\1/p')
flash_freq=$(echo "$options" | sed -n 's/.*--flash[_-]freq \([0-9a-z]*\).*/\1/p')
flash_size=$(echo "$options" | sed -n 's/.*--flash[_-]size \([0-9A-Za-z]*\).*/\1/p')
parts=$(tail -n +2 "$build_dir/flash_args" | sort -k1,1 | sed "s|^\([^ ]*\) \(.*\)|\1 $build_dir/\2|" | tr '\n' ' ')

mkdir -p "$out"
file="bc2-usb-advertiser-$version-merged.bin"
rm -f "$out"/bc2-usb-advertiser-*-merged.bin
# shellcheck disable=SC2086 # $parts is a list of address/file words on purpose
"$esptool" --chip esp32s3 "$merge" -o "$out/$file" --flash${sep}mode "$flash_mode" --flash${sep}freq "$flash_freq" --flash${sep}size "$flash_size" $parts

sha=$(sha256sum "$out/$file" | cut -d' ' -f1)
cat > "$out/manifest.json" <<JSON
{
  "version": "$version",
  "protocol": "$protocol",
  "chip": "esp32s3",
  "flashSize": "$flash_size",
  "sha256": "$sha",
  "file": "$file",
  "sourceCommit": "$commit"
}
JSON
echo "wrote $out/$file ($version, protocol $protocol, commit $commit, sha256 $sha)"
