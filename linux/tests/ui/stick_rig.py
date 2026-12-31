"""
Stick rig of the UI smoke test of the firmware panel (task 242): two fake ESP32-S3 sticks without hardware.

It builds a fake sysfs / dev tree (what LinuxStickLocator reads, redirected with BC2_STICK_SYSFS_ROOT / BC2_STICK_DEV_ROOT), puts a pty behind
every fake tty, answers the stick protocol on the pty masters (HELLO, PING) like the firmware does, and provides a fake esptool
(BC2_ESPTOOL) whose "write" takes a few seconds, prints progress, and then lets the new stick answer as BC2 firmware.

    rig = StickRig(tmpdir)           # old stick (BC2 0.3.0, MAC 9C:CC:01:E0:5E:1C) on ttyACM1, new stick (no firmware) on ttyACM0
    env = rig.environment()          # environment variables for the host process
    rig.close()
"""
import json
import os
import re
import select
import stat
import struct
import threading
import time
import tty

OLD_MAC = "9C:CC:01:E0:5E:1C"
NEW_MAC = "70:AF:09:DF:54:68"


def shipped_version():
    """Version (major, minor, patch) of the firmware image in linux/firmware/stick, from its manifest."""
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "firmware", "stick", "manifest.json")
    with open(path) as manifest:
        return tuple(int(part) for part in json.load(manifest)["version"].split("."))


def crc16(data):
    """CRC-16/CCITT-FALSE as the stick protocol uses it (polynomial 0x1021, start 0xFFFF)."""
    crc = 0xFFFF
    for byte in data:
        crc ^= byte << 8
        for _ in range(8):
            crc = ((crc << 1) ^ 0x1021) & 0xFFFF if crc & 0x8000 else (crc << 1) & 0xFFFF
    return crc


def frame(msg_type, seq, payload):
    """Encodes one protocol frame: SOF, LEN, TYPE, SEQ, PAYLOAD, CRC (LEN counts TYPE + SEQ + PAYLOAD)."""
    body = bytes([len(payload) + 2, msg_type, seq]) + payload
    return b"\xB2" + body + struct.pack("<H", crc16(body))


def hello_rsp(version, sets=5):
    """HELLO_RSP payload (35 bytes, protocol 1.3 block included) of a stick with the given firmware version and number of sets."""
    major, minor, patch = version
    payload = b"BC2ADV" + bytes([0, 1, 3, major, minor, patch, sets, 24, 27])
    payload += struct.pack("<HHH", 32, 160, 3000) + bytes.fromhex("A0B0C0D0E0F0")
    payload += bytes([0, 0, 0, 0, 0]) + bytes([1, 16 if sets == 5 else sets, sets])
    return payload


class FakeStick:
    """One fake stick: a pty whose master side answers the stick protocol while the stick 'runs BC2 firmware'."""

    def __init__(self, name, mac, version, flashed_flag, sets=5):
        self.name = name
        self.sets = sets
        self.mac = mac
        self.version = version
        self._flag = flashed_flag
        self.master, slave = os.openpty()
        tty.setraw(self.master)
        self.slave_path = os.ttyname(slave)
        self._slave = slave  # keep the slave open so the pty never reports a hang up while the host is away
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._serve, daemon=True)
        self._thread.start()

    def _running(self):
        """True when the stick answers: it has firmware from the start (a version) or got it from the fake esptool."""
        return self.version is not None or os.path.exists(self._flag)

    def _serve(self):
        buffer = b""
        while not self._stop.is_set():
            ready, _, _ = select.select([self.master], [], [], 0.1)
            if not ready:
                continue
            try:
                data = os.read(self.master, 4096)
            except OSError:
                return
            if not self._running():
                continue  # no BC2 firmware: the bytes go nowhere
            buffer += data
            while len(buffer) >= 4:
                if buffer[0] != 0xB2:
                    buffer = buffer[1:]
                    continue
                size = buffer[1] + 4
                if len(buffer) < size:
                    break
                msg_type, seq = buffer[2], buffer[3]
                buffer = buffer[size:]
                self._answer(msg_type, seq)

    def _answer(self, msg_type, seq):
        version = self.version or shipped_version()  # a flashed stick runs the shipped firmware
        if msg_type == 0x01:  # HELLO
            os.write(self.master, frame(0x81, seq, hello_rsp(version, self.sets)))
        elif msg_type == 0x02:  # PING
            os.write(self.master, frame(0x82, seq, struct.pack("<BHHI", 0, 0, 0, int(time.monotonic() * 1000) & 0xFFFFFFFF)))
        else:  # everything else (sets, stop all): acknowledged with status ok
            os.write(self.master, frame(0x80, seq, bytes([msg_type, 0])))

    def close(self):
        self._stop.set()
        self._thread.join(timeout=1)
        os.close(self.master)
        os.close(self._slave)


