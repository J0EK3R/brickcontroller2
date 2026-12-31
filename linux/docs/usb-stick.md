# USB advertiser stick on the Linux host

The host can advertise through our ESP32-S3 USB advertiser stick (`ble-usb-advertiser`, serial protocol 1.1 to 1.3) instead of the kernel advertiser
of the Raspberry Pi. The stick has five real parallel advertising sets (firmware 0.4.0 with protocol 1.3: up to 16 sets, see below), an exact advertising interval per set and a keep-alive: when the host
disappears (crash, kill -9) the stick stops advertising after two seconds. The kernel advertiser keeps the last telegram on air for several
seconds (see `raspberry-pi.md`).

Only advertising is used. Scanning and GATT stay with BlueZ.

## Plug it in and switch it on

1. Install with `sudo ./install/install-linux.sh --with-stick-tools --enable`. This installs the udev rule `99-brickcontroller2-usb-stick.rules`
   (group `dialout`, no ModemManager probing) and `esptool` in `/opt/brickcontroller2-tools/venv` (needs `python3-venv` and network). The service
   unit puts the service user into the group `dialout`.
2. Plug the stick in and check: `ls -l /dev/serial/by-id` shows `usb-Espressif_USB_JTAG_serial_debug_unit_<mac>-if00 -> ../../ttyACM1`.
   The XN297L sniffer dongle has another USB identity; it is never opened (only devices with the identity `303A:1001` are candidates,
   and each of them has to answer the stick handshake `BC2ADV` before it is used).
3. Open the web UI, **Settings -> USB stick -> USB advertiser** and choose a mode. The status line below the row says what was found.

| Mode | Behaviour |
|---|---|
| `Off` (default) | The stick is not used and no serial port is opened. The host behaves exactly as without this feature. |
| `Auto` | A new advertising device gets a set of the stick when one is connected and a set is free, otherwise the kernel advertiser. |
| `Only` | The kernel advertiser is never used. Without a stick (or with all usable sets in use: 5, or 16 with a protocol 1.3 stick) a new device gets no advertiser; the status line says "Stick required but not found". |

The mode is stored in the preferences (`UsbAdvertiser`), and it applies to devices created afterwards. A device that already advertises keeps
its advertiser until it is disconnected and connected again (no live switching). A device created while the stick was missing stays on the
kernel advertiser until it is created again. With the stick unplugged while sets run, the sets are started again with their latest data
as soon as the stick comes back (hot plug is polled once per second).

### When the stick has no free set

A set belongs to a device TYPE, not to a single device: the core creates ONE advertiser (= one stick set) for the first connected device of a
type and every further device of the same type merges its channels into the same telegram on that set (`BluetoothAdvertisingDeviceHandler`,
one instance per `DeviceType`). Three MK4 hubs therefore use one set; to occupy n sets you need n devices of n different kinds. A running scan
that is not on the stick also takes advertiser devices and competes for sets.

When every set is leased and another device type connects:

| Mode | The new device | Where you see it |
|---|---|---|
| `Only` | Gets no advertiser: `connect` fails with `Error` (also on every retry, it is never reported as connected without an advertiser). | Warning in the journal ("USB stick has no free set (mode Only) ..."), a failed connect names the reason, on the web page ("No free advertising slot on the USB stick (Only mode). Release a device or set the stick mode to Auto.", also in German) and in the MCP error of `connect_device` (same sentence appended to `connect_failed`), the stick status line and hint, MCP `usb_stick_status` (`full`, `setsInUse`, `setsTotal`, `devicesWithoutSlot`). |
| `Auto` | Runs on the kernel advertiser (with the shaper when it is on). It stays there until it is connected again, a freed set is not taken over live. If the kernel advertiser is missing too it fails like `Only`. | Warning in the journal ("... the device uses the kernel advertiser"), hint "All sets of the stick are in use: further devices use the kernel advertiser." with the number of advertisers that run there, `usb_stick_status.devicesOnKernel`. |
| `Off` | Kernel advertiser, the stick is not asked. | |

The warning of the connection ("USB stick: no free advertising set, all N sets in use") and the warning of the host about the consequence for the
mode ("USB stick has no free set (mode ...)") are each logged at most once per 5 seconds; the first one is never lost and the next one after a pause
says how many were left out.

Two counters: `devicesWithoutSlot` counts the requests that were refused because the stick was full since a set was released last (a device that
retries counts every time). `devicesOnKernel` is a live count of the advertisers that run on the kernel advertiser right now, whatever the
reason (a full stick, no stick, mode `Off`); it follows connect, disconnect, reconnecting onto the stick, mode changes and the loss of the stick.
Devices of one type share one advertiser, so the count is of advertisers, not of devices.

