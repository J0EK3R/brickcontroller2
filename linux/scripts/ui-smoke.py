#!/usr/bin/env python3
"""
UI smoke test for the BrickController2 Linux host, run against a host started with --simulate.

Usage: ui-smoke.py <base-url> <token> <screenshot-dir>

Needs the python "playwright" package with a chromium (on the dev container:
LD_LIBRARY_PATH=$HOME/chromelibs/usr/lib/x86_64-linux-gnu ~/tools/imgvenv/bin/python ui-smoke.py ...).
Flow: login, scan, rename, manual slider, creation + profile + action, play with the on-screen pad, stop,
dead-man rule (closing the browser stops the session).
"""
import sys
import time

from playwright.sync_api import sync_playwright

base, token, shots = sys.argv[1].rstrip("/"), sys.argv[2], sys.argv[3]


def check(condition, message):
    """Prints a result line and aborts on failure."""
    print(("PASS " if condition else "FAIL ") + message)
    if not condition:
        raise SystemExit(1)


def shot(page, name):
    page.screenshot(path=f"{shots}/{name}.png", full_page=True)


def sim_text(page):
    """Text of the simulation panel on the status page."""
    page.goto(base + "/status")
    page.wait_for_selector("#sim")
    return page.inner_text("#sim")


def write_count(page):
    """Number of writes the simulated SBrick received so far."""
    page.goto(base + "/status")
    page.wait_for_selector("#sim")
    el = page.query_selector(".sim-count")
    return int(el.inner_text()) if el else 0


def last_writes_end(page):
    """Last quick drive value (hex) the simulated SBrick received."""
    text = sim_text(page).upper()
    return text.split("489A6AE0:")[-1][:8] if "489A6AE0:" in text else ""


with sync_playwright() as p:
    browser = p.chromium.launch()
    ctx = browser.new_context(viewport={"width": 1000, "height": 900})
    page = ctx.new_page()

    # --- login -----------------------------------------------------------------------------
    page.goto(base + "/")
    check(page.url.endswith("/login"), "unauthenticated request is redirected to /login")
    shot(page, "01-login")
    page.fill("#token", "wrong")
    page.click("button[type=submit]")
    check("Wrong token" in page.content(), "wrong token is rejected")
    page.fill("#token", token)
    page.click("button[type=submit]")
    page.wait_for_selector("h1:has-text('Devices')")
    check(True, "login with the token works")

    # --- scan ------------------------------------------------------------------------------
    page.click("#scan-start")
    page.wait_for_selector(".device[data-address='00:0B:57:00:00:01']", timeout=15000)
    page.wait_for_selector(".device[data-address='11:22:33:44:55:66']", timeout=15000)
    check(True, "scan lists the simulated SBrick and the MouldKing DIY module")
    page.click("#scan-stop")
    shot(page, "02-devices")

    # --- rename ----------------------------------------------------------------------------
    card = page.locator(".device[data-address='00:0B:57:00:00:01']")
    card.get_by_role("button", name="Rename").click()
    page.wait_for_selector(".modal input")
    page.fill(".modal input", "Bench SBrick")
    page.keyboard.press("Enter")
    page.wait_for_selector(".device[data-name='Bench SBrick']")
    check(True, "device can be renamed")

    # --- manual control ---------------------------------------------------------------------
    card.get_by_role("link", name="Open").click()
    page.wait_for_selector("#connect")
    page.click("#connect")
    page.wait_for_selector(".badge[data-state='Connected']", timeout=15000)
    check(True, "manual connect works")
    page.eval_on_selector("#slider-0", "el => { el.value = 60; el.dispatchEvent(new Event('input', {bubbles: true})); }")
    page.wait_for_selector("#value-0:has-text('60')")
    shot(page, "03-device-slider")
    time.sleep(0.5)
    text = sim_text(page)
    # SBrick quick drive byte for 60% forward: (153 & 0xfe) | 0x02 = 0x9A
    check("489A6AE0" in text.upper() or "489a6ae0" in text, "slider value reaches the simulated device (quick drive write)")
    page.goto(base + "/devices")
    time.sleep(0.5)

    # --- creation / profile / action --------------------------------------------------------
    page.goto(base + "/creations")
    page.click("#add-creation")
    page.wait_for_selector(".modal input")
    page.fill(".modal input", "Test car")
    page.keyboard.press("Enter")
    page.wait_for_selector("h1:has-text('Test car')")
    page.click("#add-profile")
    page.wait_for_selector(".modal input")
    page.fill(".modal input", "Drive")
    page.keyboard.press("Enter")
    page.wait_for_selector("h1:has-text('Drive')")
    page.click("#add-input-list")
    page.wait_for_selector(".modal .choices")
    page.click(".modal .choices button:text-is('Axis X')")
    page.wait_for_selector("#f-device")
    page.select_option("#f-device", label="Bench SBrick (SBrick)")
    page.click("#f-save")
    page.wait_for_selector(".controller-event[data-event='Axis X']")
    check(True, "creation, profile and an axis action can be created")
    shot(page, "04-profile")

    # --- play -------------------------------------------------------------------------------
    page.goto(base + "/creations")
    page.locator(".creation[data-name='Test car'] a:has-text('Open')").click()
    page.locator(".profile[data-name='Drive'] a:has-text('Play')").click()
    page.wait_for_selector("#play-start:not([disabled])")
    page.click("#play-start")
    page.wait_for_selector("#play-state:has-text('Playing')", timeout=20000)
    check(True, "play starts and connects the device")
    page.wait_for_selector("#onscreen-pad")
    time.sleep(0.5)
    box = page.locator("#stick-left").bounding_box()
    cx, cy = box["x"] + box["width"] / 2, box["y"] + box["height"] / 2
    page.mouse.move(cx, cy)
    page.mouse.down()
    page.mouse.move(cx + box["width"] / 2, cy, steps=4)
    time.sleep(0.8)
    page.wait_for_selector("#live-values:has-text('Axis X')")
    check(True, "on-screen stick shows up as 'Controller 1 Axis X'")
    shot(page, "05-play")

    # while the stick is deflected the SBrick quick drive write must be 0xFE (full forward) on channel 0 ...
    other = ctx.new_page()
    check("FE020202" in sim_text(other).upper(), "stick deflection reaches the simulated device as a full forward write")
    page.mouse.up()
    time.sleep(0.8)
    # ... and fall back to 0x02 (stopped) when the stick is released
    check(last_writes_end(other) == "02020202", "releasing the stick sets the output back to 0")
    other.close()

    # --- stop ---------------------------------------------------------------------------------
    page.click("#play-stop")
    page.wait_for_selector("#play-start")
    check(True, "STOP ends the session")

    # --- dead man: leave the browser while playing ----------------------------------------------
    page.click("#play-start")
    page.wait_for_selector("#play-state:has-text('Playing')", timeout=20000)
    page.close()  # the circuit disappears without a stop
    watcher = ctx.new_page()
    stopped = False
    deadline = time.time() + 30
    while time.time() < deadline and not stopped:
        watcher.goto(base + "/status")
        watcher.wait_for_selector("#st-version")
        stopped = "Idle" in watcher.inner_text("#st-play")
        time.sleep(1)
    check(stopped, "closing the browser stops the play session (dead-man rule)")
    check("Disconnected" in watcher.inner_text("#sim"), "the device is disconnected after the dead-man stop")
    shot(watcher, "06-status")
    browser.close()
print("ALL PASSED")
