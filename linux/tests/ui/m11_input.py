#!/usr/bin/env python3
"""
M11 spec (task 187): the Input page that lists every controller event.

A fake browser gamepad (navigator.getGamepads replaced by a scripted pad) and the on-screen pad produce the events; the
spec checks the live panel (axis bars, button lamps), the event log with its filters, pause, clear and export, and that
nothing on the page writes to a device. Screenshots in phone / desktop x light / dark.

Usage: m11_input.py <base-url> <token> <screenshot-dir>
"""
from ui_common import Session, check, main_args, sweep

base, token, shots = main_args()

# Scripted standard-mapping gamepad; the page polls navigator.getGamepads() every 16 ms.
FAKE_PAD = """
window.__pad = { id: 'Simulated Pad', connected: true, mapping: 'standard',
                 axes: [0, 0, 0, 0], buttons: Array.from({length: 17}, () => ({ value: 0, pressed: false })) };
navigator.getGamepads = () => [window.__pad];
"""


def set_axis(page, index, value):
    page.evaluate(f"window.__pad.axes[{index}] = {value}")


def set_button(page, index, value):
    page.evaluate(f"window.__pad.buttons[{index}] = {{ value: {value}, pressed: {str(value > 0.5).lower()} }}")


def rows(page):
    return page.locator("#input-log .log-row").count()


s = Session(base, token, shots, "desktop", "light")
s.goto("/input")
page = s.page
check(page.is_visible("#input-none"), "input: no controller before any event")
check(page.is_visible("#onscreen-pad"), "input: on-screen pad is offered")
s.shot("input-empty-desktop-light")

# --- simulated physical gamepad: axis, trigger, buttons --------------------------------------------------------------------
page.evaluate(FAKE_PAD)
page.wait_for_function("document.querySelector('#gamepad-info').innerText.includes('Simulated Pad')")
check(True, "input: the simulated gamepad is detected")
set_axis(page, 0, 0.6)
set_button(page, 7, 1.0)
set_button(page, 0, 1.0)
page.wait_for_selector(".input-controller")
page.wait_for_function("document.querySelector(\".input-axis[data-code='X'] .val\")?.innerText === '0.60'")
check(True, "input: axis X shows 0.60")
check(page.locator(".input-axis[data-code='Gas'] .val").inner_text() == "1.00", "input: trigger (Gas) shows 1.00")
check(page.locator(".lamp[data-code='ButtonA']").get_attribute("class").split().count("on") == 1, "input: button A lamp is on")
check(page.locator(".lamp[data-code='ButtonB']").get_attribute("class").split().count("on") == 0, "input: button B lamp is off")
check(page.locator(".input-controller").count() == 1, "input: one controller panel")
check(page.locator(".input-controller .badge").inner_text() == "Controller 1", "input: panel is Controller 1")
page.wait_for_function("document.querySelectorAll('#input-log .log-row').length >= 3")
check(page.locator("#input-log .log-row[data-code='X']").count() >= 1, "input: log has the axis event")

# --- release: values go back to zero and are logged --------------------------------------------------------------------------
set_button(page, 0, 0)
page.wait_for_function("!document.querySelector(\".lamp[data-code='ButtonA']\").classList.contains('on')")
check(True, "input: releasing button A turns the lamp off")
first = page.locator("#input-log .log-row").first
check(first.get_attribute("data-code") == "ButtonA" and first.locator(".v").inner_text() == "0.00", "input: newest log row first (A released)")

# --- on-screen pad is the same controller -------------------------------------------------------------------------------------
page.locator("#btn-b").dispatch_event("pointerdown", {"pointerId": 1})
page.wait_for_function("document.querySelector(\".lamp[data-code='ButtonB']\")?.classList.contains('on')")
check(page.locator(".input-controller").count() == 1, "input: on-screen pad feeds the same controller")
page.locator("#btn-b").dispatch_event("pointerup", {"pointerId": 1})

# --- filters ------------------------------------------------------------------------------------------------------------------
page.select_option("#input-filter-type", "Button")
page.wait_for_function("![...document.querySelectorAll('#input-log .log-row .e')].some(e => e.innerText === 'Axis')")
check(True, "input: type filter hides axes")
check(rows(page) >= 2, "input: type filter keeps button events")
page.select_option("#input-filter-type", "Axis")
page.wait_for_function("![...document.querySelectorAll('#input-log .log-row .e')].some(e => e.innerText === 'Button')")
check(True, "input: type filter hides buttons")
page.select_option("#input-filter-type", "")
page.select_option("#input-filter-controller", "Controller 1")
check(rows(page) >= 3, "input: controller filter lists Controller 1")

# --- pause freezes the log, resume continues ---------------------------------------------------------------------------------
page.click("#input-pause")
frozen = rows(page)
set_axis(page, 1, -0.8)
page.wait_for_function("document.querySelector(\".input-axis[data-code='Y'] .val\")?.innerText === '-0.80'")
check(rows(page) == frozen, "input: paused log does not grow while the live panel still updates")
page.click("#input-pause")
page.wait_for_function(f"document.querySelectorAll('#input-log .log-row').length > {frozen}")
check(True, "input: resume shows the new events")

# --- export ------------------------------------------------------------------------------------------------------------------
with page.expect_download() as download:
    page.click("#input-export")
text = open(download.value.path()).read()
check("Controller 1\tAxis\tX\t0.60" in text, "input: export contains the tab separated events")

# --- clear -------------------------------------------------------------------------------------------------------------------
page.click("#input-clear")
page.wait_for_function("document.querySelectorAll('#input-log .log-row').length === 0")
check(page.locator(".input-controller").count() == 1, "input: clear keeps the live panel")
s.shot("input-live-desktop-light")

# --- read-only: no device output was touched ----------------------------------------------------------------------------------
check(page.locator("#input-controllers input, #input-controllers textarea").count() == 0, "input: the controller panels have no inputs")
s.assert_no_errors("input")

# --- leaving the page removes the controller again ------------------------------------------------------------------------------
s.goto("/input")
page.evaluate(FAKE_PAD)
set_axis(page, 0, 0.3)
page.wait_for_selector(".input-controller")
s.goto("/status")
s.goto("/input")
check(page.locator(".input-controller").count() == 0, "input: a fresh visit starts without the previous controller")
s.close()


def prepare(session):
    """Fills the page with some events and highlights a few inputs, then lets the log settle."""
    session.page.evaluate(FAKE_PAD)
    set_axis(session.page, 0, 0.6)
    set_axis(session.page, 3, -0.4)
    set_button(session.page, 7, 0.7)
    set_button(session.page, 0, 1.0)
    set_button(session.page, 5, 1.0)
    # the page of an earlier browser may still be listed for a moment; wait for the panel of this browser (the last one)
    session.page.wait_for_function(
        "[...document.querySelectorAll('.input-controller')].at(-1)?.querySelector(\".input-axis[data-code='X'] .val\")?.innerText === '0.60'"
        " && document.querySelectorAll('#input-log .log-row').length >= 5")


sweep(base, token, shots, "input", "/input", prepare)
s = Session(base, token, shots, "phone", "light")
s.goto("/more")
check(s.page.locator("a.card[href='input']").count() == 1, "more: entry for the input page")
s.close()
print("M11 input OK")