The reason of a failed connect belongs to that connect attempt only: it is observed in the async flow of the connect, so an older refusal or a
refusal of another device never adds a hint to an unrelated failure. With `Auto` a full stick is no reason as long as the kernel advertiser takes
the device.

The advertising shaper of the kernel path (`raspberry-pi.md`) is not used for stick devices: the stick has its own sets and keep-alive. Devices
on the kernel advertiser keep the shaper.

## MCP tools

All tools have the prefix `usb_stick_` and need the MCP extension. Read-only tools are always allowed, the others need "allow control" (like
`advertising_shaper`). A tool that talks to the stick opens it on demand even when the mode is `Off`; the port closes again a few seconds
after the last use.

| Tool | Purpose |
|---|---|
| `usb_stick_status` | mode, state (`not_found`, `connected`, `idle`, `lost`, `incompatible`), port, by-id name, firmware, protocol, limits (`maxSets` plus, with protocol 1.3, `usableSets` = set ids the host may lease, `maxVirtualSets`, `physicalSets`), `shaperFlags`, the sets in use, all candidate ports, whether the firmware supports tuning (protocol 1.2). `probe:true` forces a handshake of the stick in use; `probeAll:true` also asks the sticks that are not in use and lists each with MAC address, firmware, state and whether it is the chosen one (`preferredStick`). |
| `usb_stick_set_mode` | `off`, `auto` or `only`; persisted. |
| `usb_stick_get_params` / `usb_stick_set_params` | host side parameters: `intervalUnits` and `txPowerDbm` that replace the values of every device set (null = what the device asks for), `clear` removes both, `restartSets` (default true) applies them to running sets at once, `persist` keeps them over a restart. `usb_stick_get_params` also lists the firmware tuning values when the firmware has them. |
| `usb_stick_stats` | host side: round trip times of SET_START / SET_UPDATE (min / avg / max / p95), failed requests, losses, reconnects, processing time of the stick for the telegrams of the test advertiser; `sample:true` asks the stick (running sets, parse errors, uptime); `firmware:true` adds the counters of the firmware (protocol 1.2: frames, update processing time min/avg/max, BLE errors; protocol 1.3: `shaperSlots`, `shaperCompletes`, `shaperSlotTimeouts`, `shaperGapMsMax`, `shaperStopLate`, `slotsMinusCompletes`, null with older firmware); `reset:true` zeroes the counters after reading (needs allow control). |
| `usb_stick_test_advertise` | `start`, `update`, `stop`, `stop_all` of a test set with any PDU type, flags field, interval, TX power and payload, independent of the devices; needs allow control AND allow raw send. `durationMs` stops it by itself. |
| `usb_stick_reset` | closes the port and opens it again with a new handshake (stops the test sets, restores the firmware defaults of the tuning); refused while devices of the host advertise through the stick. |
| `usb_stick_flash` / `usb_stick_flash_status` | write a firmware image onto a chosen stick with esptool (see "Firmware management"). |
| `usb_stick_firmware` | read only: bundled version, firmware of every stick, update available; `checkRelease:true` asks GitHub for the newest release. |
| `usb_stick_set_preferred` | `target` (MAC address or by-id name) or `clear:true`: the stick BC2 advertises through; needs allow control. |
| `usb_stick_get_firmware_tuning` / `usb_stick_set_firmware_tuning` | tuning values of the firmware (protocol 1.2, firmware 0.3.0 and newer): `chanMap` (1..7, bit0 = channel 37, bit1 = 38, bit2 = 39), `intervalSpread` (0..1024, 0.625 ms units), `updateMode` (0 in place, 1 restart the set) and, with protocol 1.3, `shaperMode` (0 off, 1 automatic above 5 sets, 2 always shaped), `slotEvents` (1..8), `minSends` (1..16), `maxAgeMs` (50..5000) and the read-only `shaperState` (0 direct, 1 shaped, also given as `shaperStateName`); volatile, applied to sets started afterwards; `not_supported` with an older firmware. |

## Optimising the firmware (the loop an agent can run on the Pi)

The Pi carries the stick and the sniffer dongle, so one agent can do everything:

1. `usb_stick_test_advertise` start a set with a known payload (for example `manufacturerId 65280`, `dataHex a55a0102030405060708`), interval and TX power.
2. Measure on air with the sniffer (`ble-sniffer-studio` MCP): how many telegrams per second, the gaps, the channels.
3. Change a parameter with `usb_stick_set_params` / `usb_stick_set_firmware_tuning`, or build another firmware, copy it to the Pi (`scp`) and call
   `usb_stick_flash`. Repeat from step 1; `usb_stick_stats` gives the figures of the host and of the firmware.

## Firmware management

