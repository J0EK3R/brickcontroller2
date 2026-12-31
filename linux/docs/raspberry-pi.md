# BrickController2 on a Raspberry Pi

See the "Install on a Raspberry Pi (systemd)" and "Tested on hardware" sections of `linux/README.md`.

Requirements: Raspberry Pi OS / Debian 12 (aarch64), `bluez` running (`systemctl status bluetooth`), `libicu`.
Open `http://<pi>:8790`. The access token is off by default (anyone on the LAN can drive the motors); switch it on under
Settings > Access token, then log in with the token shown there (or the one the installer printed).
Embedding the UI in an iframe of another site is allowed by default; Settings > Web access can block it (clickjacking
protection), see the Security section of the README for the limits.

- The Bluetooth radio must not be rfkill-blocked (`rfkill list`); the installer runs `rfkill unblock bluetooth`.
- A single legacy advertising set is shared: several advertising vendors in parallel are time-sliced.
- The connection is plain HTTP; use it in a trusted network or put a reverse proxy in front.

## Advertising shaper

Settings in `settings.json` (section `Bluetooth`) or environment variables (a systemd drop-in works), read at start:

| Setting | Environment | Default | Meaning |
|---|---|---|---|
| `AdvertisingShaper` | `BC2_ADVERTISING_SHAPER=on\|off` | off | on: all advertising devices share the hardware sets through the shaper; off: one kernel instance per device |
| `AdvertisingSets` | `BC2_ADVERTISING_SETS=n` | 1 | hardware sets the shaper may use (1..32; the CYW43455 has one legacy set) |
| `AdvertisingDwellMs` | `BC2_ADVERTISING_DWELL_MS=ms` | 40 | time a telegram stays on a set before the next stream gets it (20..1000); Android keeps its own 120 ms |

Why the shaper matters on a Raspberry Pi (task 238): the CYW43455 has no extended advertising, so the kernel ignores the interval of an
instance (also the 20 ms of `AdvertisingInterval.Min`) and sends one event per 100..150 ms, about 8 telegrams per second and device; with
several devices the kernel also rotates the instances. Without the shaper a hub such as the MK6.0 therefore does not follow. Check
`journalctl -u brickcontroller2` for "Advertising shaper: on" and look at the Status page; a systemd drop-in with
`BC2_ADVERTISING_SHAPER=on` is the setting for motor control on a Pi.

On a legacy controller every data update restarts the advertising and sends at once, so a short dwell gives each device many
more telegrams. Measured on a Raspberry Pi 5 with five devices (telegrams per device and second, longest gap): 120 ms 1.6/s, up to
1237 ms; 60 ms 3.2/s, 322 ms; 30 ms 6.1/s, 328 ms.

The shaper knows two kinds of telegrams: whitened ones (all devices but CaDA Rev2) go out without a Flags field, so their manufacturer
data starts at PDU byte 12 like on Android; CaDA Rev2 telegrams get a Flags field in front. On Linux a set is one kernel instance whose data is
replaced in place, so both kinds share the hardware sets (with one set they take turns). This applies with the shaper off, too. The MCP tool
`advertising_shaper` (read-only) reports streams, running sets per kind, the set limit and the mode; it answers `supported=false` while the shaper is off (and with simulated Bluetooth). The tool and its status record live in the block `featureblock/mcp-shaper-diagnostics`, the host registers its shaper with it.

The mode is logged at start and shown on the status page. Example: `sudo systemctl edit brickcontroller2` and add
`[Service]` / `Environment=BC2_ADVERTISING_SHAPER=on`, then `sudo systemctl restart brickcontroller2`.

## Timers and the thread pool

The thread pool creates threads at once only up to its minimum (the number of cores, four on a Pi) and then adds one every 0.5 to 1 s.
A few blocked pool threads therefore delay every timer of the process by up to a second (measured: eight blocked threads delay a
100 ms timer by 900 ms with four cores, by 3 ms with a minimum of 32). The host raises the minimum to 32 at start, runs the keep-alive
of the advertising instances on its own thread, and logs neither ASP.NET page requests (below Warning) nor every MCP request (warnings and errors of the MCP web server stay;
`BC2_MCP_REQUEST_LOG=on` brings the request lines back).

## Advertising instances outlive the process

The kernel owns the advertising instances (management API). When the process ends without removing them, the controller keeps
transmitting the last telegram, for example a motor command, and rotates between the orphan and the new instances.

- **Orderly stop (SIGTERM, `systemctl stop|restart`)**: the host disconnects every device (neutral telegram) and removes all instances it created.
- **Start**: before the first use the host removes the orphans. The kernel does not list an instance with a high number (it
  lists only numbers up to the count of active instances), so the host sends Remove Advertising for every number it can hand
  out: from the top of the range down to the one above bluetoothd's own (`ActiveInstances` of `org.bluez.LEAdvertisingManager1`;
  bluetoothd takes the lowest numbers, this host the highest). "Invalid parameters" means nothing was there. The hand-out range
  of the host starts above bluetoothd's count, so cleanup and use cover the same numbers. Trade-off: a controller has only five
  numbers; with five parallel devices the host needs all of them, and a bluetoothd advertisement registered after the start
  could collide with the last one. If the count cannot be read, the top three numbers are cleared (nothing foreign is removed on a
  guess) and a warning is logged. Removed numbers are logged as a warning.