class StickRig:
    """Fake tree + sticks + esptool in a folder."""

    def __init__(self, folder, sets=5):
        """`sets`: number of advertising sets the fake sticks offer (1 makes a single device fill the stick)."""
        self.folder = folder
        self.sys = os.path.join(folder, "sys")
        self.dev = os.path.join(folder, "dev")
        os.makedirs(os.path.join(self.dev, "serial", "by-id"))
        os.makedirs(self.sys)
        self.sticks = [
            FakeStick("ttyACM1", OLD_MAC, (0, 3, 0), "", sets),  # runs BC2 0.3.0: the update is offered
            FakeStick("ttyACM0", NEW_MAC, None, os.path.join(folder, "flashed-" + NEW_MAC), sets),  # never had BC2 firmware
        ]
        for stick in self.sticks:
            self._add_tty(stick)
        self.esptool = self._write_esptool()

    def _add_tty(self, stick):
        """Creates the sysfs entries and the dev links of one stick the way the kernel and udev do."""
        usb_device = os.path.join(self.folder, "devices", stick.name)
        interface = os.path.join(usb_device, stick.name + ":1.0")
        tty_dir = os.path.join(interface, "tty", stick.name)
        os.makedirs(tty_dir)
        for attribute, value in (("idVendor", "303a"), ("idProduct", "1001"), ("serial", stick.mac)):
            with open(os.path.join(usb_device, attribute), "w") as handle:
                handle.write(value + "\n")
        os.symlink("../../../" + stick.name + ":1.0", os.path.join(tty_dir, "device"))
        os.symlink(tty_dir, os.path.join(self.sys, stick.name))
        os.symlink(stick.slave_path, os.path.join(self.dev, stick.name))
        os.symlink("../../" + stick.name, os.path.join(self.dev, "serial", "by-id", f"usb-Espressif_USB_JTAG_serial_debug_unit_{stick.mac}-if00"))

    def _write_esptool(self):
        """The fake esptool: version, flash-id (the MAC comes from the by-id name) and a slow write that flips the new stick to BC2 firmware."""
        path = os.path.join(self.folder, "esptool")
        script = f'''#!/usr/bin/env python3
import re, sys, time
args = sys.argv[1:]
if args == ["version"]:
    print("esptool v5.7.0"); print("5.7.0"); sys.exit(0)
port = args[args.index("--port") + 1]
mac = re.search(r"([0-9A-F]{{2}}(?::[0-9A-F]{{2}}){{5}})", port).group(1)
if "flash-id" in args:
    print("esptool v5.7.0"); print("Connecting..."); time.sleep(0.8)
    print("Chip type:          ESP32-S3 (QFN56) (revision v0.2)"); print("MAC:                " + mac.lower()); print("Detected flash size: 8MB")
    sys.exit(0)
for percent in range(0, 101, 10):
    print(f"Writing at 0x{{percent * 0x1000:08x}}... ({{percent}} %)", flush=True); time.sleep(0.5)
open("{self.folder}/flashed-" + mac, "w").close()
print("Hard resetting via RTS pin...")
'''
        with open(path, "w") as handle:
            handle.write(script)
        os.chmod(path, os.stat(path).st_mode | stat.S_IXUSR)
        return path

    def environment(self):
        """Environment variables the host process needs."""
        return {"BC2_STICK_SYSFS_ROOT": self.sys, "BC2_STICK_DEV_ROOT": self.dev, "BC2_ESPTOOL": self.esptool}

    def close(self):
        for stick in self.sticks:
            stick.close()
