#!/usr/bin/env python3
"""
M7 spec: help pages (topic list, rendering, device help link), status page, about page, more page, play page header.

Usage: m7_help_status.py <base-url> <token> <screenshot-dir>
"""
from ui_common import Session, check, main_args, add_manual_device, sweep

base, token, shots = main_args()
s = Session(base, token, shots, "desktop", "light")

s.goto("/help")
check(s.page.locator(".help-nav a").count() > 10, "help: many topics are listed")
s.page.click(".help-nav a[href$='pages/creation-list']")
s.page.wait_for_selector("#help-body h1")
check(s.page.locator("#help-body h1").count() == 1, "help: a topic is rendered")
s.shot("help-desktop-light")

add_manual_device(s)
s.page.locator(".device").first.get_by_role("link", name="Open").click()
s.page.wait_for_selector("#device-help")
s.page.click("#device-help")
s.page.wait_for_selector("#help-body h1")
check(True, "device page: help link opens the device manual")

s.goto("/status")
check(s.page.is_visible("#st-version") and s.page.is_visible("#st-log"), "status: host card and log")
s.page.fill("#log-filter", "zzzzzz-not-in-log")
s.page.wait_for_function("document.querySelector('#st-log').innerText.trim() === ''")
check(True, "status: log filter")
s.goto("/about")
check(s.page.is_visible("#about-version"), "about: version")
s.goto("/more")
check(s.page.locator(".cards a.card").count() >= 6, "more: entries for sequences, import, manual devices, status, help, about")
s.goto("/play")
check(s.page.is_visible("#play-fullscreen"), "play: full screen button")
s.assert_no_errors("help, status, about, more, play")
s.close()

for name, path in (("help", "/help/pages/creation-list"), ("status", "/status"), ("about", "/about"), ("more", "/more"), ("play", "/play")):
    sweep(base, token, shots, name, path)
print("M7 help and status OK")
