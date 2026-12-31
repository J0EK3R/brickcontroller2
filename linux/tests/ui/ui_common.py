"""
Shared helpers of the Playwright UI specs of the BrickController2 Linux host (run against a host started with --simulate).

Needs the python "playwright" package with a chromium (on the dev container:
LD_LIBRARY_PATH=$HOME/chromelibs/usr/lib/x86_64-linux-gnu ~/tools/imgvenv/bin/python <spec>.py <base-url> <token> <screenshot-dir>).
"""
import sys

from playwright.sync_api import sync_playwright

# Viewports of the screenshot sweep: phone and desktop.
VIEWPORTS = {"phone": {"width": 375, "height": 800}, "narrow": {"width": 600, "height": 900}, "desktop": {"width": 1280, "height": 800}}
THEMES = ("light", "dark")


def check(condition, message):
    """Prints a result line and aborts the spec on failure."""
    print(("PASS " if condition else "FAIL ") + message)
    if not condition:
        raise SystemExit(1)


class Session:
    """A logged in browser session plus the console / network error collector every spec asserts on."""

    def __init__(self, base, token, shots, viewport="desktop", theme="light", locale=None):
        self.base = base.rstrip("/")
        self.token = token
        self.shots = shots
        self.errors = []
        self._pw = sync_playwright().start()
        self.browser = self._pw.chromium.launch()
        self.context = self.browser.new_context(viewport=VIEWPORTS[viewport], color_scheme=theme, locale=locale)
        self.page = self.context.new_page()
        self.page.on("console", lambda m: self.errors.append(f"console {m.type}: {m.text}") if m.type == "error" else None)
        self.page.on("pageerror", lambda e: self.errors.append(f"pageerror: {e}"))
        self.page.on("response", lambda r: self.errors.append(f"HTTP {r.status} {r.url}") if r.status >= 400 and "/login" not in r.url else None)
        self._login()

    def _login(self):
        self.page.goto(self.base + "/login")
        self.page.fill("#token", self.token)
        self.page.click("button[type=submit]")
        self.page.wait_for_selector(".app")

    def goto(self, path):
        """Opens a page of the UI and waits for the interactive circuit to be up."""
        self.page.goto(self.base + path)
        self.page.wait_for_selector(".content h1")

    def shot(self, name):
        """Stores a full page screenshot."""
        self.page.screenshot(path=f"{self.shots}/{name}.png", full_page=True)

    def wait_count(self, selector, expected, timeout=8000):
        """Waits until the number of elements matching the selector equals expected (the UI updates over the circuit)."""
        try:
            self.page.wait_for_function(f"document.querySelectorAll({selector!r}).length === {expected}", timeout=timeout)
        except Exception:
            pass
        return self.page.locator(selector).count() == expected

    def wait_theme(self, expected, timeout=5000):
        """Waits until data-theme of the html element has the expected value (None = attribute absent)."""
        js = "document.documentElement.getAttribute('data-theme')"
        try:
            self.page.wait_for_function(f"{js} === {expected!r}".replace("None", "null"), timeout=timeout)
        except Exception:
            pass
        return self.page.evaluate(js) == expected

    def assert_no_errors(self, what):
        """Fails when the browser logged console errors or failed requests."""
        check(not self.errors, f"{what}: no console errors / failed requests" + (f" ({self.errors[:3]})" if self.errors else ""))

    def close(self):
        self.browser.close()
        self._pw.stop()


def sweep(base, token, shots, name, path, prepare=None):
    """
    Screenshots one page in the four combinations phone / desktop x light / dark.

    prepare(session) may click around before the shot is taken; the shot names are <name>-<viewport>-<theme>.
    """
    for viewport in ("phone", "desktop"):
        for theme in THEMES:
            s = Session(base, token, shots, viewport, theme)
            try:
                s.goto(path)
                if prepare:
                    prepare(s)
                s.shot(f"{name}-{viewport}-{theme}")
                s.assert_no_errors(f"{name} {viewport} {theme}")
            finally:
                s.close()


def main_args():
    """Returns (base-url, token, screenshot-dir) from the command line."""
    if len(sys.argv) != 4:
        raise SystemExit("usage: <spec>.py <base-url> <token> <screenshot-dir>")
    return sys.argv[1], sys.argv[2], sys.argv[3]


def set_range(page, selector, value):
    """Sets a range input and fires the input event Blazor listens to."""
    page.eval_on_selector(selector, f"el => {{ el.value = {value}; el.dispatchEvent(new Event('input', {{bubbles: true}})); }}")


def add_manual_device(s, search="MK 4.0"):
    """Adds the first catalogue entry that matches the search through the manual devices page."""
    s.goto("/devices/manual")
    s.page.fill("#manual-search", search)
    s.page.wait_for_selector(".manual-entry")
    s.page.locator(".manual-entry").nth(0).locator("input").check()
    s.page.click("#manual-apply")
    s.page.wait_for_selector("#device-list")


def open_settings_row(s, key):
    """Opens the settings topic that contains the generic row `key` (data-setting) by walking the topic tree."""
    s.goto("/settings")
    s.page.wait_for_selector("#settings-tree a.st-leaf")
    for topic in s.page.locator("#settings-tree a.st-leaf").evaluate_all("els => els.map(e => e.dataset.topic)"):
        s.page.click(f"#settings-tree a[data-topic='{topic}']")
        s.page.wait_for_selector(f"#settings-content[data-topic='{topic}']")
        if s.page.locator(f"[data-setting='{key}']").count() > 0:
            return
    raise SystemExit(f"FAIL no settings topic contains the row {key!r}")
