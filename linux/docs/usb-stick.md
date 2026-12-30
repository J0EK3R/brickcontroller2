# USB advertiser stick on the Linux host

The host can advertise through our ESP32-S3 USB advertiser stick (`ble-usb-advertiser`, serial protocol 1.1) instead of the kernel advertiser
of the Raspberry Pi. The stick has five real parallel advertising sets, an exact advertising interval per set and a keep-alive: when the host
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
| `Only` | The kernel advertiser is never used. Without a stick (or with all five sets in use) a new device gets no advertiser; the status line says "Stick required but not found". |

The mode is stored in the preferences (`UsbAdvertiser`), and it applies to devices created afterwards. A device that already advertises keeps
its advertiser until it is disconnected and connected again (no live switching). A device created while the stick was missing stays on the
kernel advertiser until it is created again. With the stick unplugged while sets run, the sets are started again with their latest data
as soon as the stick comes back (hot plug is polled once per second).

The advertising shaper of the kernel path (`raspberry-pi.md`) is not used for stick devices: the stick has its own sets and keep-alive. Devices
on the kernel advertiser keep the shaper.

## MCP tools

All tools have the prefix `usb_stick_` and need the MCP extension. Read-only tools are always allowed, the others need "allow control" (like
`advertising_shaper`). A tool that talks to the stick opens it on demand even when the mode is `Off`; the port closes again a few seconds
after the last use.

| Tool | Purpose |
|---|---|
| `usb_stick_status` | mode, state (`not_found`, `connected`, `idle`, `lost`, `incompatible`), port, by-id name, firmware, protocol, limits, the sets in use, all candidate ports, whether the firmware supports tuning (protocol 1.2). `probe:true` forces a handshake. |
| `usb_stick_set_mode` | `off`, `auto` or `only`; persisted. |
| `usb_stick_get_params` / `usb_stick_set_params` | host side parameters: `intervalUnits` and `txPowerDbm` that replace the values of every device set (null = what the device asks for), `clear` removes both, `restartSets` (default true) applies them to running sets at once, `persist` keeps them over a restart. `usb_stick_get_params` also lists the firmware tuning values when the firmware has them. |
| `usb_stick_stats` | host side: round trip times of SET_START / SET_UPDATE (min / avg / max / p95), failed requests, losses, reconnects, processing time of the stick for the telegrams of the test advertiser; `sample:true` asks the stick (running sets, parse errors, uptime); `firmware:true` adds the counters of the firmware (protocol 1.2: frames, update processing time min/avg/max, BLE errors); `reset:true` zeroes the counters after reading (needs allow control). |
| `usb_stick_test_advertise` | `start`, `update`, `stop`, `stop_all` of a test set with any PDU type, flags field, interval, TX power and payload, independent of the devices; needs allow control AND allow raw send. `durationMs` stops it by itself. |
| `usb_stick_reset` | closes the port and opens it again with a new handshake (stops the test sets, restores the firmware defaults of the tuning); refused while devices of the host advertise through the stick. |
| `usb_stick_flash` / `usb_stick_flash_status` | write a firmware image onto the stick with esptool (see below). |
| `usb_stick_get_firmware_tuning` / `usb_stick_set_firmware_tuning` | tuning values of the firmware (protocol 1.2, firmware 0.3.0 and newer): `chanMap` (1..7, bit0 = channel 37, bit1 = 38, bit2 = 39), `intervalSpread` (0..1024, 0.625 ms units), `updateMode` (0 in place, 1 restart the set); volatile, applied to sets started afterwards; `not_supported` with an older firmware. |

## Optimising the firmware (the loop an agent can run on the Pi)

The Pi carries the stick and the sniffer dongle, so one agent can do everything:

1. `usb_stick_test_advertise` start a set with a known payload (for example `manufacturerId 65280`, `dataHex a55a0102030405060708`), interval and TX power.
2. Measure on air with the sniffer (`ble-sniffer-studio` MCP): how many telegrams per second, the gaps, the channels.
3. Change a parameter with `usb_stick_set_params` / `usb_stick_set_firmware_tuning`, or build another firmware, copy it to the Pi (`scp`) and call
   `usb_stick_flash`. Repeat from step 1; `usb_stick_stats` gives the figures of the host and of the firmware.

## Flashing from the Pi

`usb_stick_flash {path | url | contentBase64, sha256?, baud?, confirm:true}` runs `esptool --chip esp32s3 --port <port> --before default_reset --after hard_reset
write_flash 0x0 <image>` on the USB Serial/JTAG port of the stick: esptool puts the chip into its ROM bootloader through the DTR/RTS
sequence of the port, no button is needed. The image is the merged image of the firmware release (`bc2-usb-advertiser-*-merged.bin`).
The firmware is built on another machine (ESP-IDF is too heavy for the Pi) and copied to the Pi.

* A job runs at a time; `usb_stick_flash_status` shows its log tail, the old and the new firmware version.
* Devices of the host must not advertise through the stick (disconnect them first); test sets are stopped by the flasher.
* The image is checked: size, the ESP image magic for address `0x0`, and the SHA-256 when given. Images are kept in `<data>/stick-firmware/`.
* esptool is searched in `$BC2_ESPTOOL`, then `/opt/brickcontroller2-tools/venv/bin/esptool`, then the PATH.
* When the chip does not enter its bootloader: unplug the stick, hold its button while plugging it in (ROM download mode, same USB identity) and flash again.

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

* `no_stick` / state `not_found`: `ls -l /dev/serial/by-id`, `id` of the service user (`dialout`), `udevadm test` of the rule.
* State `incompatible`: the firmware speaks another protocol major version.
* State `lost` that does not recover: unplug and plug in again; `usb_stick_reset`.
* The stick is shared with nobody: a terminal program that has the port open keeps the host from using it.
