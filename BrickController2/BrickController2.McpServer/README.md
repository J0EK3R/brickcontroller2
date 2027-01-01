# BrickController2.McpServer

Bolt-on MCP (Model Context Protocol) server for diagnosing the app from Claude Code. Off by default.
Plain `net11.0` assembly, registered by the single Autofac module `DI/McpServerModule.cs` (last module of each head).

## Enable and connect
1. Settings page, group **MCP**: switch **MCP server** on (the status line of **MCP port** shows the URL or the error).
2. Row **MCP token** -> *Copy claude command*, paste it into a shell on the PC that runs Claude Code:
   `claude mcp add --transport http bc2 http://<ip>:8765/mcp --header "Authorization: Bearer <token>"`
   Or row **MCP token** -> *Show QR code*: scan it from another phone or PC (see below).
3. Windows asks once for a firewall exception (private networks). On Android/iOS the server only answers while the app is in the foreground.

Plain HTTP with a bearer token: use it on a trusted home network only. *Regenerate token* disconnects all clients.

## QR code of the access
*Show QR code* (only while the server runs, only on an explicit press) draws the complete access as a black-on-white QR code (also in dark mode).
Its text is the usual Claude MCP configuration (compact JSON, server name `bc2`, same as in the copied command):
`{"mcpServers":{"bc2":{"type":"http","url":"http://<ip>:<port>/mcp","headers":{"Authorization":"Bearer <token>"}}}}`
* The address is chosen when the button is pressed: Wi-Fi/Ethernet first, then interfaces with a default gateway (unknown on Android, where the query is not supported), then private ranges (192.168/16, 10/8, 172.16/12);
  loopback, link-local (169.254/16), docker/VPN/virtual and mobile data interfaces are never used. If no interface qualifies, the local address of the default route is tried (private ranges only). Every address read writes one `addresses:` line to the trace. The chosen URL (no token) is shown below the code, other addresses are listed too.
  The status line and the copied command use the same choice. Without a usable address a message appears instead of a code.
* The code contains the token: whoever scans it has full access. It closes when the settings page is left (web dialog only: the Android/Windows code is a page of its own that covers the settings), when the server is switched off or
  restarted (port change), when the token is regenerated (also from another session of the Linux web UI), and after 120 s. It is never logged, stored or offered by an MCP tool
  (the page has no view model, so `get_ui_state` shows nothing of it). Screenshots and screen sharing can still capture it (no secure-screen flag on Android).
* The QR matrix comes from the ZXing encoder that the app already contains; each host draws it itself through `IMcpQrPresenter` (MAUI modal page by default, the Linux web host shows an SVG dialog).

