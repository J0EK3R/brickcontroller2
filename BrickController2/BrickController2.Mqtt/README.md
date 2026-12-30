# BrickController2.Mqtt

Bolt-on MQTT client: publishes status, log lines and device data to a broker. Off by default.
Plain `net11.0` assembly (MQTTnet 5.2.0.1603, MQTT 3.1.1) in the block `featureblock/mqtt`. Each platform head registers its three Autofac modules
after all core modules and before the MCP modules: `DI/MqttModule.cs` (connection, status, log, devices, Home Assistant discovery),
`DI/MqttValuesModule.cs` ([channel values](#channel-values)) and `DI/MqttControlModule.cs` ([MQTT as a controller](#control): hold values,
creation info and the Home Assistant control entities).

## Enable
Settings page, group **MQTT**: set **MQTT broker** (`host`, `host:1884`, `[::1]:1883`, `ws://host:9001/mqtt`, `wss://...`),
optionally TLS / user / password, then switch **MQTT** on. The status line under the broker row shows
*Connected*, *Reconnecting...* or the error. Every change of a row restarts the connection. Default ports: 1883, TLS 8883, ws 80, wss 443.
"On (accept any certificate)" is for self-signed brokers and gives no protection against a man in the middle.
The password is kept in SecureStorage (fallback: app preferences). Log lines can contain device addresses or creation names:
the default level is *Warning*, *Off* disables it. Mobile systems drop the connection in the background; the client reconnects on resume.
Android 17 and newer ask once for the *nearby devices / local network* permission (right after the Bluetooth request on the start page): without it
a broker in the LAN cannot be reached.

## Topics
`P` = topic prefix (default `bc2/<device name>`, row **MQTT topic prefix**), `tid` = device id with `#` -> `_`, `:` removed, lower case
(`MK6#AA:BB:CC:DD:EE:FF` -> `mk6_aabbccddeeff`). Scalars are plain text, composites are JSON (`"payloadVersion":1` in `P/info`).

| Topic | Payload | QoS | Retain |
|---|---|---|---|
| `P/status` | `online` / `offline` (Last Will = `offline`) | 1 | yes |
| `P/info` | JSON: app, version, platform, clientId, started, features (`log`, `values`, `control`, `discovery`, and `holdMaxSeconds` while control is on) | 1 | yes |
| `P/devices` | JSON: `{"devices":[{"tid","id","name","type"}]}` | 1 | yes |
| `P/creations` | JSON: `{"payloadVersion":1,"creations":[{"name","profiles":[names]}]}` (max 200 creations, 50 profiles each); only while **MQTT allow control** is on, otherwise cleared | 1 | yes |
| `P/play` | JSON: `{"payloadVersion":1,"active":true,"creation","profile","axes":[codes],"buttons":[codes]}` or `{"payloadVersion":1,"active":false}`; only while control is on, otherwise cleared | 1 | yes |
| `P/device/<tid>/state` | `Disconnected` / `Connecting` / `Discovering` / `Connected` / `Disconnecting` | 1 | yes |
| `P/device/<tid>/type` | internal device type name (enum name, e.g. `MK4`) | 1 | yes |
| `P/device/<tid>/battery` | number as reported (V or %, unit in `info`); empty = unknown (clears) | 1 | yes |
| `P/device/<tid>/info` | JSON: id, name, type, address, firmware, hardware, batteryUnit, channels, outputLevel, outputLevels, supportsMacros | 1 | yes |
| `P/log/<debug\|info\|warn\|error>` | JSON: ts, level, source, message (max 2000 chars), exception (`Type: message`, no stack trace) | 0 (debug/info), 1 (warn/error) | no |

Consumers must treat the retained device topics as valid only while `P/status` is `online` (after an app crash only `status` is cleared by the Last Will).

### Changing the topic prefix
The app remembers the prefixes it published to. After the prefix was changed, the first successful connect under the new prefix clears the
retained topics of the old one once: `devices`, `info`, `creations`, `play` and `device/<tid>/{state,battery,type,info}` of the device ids this app stored itself;
`status` of the old prefix is set to `offline`. This also works after an app restart or when the broker was unreachable at the change;
switching back to an old prefix never deletes the topics in use. A changed **broker address** cannot be cleaned up (the old broker is not
contacted). Another instance that still uses the old prefix may lose its retained topics until its next snapshot.

## Home Assistant (discovery)
With the row **MQTT Home Assistant discovery** (default **on**, as soon as MQTT is on) the app and every BC2 device appear in Home Assistant
as devices with entities, without any YAML. Needs **Home Assistant 2024.11 or newer** (MQTT *device-based* discovery: one config message per device,
topic `<dp>/device/<node>/config`, QoS 1, retained; `dp` = row **MQTT discovery prefix**, default `homeassistant`, an empty text restores it).
Both rows restart the connection. Existing topics and payloads are unchanged; only `P/info` gets `features.discovery`.
Discovery only adds retained config topics under `dp` and subscribes to `dp/status`; nothing that moves a motor.

| Device (node id) | Entity | Source |
|---|---|---|
| App (`bc2_<8 hex>`, a stable instance id: a changed client id or topic prefix keeps the entities) | `online` binary sensor | `P/status`, no availability (stays usable while the app is offline) |
| | `version`, `devices` sensors (diagnostic) | `P/info`, `P/devices` |
| | buttons **Stop all**, **Refresh** | `P/cmd/stop_all`, `P/cmd/refresh`; only while **MQTT allow control** is on |
| | `Active creation` sensor (attributes: profile, axes, buttons) | `P/play`; only while **MQTT allow control** is on |
| Play device (`<instance>_play`, "Active profile", linked to the app device) | per axis of the played profile a slider `<code> for N s` (-1..1, step 0.05) | publishes `{"value":v,"seconds":N}` to `P/input/1/axis/<code>/hold`; N = **MQTT max hold time** |
| | per button of the played profile two buttons `<code> tap` (0.2 s) and `<code> hold N s` | `P/input/1/button/<code>/hold`; use *tap* for toggle, sequence and macro buttons, *hold* for plain press-and-hold buttons |
| BC2 device (`<instance>_<tid>`, linked to the app device; HA model = readable type name such as `MK 4.0`, manufacturer = brand, e.g. `Mould King`, `JieStar`, `PowerBox`; unknown types show the enum name and `BrickController2`) | `connected` binary sensor, `state` enum sensor (diagnostic) | `P/device/<tid>/state` |
| | `type` sensor (diagnostic, enum name) | `P/device/<tid>/type` |
| | `battery` sensor (`V` -> voltage, `%` -> battery) | `P/device/<tid>/battery`; only for device types with a battery |
| | `Channel 1..n` sensors, **enabled by default** in HA (up to 10 values per second load the recorder: disable unwanted ones in the entity settings; HA keeps the state of entities already in its registry, so channel entities created earlier as disabled must be enabled once by hand, or remove the device and let it be rediscovered) | `P/device/<tid>/channel/<n>`; only while **MQTT publish values** is on |

* Availability of every entity except `online` follows `P/status` (the Last Will turns them *unavailable*).
* When the HA integration (re)starts it publishes `<dp>/status` = `online` (not retained). The app then publishes all configs again (at most once per 2 s);
  retained messages and `offline` are ignored.
* **What is removed (empty retained config):** a BC2 device that is removed from the app, everything when discovery is switched off, all nodes of the old
  prefix when the discovery prefix is changed, and nodes whose component set changed (control / values switched; cleared first, then published again, so HA drops
  the old entities). The nodes that were published are stored in the app preferences. Nothing can be cleared while MQTT is off or the broker is unreachable;
  the next connect does it. A changed **topic prefix** republishes the configs with the new topics under the same unique ids (HA updates the entities in place).
* **Motor control from HA only through hold entities** (see [Hold](#hold-values-no-heartbeat-needed) and [Creation info](#creation-info-pcreations-pplay)):
  the play device exists only while **MQTT allow control** is on, a creation is open on the Play page and its profile maps at least one input of
  `MQTT 1` (or of any controller). It is cleared and published again when the set of axes/buttons or the max hold time changes, and cleared when the play
  ends, control or discovery is switched off, or the prefix changes (the nodes are stored in the preferences, so a crash leaves no orphans; the next connect
  clears stale ones). The entities only publish to the existing input topics: they add no inbound topic and no subscription. Everything that applies to
  control (security, blocked-until-neutral) applies to them: after a stop a slider that still shows 0.8 must first be set to 0.
* ACL: the app user may additionally read `homeassistant/status` and write `homeassistant/#` (use your `dp`).
* Manual test steps: enable discovery, connect, open HA -> Settings -> Devices & services -> MQTT: the app device and one device per BC2 device are listed;
  stop the app hard: entities turn unavailable, the app's *online* sensor turns off; remove a device in the app: it disappears from HA; press *Refresh*.
  (Not testable without a real HA; implementation follows the HA MQTT discovery docs, abbreviations `dev`, `o`, `cmps`, `p`; full option names inside the components.)

## Channel values
Module `MqttValuesModule`; it needs the core hook `PR/vicocz/output-observer` (the block does not build alone, it is built and tested in the channel). Row **MQTT publish values** (default on) switches it; a change restarts the connection,
because `P/info` announces it (`features.values`).

| Topic | Payload | QoS | Retain |
|---|---|---|---|
| `P/device/<tid>/channel/<n>` | actual output value, plain number in [-1, 1], at most 3 decimals (`0.5`, `-1`, `0`) | 0 | yes |

* Reported are the values applied by playing a creation (controller input, sequences) and by the test controls of the device
  page and the channel setup page, not values set through the MCP `set_output` tool.
  The value is the requested one, not what the device quantised it to.
* When a device becomes *Connected*, every channel without a known value is published as `0`, so the entities do not stay `unknown`.
* At most one message per 100 ms and channel; the newest value is always sent at the end of the interval. Zero and a change of
  the sign are sent at once.
* When a device leaves *Connected* (disconnect) its non-zero channels are published as `0` at once. When a device is removed
  from the app, its retained channel topics are cleared (empty retained payload).
* After every (re)connect the last known values of the connected devices are published again. Values are only sent while
  `P/status` is `online`. The topics are retained: a subscriber that connects later (for example a restarted Home Assistant) gets the
  current value at once.

## Control
MQTT can drive the models like a game controller. **Off by default**: switch **MQTT allow control** on (Settings, group MQTT) and the app
creates one input device, **MQTT 1** ("MQTT controller 1"), on the normal input device infrastructure. Existing controller profiles, the
mapping dialog and the *Input device tester* page work unchanged. With the switch off nothing is subscribed and no controller exists;
`info` shows `"features":{"control":true|false}` according to the switch.

**Security - read this first.** The switch "MQTT allow control ⚠" is off by default. **Anyone with access to the broker can drive your models:** whoever can publish to `P/input/#` or `P/cmd/#` on your broker can drive the models of the creation that is
currently open on the Play page (and stop them). MQTT cannot start a creation or connect a device. Use a broker with authentication and access
rules, TLS, do not expose it to the internet, give the app and the controllers separate users. A mapping made with the plain "add" command (no
specific controller) reacts to **every** controller including MQTT; use "add for specific controller" to bind it to `MQTT 1`.
The app warns in the log (`P/log/warn`) at every connect when control is on and the login is anonymous or the connection to a non-local broker is not encrypted.
```
# Mosquitto ACL example (placeholders: P = your topic prefix)
user bc2app
topic write  P/#
topic read   P/input/#
topic read   P/cmd/+
user controller
topic write  P/input/#
topic write  P/cmd/+
topic read   P/status
# Home Assistant discovery (dp = discovery prefix): the app publishes the configs and listens for the HA birth message
user bc2app
topic write  dp/#
topic read   dp/status
```

| Topic | Payload | Direction / QoS |
|---|---|---|
| `P/input/1/button/<code>` | `1` `true` `on` `pressed` `down` = pressed, `0` `false` `off` `released` `up` = released (case-insensitive; other numbers: above 0.5 = pressed) | in, QoS 0 (QoS 1/2 is downgraded) |
| `P/input/1/axis/<code>` | decimal number with `.` (`-1` .. `1`), clamped; below 0.05 counts as 0, above 0.95 as 1 (like a gamepad) | in, QoS 0 |
| `P/input/1/axis/<code>/hold`, `P/input/1/button/<code>/hold` | JSON `{"value":v,"seconds":s}`, see [Hold](#hold-values-no-heartbeat-needed) | in, QoS 0 |
| `P/input/1/alive` | optional heartbeat, see below: anything = alive, `0`/`off` = disarm | in, QoS 0 |
| `P/cmd/stop_all` | any payload, also over 256 bytes (the payload is never read) | in, QoS 1 |
| `P/cmd/refresh` | any payload: republishes info, devices, states, batteries, channel values (at most once per 2 s) | in, QoS 1 |

`<code>` is 1-32 characters of `A-Z a-z 0-9 _ . -` (for example `a`, `x`, `A.Plus`, `throttle`); any valid code is accepted, the profile decides
what it means. Only controller number 1 exists. Use **one publisher per controller** (several publishers share the same keys, last writer wins).

### A held input must be repeated (watchdog)
A pressed button or an axis away from zero is a **lease, not a latch**: the publisher has to repeat the value **at least every 2 seconds, recommended every
500 ms (2 Hz or more)**. Each input has its own lease. When a lease runs out (2 s of silence plus up to 250 ms timer tick) the app **stops everything**
(see below). A neutral value (`0`) ends the lease. After such a stop the held inputs are **blocked until they send a neutral value once**, so a publisher that
keeps streaming `axis/x = 1` cannot restart the motors; the log tells which input was stopped (`P/log/warn`, text `watchdog: input axis/x ...`).

### Hold values (no heartbeat needed)
For publishers that send a value only once (Home Assistant) there are two more input topics. BC2 keeps the value itself for a bounded time:
```
P/input/1/axis/<code>/hold     {"value":0.8,"seconds":5}
P/input/1/button/<code>/hold   {"value":1,"seconds":0.2}      ("value" optional for buttons, default 1)
```
QoS 0, not retained (retained messages are ignored), JSON up to 256 bytes, same rate limit as the other input messages. `value` is clamped and snapped like the plain forms
(button: above 0.5 = pressed); `seconds` must be a finite number above 0 and is clamped to the row **MQTT max hold time** (5 / 10 / 20 / 30 / 60 s, default 10; a change
restarts the connection, `P/info` announces it as `features.holdMaxSeconds`). Missing or invalid JSON, a missing or non-positive `seconds` is dropped (counted as rejected). An axis called `hold`
is `axis/hold`, the hold form of it `axis/hold/hold`.
* A hold needs **no repetition and no heartbeat**; the 2 s lease rule does not apply to it. The plain topics keep the 2 s lease unchanged.
* A new hold on the same input replaces the old one (new deadline, no stacking); a plain message replaces a hold by a lease; a hold replaces a lease (last writer wins).
* A neutral value (`0`, on either form) ends the hold at once. A blocked input drops every non-neutral message, holds included.
* The deadline is a **normal end, not a stop**: the neutral value is raised for that input only (a toggle or sequence button is simply released, like a physical release),
  the other inputs keep running; the end is logged at debug level. A 0.2 s tap is released after about 0.2-0.25 s.
* Every stop trigger (see below) ends all holds and blocks their inputs until a neutral value arrives. An armed heartbeat that goes silent stops holds too. Holds count against the 64 held inputs.
* **A hold is control**: whoever can publish `P/input/#` can move the models, so the ACL above is enough (no new topic) and the security notes apply unchanged.

### Heartbeat (recommended for toggle, sequence and macro buttons)
Buttons mapped as *toggle*, *sequence*, *macro*, *accelerator* etc. keep running after the release, so they have no lease. A publisher that uses them should send
`P/input/1/alive` (any payload) at least every 2 s, recommended 500 ms. The first message arms a session lease; while armed, 2 s of silence stops everything. Send `0` to
disarm (for example when the controller quits cleanly). Publishers that never send `alive` are not protected against dying while such an action is running.

### What "stop everything" does
Triggers: lease or heartbeat expired, connection to the broker lost, MQTT or control switched off (also by any settings change), app goes to the background, controller
removed with held inputs (inputs blocked only), message queue overflow (the UI thread stalled), and `P/cmd/stop_all`. A stop writes 0 to **all connected devices** (also those not
used by the open creation), releases the MQTT inputs, stops running sequences and toggle macros, forgets the toggle/accelerator/train state of the open creation (so the next press of a toggle
button switches the motor *on* again) and writes 0 once more. A stop caused by a lost connection, a session end or going to the background only acts when MQTT moved something before,
so a flapping broker does not disturb a model that a physical gamepad drives; `cmd/stop_all` always acts. A stop also resets the playback of a physical gamepad on the same creation.

### This is NOT an emergency stop
MQTT control is a convenience, not a safety function. Not covered: a frozen or killed app, a dead battery, a broken or stalled Bluetooth link (devices keep their last command until
their own firmware times out), a `SetOutput` that is queued behind a stalled device, a stop that takes 2.25 s after the last message at worst (network cut, publisher crash), latched
actions without heartbeat, and messages of `cmd/stop_all` that are lost (QoS 1 resends, but the broker may be gone). Sequences may re-drive their channel for up to 50 ms until the UI thread processes the stop.
Never rely on it for anything that can hurt; keep the physical power switch of every model within reach.

### Retained messages
Retained control messages are ignored (the replay of an old state must never move a motor). A *live* message published with `-r` reaches a connected app as an ordinary message (MQTT 3.1.1
clears the flag), so it acts once; after the next connect only the retained copy is replayed and ignored. Clear a stray retained message with `mosquitto_pub -t <topic> -n -r`.

### Limits and invalid input
Payloads over 256 bytes (except on `cmd/stop_all`), other topics/controller numbers, invalid codes, unparsable or non-finite numbers (`abc`, `1,5`, `NaN`, `1e999`) and retained messages are dropped without effect and
never refresh a lease. At most 200 control messages per second, 5 `stop_all` per second (a request over the limit is not lost: one stop follows within about 0.5 s of the last request, unless an accepted request or another stop already served it), 64 held inputs, 256 distinct codes. A summary of dropped messages (reasons only, never the payload) is logged at most once per second.

### Creation info (`P/creations`, `P/play`)
While **MQTT allow control** is on (creation names are private data, so they are not published otherwise; switching control off clears both topics) the app publishes retained QoS 1:
* `P/creations`: all creations with their profile names (plain text, duplicates as they are); at connect, on `cmd/refresh`, when the creation list changes and on every play change (this covers renames).
* `P/play`: the creation and profile that is open on the Play page, with the axis and button codes the profile maps from `MQTT 1` or from any controller (events bound to another specific controller,
  for example a gamepad, are not listed; codes that fail the code rules are skipped; at most 32 each), or `{"active":false}`. Published at connect, on `cmd/refresh` and (debounced 300 ms, only when the JSON changed) on every change.
Consumers treat both as valid only while `P/status` is `online`. Opening a creation over MQTT is not possible.

### Mapping a controller profile
Open the creation -> controller profile -> add. While the dialog waits, publish from a shell (`P` = your prefix):
* axis: `mosquitto_pub -t P/input/1/axis/x -m 1`, then `-m 0` (the dialog takes the first value above 0.5);
* button: `-m 1` then `-m 0` on `P/input/1/button/a` (**the release completes the dialog**).
Use "add for specific controller" to store `MQTT 1`. The tester page shows the controller live.

### Windows test steps
`$p = "-h localhost -u bc2 -P <password>"`, prefix `bc2/pc` (take the real one from `mosquitto_sub -t "bc2/#" -v`).
1. Settings -> MQTT: broker, user/password, MQTT on, **MQTT allow control on**. `info` shows `"control":true`. Watch: `mosquitto_sub.exe $p -t "bc2/pc/#" -v`.
2. Map an axis `x` and a button `a` (see above) to a motor, open the Play page, connect the devices.
3. Held axis with repeat: `1..25 | % { mosquitto_pub.exe $p -t bc2/pc/input/1/axis/x -m 0.8; Start-Sleep -Milliseconds 200 }` -> motor runs, stops about 2.3 s after the last message, a `watchdog` warn appears.
4. Silence: one `-m 1` and nothing else -> stops after about 2 s; the next `-m 1` is ignored until a `-m 0` was sent.
5. Toggle button (SimpleToggle): tap `-m 1` then `-m 0` -> motor stays on; `mosquitto_pub.exe $p -t bc2/pc/cmd/stop_all -m x` -> off; tap again -> **on**.
6. Heartbeat: toggle on, send `-t bc2/pc/input/1/alive -m 1` every 500 ms, stop sending -> stops after about 2.3 s.
7. Broker loss while holding the 5 Hz loop: `Stop-Service mosquitto` -> motor stops at once; `Start-Service mosquitto` -> app reconnects, the loop is blocked until it sent `0`.
8. Retained: `-t bc2/pc/input/1/axis/x -m 1 -r` acts once (live), restart the app: nothing happens. Clear with `-n -r`.
9. Invalid: `-m abc`, `-m 1,5`, `-m NaN`, a 300 byte payload, `input/2/axis/x` -> nothing happens, no crash.
10. Switch **allow control** off: publishing has no effect, `mosquitto_sub -t '$SYS/#'` / the broker log shows no subscription, `info` says `"control":false`. Minimise the app while holding -> motor stops.
11. Hold: `mosquitto_pub.exe $p -t bc2/pc/input/1/axis/x/hold -m '{"value":0.8,"seconds":3}'` -> motor runs for about 3 s without any repetition and stops by itself (no warning);
    the same with `"seconds":300` stops after the max hold time; `-m '{"value":0,"seconds":1}'` during a hold stops it at once; `cmd/stop_all` during a hold stops it and the next hold is dropped until `value` 0 was sent.
    Tap: `-t bc2/pc/input/1/button/a/hold -m '{"seconds":0.2}'` presses and releases the button.
12. Creation info: open a creation on the Play page, `mosquitto_sub.exe $p -t bc2/pc/play -t bc2/pc/creations -v` shows the retained creation list and the played profile; switch the profile and leave the page (`active:false`).
    In Home Assistant the **Active profile** device appears while the page is open (sliders and tap/hold buttons); a slider change moves the motor for the max hold time.
13. `cmd/refresh` (`-m 1`): `info`, `devices`, states, batteries and values reappear in the watcher.

## Broker setup for a real test
**A. Mosquitto on Windows 11**
1. Install Mosquitto 2.x (mosquitto.org -> Download -> Windows installer; service `mosquitto`).
2. Admin PowerShell in `C:\Program Files\mosquitto`: `.\mosquitto_passwd.exe -c passwd bc2` (enter a password).
3. Replace the content of `mosquitto.conf` (Mosquitto 2 accepts only localhost without a listener):
   ```
   listener 1883
   allow_anonymous false
   password_file C:\Program Files\mosquitto\passwd
   ```
4. `Restart-Service mosquitto`; open the port for the private network:
   `New-NetFirewallRule -DisplayName "Mosquitto 1883" -Direction Inbound -Protocol TCP -LocalPort 1883 -Action Allow -Profile Private`.
5. Watch everything in a second console: `.\mosquitto_sub.exe -h localhost -u bc2 -P <password> -t "bc2/#" -v` (GUI alternative: MQTT Explorer).
6. BC2 Settings -> MQTT: broker `localhost:1883` (phone: the PC's LAN IP), user `bc2`, password, switch on. Expect `status online`, `info`, `devices`,
   device topics. Kill the app hard (Task Manager) to see the Last Will `offline`.

**B. Home Assistant**: Settings -> Apps -> App-Store -> install "Mosquitto broker" -> Start; create an HA user (Settings -> People -> Users) as MQTT login;
Settings -> Devices & services -> add the MQTT integration. BC2 broker = HA IP, port 1883, that user. With discovery on (default) the app and its devices show up under Settings -> Devices & services -> MQTT; see [Home Assistant](#home-assistant-discovery). Raw topics: MQTT integration -> Configure -> "Listen to a topic" `bc2/#`.

**C. Docker (any host)**: put the three config lines of A (and a `passwd` file) into a volume `mosq`, then
`docker run -d -p 1883:1883 -v mosq:/mosquitto/config eclipse-mosquitto`.

TLS later: Mosquitto `listener 8883` + `cafile`/`certfile`/`keyfile`; with a self-signed certificate use the row "On (accept any certificate)".

## Tests
`dotnet test BrickController2/BrickController2.Tests` (no external broker: fake transport plus an in-process `MQTTnet.Server`
with a TCP proxy that cuts connections; the server package is referenced by the test project only).
