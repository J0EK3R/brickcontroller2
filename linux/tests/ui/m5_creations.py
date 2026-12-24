#!/usr/bin/env python3
"""
M5 spec: creations, profiles, input events and the full action editor (create, edit, validation, curve preview).

Usage: m5_creations.py <base-url> <token> <screenshot-dir>
"""
from ui_common import Session, check, main_args, set_range, add_manual_device, sweep

base, token, shots = main_args()
s = Session(base, token, shots, "desktop", "light")
add_manual_device(s)

# --- creation --------------------------------------------------------------------------------------------------------------
s.goto("/creations")
check(s.page.is_visible("text=No creations yet"), "creations: empty state")
s.shot("creations-empty-desktop-light")
s.page.click("#add-creation")
s.page.wait_for_selector(".modal input")
s.page.fill(".modal input", "Test car")
s.page.keyboard.press("Enter")
s.page.wait_for_selector("h1:has-text('Test car')")
check(True, "creations: a new creation opens its page")

# --- profile ---------------------------------------------------------------------------------------------------------------
s.page.click("#add-profile")
s.page.wait_for_selector(".modal input")
s.page.fill(".modal input", "Drive")
s.page.keyboard.press("Enter")
s.page.wait_for_selector("h1:has-text('Drive')")
check(s.page.is_visible("text=No inputs yet"), "profile: empty state")

# --- axis input + action ----------------------------------------------------------------------------------------------------
s.page.click("#add-input-list")
s.page.wait_for_selector(".modal .choices")
s.page.click(".modal .choices button:text-is('Axis X')")
s.page.wait_for_selector("#f-save")
check(s.page.is_visible("#f-axistype") and s.page.is_visible("#f-char") and s.page.is_visible("#f-active") and s.page.is_visible("#f-dead"), "editor: axis fields are shown")
check(not s.page.is_visible("#f-buttontype"), "editor: no button type for an axis")
check(s.page.is_visible("#curve-card"), "editor: response curve preview")
s.page.select_option("#f-channel", "1")
s.page.select_option("#f-axistype", "Train")
s.page.select_option("#f-char", "Exponential")
s.page.check("#f-invert")
set_range(s.page, "#f-max", 60)
set_range(s.page, "#f-dead", 10)
s.page.wait_for_selector("#f-max-value:has-text('60%')")
before = s.page.get_attribute(".curve .line", "points")
set_range(s.page, "#f-dead", 30)
s.page.wait_for_function(f"document.querySelector('.curve .line').getAttribute('points') !== {before!r}")
check(True, "editor: the curve follows the dead zone")
set_range(s.page, "#f-dead", 10)
s.shot("action-editor-axis-desktop-light")
s.page.click("#f-save")
s.page.wait_for_selector(".controller-event[data-event='Axis X']")
s.page.wait_for_selector(".action")
check("Train" in s.page.inner_text(".action"), "profile: the action is listed with its behaviour")

# edit keeps every field
s.page.click(".action a[title=Edit]")
s.page.wait_for_selector("#f-save")
check(s.page.input_value("#f-channel") == "1" and s.page.input_value("#f-axistype") == "Train" and s.page.input_value("#f-char") == "Exponential", "editor: edit shows the saved values")
check(s.page.is_checked("#f-invert") and s.page.input_value("#f-max") == "60" and s.page.input_value("#f-dead") == "10", "editor: invert, maximum and dead zone persisted")
s.page.click("#f-save")
s.page.wait_for_selector(".controller-event")

# --- button input: validation of the sequence behaviour -------------------------------------------------------------------------
s.page.click("#add-input-list")
s.page.wait_for_selector(".modal .choices")
s.page.click(".modal .choices button:text-is('Button ButtonA')")
s.page.wait_for_selector("#f-buttontype")
check(not s.page.is_visible("#f-axistype") and not s.page.is_visible("#curve-card"), "editor: button inputs have no axis fields")
s.page.select_option("#f-buttontype", "Sequence")
s.page.wait_for_selector("#f-sequence")
s.page.click("#f-save")
s.page.wait_for_selector("#action-error")
check("sequence" in s.page.inner_text("#action-error").lower(), "editor: a sequence behaviour needs a sequence")
s.page.select_option("#f-buttontype", "SimpleToggle")
s.page.wait_for_selector("#f-sequence", state="detached")
check(True, "editor: the sequence picker disappears for other behaviours")
s.page.click("#f-save")
s.page.wait_for_selector(".controller-event[data-event='Button ButtonA']")

# --- creation page: copy, rename, play link, delete -----------------------------------------------------------------------------
s.page.goto(base + "/creations")
s.page.wait_for_selector(".creation")
check(s.page.locator(".creation .pic-sm").count() >= 1, "creations: the card shows the device picture")
s.page.locator(".creation").get_by_role("button", name="Copy").click()
s.page.wait_for_selector(".modal input")
s.page.fill(".modal input", "Test car B")
s.page.keyboard.press("Enter")
s.wait_count(".creation", 2)
check(s.page.locator(".creation[data-name='Test car B']").count() == 1, "creations: copy creates a second creation")
s.shot("creations-list-desktop-light")
s.page.locator(".creation[data-name='Test car B']").get_by_role("button", name="Delete").click()
s.page.wait_for_selector(".modal")
s.page.click(".modal footer button.primary")
check(s.wait_count(".creation", 1), "creations: delete asks and removes")
s.assert_no_errors("creations and action editor")
s.close()

sweep(base, token, shots, "creations", "/creations")
print("M5 creations OK")
