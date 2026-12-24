#!/usr/bin/env python3
"""
M1 spec: app shell, navigation, theme switch (light / dark / system), settings page, responsive layout.

Usage: m1_shell.py <base-url> <token> <screenshot-dir>
"""
from ui_common import Session, check, main_args, sweep

base, token, shots = main_args()

# --- the layout at phone and desktop width, light and dark -----------------------------------------------------------
for name, path in (("devices", "/devices"), ("settings", "/settings"), ("more", "/more"), ("status", "/status")):
    sweep(base, token, shots, name, path)

# --- phone: bottom tab bar instead of the sidebar -----------------------------------------------------------------------
s = Session(base, token, shots, "phone", "light")
s.goto("/devices")
check(s.page.is_visible(".tabbar"), "phone: the bottom tab bar is visible")
check(not s.page.is_visible(".sidebar"), "phone: the sidebar is hidden")
tabs = s.page.locator(".tabbar a")
check(tabs.count() == 5, "phone: five tabs (Devices, Creations, Play, Settings, More)")
# every tab is at least 44 px high (touch target)
check(all(tabs.nth(i).bounding_box()["height"] >= 44 for i in range(tabs.count())), "phone: tab targets are at least 44 px high")
s.page.click(".tabbar a[href='more']")
s.page.wait_for_selector("h1:has-text('More')")
s.assert_no_errors("phone navigation")
s.close()

# --- desktop: sidebar, no tab bar ---------------------------------------------------------------------------------------
s = Session(base, token, shots, "desktop", "light")
s.goto("/devices")
check(s.page.is_visible(".sidebar") and not s.page.is_visible(".tabbar"), "desktop: sidebar visible, tab bar hidden")
for label in ("Devices", "Creations", "Play", "Settings", "Status", "More"):
    check(s.page.locator(f".sidebar a:has-text('{label}')").count() == 1, f"desktop: sidebar entry {label}")

# --- theme switch: dark / light / system, remembered ---------------------------------------------------------------------
s.page.click(".sidebar button[title=Dark]")
check(s.wait_theme("dark"), "theme: Dark sets data-theme=dark")
s.page.reload()
s.page.wait_for_selector(".sidebar")
check(s.page.evaluate("document.documentElement.getAttribute('data-theme')") == "dark", "theme: the choice survives a reload (no flash: set before first paint)")
bg = s.page.evaluate("getComputedStyle(document.body).backgroundColor")
check(bg != "rgb(246, 247, 249)", "theme: dark background colour is applied")
s.page.click(".sidebar button[title=Light]")
check(s.wait_theme("light"), "theme: Light")
s.page.click(".sidebar button[title=System]")
check(s.wait_theme(None), "theme: System removes the explicit choice")
s.assert_no_errors("desktop shell")
s.close()

# system default follows the browser colour scheme
s = Session(base, token, shots, "desktop", "dark")
s.goto("/devices")
check(s.page.evaluate("getComputedStyle(document.body).backgroundColor") != "rgb(246, 247, 249)", "theme: system default follows prefers-color-scheme: dark")
s.close()
print("M1 shell OK")
