#!/usr/bin/env python3
"""
M9 spec (tasks 182 / 183 part 1): the View menu with its eight views on every list page, device pictures on the manual
devices page and the help buttons of the device types.

Usage: m9_views.py <base-url> <token> <screenshot-dir>
"""
from ui_common import Session, check, main_args

VIEWS = ["xl", "large", "medium", "small", "list", "details", "tiles", "content"]

base, token, shots = main_args()
s = Session(base, token, shots, "desktop", "light")


def pick(page_key, view):
    """Opens the View menu of a page and picks a view."""
    s.page.click(f"#view-menu-{page_key}")
    s.page.wait_for_selector(".vm-menu")
    s.page.click(f".vm-item[data-view='{view}']")
    s.page.wait_for_selector(f".lv[data-view='{view}']")


# --- devices: scan the three simulated devices, then walk through all views ---------------------------------------------------
s.goto("/devices")
s.page.click("#scan-start")
s.page.wait_for_selector(".device[data-address='98:7B:F3:00:00:03']", timeout=15000)
s.page.click("#scan-stop")
s.page.wait_for_selector("#scan-result", timeout=15000)
check(s.page.locator(".lv").get_attribute("data-view") == "tiles", "devices: the default view is Tiles (the old card look)")

s.page.click("#view-menu-devices")
s.page.wait_for_selector(".vm-menu")
check(s.page.locator(".vm-item").count() == 8, "view menu: eight entries")
check(s.page.locator(".vm-item[aria-checked=true]").get_attribute("data-view") == "tiles", "view menu: the active view is marked")
check(s.page.evaluate("document.activeElement.dataset.view") == "tiles", "view menu: the keyboard focus is on the active entry")
s.page.keyboard.press("ArrowDown")
check(s.page.evaluate("document.activeElement.dataset.view") == "content", "view menu: arrow keys move through the entries")
s.page.keyboard.press("Escape")
s.page.wait_for_selector(".vm-menu", state="detached")
s.page.wait_for_function("document.activeElement.id === 'view-menu-devices'")
check(s.page.evaluate("document.activeElement.id") == "view-menu-devices", "view menu: Escape closes it and returns to the button")
s.page.click("#view-menu-devices")
s.page.wait_for_selector(".vm-menu")
s.page.mouse.click(5, 400)
s.page.wait_for_selector(".vm-menu", state="detached")
check(True, "view menu: a click outside closes it")

for view in VIEWS:
    pick("devices", view)
    check(s.wait_count(".device", 3), f"devices/{view}: three devices")
    check(s.page.locator(".device img").count() == 3, f"devices/{view}: every device shows its picture")
    check(s.page.locator(".device a.lv-name").first.get_attribute("href").startswith("devices/"), f"devices/{view}: the name opens the device page")
    s.shot(f"devices-{view}")

# details: sortable columns
pick("devices", "details")
check(s.page.locator(".lv-details thead th").count() == 7, "details: name + five columns + actions column")
s.page.click(".lv-sort:has-text('Address')")
first = s.page.locator(".lv-details tbody tr").first.get_attribute("data-address")
s.page.click(".lv-sort:has-text('Address')")
last_after = s.page.locator(".lv-details tbody tr").first.get_attribute("data-address")
check(first != last_after, "details: clicking a header twice reverses the order")

s.assert_no_errors("view menu")

# the choice is remembered per browser and per page
s.page.reload()
s.page.wait_for_selector(".device")
s.page.wait_for_selector(".lv[data-view='details']")
check(True, "devices: the chosen view is restored after a reload")
check(s.page.evaluate("localStorage.getItem('bc2-view-devices')") == "details", "devices: stored under bc2-view-devices")

s.assert_no_errors("devices views")
# --- help buttons ------------------------------------------------------------------------------------------------------------
pick("devices", "tiles")
help_buttons = s.page.locator(".device a[data-help-topic]")
print(f"INFO devices with a help topic in the simulation: {help_buttons.count()} of 3")
check(help_buttons.count() >= 1, "devices: a help button on devices whose type has a help topic")
topic = help_buttons.first.get_attribute("data-help-topic")
pick("devices", "xl")
check(s.page.locator(f".device a[data-help-topic='{topic}']").count() >= 1, "devices: the help button is also there in the icon views (icon only)")
s.page.locator(f".device a[data-help-topic='{topic}']").first.click()
s.page.wait_for_selector("#help-body h1, #help-body h2")
check(s.page.url.endswith("/help/" + topic), "devices: the help button opens the page of the device type")

# the device page has the same button in its toolbar
s.goto("/devices")
s.page.wait_for_selector(".device")
s.page.locator(".device a.lv-name").first.click()
s.page.wait_for_selector("#rename")
check(s.page.locator(".page-header #device-help").count() == 1, "device page: the help button sits in the page toolbar")

