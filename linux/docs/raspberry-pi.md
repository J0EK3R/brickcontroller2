# BrickController2 on a Raspberry Pi

See the "Install on a Raspberry Pi (systemd)" and "Tested on hardware" sections of `linux/README.md`.

Requirements: Raspberry Pi OS / Debian 12 (aarch64), `bluez` running (`systemctl status bluetooth`), `libicu`.
Open `http://<pi>:8790`. The access token is off by default (anyone on the LAN can drive the motors); switch it on under
Settings > Access token, then log in with the token shown there (or the one the installer printed).

- The Bluetooth radio must not be rfkill-blocked (`rfkill list`); the installer runs `rfkill unblock bluetooth`.
- A single legacy advertising set is shared: several advertising vendors in parallel are time-sliced.
- The connection is plain HTTP; use it in a trusted network or put a reverse proxy in front.
