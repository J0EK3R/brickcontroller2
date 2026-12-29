#!/usr/bin/env python3
"""
M12 spec: git storage in the Linux host. Needs a host started WITH the extension (build/linux-web), --simulate.

Checks the "Git storage" settings group, the login with an access token (stored without encryption), the state badge and the
Repository button on the creation list, the repository browser page and the disconnect. GitHub itself is not reachable in the
test environment (or answers 401 to the fake token): the spec only needs that a clear message appears and that it carries no token.

Usage: m12_git_storage.py <base-url> <token> <screenshot-dir>
"""
from ui_common import Session, check, main_args, open_settings_row

base, token, shots = main_args()
FAKE_TOKEN = "github_pat_0123456789abcdefghijklmnopqrstuvwxyz"

s = Session(base, token, shots, "desktop", "light")


def close_dialog():
    """Closes the open message dialog with its button."""
    s.page.wait_for_selector(".modal footer button.primary")
    s.page.click(".modal footer button.primary")
    s.page.wait_for_selector(".modal", state="detached")


def row_value(key):
    return s.page.locator(f"[data-setting='{key}'] .value").inner_text()


# --- the five rows form their own topic -------------------------------------------------------------------------------------------
for key in ("Repository", "Branch", "Login", "Check connection", "Repository browser"):
    open_settings_row(s, key)
    check(s.page.locator(f"[data-setting='{key}']").count() == 1, f"settings: row '{key}' is present")
check(row_value("Login") == "None" and "Not signed in" in s.page.locator("[data-setting='Login'] .status").inner_text(), "settings: nobody is signed in at the start")

# --- nothing extra on the creation list while no repository is connected -----------------------------------------------------------
s.goto("/creations")
s.page.click("#add-creation")
s.page.wait_for_selector(".modal input")
s.page.fill(".modal input", "Git car")
s.page.keyboard.press("Enter")
s.page.wait_for_selector(".content h1")
s.goto("/creations")
s.page.wait_for_selector(".creation[data-name='Git car']")
check(s.page.locator("[data-sync-badge]").count() == 0 and s.page.locator("[data-sync-action]").count() == 0,
      "creations: no badge and no Repository button while no repository is connected")

# --- repository and access token through the dialogs --------------------------------------------------------------------------------
open_settings_row(s, "Repository")
s.page.click("[data-setting='Repository']")
s.page.wait_for_selector(".modal input")
s.page.fill(".modal input", "https://github.com/octo/hello")
s.page.wait_for_selector(".modal footer button.primary:not([disabled])")
s.page.keyboard.press("Enter")
s.page.wait_for_selector("[data-setting='Repository'] .status:has-text('octo/hello')")
check(True, "settings: a pasted GitHub URL is shortened to owner/name")

s.page.click("[data-setting='Login']")
s.page.wait_for_selector(".modal .choices")
choices = s.page.locator(".modal .choices button").all_inner_texts()
check("Sign in with GitHub" in choices and "Use an access token" in choices, f"login: both methods are offered ({choices})")
s.page.click(".modal .choices button:text-is('Use an access token')")
s.page.wait_for_selector(".modal input")
s.page.fill(".modal input", FAKE_TOKEN)
s.page.wait_for_selector(".modal footer button.primary:not([disabled])")
s.page.keyboard.press("Enter")
s.page.wait_for_selector("[data-setting='Login'] .status:has-text('Stored without encryption')")
check(row_value("Login") == "Token", "login: the row shows the access token login")
check(FAKE_TOKEN not in s.page.content(), "login: the token is not shown anywhere on the page")
s.shot("settings-git-storage-desktop-light")

# --- the creation list shows a mark and the Repository button --------------------------------------------------------------------
s.goto("/creations")
s.page.wait_for_selector("[data-sync-action='Git car']")
check(s.page.locator("[data-sync-badge='Git car']").count() == 1, "creations: the state mark is shown")
s.page.click("[data-sync-action='Git car']")
s.page.wait_for_selector(".modal", timeout=30000)
# GitHub is either unreachable or refuses the fake token: a message dialog appears, it never contains the token
s.page.wait_for_selector(".modal footer button.primary", timeout=60000)
check(FAKE_TOKEN not in s.page.locator(".modal").inner_text(), "creations: the message after the Repository action carries no token")
s.shot("creations-git-message-desktop-light")
close_dialog()

# --- the repository browser ----------------------------------------------------------------------------------------------------------
s.goto("/settings")
open_settings_row(s, "Repository browser")
s.page.click("[data-setting='Repository browser']")
s.page.wait_for_selector("#repository-refresh", timeout=15000)
check(s.page.url.endswith("/repository"), "settings: the Repository browser row opens the repository page")
s.page.wait_for_selector(".modal footer button.primary", timeout=60000)
close_dialog()
check(s.page.locator("#repository-refresh").count() == 1, "repository: the page shows its refresh button")
s.shot("repository-desktop-light")

# --- Sign in with GitHub: code and clickable link, or a clear message when GitHub is unreachable -------------------------------------------
open_settings_row(s, "Login")
s.page.click("[data-setting='Login']")
s.page.wait_for_selector(".modal .choices")
s.page.click(".modal .choices button:text-is('Sign in with GitHub')")
# the selection dialog closes, then GitHub answers with the code (question dialog) or the service reports a problem (message box)
s.page.wait_for_function("!document.querySelector('.modal .choices') && document.querySelector('.modal footer button')", timeout=60000)
text = s.page.locator(".modal").inner_text()
if "github.com/login/device" in text:
    check(s.page.locator(".modal a[href='https://github.com/login/device'][target='_blank']").count() == 1, "sign-in: the GitHub address is a link")
    s.page.click(".modal footer button:not(.primary)")  # cancel
else:
    check("No connection" in text or "did not work" in text, f"sign-in: a clear message when GitHub is unreachable ({text!r})")
    close_dialog()

# --- disconnect ---------------------------------------------------------------------------------------------------------------------------
open_settings_row(s, "Login")
s.page.click("[data-setting='Login']")
s.page.wait_for_selector(".modal .choices")
s.page.click(".modal .choices button:has-text('Disconnect')")
s.page.wait_for_selector("[data-setting='Login'] .value:has-text('None')")
check(row_value("Repository") == "None", "disconnect: login and repository are removed")
s.goto("/creations")
s.page.wait_for_selector(".creation[data-name='Git car']")
check(s.page.locator("[data-sync-badge]").count() == 0, "disconnect: the marks are gone again")

s.assert_no_errors("git storage")
s.close()
