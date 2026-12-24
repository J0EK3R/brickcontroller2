#!/usr/bin/env python3
"""
M2 spec: MCP + MQTT in the Linux host. Needs a host started WITH the extension (build/linux-web), --simulate.

Switches the MCP server on through the generic settings rows, copies the token through the browser clipboard relay,
calls the MCP endpoint over HTTP with it, checks the Integrations card on the status page and that MQTT is configurable.

Usage: m2_integrations.py <base-url> <token> <screenshot-dir>
"""
import json
import re
import urllib.request

from ui_common import Session, check, main_args, sweep, open_settings_row, set_range, add_manual_device

base, token, shots = main_args()

s = Session(base, token, shots, "desktop", "light")
s.context.grant_permissions(["clipboard-read", "clipboard-write"], origin=base)

# --- both integrations show up as settings topics (own tree nodes), switched off -------------------------------------------
for key in ("MCP server", "MCP port", "MCP token"):
    open_settings_row(s, key)
    check(s.page.locator(f"[data-setting='{key}']").count() == 1, f"settings: row '{key}' is present")
check(not s.page.is_checked("[data-setting='MCP server'] input"), "MCP is off by default")
for key in ("MQTT", "MQTT broker", "MQTT publish values", "MQTT Home Assistant discovery"):
    open_settings_row(s, key)
    check(s.page.locator(f"[data-setting='{key}']").count() == 1, f"settings: row '{key}' is present")
check(not s.page.is_checked("[data-setting='MQTT'] input"), "MQTT is off by default")
open_settings_row(s, "MCP port")

# --- change the port through the input dialog, then switch MCP on ----------------------------------------------------------
s.page.click("[data-setting='MCP port']")
s.page.wait_for_selector(".modal input")
s.page.fill(".modal input", "48765")
s.page.wait_for_selector(".modal footer button.primary:not([disabled])")
s.page.keyboard.press("Enter")
s.page.wait_for_selector(".setting-row[data-setting='MCP port'] .value:has-text('48765')")
check(True, "MCP port can be changed through the dialog")
s.page.check("[data-setting='MCP server'] input")
s.page.wait_for_selector("[data-setting='MCP port'] .status:has-text('48765')", timeout=15000)
check(True, "switching MCP on shows the listening address in the row status")
s.shot("settings-mcp-on-desktop-light")

# --- the token goes through the clipboard relay -----------------------------------------------------------------------------
s.page.click("[data-setting='MCP token']")
s.page.wait_for_selector(".modal")
s.page.click(".modal button:has-text('Copy token')")
s.page.wait_for_function("navigator.clipboard.readText().then(t => t.length >= 16)")
copied = s.page.evaluate("navigator.clipboard.readText()")
check(len(copied) >= 16, "copy token: the token reached the browser clipboard")

# --- MCP over HTTP: unauthorised is refused, the token works --------------------------------------------------------------
host = re.sub(r":\d+$", "", base)
url = f"{host}:48765/mcp"
def call(auth):
    request = urllib.request.Request(url, data=json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/list"}).encode(),
                                     headers={"Content-Type": "application/json", **({"Authorization": f"Bearer {auth}"} if auth else {})})
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            return response.status, json.loads(response.read())
    except urllib.error.HTTPError as error:
        return error.code, None
check(call(None)[0] == 401, "MCP: a request without a token is refused")
status, body = call(copied.strip())
tools = [t["name"] for t in body["result"]["tools"]] if status == 200 else []
check(status == 200 and len(tools) > 5, f"MCP: tools/list with the token works ({len(tools)} tools)")

# --- status page card -------------------------------------------------------------------------------------------------------------
s.goto("/status")
s.page.wait_for_selector("#st-integrations")
text = s.page.inner_text("#st-integrations")
check("MCP: listening" in text and "MQTT: switched off" in text, "status: the Integrations card shows MCP listening and MQTT off")
s.shot("status-integrations-desktop-light")

# --- a device that MCP observes: connect, move a slider, disconnect (the core must not need the MAUI main thread) ----------------
# (the MCP device observer subscribes to Device.PropertyChanged; before the dispatcher hook every state change threw and the
# page stayed on "Disconnecting...")
def connect_slider_disconnect(label):
    """Connects the device whose detail page is open, moves a slider and disconnects it again."""
    s.page.wait_for_selector("#connect")
    s.page.click("#connect")
    s.page.wait_for_selector(".badge[data-state='Connected']", timeout=15000)
    set_range(s.page, "#slider-0", 50)
    s.page.wait_for_selector("#value-0:has-text('50')")
    s.page.click("#disconnect")
    s.page.wait_for_selector(".badge[data-state='Disconnected']", timeout=15000)
    check(True, f"observed {label} device: connect, slider and disconnect work")

# a GATT device from the scan
s.goto("/devices")
s.page.click("#scan-start")
s.page.wait_for_selector(".device[data-address='00:0B:57:00:00:01']", timeout=15000)
s.page.click("#scan-stop")
s.page.locator(".device[data-address='00:0B:57:00:00:01']").get_by_role("link", name="Open").click()
connect_slider_disconnect("GATT")
# a manual (advertising) device: the case that ended in "Disconnecting..."
add_manual_device(s)
s.page.locator("#device-list .device").filter(has_text="MK4").get_by_role("link", name="Open").first.click()
connect_slider_disconnect("advertising")
s.goto("/settings/integrations")

# --- switch MCP off again (the port must be free for the next run) -----------------------------------------------------------------
open_settings_row(s, "MCP server")
s.page.uncheck("[data-setting='MCP server'] input")
s.page.wait_for_function("!document.querySelector(\"[data-setting='MCP port'] .status\")?.textContent.includes('48765')", timeout=15000)
check(True, "switching MCP off stops the listener")
s.assert_no_errors("integrations")
s.close()

sweep(base, token, shots, "settings-integrations", "/settings/integrations")
print("M2 integrations OK")
