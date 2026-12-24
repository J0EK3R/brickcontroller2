# BrickController2 on a Raspberry Pi

See the "Install on a Raspberry Pi (systemd)" and "Tested on hardware" sections of `linux/README.md`.

Requirements: Raspberry Pi OS / Debian 12 (aarch64), `bluez` running (`systemctl status bluetooth`), `libicu`.
Open `http://<pi>:8790`. The access token is off by default (anyone on the LAN can drive the motors); switch it on under
Settings > Access token, then log in with the token shown there (or the one the installer printed).

- The Bluetooth radio must not be rfkill-blocked (`rfkill list`); the installer runs `rfkill unblock bluetooth`.
- A single legacy advertising set is shared: several advertising vendors in parallel are time-sliced.
- The connection is plain HTTP; use it in a trusted network or put a reverse proxy in front.

## Advertising instances outlive the process

The kernel owns the advertising instances (management API). When the process ends without removing them, the controller keeps
transmitting the last telegram, for example a motor command, and rotates between the orphan and the new instances.

- **Orderly stop (SIGTERM, `systemctl stop|restart`)**: the host disconnects every device (neutral telegram) and removes all instances it created.
- **Start**: before the first use the host removes the orphans. The kernel does not list an instance with a high number (it
  lists only numbers up to the count of active instances), so the host sends Remove Advertising for every number from the top of
  the range down to the one above bluetoothd's own (`ActiveInstances` of `org.bluez.LEAdvertisingManager1`; bluetoothd takes the
  lowest numbers, this host the highest). "Invalid parameters" means nothing was there. If the count cannot be read, the top three
  numbers are cleared and a warning is logged. Removed numbers are logged as a warning.
- **Crash (SIGKILL, power-fail of the process)**: nothing can run in the dying process. The unit has `Restart=on-failure` and
  `RestartSec=3`; systemd counts a kill signal as a failure, so the host is back after about 3 s and the start cleanup removes
  the orphan. Until then the last telegram stays on air (about 3 s plus start time).
