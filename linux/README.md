# BrickController2 for Linux / Raspberry Pi (web UI)

A headless host for the BrickController2 business logic (devices, creations, controller profiles, play). It serves a
Blazor Server web UI on port **8790**, talks to Bluetooth through BlueZ and is meant to run as a systemd service on a
Raspberry Pi. Everything lives in this `linux/` folder; no upstream file is changed and the root solution / the
Windows and Visual Studio builds are not affected.

## Layout

| Folder | Content |
|--------|---------|
| `src/BrickController2.Linux` | platform services (Bluetooth, preferences, input), composition of the unchanged core |
| `src/BrickController2.Web` | Razor class library: pages, components, play session, scan and connection services |
| `src/BrickController2.Host` | the executable: Kestrel, auth, command line, settings |
| `tests/BrickController2.Linux.Tests` | unit, composition and in-process host tests (no Bluetooth, root or D-Bus needed) |
| `scripts/` | `run-tests.sh`, `smoke-simulate.sh`, `ui-smoke.py` |

## Build, test, run

```sh
dotnet build linux/BrickController2.Linux.slnx -c Release
linux/scripts/run-tests.sh                       # host tests + the existing core tests
dotnet linux/src/BrickController2.Host/bin/Release/net10.0/BrickController2.Host.dll --simulate --data-dir /tmp/bc2 --url http://127.0.0.1:8790
```

`--simulate` replaces Bluetooth by a simulated stack with one GATT device (an SBrick) and one advertising device
(a MouldKing DIY module). The Status page then shows everything the simulated devices received. This is what the
tests and `linux/scripts/ui-smoke.py` (Playwright) use.

## Command line

```
--data-dir <path>     data folder (default: $XDG_DATA_HOME or ~/.local/share/brickcontroller2)
--url <url>           listen URL (default http://0.0.0.0:8790; or Web:Url in settings.json)
--simulate            simulated Bluetooth
--show-token          print the access token and exit
--regenerate-token    create a new token, print it and exit
--no-auth             disable the login (loopback URLs only)
```

## Data folder

`creations.db3`, `devices.db3` (owned by the core), `preferences.json` (replaces the MAUI preferences, contains the
app identifier), `settings.json` (`Web:Url`, `Bluetooth:Adapter`, `Bluetooth:Advertiser`), `token` (mode 0600).
The host sets `XDG_DATA_HOME` to the data folder because the core derives its database paths from it, and refuses to
start if that did not take effect.

## Security

The UI is protected by a random token (`token` file or `BC2_TOKEN`) that is exchanged for a signed 7 day cookie. Failed
logins are limited to 5 per minute and address. The connection is **plain HTTP**: use it in a trusted network only.

## Play and safety

One play session exists at a time (devices are exclusive). It belongs to the browser tab that started it. Outputs are
set to 0 and devices are disconnected when you press STOP, leave the page, the browser is gone for more than 5 s, a
device disconnects, or the host shuts down.

## Not in this version

Power Functions infrared (no IR hardware), sensors, sharing/clipboard, MCP/MQTT, sequences and macros in the profile
editor, import/export. The core's `PropertyChanged` events must not be subscribed to on this platform (the core raises
them through the MAUI main thread), so the pages poll.
