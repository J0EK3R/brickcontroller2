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
| `tests/ui` | Playwright specs of the web UI (shell and themes, devices, manual devices, device detail, list views, MCP/MQTT) |
| `scripts/` | `run-tests.sh`, `smoke-simulate.sh`, `ui-smoke.py`, `publish-linux-arm64.sh`, `install-linux.sh` |
| `packaging/` | systemd unit |

## Build, test, run

```sh
dotnet build linux/BrickController2.Linux.slnx -c Release
linux/scripts/run-tests.sh                       # host tests + the existing core tests
dotnet linux/src/BrickController2.Host/bin/Release/net11.0/BrickController2.Host.dll --simulate --data-dir /tmp/bc2 --url http://127.0.0.1:8790
```

`--simulate` replaces Bluetooth by a simulated stack with one GATT device (an SBrick) and two advertising devices
(a MouldKing DIY module and a BuWizz 3, the latter has device settings and servo / stepper channels but cannot
connect). The Status page then shows everything the simulated devices received. This is what the tests and the UI
specs use: `PLAYWRIGHT_PYTHON=<python with playwright> linux/scripts/smoke-simulate.sh --ui [screenshot-dir]` runs
`ui-smoke.py` and every spec in `tests/ui`, each against a fresh host.

## Web UI

Responsive shell (sidebar on desktop, bottom tab bar on phones), light / dark / system theme (remembered in the
browser), toasts and modal dialogs. Every list page (Devices, Add manually, Creations, profiles, Sequences) has a
"View" menu with the eight views of the Windows Explorer (extra large / large / medium / small icons, list, details with
sortable columns, tiles, content), remembered per page in the browser; device pictures and a help button (?) per device
type are shown in every view. Pages: Devices (cards, scan, search, filter, rename, delete), "Add manually"
(the manual device catalogue of the app, with confirmation before devices are deleted), device page (connect, sliders,
output level, rename, delete), device settings (generic editors, reset to default), channel setup (servo / stepper
test), Creations (cards with device pictures, rename, copy, export, delete), creation page with controller profiles
(copy, export, import), profile page (inputs grouped per controller, add an input by pressing a key / button or from a
list), the action editor (every field of a controller action: device, scope, channel, output type, invert, button / axis
type, characteristic, maximum output, active / dead zone, servo and stepper angles, sequence, macro and option, with a live
response curve), Sequences (list, step editor with value / duration, loop, interpolate, preview, copy), Import / export
(JSON files and pasted text; a taken name gets a numeric suffix), Play (full screen), Input (read-only live view of every controller event: axis bars, button lamps, filterable event log with pause, clear and export), Help (the embedded help documents of
the app, language follows the UI language, device manuals from the device page), Settings (a tree of topics on the left, the selected topic on the right: appearance,
the generic settings rows of the core and the blocks, web access / token, with the extension MCP and MQTT, host; search box,
the topic is in the URL `/settings/<topic>`, a drop-down replaces the tree on phones), Status (host, Bluetooth, devices, play session, integrations, filterable log) and About.
The Settings page renders the generic settings rows of the core (`ISettingsItem`) with the same dialogs as the app.

## MCP server, MQTT client and git storage (optional extension)

The MCP server, the MQTT client and the git storage of the feature blocks `featureblock/mcp`, `featureblock/mqtt` and
`featureblock/git-storage` run in this host
as the extension `BrickController2.Linux.Ext` (an assembly `BrickController2.Linux.Ext*.dll` next to the host is
loaded at start; `--no-extensions` skips it). MCP and MQTT are off by default and are switched on in Settings, the git storage
works once a repository and a login are set. See `docs/mcp-mqtt.md`. The Ext project only exists on a build that contains the
blocks (the channel `build/linux-web`);
without it the host builds and runs as before. `scripts/run-tests-ext.sh` runs all tests including the glue tests.

When the git storage is connected on a host that is reachable in the LAN, switch the web login on (see Security): without it
everybody in the network can upload, delete or disconnect. Dialogs open in the browser session that registered last.

## Command line

```
--data-dir <path>     data folder (default: $XDG_DATA_HOME or ~/.local/share/brickcontroller2)
--url <url>           listen URL (default http://0.0.0.0:8790; or Web:Url in settings.json)
--simulate            simulated Bluetooth
--show-token          print the access token and exit
--regenerate-token    create a new token, print it and exit
--require-token       ask for the access token from the start (default: off; or Web:RequireToken in settings.json)
--no-auth             start with the login off, overriding settings.json (loopback URLs only)
--adv-bench           measure the advertising update time per transport and exit
```

## Data folder

`creations.db3`, `devices.db3` (owned by the core), `preferences.json` (replaces the MAUI preferences, contains the
app identifier), `settings.json` (`Web:Url`, `Web:RequireToken`, `Web:BlockEmbedding`, `Web:Language`, `Bluetooth:Adapter`, `Bluetooth:Advertiser`), `token` (mode 0600).
The host sets `XDG_DATA_HOME` to the data folder because the core derives its database paths from it, and refuses to
start if that did not take effect.

## Language