**Settings -> USB stick** shows, below the mode row, the section *Stick firmware*: every connected stick (USB identity `303A:1001`) with its MAC address,
port, by-id name and state, and the buttons for the firmware. The same functions exist as MCP tools (see below).

* **List.** The list is read from sysfs (nothing is opened). The sticks are asked who they are (HELLO, the same handshake the connection uses) when the
  page opens, on *Reload list* and when a stick is plugged in or pulled; the stick the host advertises through is described from its open connection, its
  port is never opened a second time. States: *in use for advertising*, *BC2 firmware x.y.z (protocol a.b)*, *no BC2 firmware (does not answer)*,
  *port held by another program*, *being flashed*.
* **Identity.** A stick is identified by its MAC address (the USB serial number of the ESP32-S3 USB Serial/JTAG peripheral; it survives a re-plug that
  renumbers `ttyACM0` / `ttyACM2`). A board without a USB serial number is listed but cannot be flashed.
* **Install / reinstall.** *Install firmware* (a stick without BC2 firmware) or *Reinstall firmware* (a BC2 stick) opens a confirmation for exactly that
  stick. A stick that does not answer as BC2 firmware, and an image that is not a BC2 image, need an explicit checkbox before *Install now* is enabled.
* **Update.** *Update to x.y.z* appears only for a BC2 stick whose plain version is lower than the newest available version. A stick with an unknown or
  a newer version never gets an update; installing an older image is a *downgrade*, chosen explicitly in the confirmation (the page says so).
* **Image sources.** *Bundled image* (shipped in the package at `firmware/stick/`, works offline; folder override `BC2_STICK_FIRMWARE_DIR`),
  *Newest release* (GitHub release of `J0EK3R/ble-usb-advertiser`, asset `bc2-usb-advertiser-*-merged.bin`; only asked when you press *Check for updates*,
  never in the background; needs a SHA-256 from the release (`digest` field or a `.sha256` file), otherwise it is shown but not offered), and *Own file*
  (upload up to 8 MB). Every image is verified before it is written: size, SHA-256, ESP image header (chip id ESP32-S3, flash size) and, for BC2 images,
  the application descriptor (`bc2-usb-advertiser`). The checksum of a release comes from the same GitHub release as the image: it protects against a
  corrupted download only, not against a manipulated release. Downloads (release asset or `url`) must be https, also after redirects, and stop at 8 MB.
  A stick without a `/dev/serial/by-id` link is not written (the udev rule creates it).
* **Progress.** The job card shows the step (looking up, checking chip / MAC / flash size, writing with a progress bar, waiting, asking the stick),
  the firmware before and after, readable errors and the esptool output in *Details*.

### Which stick advertises

Several sticks can be plugged in. BC2 uses exactly one for advertising and the choice is predictable:

* **Chosen stick.** *Use for advertising* stores the MAC address (`UsbStickPreferredId`) and reconnects (refused while devices of the host advertise through
  the stick). With a choice, ONLY this stick is ever opened by the advertiser path; if it is not plugged in, BC2 uses no stick (the kernel advertiser in
  mode `Auto`) and the page says so. *Clear the choice* removes it.
* **No choice.** The sticks are tried in the order of their MAC address (not of the tty number, so a re-plug does not change it); the first one that answers
  is used. With two sticks plugged in the page shows a hint naming the stick it uses. Flashing a new stick never changes the choice; pin the stick you want
  BEFORE you flash a second one.

### What the flasher checks before it writes

The target is named explicitly (MAC address or by-id name; required when more than one stick is plugged in; with one stick it may be left out) and looked up
again from sysfs before every step that can renumber the port. Then, in this order:

1. The target is resolved (`target_not_found`, `target_ambiguous`, `target_no_mac`), its state is read, and a stick without BC2 firmware needs the overwrite
   confirmation (`needs_confirmation_overwrite`; MCP `overwriteUnknown:true`).
2. `esptool flash-id` runs on the by-id path of the target without writing: the chip must be an ESP32-S3 (`not_esp32s3`), the MAC reported by esptool must be the
   target's (`mac_mismatch`), the flash must hold the image (`flash_too_small`). Nothing is written when one of them fails.
3. If the target is the stick the host is connected to, its connection is closed first (devices of the host must not advertise through it: `sets_in_use`);
   another stick is flashed without touching that connection. The target is reserved while the job runs, so neither the hot plug poll nor a device creation
   opens it.
4. `esptool write-flash 0x0 <image>` (esptool 4: `write_flash`; the dialect is detected once with `esptool version`, deprecation notes of esptool 5 are no
   errors, only the exit code counts), then the host waits up to 15 s for the stick WITH THE SAME MAC to appear and answer HELLO. An answer of another stick never
   counts (`flash_failed`).

