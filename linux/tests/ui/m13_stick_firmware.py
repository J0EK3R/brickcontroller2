#!/usr/bin/env python3
"""
M13 spec (task 242): the firmware panel of Settings, USB stick, with two fake sticks (see stick_rig.py).

Starts its own host (the sticks have to exist before it starts) with --simulate, so it is not part of smoke-simulate.sh; run it with
linux/scripts/smoke-stick.sh. It walks through: the list of both sticks, choosing the old stick for advertising, installing the bundled
firmware on the NEW stick (progress, result), reinstalling it, and the 600 px / German views.

Usage: m13_stick_firmware.py <host-dll> <screenshot-dir>
"""
import json
import os
import subprocess
import sys
import tempfile
import time
import urllib.request

from stick_rig import NEW_MAC, OLD_MAC, StickRig
from ui_common import Session, check

dll, shots = sys.argv[1], sys.argv[2]
# version of the firmware image that the package ships: the fake sticks report it after a flash, the panel has to show it
FIRMWARE_FOLDER = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "firmware", "stick")
with open(os.path.join(FIRMWARE_FOLDER, "manifest.json")) as manifest:
    BUNDLED = json.load(manifest)["version"]
os.makedirs(shots, exist_ok=True)
port = int(os.environ.get("BC2_SMOKE_PORT", "8792"))
base = f"http://127.0.0.1:{port}"
folder = tempfile.mkdtemp(prefix="bc2-stick-ui-")
rig = StickRig(folder)
data = os.path.join(folder, "data")
os.makedirs(data)
# the USB advertiser mode is Off by default; the stick in use is only shown as "advertising" when the host really uses the stick
with open(os.path.join(data, "preferences.json"), "w") as handle:
    json.dump({"\u001fUsbAdvertiser": "Auto"}, handle)