## Tools (stage 1)
`app_info`, `list_devices`, `get_device`, `get_trace`, `clear_trace`, `get_ble_traffic`, `get_outputs`, `stop_all`.
`app_info` also returns `appIdentifier` (read-only, no gate): the app's pairing identifier, which advertising receivers latch from the first
Connect telegram, so `advertise_raw` clients need it. Shape: `{"hex","mouldKing","jieStar","powerBox","caDA"}`, e.g. `"3B60A1"` / `"3B60"` x3 / `"3B60A1"`.
MouldKing, JieStar and PowerBox use the first 2 bytes, CaDA the first 3 (`AppIdentifierLength` of the device managers); `hex` is the 3 bytes the tool reads.
Only 3 bytes (the service's minimum) are requested, so reading never writes preferences. The field is `null` if the service cannot be read.
`get_trace` / `get_ble_traffic` are cursor based: pass `nextCursor` of the last answer as `since`.

**`warnings` (set_output, get_ble_traffic):** both answers carry `"warnings": ["bluetooth_unavailable: ..."]` while the app reports Bluetooth as off or not available
(`IDeviceManager.IsBluetoothOnAsync()`, the same value as `app_info.bluetoothOn`; on Windows "no radio that is on and no usable advertiser stick"). The telegrams are still recorded, but may not leave the device.
The field is absent when Bluetooth is usable **or when the state is unknown** (the check throws or does not answer within 250 ms). The result is cached for 5 s; only the first call after start or after the cache expired can take up to 250 ms longer (after the lease is applied), and the check never makes a call fail.
Limit: the operating system advertiser of Windows cannot report a failure, so a missing warning does not prove that a telegram was sent.

## Versioning
`serverVersion` (`initialize` -> `serverInfo.version`, `app_info` -> `mcp.serverVersion`) is the manually maintained version of the
tool interface; the single place is `Protocol/McpServerVersion.cs`. It is not a build stamp (the app version stays the same for every rebuild).
* MAJOR: breaking change of a tool (tool or argument removed/renamed, changed meaning).
* MINOR: new tool, argument or result field.
* PATCH: behaviour fix without interface change.

Every change to MCP tools (any mcp* block) bumps the version in the same commit.
* 1.15.0: `connect_device` accepts `maxServoAngle` up to the limit the device reports for the channel (`Device.GetMaxServoAngleLimit`: 180 for every device except the MKH4.0 with 360000 = 1000 turns); a larger value is refused with an `ARG` error that names the limit and the channel. The schema maximum is `2147483647` because the limit depends on the device. `servoBaseAngle` stays at +/-180. Needs the limit API of the MKH4.0 work (channels with `wip/MKH4.0_MKH6.0`); on a channel without it every device reports 180 and nothing changes.
* 1.14.2: `connect_device` appends the reason to the `connect_failed` error when the platform knows one (Linux host: every set of the USB stick is in use, with the hint to release a device or use mode Auto; the reason belongs to that connect attempt only); `usb_stick_status.devicesOnKernel` is a live count of the advertisers on the kernel advertiser (it no longer drops to 0 when a stick set is released) and `devicesWithoutSlot` is documented as a count of refused requests.
* 1.14.1: `usb_stick_flash` accepts images up to 8 MB as `contentBase64` (before, the request limit refused them with HTTP 413); a `path` the service cannot see (sandbox: `/tmp`, `/home`) gives an error that names a folder that works (Linux host).
* 1.14.0: `usb_stick_status` reports `setsInUse`, `setsTotal`, `full`, `devicesWithoutSlot` and `devicesOnKernel` (Linux host).
* 1.13.0: firmware management of the USB advertiser stick (Linux host): `usb_stick_flash` takes `target` (MAC address or by-id name of the stick, required when several sticks are plugged in), `source` (`bundled`, `release`, `path`, `url`, `contentBase64`; an unknown value is an error) and `overwriteUnknown`; `usb_stick_status` takes `probeAll` and lists every stick with MAC address, firmware, state, in use / chosen, plus `preferredStick`, `choice` and `chosenStick`; `usb_stick_flash_status` reports phase, percent, target, image version and origin and an `errorCode`; new tools `usb_stick_firmware` (read-only: bundled image, optional release check, update offer per stick) and `usb_stick_set_preferred` (choose or clear the stick used for advertising, needs *allow control*).
* 1.12.0: new read-only tool `advertising_shaper` (state of the advertising shaper of the Linux host; `supported=false` where the platform has no shaper, block `featureblock/mcp-shaper-diagnostics`); `usb_stick_status` reports `usableSets`, `maxVirtualSets`, `physicalSets`, `shaperFlags`; `usb_stick_stats` (firmware) adds the shaper counters; the firmware tuning tools handle the shaper keys of protocol 1.3 (Linux host).
* 1.11.0: `navigate` answers carry `phasesMs`; `set_output` / `get_ble_traffic` carry `warnings` while Bluetooth is off or not available; importing the same changed bundle twice recognises the renamed copy (`identical` / `reused`). 1.10.x is used by the Linux shaper branch, so this is deliberately above it.

## Request limits

The endpoint reads a POST body only AFTER the token was checked, so a client without a valid token costs no memory (401 without reading). For an authorized
client the body may be 64 KB (413 above that) and has 10 s to arrive (408 after that). A host that needs larger tool arguments registers its own
`McpHttpLimits(maxBodyBytes, bodyReadTimeout)` in the container (the Linux host does this for the firmware upload of `usb_stick_flash`); the phone and
desktop apps keep the defaults. JSON documents are limited to a nesting depth of 16.

## What is captured
* Trace: `ILogger` output of the whole app (any build; the head has to call `ConfigureLogging`, otherwise MAUI drops it), `Trace`/`Debug` output (DEBUG builds; with a debugger attached the DEBUG `AddDebug()` logger echoes every `ILogger` message to `Debug.WriteLine`, so it is then captured a second time with source `debug`), device events, unhandled exceptions, MCP audit lines.
* BLE: everything that passes `IBluetoothLEService` (GATT write/read/notify, advertiser telegrams, connect/disconnect, throttled scan results).
  Not captured: code that talks to hardware without that service (e.g. Android infrared output).
* Capture only runs while the server is enabled; the buffers are bounded (ring buffers).

## Control and raw send (stage 2, `Control/`)
Device control is a second, separate opt-in on top of the server. Registered by `DI/McpControlModule.cs`, which the heads register
**after** `McpServerModule` (its BLE decorator wraps the traffic capture, so the capture still records every write, raw ones too).
Nothing in the core project is changed and the block has no compile-time reference to a device type: the raw profile is chosen by
`DeviceType.ToString()` at runtime (`MKH4` today, so raw works only in channels that contain that device).

### Switches (settings page, group MCP, both off by default, both ask for confirmation when switched on)
* **MCP allow control** (persisted): `connect_device`, `disconnect_device`, `set_output`, `set_device_settings`, `calibrate_output`, `navigate`, `scan_devices`, `add_manual_devices`, `rename_device`, `delete_device` and the changing tools of *Creations and sequences* (all but the read-only ones). While off every call answers `control_disabled`.
* **MCP allow raw send** (persisted, off by default, switching *allow control* off clears it; it may be switched on while control is off and then stays on, but is only effective together with *allow control*): `send_raw`, answers `raw_disabled` otherwise. The row title carries a warning sign (⚠).

Anyone with the token can move your models while *allow control* is on: enable it only on a trusted network and regenerate the token afterwards.

### Tools
Errors are tool errors whose text starts with a stable code (`<code>: <text>`).
* `connect_device {deviceId, channels?, requestInfo?, timeoutMs?}`: connects through the UI thread like a page does (synchronous, max 25 s). Optional channel configuration (`motor` or `servo` with `maxServoAngle`, `servoBaseAngle`). `maxServoAngle` is 1..limit of the channel (180; the MKH4.0 up to 360000 degrees = 1000 turns, a long move: the motor runs on to its target if the link is lost), a larger value gives `ARG` with the limit in the text; `servoBaseAngle` is -180..180.
  Repeated calls on an MCP connection are idempotent. Codes: `control_disabled unknown_device device_in_use connect_failed connect_timeout cancelled ui_unavailable`.
* `disconnect_device {deviceId, timeoutMs?}`: zeroes all channels, then disconnects. `wasConnected:false` when already disconnected. Codes: `not_owned disconnect_timeout ui_unavailable`.
* `set_output {deviceId, channel+value | outputs[], ttlMs?}`: value -1..1, **every value is a lease** of `ttlMs` (100..10000, default 1000); the channel returns to 0 by itself
  (a servo to its centre). Repeat the call to keep driving, use `ttlMs <= 2000`. Value 0 stops at once. Codes: `not_connected not_owned rate_limited set_failed` (20 calls/s per device).
* `send_raw {deviceId, ascii | hex, holdMs?, awaitMs?, packetSize?}`: for protocol probes. Max 128 bytes and 4 messages per call, 10 calls/s and 2 KB/s per device. Only complete, well-formed messages are written
  (grammar and allow-list of the device profile; the firmware-update command `T00DW` is rejected as ascii, hex, embedded in other messages and as a fragment), in chunks of at most `packetSize` bytes (1..128, default 20; larger than 20 needs a negotiated ATT MTU, a too large write fails with `write_failed`; the answer reports `packetSize` and `chunks`) through
  the same write path as the device itself. A speed drive telegram (4) gets a hold: the stop telegram follows after `holdMs`. Position telegrams (3) get no hold (a later 4 message cancels a running position move; a hold armed by an earlier call may still stop it); `messages[].kind` is `position` for them. Codes: `raw_unsupported denied_command malformed_telegram payload_too_large device_busy write_failed rate_limited`.
* `advertise_raw {manufacturerId, hex, durationMs?, interval?, txPower?, stopHex?, stopMs?}` (needs both switches, no device involved): advertises raw manufacturer data through the BLE service, so start, update and stop show up in `get_ble_traffic`
  (`trafficCursor` is the cursor from before the start). `manufacturerId` 0..65535, `hex` 1..24 bytes (a legacy advertisement is 31 bytes: flags 3 + AD header 2 + company id 2), advertised for `durationMs` (100..10000, default 1000), then it stops by itself.
  `interval` (Min default, Low, Medium, High, Max) and `txPower` (Min, UltraLow, Low, Medium, High, Max default) are names, case-insensitive, no numbers. Optional `stopHex` (same rules) is advertised for `stopMs` (100..5000, default 500, only with `stopHex`) after `durationMs`
  and also whenever the advertisement is ended early (hubs have no failsafe, the stop telegram is the safe end); without `stopHex` an early end just stops. Only one advertisement at a time (`advertise_busy` with the time left), 5 calls/s and 512 bytes/s.
  `stop_all` (counted in `leasesCancelled`), *allow control* or *allow raw send* switched off, server stop, app sleep and container dispose end it; `dispose` stops at once without the stop data. `app_info` shows `mcp.control.advertising`.
  Codes: `control_disabled raw_disabled payload_too_large malformed_telegram advertise_unsupported advertise_failed advertise_busy rate_limited cancelled`.
  Platform notes: "started" only means the platform accepted the call. Android reports no advertising errors (too many advertising sets or too large data are silent no-ops, a flags field is added), so check with a scanner. WinUI ignores `interval` and `txPower`.
  The advertising of the app's own devices is not detected: a probe towards a hub the app currently drives collides on air, and Android may run out of advertising sets.
* `set_device_settings {deviceId, settings{name:value}}`: changes device settings like the save button of the settings page (1..32 entries, **all or nothing**: one invalid entry changes and persists nothing).
  Names and values exactly as `get_device` shows them: `bool` = `true`/`false`, `enum` = member name (case-insensitive, no numbers), `percent` = number 0..100 (**rejected, not clamped**, no `"63%"` strings), `double` = finite number;
  other types (colours) are refused. The answer has `deviceState`, `applied` (`live` = connected by MCP and applied by the device, `next_connect` = disconnected, applied at the next connect, `none` = nothing changed), `changed`
  and per setting `name kind old new oldDisplay newDisplay changed`; **to restore, pass `old` back** (bit-identical, `get_device.value` shows only the rounded "63%"). Every change is written to the audit trace with old -> new.
  Refused with `device_in_use` when the app uses the device (connected by the app, open on a page, used by a creation), `device_busy` while a connect/disconnect is running or a `set_output` lease / raw hold / raw write is active
  (`set_output 0` or `stop_all` first), `settings_failed` when persisting failed (the values in memory are restored). Argument errors for unknown names and bad values. Codes: `control_disabled unknown_device unsupported device_in_use device_busy settings_failed`.
  The device itself decides what a connected device sends (MKH4: only changed stall protection / strength / limits, best effort). **An open device settings page is not detected**: it keeps its old copies but saves only what the user changed, so a value
  set over MCP survives unless the user edits the same setting there (last save wins).
* `calibrate_output {deviceId, channel, action?, baseAngle?, timeoutMs?}`: calibrates a **servo channel** like the channel setup page, through the generic device API (`CanAutoCalibrateOutput`/`AutoCalibrateOutputAsync`, `CanResetOutput`/`ResetOutputAsync`).
  `action` `auto` (default): the current shaft position becomes the centre; `reset`: move to `baseAngle` (-180..180, default = `servoBaseAngle` of the connection) and make it the centre (value = angle / 180). `baseAngle` is refused with `auto`; `timeoutMs` 1000..30000 (default 10000).
  The device must be connected through `connect_device` and the channel must be listed there as `type:"servo"`. It runs on the running connection (no reconnect); the device must be quiet: refused with `device_busy` while a `set_output` lease, raw hold or raw write is active
  (`set_output 0` or `stop_all` first), during connect/disconnect and while another calibration runs; `set_output`, `send_raw` and `set_device_settings` answer `device_busy` during a calibration. `device_in_use` when the app uses the device, `unsupported` for a motor channel or a device without calibration.
  Answer: `deviceId channel action success baseAngle previousBaseAngle message`. `auto`: `baseAngle` = `(int)(angle*180)` reported by the device, `success:false` when the device did not confirm (nothing changed). `previousBaseAngle` is the angle the connection was set up with.
  The centre is **not** stored in any creation; to keep it connect again with `servoBaseAngle=baseAngle`. Codes: `control_disabled unknown_device unsupported not_connected not_owned device_in_use device_busy calibrate_timeout calibrate_failed cancelled`. Start, result and failures are written to the audit trace.
* `scan_devices {durationSeconds?}`: scans like the devices page and stores new devices (`durationSeconds` 1..30, default 8; out of range is an argument error, not clamped). The core skips devices that are already stored,
  so the answer lists only `added[]` (`deviceId name deviceType address`) plus `knownBefore`, `total`, `scanOk` (`false` = the scan reported an error like the app's "error during scanning"; `added` is kept and a `warning` is set).
  Needs no UI thread. Refused with `scan_busy` (the devices page or another `scan_devices` scans), `bluetooth_off` and `advertise_busy` (an `advertise_raw` runs: scanning next to advertising may disturb both). Connected devices are not touched.
  Codes: `control_disabled scan_busy bluetooth_off advertise_busy cancelled`.
* `advertising_shaper {}` (read-only, no *allow control* needed, serverVersion 1.12.0): `supported`, `streams`, `nonConnectableSets`, `connectableSets`, `setLimit` (null = not known yet), `mode` (`idle` / `dedicated` / `multiplexing`), `overloaded`, `maxSets`, `dwellMs`. Only the Linux host has a shaper that can be switched on (`BC2_ADVERTISING_SHAPER=on`); elsewhere the answer is `supported=false`.
* `list_manual_devices {}` (read-only, no *allow control* needed): the devices of the app page "Manually add devices" (everything from `IManualDeviceManager`, available entries only, page order):
  `devices[]` (`deviceId` as in `list_devices`, `deviceType vendor typeName address name exists`; `name` = default name the app gives, `exists` = a stored device has the same type and address), `total`, `existing`.
* `add_manual_devices {ids?, deviceType?}`: creates manual devices like the apply button of that page: the same `IDeviceManager.CreateDeviceAsync` call with the same default name and settings, stored in the database and visible in the UI at once
  (the core adds to the collection on the UI thread itself, so no UI hop here). `ids` (1..100, e.g. `["MK6#Device1"]`, case-insensitive) and/or `deviceType` (all manual devices of that type, e.g. `MK6`); at least one, duplicates are merged.
  Answer: `results[]` (`deviceId`, `status` = `added` | `already_exists` | `unknown` | `failed`, `name`, `message` for `unknown`/`failed`) and the counts `added alreadyExisting unknown failed`. One bad id does not stop the others; a device that exists is never duplicated or changed.
  Refused as a whole with `scan_busy` (a scan runs), `unknown_device_type` (nothing matches `deviceType`) and `cancelled` (devices reported so far are stored). Runs one at a time with rename/delete. Connected devices and an open "Manually add devices" page are not affected
  (the page only creates entries it still shows as missing and the core skips existing devices). Codes: `control_disabled scan_busy unknown_device_type cancelled`.
* `rename_device {deviceId, name}`: renames a stored device (`Device.RenameDeviceAsync`). The name is trimmed, 1..100 characters (the cap is an MCP side sanity limit, the app has none), no control characters; duplicate names are allowed like in the app.
  Answer: `deviceId oldName name changed` (`changed:false` and no write when the trimmed name is the same). Codes: `control_disabled unknown_device device_in_use device_busy scan_busy rename_failed`.
* `delete_device {deviceId}`: deletes a stored device (`IDeviceManager.DeleteDeviceAsync`, on the UI thread). **No cascade, like the app**: creations keep the device id and show it as Missing; the answer lists them in `referencedBy[]` (`creation`, `profile`, distinct)
  and adds a `note` when there are any. Answer: `deviceId name deleted referencedBy[] note?`. A deleted device appears again with `scan_devices`. Codes: `control_disabled unknown_device device_in_use device_busy scan_busy ui_unavailable delete_failed`.
  `rename_device` and `delete_device` are refused for **every** connected device (also an MCP connection: `disconnect_device` first, `device_in_use`), for a device that is connecting, disconnecting, calibrating, driven (raw hold / raw write, `device_busy`),
  open on a page or used by a running creation (`device_in_use`), and while a scan runs (`scan_busy`). They run one at a time.
* `get_ui_state {}` (read-only, no *allow control* needed): the open pages, top first: `pages[]` (`page`, `viewModel`, `modal`, `index` and the context that is known: `deviceId`, `channel`, `creation`, `creationId`, `profile`, `deviceIds`),
  `depth`, `isHome`, `topPage` and `devicesInUse` (`null` when the page probe cannot tell). Code: `ui_unavailable`.
* `navigate {action, page?, deviceId?, channel?, creation?, profile?, timeoutMs?, watchMs?}`: steers the page navigation of the app (needs *allow control*). `home` closes all pages down to the start page, **page by page** (modal pages first), so every page runs its own
  cleanup: the channel setup, device and player pages disconnect their devices, the hub stays powered and the app and the MCP server keep running; `connect_device` works afterwards. `back` closes the top page; on the start page both answer `alreadyHome:true`.
  `open` shows one page of a fixed list: `settings`, `devices`, `device {deviceId}`, `device_settings {deviceId}`, `channel_setup {deviceId, channel}` (opened as channel test, so it cannot save into a creation; it connects the hub),
  `creation {creation}` and `player {creation, profile?}` (`creation` and `profile` are an id or a name, case-insensitive; the player skips the pre-checks of the creation page for missing sequences or macros). Controls inside a page cannot be operated.
  Pages are closed **without saving**: unsaved editor changes are lost. After closing, the call waits up to `timeoutMs` (1000..30000, default 15000) until the devices of the closed pages are disconnected; devices that are still busy are listed in `devicesStillBusy`.
  `open` of a page that connects a hub (`device`, `channel_setup`, `player`) waits up to `timeoutMs` until every hub of the page has been **Connected for 2 s without interruption** (a hub still connected by the page below may be disconnected right after the open) or the opened page closed itself (the page may start connecting seconds late and a hub may retry internally, so a transient Disconnected does not end the wait); hubs still not connected are listed in `devicesStillBusy`.
  **Timing:** the answer carries `elapsedMs` (whole call on the server) and `phasesMs {readMs, closeMs, openMs, settleMs, watchMs, probeMs}` (a phase that did not run is 0). `home` / `back` of a page that names a device
  always wait for the settle grace (up to 1 s) and the `watchMs` window (default 3000, pass `watchMs: 0` to skip it), `open` of a hub page waits for the 2 s connect window; this is by design, not a delay of the app.
  If `elapsedMs` is much smaller than the time the client measured, the rest is network / client (e.g. Wi-Fi power save of the phone).
  While a device of an open page is still connecting or disconnecting every `navigate` call is refused with `navigation_busy` (retry after a moment): changing pages in that window can leave a closed page's connect loop running.
  After `home` / `back` the devices of the closed pages are **watched** for `watchMs` (0..10000, default 3000, 0 = off; the watch shares the `timeoutMs` budget): a device the app (re)connects although no open page uses it (and MCP does not own it)
  is listed in `orphanedDevices` with an `orphanedHint`; disconnecting does not help, only an app restart stops such a loop (the cause is in the core page view models).
  Answer: `action alreadyHome closedPages[] openedPage? devicesStillBusy[] orphanedDevices[] (home / back) orphanedHint? pages[] devicesInUse elapsedMs`. Arguments are validated and ids resolved before the UI is touched. Pages that would connect a device MCP owns are refused
  (`device_owned_by_mcp`, use `disconnect_device` first). Codes: `control_disabled ui_unavailable navigation_failed navigation_busy unknown_page unknown_device unknown_creation unknown_profile ambiguous device_owned_by_mcp`.
* Changed stage 1 tools: `get_device` adds `kind`, `raw`, `options` (enum) and `min`/`max` (percent) to every setting (`value` stays the display form); `app_info` shows the real switches and `mcp.control`; `stop_all` also cancels all leases and holds; `get_outputs.lastTelegram` is the last **complete drive message** the device wrote
  (never the acknowledge byte or the heartbeat; `null` until the first one), the old value is `lastWrite`; new `owner`, `leases`, `rawHold`.

### Ownership
MCP only drives connections it created itself. Connections of the app (device page, player) are never touched except by `stop_all`.
`connect_device` is refused (`device_in_use`) while a page or a creation uses the device or the app has it connected. If the user opens a page for an MCP-owned device,
MCP stops it, releases it and disconnects, so the page connects with its own configuration (one extra connecting dialog); the next MCP call answers `not_owned`/`not_connected`.
Ownership is kept per device id (device type + address), not per address: several virtual devices (e.g. MK6, SCM8, MK4) can share one address
and are connected, stopped, released and taken over independently of each other (serverVersion 1.9.1).
Page detection reads the public view-model members of the page stack on the UI thread (best effort, checked every 500 ms).

### Safety
The emergency stop (sleep, control off, server stop, dispose, `stop_all`) also zeroes every device that still has a lease when its connection entry is missing.
While an emergency stop runs, every new non-zero `set_output`, sequence start, `send_raw` drive and `advertise_raw` is refused with `device_busy` (nothing is written; retry in a moment), so no output can start between the zero of its device and the drop of the leases. Requests after the stop work again.
Advertising hubs (SCM8, MK4, MK6, ...) send a change only with the next round of their output loop, and the loop ends with the connection. So every release of an MCP connection (`disconnect_device`, control off, server stop, takeover by a page, failing lease or raw stop) first zeroes the device at once and then keeps it connected until its last output change is 0.5 s old (at most 1.5 s, at most half of the tool timeout; an idle device is not delayed, parallel releases wait once, `set_output` is refused meanwhile). The release writes `disconnect dev=.. holdMs=..` and `disconnected dev=.. uiStartMs=.. doneMs=..` audit lines. `stop_all` and sleep stay immediate and do not disconnect; the dispose at app stop waits the same remaining hold (serverVersion 1.9.3).
Motors stop when: the lease ends, `set_output 0`, `stop_all`, *allow control* is switched off, the server stops/restarts/fails, the app goes to sleep, the container is disposed, the connection is lost,
a page takes the device over, or the stop of a lease fails repeatedly (then the device is disconnected; a raw stop that cannot be written is retried 3 times and then the device is disconnected as well; it is also written once more after a raw send that still held the device). A connect that completes after control was switched off or the server stopped is undone at once (`control_disabled`). All stop paths run on the calling or timer thread and never wait for the UI thread.
This is **not an emergency stop** in the safety sense: a lost BLE write, a broken link or a frozen app cannot be covered. Keep the hand near the power switch. A raw stop can take up to about 7.5 s before the device is disconnected (up to about 12 s when a raw send is still writing); `disconnect_device` (and every release of an MCP connection) waits up to 10 s for raw stops that are still pending before it closes the link; if it cannot be written at all a motor can keep running, because no hub failsafe is known (the disconnect is only a last resort).

### Hardware test script (MKH4, Windows, hub with a motor on A, no page open; switches on)
1. `app_info` (both switches true), `list_devices`, note the id and `get_ble_traffic` `nextCursor`.
2. `connect_device` with channel 0 motor: `Connected`, `owner:"mcp"`, `rawSupported:true`; traffic shows the handshake. Repeat: `alreadyConnected:true`.
3. `set_output 0.3, ttlMs 1500`: motor runs; `get_outputs.lastTelegram` is a full 25-character `T144...W` (not `01`, not `T00CW`); after 1.7 s the motor stopped. Then `ttlMs 3000` and no call: stops by itself.
4. Replace (`0.3` then `-0.3`), `value 0`, bounds (`ttlMs 20000`, `value 1.5` give argument errors without BLE traffic), 25 calls in a second give `rate_limited`.
5. Servo (needs an encoder motor): reconnect with `type:"servo"`, `set_output 0.5, ttlMs 2000`: moves, returns to centre after 2 s.
6. Raw reads: `T00EW`, `T00CW`, `T02A01W` with `awaitMs 500`. Blocked: `T00DW` (also hex), `T00CWT00DW`, `T00D`, `T002W`: no traffic, module still answers `T00EW`.
7. Raw drive `T14407FFF000000000000000W` with `holdMs 800`: stop telegram `T14400000000000000000000W` follows. Interleaving: `set_output 0.3 ttl 5000`, 20 quick `T00CW`: every `T144` stays 20+5 contiguous.
8. Switch *allow raw* off: `raw_disabled`, motor continues. Switch *allow control* off during `ttl 10000`: motor stops, device disconnected. Server off: motor stops, device disconnected.
   Switch both on, restart the app: both are still on (persisted). Switch *allow raw* on, *allow control* off, restart, *allow control* on again: *allow raw* is off.
9. Open the device page of an MCP-connected hub: MCP releases it, page reconnects. Open the page first, then `connect_device`: `device_in_use`.
10. Settings (MKH4): `get_device`: `MKH4MoveSpeed` has `raw:62.5`, `value:"63%"`. `set_device_settings {"MKH4MoveSpeed":40}`, check `get_device` and the app's settings page, restore with the returned `old` (`raw` is 62.5 again).
    Connected through `connect_device`: change stall protection, `get_ble_traffic` shows the matching `F` message. With an active `set_output` lease: `device_busy`; hub connected by the app: `device_in_use`.
11. Calibration (MKH4 + XL motor with coloured pins): `connect_device` with `channels:[{channel:N,type:"servo",servoBaseAngle:0}]`, move the pins off-centre (`set_output`, then `set_output 0`), `calibrate_output {deviceId, channel:N}` gives `success:true`.
    `disconnect_device`, `connect_device` again with the same servo config: the pins stay exactly where they were at the calibration (new centre). With an active lease: `device_busy`; motor channel: `unsupported`; control switch off: `control_disabled`.
12. Large servo range (MKH4.0 with XL motor on port A): `connect_device` with `channels:[{channel:0,type:"servo",maxServoAngle:3600}]` (10 turns), `set_output` 0.2 (= 720 degrees), then 0: `get_ble_traffic` shows the matching position telegram; `maxServoAngle:360001` gives `ARG` naming 360000 and nothing is connected; on an MKH6.0 or SBrick `maxServoAngle:181` gives `ARG` naming 180, 180 works; a repeated identical `connect_device` answers `alreadyConnected:true`. Keep the test moves short.

## Creations and sequences (`Creations/`, serverVersion 1.9.0)
16 tools manage the stored creations and sequences and test-play a sequence. Registered by `McpControlModule`; code in `Creations/` (tools in `Creations/Tools/`) and `Control/Sequences/`.
Read tools (`list_creations`, `export_creations`, `validate_creation`, `list_sequences`, `get_sequence`, `export_sequences`) are read-only and work without *allow control*; every other tool needs it, is audited
(`mcp-control` trace: tool, target, outcome) and shares one rate limit of 10 changes per second. Starting and stopping a creation is not a tool of its own: `navigate` with `open player` / `back` / `home` does it.

| Tool | Arguments | Answer |
|---|---|---|
| `list_creations` | - | `creations[]`: `id name profiles[{id name events actions}] devices[{id exists name?}] sequences[{name exists}] inUse{editor player}` |
| `export_creations` | `creations[]?` (ids as text or names, default all), `includeSequences` (true) | `bundle counts missingSequences sizeBytes` |
| `import_creations` | `bundle` (object) or `json` (text), `dryRun`, `onConflict` rename\|replace\|skip, `sequenceConflict`, `deviceMap{old:new}`, `only[]` | `dryRun source written[]/plan[]{kind name finalName action id} warnings[]` |
| `rename_creation` | `creation` (id or name), `newName` | `id oldName name changed` |
| `delete_creation` | `creation` | `deleted{id name} backup sequencesKept missingSequences` |
| `validate_creation` | `creation` or `bundle`/`json` (+ `deviceMap`) | `ok checked problems[{severity code profile event device channel text}]` |
| `list_sequences` | - | `sequences[{id name loop interpolate points totalDurationMs usedBy[] running}] runs[] lastRuns[]` |
| `get_sequence` | `sequence` (id or name) | the sequence with `controlPoints[{value durationMs}]` and `usedBy[]` |
| `export_sequences` / `import_sequences` | like the creation tools (`sequences[]` / `only[]`) | like the creation tools |
| `create_sequence` | `name`, `loop`, `interpolate`, `controlPoints[]` (>= 1) | the new sequence |
| `update_sequence` | `sequence`, any of `name loop interpolate controlPoints[]` (replaced as a whole) | `sequence changed[] referencesUpdated[{creation profile actions}]` |
| `duplicate_sequence` | `sequence`, `newName?` (default `<name> copy`, made unique) | the new sequence |
| `delete_sequence` | `sequence`, `force` | `deleted{id name} usedBy[] backup` |
| `start_sequence` | `sequence`, `deviceId`, `channel`, `invert`, `maxMs` | `run{id sequence deviceId channel invert kind startedAt endsAt maxMs} runs[]` |
| `stop_sequence` | `runId?` or `deviceId` (+ `channel`); none = all | `stopped[{run reason}] runs[]` |

### Bundle format v1 (`bc2-bundle`)
```
{ "format": "bc2-bundle", "version": 1, "exportedAt": "<ISO-8601 UTC>",
  "creations": [ { "name", "profiles": [ { "name", "events": [ { "controllerId", "eventType": "Button|Axis", "eventCode",
      "actions": [ { "deviceId", "channel", "output": "NormalMotor|ServoMotor|StepperMotor", "invert",
         "button", "axis", "characteristic", "maxOutputPercent", "activeZonePercent", "deadZonePercent",
         "maxServoAngle", "servoBaseAngle", "stepperAngle", "sequence", "macroId", "macroChoice" } ] } ] } ] } ],
  "sequences": [ { "name", "loop", "interpolate", "controlPoints": [ { "value", "durationMs" } ] } ] }
```
* Own DTOs, never the live app model. Enums are written by **name** (the app's JSON uses numbers). No ids and no device data: device ids are plain references, `deviceMap` rewrites them on import.
  Sequence values are rounded to 6 digits. `macroChoice` is a JSON scalar (string, boolean, number, null). Missing optional fields get the model defaults (`activeZonePercent` 100).
* Unknown properties are ignored with a warning; `version` greater than 1: `unsupported_version`; wrong `format`: `invalid_bundle`.
* Input is detected in this order: `format == "bc2-bundle"`; the app share wrapper `{"ct":"bc2c"|"bc2s","p":{...}}` (the compact gzip string is `unsupported_format`); the app's single creation JSON (has `ControllerProfiles`);
  the app's single sequence JSON (has `ControlPoints`). The app forms are read with Newtonsoft under strict settings (no type names, depth 16) and converted to the bundle shape.
* Limits: text 2 MiB, depth 16, 50 creations, 200 sequences, 20 profiles per creation, 200 events per profile, 64 actions per event, 500 points per sequence, point value -1..1, point duration 1..60000 ms,
  total duration 600000 ms, names 1..100 characters (trimmed, no control characters), other strings 200 (macro choice 500).
* Structural errors are refused before anything is written: names, limits, enum names, duplicate creation / sequence / profile names (case-insensitive) and two actions of one event on the same device and channel
  (the app's rename cascade would delete one of them). Unknown devices, sequences, macros and channels beyond the device are only **warnings** on import (a backup of another setup must stay importable) and entries of `validate_creation`.

### Import and replace semantics
* Order: sequences first (creations reference them by name), then creations, one item at a time. The first failing write ends the import: `partial_write` lists `Written` and `Not written`
  (`store_failed` when nothing was written). Run it again with `onConflict: skip`: items with identical content are recognised (`identical`, `reused`) and never rewritten, so a restore is idempotent.
* Names are compared case-insensitively. `rename` writes `name 1`, `name 2` ... (up to 999); when a stored copy `name N` (digits only) already has the imported content, nothing is written and the item is reported
  as `identical` (`reused` for a sequence imported together with creations) under that copy's name and id, so importing the same changed bundle twice creates one copy. A sequence with the same name but other content is imported under a new name and the imported actions are rewritten to it;
  `skip` keeps the stored sequence (warning); `replace` updates it in place (one row, id and name stay, references stay valid).
* Creation `replace`: the new copy is inserted under a temporary name `"<name> [import xxxxxxxx]"`, verified (profiles, events, actions), then the old creation is deleted and the copy renamed. A failure leaves at least one
  complete copy (`partial_write` names the temporary name); the creation gets a **new id**, so clients must list again. Deleting a creation never deletes sequences.
* `dryRun` returns the plan with the final names and writes nothing. `delete_creation` and `delete_sequence` return a backup bundle taken before the delete.

### UI thread and in-use check
All tools run on the UI thread (the collections are bound to the UI), one at a time (a dispatch timeout means nothing was started: `ui_unavailable`). A change is refused with `item_in_use` while the creation is open in the creation editor
(or one of its profile pages) or the player, or the sequence is open in the sequence editor or played by a creation in the player (a rename also refuses when a creation that uses it is in an editor). `navigate back` / `home` frees it.
If the open pages cannot be read the change is refused (`ui_unavailable`, fail closed); a host without pages counts as "nothing open".

### Test run of a sequence
`start_sequence` is built on the output leases, not on the app's `SequencePlayer` (which writes straight to the device without lease, time limit or ownership check). Every 50 ms the run renews an output lease of 250 ms; the time comes from the clock.
Preconditions as `set_output`: *allow control* on, device connected and owned by MCP (`connect_device`), not calibrating, sequence with at least one point and a duration. `maxMs` 100..60000 is a hard limit, also for looping
sequences (default: the total duration, looping sequences 10000). At most 8 runs, one per channel; `channel_busy` while a lease or run exists on the channel (`set_output 0` first). On a servo channel (`connect_device` with `type:"servo"`) the value -1..1 is the position and the end is the centre.
A run ends with value 0 when the sequence or `maxMs` is over (`completed` / `max_duration`), on `stop_sequence` / `stop_all` (`stopped`), `disconnect_device` or a page taking the device over (`disconnected`), a lost link (`link_lost`),
*allow control* switched off or the server stopping (`control_off`), another writer on the channel (`set_output`, `interrupted`) and a failing write (`error`: the zero is tried once, otherwise the lease expiry retries and finally disconnects the device).
If the whole app dies the lease runs out within 250 ms and the channel returns to 0. A running sequence cannot be changed or deleted (`sequence_running`). Running sequences are visible in `start_sequence`, `stop_sequence`, `list_sequences` (`running`, `runs`, `lastRuns` with `endReason`)
and, as ordinary leases, in `get_outputs`.

### Error codes (`<code>: <text>`)
`invalid_bundle` (malformed JSON or schema, the text names the JSON path), `unsupported_version`, `unsupported_format`, `bundle_too_large`, `limit_exceeded`, `invalid_name`, `name_taken`, `unknown_creation`, `unknown_sequence`, `ambiguous`,
`item_in_use`, `sequence_referenced`, `sequence_running`, `store_failed` (nothing was written), `partial_write`, `ui_unavailable`, `rate_limited`, `control_disabled`; test run: `channel_busy`, `too_many_runs`, `unknown_run`, `not_connected`, `not_owned`, `device_busy`, `unknown_device`, `set_failed`.
