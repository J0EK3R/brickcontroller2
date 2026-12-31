# Mould King - MKH 4.0

**Mould King - MKH 4.0** is a Bluetooth LE (BLE) module that drives up to four motors.

![Mould King - DIY](../../../../BrickController2/BrickController2/UI/Images/mkh4_image.png)

## Channels

The device exposes 4 channels:

| Channels | Purpose | Output |
|---|---|---|
| 1 - 4 | Ports A, B, C, D | -100 % to +100 % |

## Getting started

1. Power on the **Mould King - MKH 4.0** module by pressing its button.
2. Open the device list and press ![](../../../icons/search.svg) **Scan for new devices**. Found devices are added to the list.
3. Use the device in a creation: assign its channels to controller actions.

## Detection

The module is found by its Bluetooth name (starting with `YX-01` or `YX-05`) or by its service, so it is also detected on platforms that do not report the service of an advertisement.

A newly found module is listed as `MKH4.0 - <Bluetooth name>` (for example `MKH4.0 - YX-0127X4`). Modules that were added earlier keep their name; rename them in the device settings if you like.

## Connection

- While connected, the module is queried about once per second to keep the session alive.
- When the connection is closed, all motors are stopped and the module is told that the session ends.

## Servo channels

A channel can be used as a normal motor or, with an encoder motor, as a servo (position control). Position moves (connecting, calibration, servo targets) use the speed from the device settings, by default 62.5 % of the maximum speed.

### Large servo ranges

For the MKH 4.0 the servo range is not limited to the 180 degrees of the slider. In the servo settings of a channel (and of a controller action) a number field below the slider takes any value up to **360000 degrees** (1000 turns in each direction); the number of turns is shown next to it. The slider still covers 0 to 180 degrees. All other devices, including the [MKH 6.0](../mkh6/README.md), stay at 180 degrees. The base angle (centre) stays limited to -180 to 179 degrees.

Read this before using large angles:

- **Time:** measured with an XL motor at the default move speed, the shaft makes about 2 turns per second, so 1000 turns take about 8 minutes. Other motor types were not measured. A full-scale value is always a move of the whole range.
- **Releasing the control** (button released, stick back at the centre, value 0) sends the target "centre", so the motor turns all the way back.
- **Disconnecting in BrickController2 stops the move.** Before the connection is closed, BrickController2 sends a stop message (all speeds zero) that cancels a running position move. The shaft stays where it is; the next connection moves it back to the base angle, which can take a long time.
- **A lost connection does not stop the move.** If the Bluetooth link is lost, the app crashes or Bluetooth is switched off while a move is running, the module cannot receive a stop message and drives on to its target. Nothing can stop it then (apart from switching the module off); with 1000 turns that takes minutes.
- **Power cycle:** the position counter of the module is volatile. After switching the module off and on, the shaft position at that moment is the new zero, so the centre is shifted by the turns made before.
- **Auto calibrate** and *Center here* only work within +/-180 degrees of the centre and report nothing after a larger move.
- **Mixed modules:** a speed message (normal motor on another port) cancels a running servo move, and a position message (servo) stops the running normal motors. A long servo move therefore needs a module without normal motors in use at the same time.

The hint shown next to the number field in the app repeats the two most important points: large angles take many turns, and a motor runs on to its target if the connection is lost.

## Device settings

Open the settings of the device in the device list (swipe the device to the left, then press **Settings**). Without any change, the module behaves as described above.

| Setting | Default | Meaning |
|---|---|---|
| Stall protection | on | Sent to the module after connecting and when changed. |
| Position move speed (%) | 62.5 % | Speed of position moves, 1 % to 100 %. The slider works in steps of 1 %, so the default is shown rounded. |
| Set motor strength | off | While off, no motor strength is sent and the module keeps what it has. |
| Motor strength (%) | 100 % | Sent after connecting and when changed, only if *Set motor strength* is on. |
| Motor type (per port A - D) | XL | XL = 1650 units per degree (594000 per turn), L = about 1097 units per degree (395000 per turn), M = about 1097 units per degree (395000 per turn). The values of each type are independent. Used for servo angles and the limit percentages. |
| Limit positions (per port A - D) | off | Enables the position limits of the port. |
| Positive limit / Negative limit (% of one turn) | 17 % each | Limits of the port as percent of one revolution of the motor shaft (1 % is 3.6 degrees). Used only if *Limit positions* is on. |

Notes:

- Motor strength and limits are stored in the module. Switching the options off does not restore the previous state; power cycle the module for that.
- Changes are sent to a connected module immediately, otherwise with the next connection.
- Limits cannot be entered as raw encoder values, only as percent of one turn.
- The limit feature is experimental. Enabling the limits of a port also changes the leading digit of that port in the speed message to `1` (otherwise `0`). The effect of this digit has not been verified on hardware.

## Notes

- The six-port [MKH 6.0](../mkh6/README.md) shares this implementation.
- Messages longer than 20 characters are split into several writes; the module reassembles them.

## See also

- [Devices](../../pages/device-list/README.md)
- [Controller action](../../pages/controller-action/README.md)