host = subprocess.Popen(
    ["dotnet", dll, "--simulate", "--require-token", "--data-dir", data, "--url", base],
    env={**os.environ, **rig.environment()}, stdout=open(os.path.join(folder, "host.log"), "w"), stderr=subprocess.STDOUT)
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
    s.goto("/settings/group-usbstick")
    s.page.wait_for_selector("#stick-firmware")
    check(s.wait_count(".stick-card", 2), "both sticks are listed")
    # the sticks are asked once when the page opens: the old one answers, the new one has no BC2 firmware
    s.page.wait_for_function("document.querySelector(\"[data-mac='%s'] .stick-state\").textContent.includes('No BC2 firmware')" % NEW_MAC, timeout=15000)
    s.page.wait_for_function("document.querySelector(\"[data-mac='%s'] .stick-state\").textContent.includes('0.3.0')" % OLD_MAC, timeout=15000)
    new_card = s.page.locator(f".stick-card[data-mac='{NEW_MAC}']")
    old_card = s.page.locator(f".stick-card[data-mac='{OLD_MAC}']")
    check("0.3.0" in old_card.inner_text(), "the old stick shows its firmware 0.3.0")
    check(old_card.locator("[data-action='update']").count() == 1 and BUNDLED in old_card.locator("[data-action='update']").inner_text(), f"an update to {BUNDLED} is offered for the old stick")
    check(new_card.locator("[data-action='update']").count() == 0, "no update for a stick without BC2 firmware")
    check(new_card.locator("[data-action='install']").inner_text().strip() == "Install firmware", "the new stick offers Install firmware")
    check(s.page.is_visible("#stick-hint"), "two sticks without a choice show the hint")
    s.shot("stick-firmware-list-en-desktop")

    # choose the old stick for advertising (the predictable choice) before the new one is flashed
    old_card.locator("[data-action='choose']").click()
    s.page.wait_for_selector(f".stick-card[data-mac='{OLD_MAC}'] [data-badge='chosen']")
    s.page.wait_for_selector("#stick-hint[data-choice='pinned']")
    check(OLD_MAC in s.page.inner_text("#stick-hint"), "after the choice the hint names the chosen stick")
    s.page.wait_for_selector(f".stick-card[data-mac='{OLD_MAC}'] [data-badge='in-use']")

    # install the bundled firmware on the NEW stick: needs the overwrite confirmation
    new_card.locator("[data-action='install']").click()
    s.page.wait_for_selector("#stick-confirm")
    check(NEW_MAC in s.page.inner_text("#stick-confirm h3"), "the confirmation names the target stick")
    check(s.page.is_disabled("#stick-start"), "Install now stays disabled until the overwrite is confirmed")
    box = s.page.locator("#stick-overwrite").bounding_box()
    text = s.page.locator("#stick-overwrite + span").bounding_box()
    check(abs(box["y"] - text["y"]) < 12 and text["x"] > box["x"], "the overwrite checkbox and its text share one line")
    s.shot("stick-firmware-confirm-en-desktop")
    s.page.check("#stick-overwrite")
    s.page.click("#stick-start")
    s.page.wait_for_selector("#stick-job[data-phase='writing']", timeout=15000)
    s.shot("stick-firmware-writing-en-desktop")
    s.page.wait_for_selector("#stick-job[data-state='done']", timeout=60000)
    check(s.page.inner_text("#stick-job-new").strip() == BUNDLED, f"the new stick answers with {BUNDLED} after the flash")
    check(s.page.inner_text("#stick-job-old").strip() == "none", "old -> new: no firmware before")
    s.page.wait_for_function("document.querySelector(\"[data-mac='%s'] .stick-state\").textContent.includes('%s')" % (NEW_MAC, BUNDLED), timeout=10000)
    check(new_card.locator("[data-action='install']").inner_text().strip() == "Reinstall firmware", "the flashed stick now offers a reinstall")
    s.shot("stick-firmware-done-en-desktop")

    # reinstall on the same stick: it runs the bundled version now, so the job has to report it as the firmware before (regression: it showed "none")
    new_card.locator("[data-action='install']").click()
    s.page.wait_for_selector("#stick-confirm")
    if s.page.locator("#stick-overwrite").count() and s.page.is_disabled("#stick-start"):
        s.page.check("#stick-overwrite") # a stick with BC2 firmware may not need the overwrite confirmation
    s.page.click("#stick-start")
    # the panel still shows the finished first job until the new one replaces it: wait for the new job to write, then to finish
    s.page.wait_for_selector("#stick-job[data-phase='writing']", timeout=15000)
    s.page.wait_for_selector("#stick-job[data-state='done']", timeout=60000)
    check(s.page.inner_text("#stick-job-old").strip() == BUNDLED, f"reinstall: the firmware before is {BUNDLED}, not none")
    check(s.page.inner_text("#stick-job-new").strip() == BUNDLED, f"reinstall: the stick answers with {BUNDLED} again")

    # own file: upload the bundled image of the package (about 0.5 MB) through the file input and install it (task 242 follow-up: upload limits)
    bundled = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "firmware", "stick")
    bundled_file = os.path.join(bundled, json.load(open(os.path.join(bundled, "manifest.json")))["file"])
    check(0.3e6 < os.path.getsize(bundled_file) < 1.5e6, "the bundled image is about 0.5 MB")
    new_card.locator("[data-action='install']").click()
    s.page.wait_for_selector("#stick-confirm")
    s.page.check("input[name='stick-origin'][value='file']")
    s.page.set_input_files("#stick-upload", bundled_file)
    s.page.wait_for_selector("#stick-upload-info", timeout=30000)
    check("BC2 stick image" in s.page.inner_text("#stick-upload-info"), "the uploaded image is recognised as a BC2 stick image")
    s.shot("stick-firmware-upload-en-desktop")
    if s.page.locator("#stick-overwrite").count() and s.page.is_disabled("#stick-start"):
        s.page.check("#stick-overwrite")
    s.page.click("#stick-start")
    s.page.wait_for_selector("#stick-job[data-phase='writing']", timeout=15000)
    s.page.wait_for_selector("#stick-job[data-state='done']", timeout=60000)
    check(s.page.inner_text("#stick-job-new").strip() == BUNDLED, f"the stick answers with {BUNDLED} after the own-file install")

    # an image chosen for the last install is gone when the next install is opened
    new_card.locator("[data-action='install']").click()
    s.page.wait_for_selector("#stick-confirm")
    s.page.check("input[name='stick-origin'][value='file']")
    s.page.wait_for_selector("#stick-upload")
    check(s.page.locator("#stick-upload-info").count() == 0 and s.page.is_disabled("#stick-start"), "no stale upload is offered for the next install")
    s.page.click("#stick-cancel")
    s.page.wait_for_selector("#stick-confirm", state="detached")

    # limits of the upload: the bundled image padded to exactly 8 MB gets through (the limit is inclusive), one byte more is refused with a message
    limit = 8 * 1024 * 1024
    for size, accepted in ((limit, True), (limit + 1, False)):
        blob = os.path.join(folder, f"blob-{size}.bin")
        with open(blob, "wb") as handle:
            handle.write(open(bundled_file, "rb").read().ljust(size, b"\xff"))
        new_card.locator("[data-action='install']").click()
        s.page.wait_for_selector("#stick-confirm")
        s.page.check("input[name='stick-origin'][value='file']")
        s.page.set_input_files("#stick-upload", blob)
        if accepted:
            s.page.wait_for_selector("#stick-upload-info", timeout=30000)
            check("BC2 stick image" in s.page.inner_text("#stick-upload-info"), "an 8 MB file passes the upload and is inspected")
        else:
            s.page.wait_for_selector("#stick-message", timeout=30000)
            check(s.page.locator("#stick-upload-info").count() == 0, "a file over 8 MB gives no upload info")
            check("larger than 8 MB" in s.page.inner_text("#stick-message"), "a file over 8 MB is refused with a message")
            s.shot("stick-firmware-upload-too-large-en-desktop")
        s.page.click("#stick-cancel")
        s.page.wait_for_selector("#stick-confirm", state="detached")

    # the stick in use was not touched: it is still connected and still the chosen one
    check("0.3.0" in old_card.inner_text() and old_card.locator("[data-badge='in-use']").count() == 1, "the stick in use was not touched")
    s.assert_no_errors("firmware panel en desktop")
    s.close()

    # 600 px and German views
    s600 = Session(base, token, shots, "narrow", "light", locale="en-US")
    s600.goto("/settings/group-usbstick")
    s600.page.wait_for_selector("#stick-job")
    s600.shot("stick-firmware-en-600px")
    s600.assert_no_errors("firmware panel 600 px")
    s600.close()

    sde = Session(base, token, shots, "desktop", "light", locale="de-DE")
    sde.goto("/settings/group-usbstick")
    sde.page.wait_for_selector("#stick-job")
    check("Stick-Firmware" in sde.page.inner_text("#stick-firmware") and "Firmware neu installieren" in sde.page.inner_text("#stick-firmware"), "the German panel is translated")
    sde.shot("stick-firmware-de-desktop")
    sde.page.locator(f".stick-card[data-mac='{NEW_MAC}'] [data-action='install']").click()
    sde.page.wait_for_selector("#stick-confirm")
    sde.shot("stick-firmware-confirm-de-desktop")
    sde.assert_no_errors("firmware panel de")
    sde.close()
    print("m13 ok")
finally:
    host.terminate()
    host.wait(timeout=10)
    rig.close()
