#!/usr/bin/env python3
"""
M14 spec (task 244): a device that cannot connect because every set of the USB stick is in use says so on its page.

Starts its own host (the fake stick has to exist before it starts) with --simulate, a fake stick with ONE set and the stick mode Only.
The first device (MK 4.0) takes the set, the second one (MK 6.0, its own device type and so its own set) is refused: its page has to
show the reason with the hint what to do, in English and in German. Run it with linux/scripts/smoke-stick.sh.

Usage: m14_stick_full.py <host-dll> <screenshot-dir>
"""
import json
import os
import subprocess
import sys
import tempfile
import time
import urllib.request

from stick_rig import StickRig
from ui_common import Session, check

dll, shots = sys.argv[1], sys.argv[2]
os.makedirs(shots, exist_ok=True)
port = int(os.environ.get("BC2_SMOKE_PORT", "8793"))
base = f"http://127.0.0.1:{port}"
folder = tempfile.mkdtemp(prefix="bc2-stick-full-")
rig = StickRig(folder, sets=1)
data = os.path.join(folder, "data")
os.makedirs(data)
with open(os.path.join(data, "preferences.json"), "w") as handle:
    json.dump({"\u001fUsbAdvertiser": "Only"}, handle)
host = subprocess.Popen(
    ["dotnet", dll, "--simulate", "--require-token", "--data-dir", data, "--url", base],
    env={**os.environ, **rig.environment()}, stdout=open(os.path.join(folder, "host.log"), "w"), stderr=subprocess.STDOUT)

REASONS = {
    "en-US": "No free advertising slot on the USB stick (Only mode). Release a device or set the stick mode to Auto.",
    "de-DE": "Kein freier Sendeplatz am USB-Stick (Modus nur Stick). Gerät freigeben oder den Stick-Modus auf Automatisch stellen.",
}


def add_device(s, search):
    """Adds the first catalogue entry of the search through the manual devices page (waits until the filter has been applied)."""
    s.goto("/devices/manual")
    s.page.fill("#manual-search", search)
    first = s.page.locator(".manual-entry").first
    s.page.wait_for_function("([sel, text]) => { const e = document.querySelector(sel); return e && e.textContent.includes(text); }", arg=[".manual-entry", search])
    first.locator("input").check()
    s.page.wait_for_selector("#manual-apply:not([disabled])")
    s.page.click("#manual-apply")
    s.page.wait_for_selector("#device-list")


def open_device(s, position):
    """Opens the detail page of the device at the given position of the device list."""
    s.goto("/devices")
    s.page.wait_for_selector("#device-list .device")
    s.page.locator("#device-list .device").nth(position).locator("a").first.click()
    s.page.wait_for_selector("#connect:not([disabled])", timeout=20000)


try:
    for _ in range(80):
        try:
            urllib.request.urlopen(base + "/healthz", timeout=1)
            break
        except Exception:
            time.sleep(0.5)
    else:
        raise SystemExit("host did not start: " + open(os.path.join(folder, "host.log")).read())
    token = open(os.path.join(data, "token")).read().strip()

    s = Session(base, token, shots, "desktop", "light", locale="en-US")
    add_device(s, "MK 4.0")
    add_device(s, "MK 6.0")
    check(s.page.locator("#device-list .device").count() == 2, "two advertising devices of different types exist")

    # the first device takes the only set of the stick
    open_device(s, 0)
    s.page.click("#connect")
    s.page.wait_for_selector(".badge[data-state='Connected']", timeout=15000)
    check(s.page.locator("#device-error").count() == 0, "the first device connects")

    # the second device finds no set: the page shows the reason of THIS attempt
    s.goto("/devices")
    open_device(s, 1)
    s.page.click("#connect")
    s.page.wait_for_selector("#device-error", timeout=15000)
    text = s.page.inner_text("#device-error")
    check(REASONS["en-US"] in text, f"the English error names the full stick: {text!r}")
    check("switched on and in range" not in text, "the misleading generic hint is gone")
    s.shot("device-stick-full-en")
    s.assert_no_errors("stick full en")
    s.close()

    # the other language, a fresh attempt
    sde = Session(base, token, shots, "desktop", "light", locale="de-DE")
    # the English browser is gone and its circuit released the first device (and so the set): take the set again
    open_device(sde, 0)
    sde.page.click("#connect")
    sde.page.wait_for_selector(".badge[data-state='Connected']", timeout=15000)
    open_device(sde, 1)
    sde.page.click("#connect")
    sde.page.wait_for_selector("#device-error", timeout=15000)
    text = sde.page.inner_text("#device-error")
    check(REASONS["de-DE"] in text, f"the German error names the full stick: {text!r}")
    sde.shot("device-stick-full-de")
    sde.assert_no_errors("stick full de")
    sde.close()
    print("m14 ok")
finally:
    host.terminate()
    host.wait(timeout=10)
    rig.close()
