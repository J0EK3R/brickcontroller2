#!/usr/bin/env python3
"""
M3 spec: devices list (scan, search, filter, rename, delete) and the manual devices checklist (tick, apply, untick deletes).

Usage: m3_devices.py <base-url> <token> <screenshot-dir>
"""
import time

from ui_common import Session, check, main_args, sweep

base, token, shots = main_args()

s = Session(base, token, shots, "desktop", "light")
s.goto("/devices")
check(s.page.is_visible("text=No devices yet"), "empty state is shown without devices")
s.shot("devices-empty-desktop-light")

# --- scan ----------------------------------------------------------------------------------------------------------------
s.page.click("#scan-start")
s.page.wait_for_selector("#scan-panel")
s.page.wait_for_selector(".device[data-address='00:0B:57:00:00:01']", timeout=15000)
s.page.wait_for_selector(".device[data-address='11:22:33:44:55:66']", timeout=15000)
s.page.wait_for_selector(".device[data-address='98:7B:F3:00:00:03']", timeout=15000)
check(True, "scan lists the simulated SBrick, the MouldKing DIY module and the BuWizz 3")
s.page.click("#scan-stop")
s.page.wait_for_selector("#scan-result", timeout=15000)
check(s.wait_count(".device img", 3), "all devices show their type picture")

# --- search and filter ---------------------------------------------------------------------------------------------------
s.page.fill("#device-search", "sbrick")
check(s.wait_count(".device", 1), "search by type narrows the list")
s.page.fill("#device-search", "")
s.page.click(".segmented button:has-text('Connected')")
s.wait_count(".device", 0)
check(s.page.is_visible("text=No device matches"), "filter 'Connected' shows nothing when nothing is connected")
s.page.click(".segmented button:has-text('All')")

# --- rename through the input dialog ------------------------------------------------------------------------------------
card = s.page.locator(".device[data-address='00:0B:57:00:00:01']")
card.get_by_role("button", name="Rename").click()
s.page.wait_for_selector(".modal input")
s.shot("devices-rename-dialog-desktop-light")
s.page.fill(".modal input", "")
s.page.wait_for_selector(".modal footer button.primary[disabled]")
check(True, "rename: empty name cannot be confirmed")
s.page.fill(".modal input", "Bench SBrick")
s.page.wait_for_selector(".modal footer button.primary:not([disabled])")
s.page.keyboard.press("Enter")
s.page.wait_for_selector(".device[data-name='Bench SBrick']")
check(True, "device can be renamed")

# --- delete asks first ----------------------------------------------------------------------------------------------------
card = s.page.locator(".device[data-address='11:22:33:44:55:66']")
card.get_by_role("button", name="Delete").click()
s.page.wait_for_selector(".modal")
s.page.click(".modal footer button:has-text('Cancel')")
check(s.wait_count(".device", 3), "delete: cancel keeps the device")
card.get_by_role("button", name="Delete").click()
s.page.wait_for_selector(".modal")
s.page.click(".modal footer button.primary")
s.page.wait_for_function("document.querySelectorAll('.device').length === 2")
check(True, "delete: confirming removes the device")

# --- manual devices ---------------------------------------------------------------------------------------------------------
s.page.click("#add-manual")
s.page.wait_for_selector("#manual-list")
check(s.page.locator("#manual-list .card").count() > 3, "manual: the catalog groups are listed (Vendor - Type)")
check(s.page.is_visible("text=Mould King - MK 4.0"), "manual: groups are named 'Vendor - Type'")
s.page.fill("#manual-search", "MK 4.0")
s.page.wait_for_selector(".manual-entry")
rows = s.page.locator(".manual-entry")
count = rows.count()
check(count == 3, "manual: MK 4.0 has three entries (Device1..3)")
s.shot("manual-search-desktop-light")
check(s.page.is_disabled("#manual-apply"), "manual: Apply is disabled while nothing changed")
rows.nth(0).locator("input").check()
rows.nth(1).locator("input").check()
s.page.wait_for_function("document.querySelector('#manual-apply').innerText.includes('2 add')")
check(not s.page.is_disabled("#manual-apply"), "manual: Apply shows the pending change")
s.page.click("#manual-apply")
s.page.wait_for_selector("#device-list")
s.page.wait_for_function("document.querySelectorAll('.device').length === 4")
check(s.page.locator(".device[data-address='Device1']").count() == 1, "manual: the ticked entries are added as devices (address Device1, Device2)")

# untick deletes (after a confirmation that lists what goes)
s.page.click("#add-manual")
s.page.fill("#manual-search", "MK 4.0")
s.page.wait_for_selector(".manual-entry")
check(s.wait_count(".manual-entry input:checked", 2), "manual: existing devices come up ticked")
s.page.locator(".manual-entry").nth(0).locator("input").uncheck()
s.page.click("#manual-apply")
s.page.wait_for_selector(".modal")
check("Device1" in s.page.inner_text(".modal .body") or "MK" in s.page.inner_text(".modal .body"), "manual: the confirmation names what will be deleted")
s.shot("manual-confirm-desktop-light")
s.page.click(".modal footer button.primary")
s.page.wait_for_function("document.querySelectorAll('.device').length === 3")
check(True, "manual: unticking deletes the device")
s.assert_no_errors("devices and manual devices")
s.close()

# --- persistence across a reload of the data (list comes from the database) -------------------------------------------------
s = Session(base, token, shots, "desktop", "light")
s.goto("/devices")
check(s.wait_count(".device", 3), "devices persist across a new session")
s.close()

sweep(base, token, shots, "devices-list", "/devices")
sweep(base, token, shots, "manual-devices", "/devices/manual")
print("M3 devices OK")
