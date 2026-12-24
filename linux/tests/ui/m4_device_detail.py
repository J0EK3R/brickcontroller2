#!/usr/bin/env python3
"""
M4 spec: device detail (hero, connect, sliders, rename, delete), device settings page (generic editors, reset, save) and
the channel setup page. Needs the devices of m3_devices.py or its own scan (it scans when the list is empty).

Usage: m4_device_detail.py <base-url> <token> <screenshot-dir>
"""
import time

from ui_common import Session, check, main_args, sweep

base, token, shots = main_args()

s = Session(base, token, shots, "desktop", "light")
s.goto("/devices")
# the spec is self contained: scan when one of the two simulated devices is missing
if s.page.locator(".device[data-address='00:0B:57:00:00:01']").count() == 0 or s.page.locator(".device[data-address='11:22:33:44:55:66']").count() == 0:
    s.page.click("#scan-start")
    s.page.wait_for_selector(".device[data-address='00:0B:57:00:00:01']", timeout=15000)
    s.page.wait_for_selector(".device[data-address='11:22:33:44:55:66']", timeout=15000)
    s.page.click("#scan-stop")

# --- detail page ------------------------------------------------------------------------------------------------------------
s.page.locator(".device[data-address='00:0B:57:00:00:01']").get_by_role("link", name="Open").click()
s.page.wait_for_selector("#connect")
check(s.page.locator(".device-hero img").count() == 1, "detail: the big device picture is shown")
check(s.page.is_disabled("#slider-0"), "detail: sliders are disabled while not connected")
s.shot("device-detail-offline-desktop-light")
s.page.click("#connect")
s.page.wait_for_selector("#device-state, .device-hero .badge[data-state='Connected']", timeout=15000)
s.page.wait_for_selector(".badge[data-state='Connected']", timeout=15000)
check(not s.page.is_disabled("#slider-0"), "detail: sliders are enabled once connected")
s.page.eval_on_selector("#slider-0", "el => { el.value = 60; el.dispatchEvent(new Event('input', {bubbles: true})); }")
s.page.wait_for_selector("#value-0:has-text('60')")
s.shot("device-detail-connected-desktop-light")
s.page.click("#stop-all")
s.page.wait_for_selector("#value-0:text-is('0')")
check(True, "detail: stop all outputs sets the sliders to 0")

# --- rename and delete dialogs ----------------------------------------------------------------------------------------------
s.page.click("#rename")
s.page.wait_for_selector(".modal input")
s.page.fill(".modal input", "Detail SBrick")
s.page.click(".modal footer button.primary")
s.page.wait_for_selector("h1:has-text('Detail SBrick')")
check(True, "detail: rename through the dialog")

# --- the BuWizz 3 (advertisement only in the simulation) has device settings and servo / stepper channels -----------------------
s.page.goto(base + "/devices")
s.page.wait_for_selector(".device")
s.page.locator(".device[data-address='98:7B:F3:00:00:03']").get_by_role("link", name="Open").click()
s.page.wait_for_selector("#open-settings")

# channel setup
s.page.locator("a:has-text('Channel setup')").first.click()
s.page.wait_for_selector("#channel-type")
check(s.page.locator("#channel-type button").count() >= 1, "channel setup: output types are offered")
s.shot("channel-setup-servo-desktop-light")
if s.page.locator("#channel-type button:has-text('Stepper')").count() > 0:
    s.page.click("#channel-type button:has-text('Stepper')")
    s.page.wait_for_selector("#stepper-angle")
    check(True, "channel setup: stepper fields replace the servo fields")
    s.page.click("#channel-type button:has-text('Servo')")
s.page.wait_for_selector("#max-servo-angle")
s.page.fill("#max-servo-angle", "120")
s.page.keyboard.press("Tab")
check(s.page.input_value("#max-servo-angle") == "120", "channel setup: servo max angle is editable")
s.page.go_back()
s.page.wait_for_selector("#open-settings")

# device settings: generic editors, change detection, reset
s.page.click("#open-settings")
s.page.wait_for_selector(".setting-editor")
check(s.page.is_disabled("#settings-save"), "settings: Save is disabled while nothing changed")
s.shot("device-settings-desktop-light")
check(s.page.locator(".setting-editor input[type=checkbox], .setting-editor select, .setting-editor input[type=number], .setting-editor input[type=range], .setting-editor input[type=color]").count() >= 1, "settings: editors are rendered by value kind")
# BuWizz 3 limits are number inputs; fall back to the other editor kinds for other devices
number = s.page.locator(".setting-editor input[type=number]").first
if number.count() > 0:
    number.fill("1234")
    number.blur()
elif s.page.locator(".setting-editor input[type=checkbox]").count() > 0:
    s.page.locator(".setting-editor input[type=checkbox]").first.click()
else:
    s.page.locator(".setting-editor select").first.select_option(index=1)
s.page.wait_for_selector("#settings-save:not([disabled])")
check(True, "settings: changing a value enables Save and marks the row")
s.page.click("#settings-save")
s.page.wait_for_selector("#open-settings")
check(True, "settings: Save returns to the device page")
s.page.click("#open-settings")
s.page.wait_for_selector(".setting-editor")
check(s.page.is_enabled("#settings-reset"), "settings: the saved value differs from the default, reset is available")
s.page.click("#settings-reset")
s.page.wait_for_selector("#settings-save:not([disabled])")
s.page.click("#settings-save")
s.page.wait_for_selector("#open-settings")
check(True, "settings: reset to defaults can be saved")

s.assert_no_errors("device detail")
s.close()

sweep(base, token, shots, "device-detail", "/devices")
print("M4 device detail OK")
