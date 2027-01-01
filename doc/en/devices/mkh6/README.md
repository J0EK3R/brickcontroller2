# Mould King - MKH 6.0

**Mould King - MKH 6.0** is a Bluetooth LE (BLE) module that drives up to six motors.

![Mould King - MKH 6.0](../../../../BrickController2/BrickController2/UI/Images/mkh6_image.png)

## Channels

The device exposes 6 channels:

| Channels | Purpose | Output |
|---|---|---|
| 1 - 6 | Ports A, B, C, D, E, F | -100 % to +100 % |

## Getting started

1. Power on the **Mould King - MKH 6.0** module by pressing its button.
2. Open the device list and press ![](../../../icons/search.svg) **Scan for new devices**. Found devices are added to the list.
3. Use the device in a creation: assign its channels to controller actions.

## Detection

The module is found by its Bluetooth name (starting with `YX-02` or `YX-06` (for example `YX-0227X6`)) or by its service, so it is also detected on platforms that do not report the service of an advertisement.

A newly found module is listed as `MKH6.0 - <Bluetooth name>` (for example `MKH6.0 - YX-0227X6`). Modules that were added earlier keep their name; rename them in the device settings if you like.

## Connection

- While connected, the module is queried about once per second to keep the session alive.
- When the connection is closed, all motors are stopped and the module is told that the session ends.

## Servo channels

A channel can be used as a normal motor or, with an encoder motor, as a servo (position control). Position moves (connecting, calibration, servo targets) use the speed from the device settings, by default 62.5 % of the maximum speed.

## Device settings

Open the settings of the device in the device list (swipe the device to the left, then press **Settings**). Without any change, the module behaves as described above.

| Setting | Default | Meaning |
|---|---|---|
| Stall protection | on | Sent to the module after connecting and when changed. |
| Position move speed (%) | 62.5 % | Speed of position moves, 1 % to 100 %. The slider works in steps of 1 %, so the default is shown rounded. |
| Set motor strength | off | While off, no motor strength is sent and the module keeps what it has. |
| Motor strength (%) | 100 % | Sent after connecting and when changed, only if *Set motor strength* is on. |
| Motor type (per port A - F) | XL | XL = 1650 units per degree (594000 per turn), L = about 1097 units per degree (395000 per turn), M = about 1097 units per degree (395000 per turn). The values of each type are independent. Used for servo angles and the limit percentages. |
| Limit positions (per port A - F) | off | Enables the position limits of the port. |
| Positive limit / Negative limit (% of one turn) | 17 % each | Limits of the port as percent of one revolution of the motor shaft (1 % is 3.6 degrees). Used only if *Limit positions* is on. |

Notes:

- Motor strength and limits are stored in the module. Switching the options off does not restore the previous state; power cycle the module for that.
- Changes are sent to a connected module immediately, otherwise with the next connection.
- Limits cannot be entered as raw encoder values, only as percent of one turn.
- The limit feature is experimental. Enabling the limits of a port also changes the leading digit of that port in the speed message to `1` (otherwise `0`). The effect of this digit has not been verified on hardware.

## Notes

- The MKH 6.0 shares its implementation and settings with the [MKH 4.0](../mkh4/README.md); only the number of ports differs.
- Tested with firmware V1.1.1 on Windows (speed on ports A and B, servo on port A). Ports E and F have not been tested on hardware.
- A hub that was previously stored as MKH 4.0 must be deleted from the device list and scanned again to become an MKH 6.0.
- Messages longer than 20 characters are split into several writes; the module reassembles them.

## See also

- [Devices](../../pages/device-list/README.md)
- [Controller action](../../pages/controller-action/README.md)
