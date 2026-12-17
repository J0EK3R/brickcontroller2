# BrickController2.Mqtt

Bolt-on MQTT client: publishes status, log lines and device data to a broker. Off by default.
Plain `net10.0` assembly (MQTTnet 5.2.0.1603, MQTT 3.1.1), registered by the single Autofac module `DI/MqttModule.cs`.
Stage 1 of task 105 (status, log, devices); channel values: see below. Planned: control as a controller (stage 3).

## Enable
Settings page, group **MQTT**: set **MQTT broker** (`host`, `host:1884`, `[::1]:1883`, `ws://host:9001/mqtt`, `wss://...`),
optionally TLS / user / password, then switch **MQTT** on. The status line under the broker row shows
*Connected*, *Reconnecting...* or the error. Every change of a row restarts the connection. Default ports: 1883, TLS 8883, ws 80, wss 443.
"On (accept any certificate)" is for self-signed brokers and gives no protection against a man in the middle.
The password is kept in SecureStorage (fallback: app preferences). Log lines can contain device addresses or creation names:
the default level is *Warning*, *Off* disables it. Mobile systems drop the connection in the background; the client reconnects on resume.

## Topics
`P` = topic prefix (default `bc2/<device name>`, row **MQTT topic prefix**), `tid` = device id with `#` -> `_`, `:` removed, lower case
(`MK6#AA:BB:CC:DD:EE:FF` -> `mk6_aabbccddeeff`). Scalars are plain text, composites are JSON (`"payloadVersion":1` in `P/info`).

| Topic | Payload | QoS | Retain |
|---|---|---|---|
| `P/status` | `online` / `offline` (Last Will = `offline`) | 1 | yes |
| `P/info` | JSON: app, version, platform, clientId, started, features | 1 | yes |
| `P/devices` | JSON: `{"devices":[{"tid","id","name","type"}]}` | 1 | yes |
| `P/device/<tid>/state` | `Disconnected` / `Connecting` / `Discovering` / `Connected` / `Disconnecting` | 1 | yes |
| `P/device/<tid>/battery` | number as reported (V or %, unit in `info`); empty = unknown (clears) | 1 | yes |
| `P/device/<tid>/info` | JSON: id, name, type, address, firmware, hardware, batteryUnit, channels, outputLevel, outputLevels, supportsMacros | 1 | yes |
| `P/log/<debug\|info\|warn\|error>` | JSON: ts, level, source, message (max 2000 chars), exception (`Type: message`, no stack trace) | 0 (debug/info), 1 (warn/error) | no |

Consumers must treat the retained device topics as valid only while `P/status` is `online` (after an app crash only `status` is cleared by the Last Will).

### Changing the topic prefix
The app remembers the prefixes it published to. After the prefix was changed, the first successful connect under the new prefix clears the
retained topics of the old one once: `devices`, `info` and `device/<tid>/{state,battery,info}` of the device ids this app stored itself;
`status` of the old prefix is set to `offline`. This also works after an app restart or when the broker was unreachable at the change;
switching back to an old prefix never deletes the topics in use. A changed **broker address** cannot be cleaned up (the old broker is not
contacted). Another instance that still uses the old prefix may lose its retained topics until its next snapshot.

## Channel values (stage 2)
Block `featureblock/mqtt-values` (module `MqttValuesModule`, needs the core hook `PR/vicocz/output-observer`: it does not build alone,
it is built and tested in the channel). Row **MQTT publish values** (default on) switches it; a change restarts the connection,
because `P/info` announces it (`features.values`).

| Topic | Payload | QoS | Retain |
|---|---|---|---|
| `P/device/<tid>/channel/<n>` | actual output value, plain number in [-1, 1], at most 3 decimals (`0.5`, `-1`, `0`) | 0 | no |

* Only values applied by playing a creation (controller input, sequences) are reported, not the test sliders of the UI.
  The value is the requested one, not what the device quantised it to.
* At most one message per 100 ms and channel; the newest value is always sent at the end of the interval. Zero and a change of
  the sign are sent at once.
* When a device leaves *Connected* (disconnect, removal) its non-zero channels are published as `0` at once.
* After every (re)connect the last known values of the connected devices are published again. Values are only sent while
  `P/status` is `online`; they are not retained, so a late subscriber sees nothing until the next change.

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
Settings -> Devices & services -> add the MQTT integration. BC2 broker = HA IP, port 1883, that user. Topics: MQTT integration -> Configure -> "Listen to a topic" `bc2/#`.

**C. Docker (any host)**: put the three config lines of A (and a `passwd` file) into a volume `mosq`, then
`docker run -d -p 1883:1883 -v mosq:/mosquitto/config eclipse-mosquitto`.

TLS later: Mosquitto `listener 8883` + `cafile`/`certfile`/`keyfile`; with a self-signed certificate use the row "On (accept any certificate)".

## Tests
`dotnet test BrickController2/BrickController2.Tests` (no external broker: fake transport plus an in-process `MQTTnet.Server`
with a TCP proxy that cuts connections; the server package is referenced by the test project only).
