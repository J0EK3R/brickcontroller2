"""
Playwright spec: the access token is off by default and can be switched on and off on the settings page.

Needs a host started WITHOUT --require-token (the default). Flow: pages open without login, switch the token on (this
browser stays logged in), a fresh browser must log in, switch it off again, a fresh browser needs no login.

Usage: m8_access.py <base-url> <token> <screenshot-dir>
"""
from playwright.sync_api import sync_playwright

from ui_common import check, main_args

base, token, shots = main_args()
base = base.rstrip("/")

with sync_playwright() as pw:
    browser = pw.chromium.launch()

    # --- default: no login at all --------------------------------------------------------------------------------------
    first = browser.new_context().new_page()
    first.goto(base + "/devices")
    first.wait_for_selector(".content h1")
    check(first.url.endswith("/devices"), "default: the devices page opens without a login")
    check(first.locator("form[action='/logout']").count() == 0, "default: no log out button")
    first.goto(base + "/settings/web-access")
    first.wait_for_selector("#access-state")
    check(first.inner_text("#access-state") == "off", "settings: the access token is off")
    first.screenshot(path=f"{shots}/access-off.png", full_page=True)

    # --- switch on: this browser keeps its access ----------------------------------------------------------------------
    first.click("#access-toggle")
    first.wait_for_selector("#access-switched")
    check(first.inner_text("#access-state") == "required", "settings: switched on")
    first.click("summary:has-text('Show the token')")
    check(first.inner_text("#access-token").strip() == token, "settings: shows the token")
    first.screenshot(path=f"{shots}/access-on.png", full_page=True)
    first.goto(base + "/devices")
    first.wait_for_selector(".content h1")
    check(first.url.endswith("/devices"), "on: the browser that switched it on stays logged in")

    # --- a fresh browser must log in -------------------------------------------------------------------------------------
    second = browser.new_context().new_page()
    second.goto(base + "/devices")
    check(second.url.endswith("/login"), "on: a fresh browser is sent to the login")
    second.fill("#token", token)
    second.click("button[type=submit]")
    second.wait_for_selector(".app")
    check(True, "on: the token logs in")

    # --- switch off again --------------------------------------------------------------------------------------------------
    first.goto(base + "/settings/web-access")
    first.wait_for_selector("#access-toggle")
    first.click("#access-toggle")
    first.wait_for_selector("#access-switched")
    check(first.inner_text("#access-state") == "off", "settings: switched off again")
    third = browser.new_context().new_page()
    third.goto(base + "/devices")
    third.wait_for_selector(".content h1")
    check(third.url.endswith("/devices"), "off: a fresh browser needs no login")
    browser.close()