s.assert_no_errors("help")
# --- manual devices: pictures + help in every view -------------------------------------------------------------------------
s.goto("/devices/manual")
s.page.fill("#manual-search", "MK 4.0")
s.page.wait_for_selector(".manual-entry")
check(s.page.locator(".manual-entry img").count() == 3, "manual: each catalog entry shows the device picture")
check(s.page.locator(".manual-entry a[data-help-topic]").count() == 3, "manual: each catalog entry has a help button")
for view in VIEWS:
    pick("manual", view)
    check(s.page.locator(".manual-entry img").count() == 3, f"manual/{view}: pictures")
    if view in ("large", "details"):
        s.shot(f"manual-{view}")
# an item click ticks the entry, the checkbox itself does not toggle twice
s.page.locator(".manual-entry").first.locator("input").check()
check(s.wait_count(".manual-entry input:checked", 1), "manual: the checkbox ticks exactly once")
s.page.locator(".manual-entry").nth(1).locator(".lv-name").click()
check(s.wait_count(".manual-entry input:checked", 2), "manual: clicking the entry ticks it")

s.assert_no_errors("manual views")
# --- creations, profiles, sequences: Details and Large icons ---------------------------------------------------------------
s.goto("/creations")
s.page.click("#add-creation")
s.page.wait_for_selector(".modal input")
s.page.fill(".modal input", "Test car")
s.page.keyboard.press("Enter")
s.page.wait_for_selector("h1:has-text('Test car')")
s.page.click("#add-profile")
s.page.wait_for_selector(".modal input")
s.page.fill(".modal input", "Drive")
s.page.keyboard.press("Enter")
s.page.wait_for_selector("h1:has-text('Drive')")
s.goto("/creations")
s.page.wait_for_selector(".creation")
for view in VIEWS:
    pick("creations", view)
    check(s.wait_count(".creation", 1), f"creations/{view}: one creation")
    if view in ("large", "details"):
        s.shot(f"creations-{view}")
s.page.locator(".creation a.lv-name").first.click()
s.page.wait_for_selector("#profile-list")
for view in VIEWS:
    pick("profiles", view)
    check(s.wait_count(".profile", 1), f"profiles/{view}: one profile")
    if view in ("large", "details"):
        s.shot(f"profiles-{view}")
check(s.page.evaluate("localStorage.getItem('bc2-view-profiles')") == "content", "profiles: own storage key")

# profile page: inputs and their actions in the views (task 182 review round 1)
s.page.locator(".profile a.lv-name").first.click()
s.page.wait_for_selector("text=No inputs yet")
s.page.click("#add-input-list")
s.page.wait_for_selector(".modal .choices")
s.page.click(".modal .choices button:text-is('Axis X')")
s.page.wait_for_selector("#f-save")
s.page.click("#f-save")
s.page.wait_for_selector(".controller-event")
for view in VIEWS:
    pick("profile-inputs", view)
    s.page.wait_for_selector(f"#input-list[data-view='{view}']")
    check(s.wait_count(".controller-event", 1), f"profile inputs/{view}: one input")
    pick("profile-actions", view)
    s.page.wait_for_selector(f"#action-list[data-view='{view}']")
    check(s.wait_count(".action", 1), f"profile actions/{view}: one action")
    check(s.page.locator(".lv .action a[href^='actions/']").count() >= 1, f"profile actions/{view}: an action opens the editor")
    if view in ("large", "details"):
        s.shot(f"profile-{view}")
check(s.page.evaluate("localStorage.getItem('bc2-view-profile-actions')") == "content", "profile: own storage key per list")
check(s.page.locator(".controller-event a[href$='/actions/new']").count() >= 1, "profile inputs: adding an action stays reachable")
s.page.locator("#action-list a.lv-name").first.click()
s.page.wait_for_selector("#f-save")
check(True, "profile: clicking an action opens the action editor")
s.assert_no_errors("profile views")

s.goto("/sequences")
s.page.click("#add-sequence")
s.page.wait_for_selector(".modal input")
s.page.fill(".modal input", "Wave")
s.page.keyboard.press("Enter")
s.page.wait_for_selector("#seq-save")
s.goto("/sequences")
s.page.wait_for_selector(".sequence")
for view in VIEWS:
    pick("sequences", view)
    check(s.wait_count(".sequence", 1), f"sequences/{view}: one sequence")
    if view in ("large", "details"):
        s.shot(f"sequences-{view}")

s.assert_no_errors("view menu and list views")
s.close()

# --- phone, dark: the menu and three views fit the narrow screen -------------------------------------------------------------
s = Session(base, token, shots, "phone", "dark")
s.goto("/devices")
s.page.click("#view-menu-devices")
s.page.wait_for_selector(".vm-menu")
s.shot("devices-menu-phone-dark")
check(s.page.evaluate("document.querySelector('.vm-menu').getBoundingClientRect().right <= window.innerWidth"), "phone: the menu stays inside the screen")
s.page.keyboard.press("Escape")
for view in ("xl", "details", "tiles", "list"):
    pick("devices", view)
    check(s.page.evaluate("document.documentElement.scrollWidth <= window.innerWidth"), f"phone/{view}: no horizontal page scroll")
    s.shot(f"devices-{view}-phone-dark")
s.assert_no_errors("phone views")
s.close()