The web UI is available in English and German. Settings > General > Appearance has a **Language** choice: `system`
(default: the language the browser asks for in `Accept-Language`, English when that is not German), `en` or `de`. It is
stored as `"Web": { "Language": "system" | "en" | "de" }` in `settings.json`; a missing key or an unknown value means
`system`, so old files keep working. An explicit choice applies to every browser and wins over the browser language; with
`system` each browser gets its own language. The choice is stored before it is applied and takes effect when the next
page is loaded (a page reload, no restart). It also selects the help pages (German documents where they exist, English
otherwise) and the language of the core texts (device settings rows). The MCP tools, MQTT topics, log output and exports
stay English. Texts are in `src/BrickController2.Web/Resources/Strings.resx` (English) and `Strings.de.resx` (German); the
resource tests check that both files match and that every text used in the source exists.

## Security

The access token is **off by default**: everybody who can reach the port can use the UI and drive the motors, so keep the
host in a trusted network or switch the token on (Settings > Access token, or `Web:RequireToken` / `--require-token`). When on,
the UI asks for a random token (`token` file or `BC2_TOKEN`) that is exchanged for a signed 7 day cookie; failed logins are
limited to 5 per minute and address. Switching it on from the settings page keeps that browser logged in. The token file is
created either way. The same-origin checks stay active when the token is off. The MCP token is separate and always required.
The connection is **plain HTTP**.

### Embedding in other sites

Embedding the UI in an iframe of another page is **allowed by default** (`Web:BlockEmbedding` is `false`, also when the key
is missing), so no response carries `X-Frame-Options` or a CSP `frame-ancestors` directive. While it is allowed, a malicious
page could overlay or frame the UI and trick you into clicking in it (clickjacking). Switch it on under Settings > Web
access (or `"Web": { "BlockEmbedding": true }` in `settings.json`); every response, the login page included, then carries
`X-Frame-Options: SAMEORIGIN` and `Content-Security-Policy: frame-ancestors 'self'`. The switch takes effect at once, no
restart. Two limits of embedding: with the access token on, the session cookie is `SameSite=Strict` and is not sent inside an
iframe on another site, so the login does not work there; and a page served over HTTPS cannot embed the plain HTTP UI (mixed
content).

## Play and safety

One play session exists at a time (devices are exclusive). It belongs to the browser tab that started it. Outputs are
set to 0 and devices are disconnected when you press STOP, leave the page, the browser is gone for more than 5 s, a
device disconnects, or the host shuts down.

## Not in this version

Power Functions infrared (no IR hardware), sensors, sharing, sequences and macros in the profile
editor, import/export. MCP/MQTT need the optional extension (see above).

The core raises `PropertyChanged` with the MAUI `MainThread`, which a headless host does not have. This host installs an
ordered background dispatcher (`OrderedDispatcher`) as the `MainThread` implementation (through the non-public MAUI hook
`MainThread.SetCustomImplementation`, checked by a contract test), so observers (MCP, MQTT) work and the core needs no host
specific code; the web pages still poll, which is simpler than marshalling every notification into a Blazor circuit.

## Install on a Raspberry Pi (systemd)

```sh
linux/scripts/publish-linux-arm64.sh                       # builds linux/artifacts/brickcontroller2-linux-arm64.tar.gz
scp linux/artifacts/brickcontroller2-linux-arm64.tar.gz pi:/tmp/
# on the Pi
tar -xzf /tmp/brickcontroller2-linux-arm64.tar.gz -C /tmp
sudo /tmp/brickcontroller2-linux-arm64/install/install-linux.sh --enable
```

The installer creates the system user `brickcontroller2` (member of `bluetooth`, which the stock D-Bus policy lets
talk to `org.bluez`), installs to `/opt/brickcontroller2`, links `/usr/local/bin/brickcontroller2`, installs the unit
(`AmbientCapabilities=CAP_NET_ADMIN CAP_NET_RAW` for the advertising fast path), releases an rfkill block on the
Bluetooth radio (fresh Raspberry Pi OS images ship with it blocked) and, with `--enable`, restarts the service and
prints the URL and the token. Data lives in `/var/lib/brickcontroller2`; the token is in
`/var/lib/brickcontroller2/token` (mode 0600, readable by root and the service user). `--no-lan` listens on
127.0.0.1 only, `--uninstall [--purge]` removes it again, `--dest-root DIR` is a dry run below `DIR`.

Troubleshooting: `journalctl -u brickcontroller2`, `systemctl status brickcontroller2`, `rfkill list`,
`brickcontroller2 --adv-bench` (as root, service stopped) prints the advertising update times.

## Tested on hardware

Raspberry Pi 5, Debian 12 aarch64, BlueZ 5.66 (BCM43455), service as systemd unit, 2026-12-24:

| Area | Result |
|------|--------|
| Install, service start/restart, login with token, pages, creations + profiles persisted across restart | works |
| Adapter power / BlueZ D-Bus access as the service user | works (after the MessageWriter fix) |
| Scan (BlueZ discovery through the UI) | works, no BrickController2 device was in range |
| Advertising transports | both work; `mgmt` (default for `auto`) 3.7 ms per data update, `bluez` 3.8 ms; every update reaches the controller (HCI trace) |
| Scan start and an advertiser start at the same moment | the controller can refuse the add ("Failed"); the host retries (fixed) |
| GATT devices, advertising devices with real motors | not tested (nothing in range of the Pi) |
| evdev gamepads | not implemented (browser gamepads and the on-screen pad work) |