- **Crash (SIGKILL, power-fail of the process)**: nothing can run in the dying process. The unit has `Restart=on-failure` and
  `RestartSec=3`; systemd counts a kill signal as a failure, so the host is back after about 3 s and the start cleanup removes
  the orphan. Until then the last telegram stays on air (about 3 s plus start time).
- **Kernel timeout (kill -9 followed by a stop, restart limit reached, hang)**: every instance is created with a lifetime of
  3 s (timeout of the parameters). The kernel removes the instance itself when nobody refreshes it, so the last telegram cannot
  stay on air for ever. While the process lives, the transport refreshes every instance that got no command for half a second (checked every second)
  (parameters + data again; the data alone does not reset the lifetime, in kernel v6.12 only `Add Extended Advertising Parameters`
  does, and the data command restarts the advertising of that instance, as every update does). A refresh that fails (for example
  "Failed" while a scan starts) is retried at the next tick, an instance that expired in between is re-created by the parameters.
  If the process hangs but its timer thread keeps running, the telegram stays on air (the application's own watchdog covers that);
  if the whole process is frozen or dead, the instance disappears after about 3 s with one instance.
  The kernel counts the 3 s in on-air rotation time (every instance gets a turn of 2 s), not in wall-clock time: with N
  instances an orphan can stay on air up to about N x 3 s (about 15 s with five). A shorter lifetime is not possible (the
  timeout is whole seconds, and 1 s would expire between two keep-alive ticks with a single instance), so this is documented
  instead of tuned.

## Advertising: Flags field and transports

The platform services of the app whiten the telegrams of MouldKing, JieStar, PowerBox and CaDA Rev1 for the position they have in the
advertising PDU: byte 12 when no Flags field precedes the manufacturer data (Android advertises these telegrams non-connectable, and so does
this host). Only the CaDA Rev2 telegram (company id 0xC200, 16 bytes) is not position dependent and is sent with a Flags field (`02 01 06`).
The host decides per telegram (`AdvertisingKinds.Of`), with the shaper on or off.

| Advertising path | Whitened telegrams (MK, JieStar, PowerBox, CaDA Rev1) | CaDA Rev2 |
|---|---|---|
| Management transport (kernel instances, the default with `CAP_NET_ADMIN`) | no Flags field, byte 12 | Flags field |
| BlueZ D-Bus fallback (`Advertiser=Auto` without the management socket, or `BlueZ`) | registered as `Type=broadcast`: BlueZ adds no Flags field, byte 12 | registered as `peripheral`; BlueZ adds Flags only while the adapter is discoverable |
| USB stick | set started without Flags field (SET_START flags 0), byte 12 | set started with Flags field |

Limits: the BlueZ path is slow (every data change is an unregister/register round trip) and takes the interval only as a request;
`Auto` logs a warning when it falls back to it.

## Advertising while a scan runs (connectable instances)

Measured on a Raspberry Pi 5 (BCM43455, kernel 6.12): while LE scanning is enabled (every `scan_devices` / discovery) the kernel cannot
start a non-connectable instance. For it the kernel first programs a fresh non-resolvable private address ("LE Set Random Address"),
the controller refuses that with "Command Disallowed" as long as the scan runs, the data command fails with status "Failed" and the
kernel removes the instance. Without a workaround every motor stops 2-4 s after a scan starts, and a CaDA Rev1 car cannot be found
(the app has to advertise its scan telegram during the scan).

The management transport therefore works in two modes:

- **Non-connectable** (default): no scan, nothing changes.
- **Connectable** (`MGMT_ADV_FLAG_CONNECTABLE`): when a data command fails with "Failed" it is repeated at once with that flag
  (public address, no random address needed; no Flags field is added, so the telegram stays at PDU byte 12). The transport stays
  connectable while the scan runs; updates and keep-alive refreshes take the same path. A controller that failed once is
  remembered: while the kernel reports a scan (management event Discovering), the flag is used straight away. After the scan the
  next telegram is non-connectable again at once (event seen), otherwise one non-connectable attempt per second finds the way back
  (a scan of another program is not reported if it started before the host; the attempt fails and falls back at once).

Why not always connectable: a connectable instance (ADV_IND) can be connected to by any central in range and answers scan requests.
Limiting that to the seconds of a scan keeps the Pi invisible to strangers while driving. When a central does connect to a connectable
instance the controller stops advertising it; the keep-alive refresh (parameters and data, at most one second later) starts it again.
Stop, the 3 s kernel timeout and the dwell of the shaper are unchanged. The log shows one line per switch ("Advertising instances are
now connectable/non-connectable") and one warning per run of failing commands.

## USB advertiser stick

The host can advertise through our USB stick instead of the kernel (setting `UsbAdvertiser` = Off | Auto | Only, default Off): five real
parallel sets, exact intervals and a two second keep-alive that silences the motors after a crash. Setup, the MCP tools and flashing are in
[usb-stick.md](usb-stick.md).