The image folder of the data directory (`<data>/stick-firmware/`) keeps the five newest copies. esptool is searched in `$BC2_ESPTOOL`, then
`/opt/brickcontroller2-tools/venv/bin/esptool`, then the PATH. When the chip does not enter its bootloader: unplug the stick, hold its button while plugging
it in (ROM download mode, same USB identity) and flash again.

### The bundled image

`linux/firmware/stick/` holds the merged image and `manifest.json` (`version`, `protocol`, `chip`, `flashSize`, `sha256`, `file`, `sourceCommit`). It is made
from a clean checkout of `ble-usb-advertiser` with its ESP-IDF build:

```
linux/scripts/make-stick-firmware.sh --source <checkout of ble-usb-advertiser> [--build <build dir>] [--esptool <path>]
```

The script refuses a dirty checkout and a build that is older than the sources, takes the version from the `BC2_FW_*` constants (what the firmware reports in
HELLO, not the git describe text inside the application descriptor) and merges with the dialect of the installed esptool. The package carries the folder as
`firmware/stick` next to the program (`/opt/brickcontroller2/firmware/stick`).

### MCP

`usb_stick_flash {target, source, path | url | contentBase64, sha256?, overwriteUnknown?, baud?, confirm:true}`:

* `target` MAC address or by-id name (required with more than one stick).
* `source` `bundled` (default), `release` (newest GitHub release, checksum required) or `path` / `url` / `contentBase64` (an own file; giving `path`, `url` or
  `contentBase64` implies it).
* `path` must be a file the service can read. The service runs sandboxed (systemd `PrivateTmp` and `ProtectHome`): it has its own empty `/tmp` and no
  access to `/home`, so a file the user sees there looks missing to it (`invalid_argument`, the message says so). Use `<data folder>/stick-firmware/`
  (default `/var/lib/brickcontroller2/stick-firmware/`) or a folder below `/opt/brickcontroller2`, or send the image as `contentBase64`.
* `contentBase64` carries the image itself, at most 8 MB (the image is about 0.5 MB, 8 MB is the flash size); the MCP request body of the Linux host
  may be up to about 11 MB for that (the base64 text of an 8 MB image plus 64 KB), only for requests with a valid token (every other MCP host keeps 64 KB). A larger image is refused (`invalid_image`
  or HTTP 413).
* `overwriteUnknown:true` confirms that a stick without BC2 firmware, or an image that is not a BC2 image, may be written.

`usb_stick_flash_status` returns `state`, `phase` (`resolving`, `prechecking`, `writing`, `waiting`, `verifying`, `done`, `failed`), `percent`, `target`,
`imageVersion`, `oldFirmware`, `newFirmware`, `error` and the log tail. `usb_stick_status` lists every stick (`mac`, `firmware`, `protocol`, `state`, `inUse`,
`preferred`) and `preferredStick`; `probeAll:true` asks the sticks that are not in use. `usb_stick_firmware` (read only) shows the bundled version, the
installed versions and, with `checkRelease:true`, the newest release. `usb_stick_set_preferred {target | clear:true}` chooses the stick for advertising
(needs allow control).

## On-air layout: the Flags field per telegram kind

The platform services of this host whiten MouldKing, JieStar, PowerBox and CaDA Rev1 telegrams for PDU byte 12 (no AD Flags field in front of the
manufacturer data, as on Android). The host therefore starts the set of such a telegram **without** the Flags field (SET_START flags bit 0 = 0,
ADV_IND), exactly like the kernel advertiser. Only the CaDA Rev2 telegram (company id 0xC200, 16 bytes) is not position dependent and gets the
Flags field (`02 01 06`, data at byte 15). The decision is `AdvertisingKinds.Of`; a telegram of another kind on a running set restarts the set
(stop, start). Up to 27 bytes of data fit without, 24 with the Flags field. The Windows host keeps the Flags field for everything (its services
whiten for byte 15); the shared set lease takes the choice as an optional argument.

| Telegram | Flags field | Manufacturer data at PDU byte |
|---|---|---|
| MouldKing, JieStar, PowerBox, CaDA Rev1 | no | 12 |
| CaDA Rev2 | yes | 15 |

## Troubleshooting

* Two sticks and the wrong one advertises: choose the stick in Settings -> USB stick (*Use for advertising*) or `usb_stick_set_preferred`.
* A stick is listed as *no BC2 firmware (does not answer)* although it has: it may still be booting, in its ROM bootloader, or another program holds the port; press *Reload list*.
* `no_stick` / state `not_found`: `ls -l /dev/serial/by-id`, `id` of the service user (`dialout`), `udevadm test` of the rule.
* State `incompatible`: the firmware speaks another protocol major version.
* State `lost` that does not recover: unplug and plug in again; `usb_stick_reset`.
* The stick is shared with nobody: a terminal program that has the port open keeps the host from using it.
