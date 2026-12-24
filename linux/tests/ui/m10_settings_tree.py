#!/usr/bin/env python3
"""
M10 spec (task 183): the settings page with the topic tree on the left (search, deep links, back button, phone drop-down).

Usage: m10_settings_tree.py <base-url> <token> <screenshot-dir>
"""
from ui_common import Session, check, main_args, sweep

base, token, shots = main_args()

# --- desktop: tree, deep links, history --------------------------------------------------------------------------------------
s = Session(base, token, shots, "desktop", "light")
s.goto("/settings")
s.page.wait_for_selector("#settings-tree")
check(s.page.is_visible("#settings-tree") and not s.page.is_visible("#settings-topic-select"), "desktop: tree visible, phone drop-down hidden")
check(s.page.get_attribute("#settings-content", "data-topic") == "appearance", "/settings opens the first topic (Appearance)")
check(s.page.locator("#settings-tree a.st-leaf.active").get_attribute("data-topic") == "appearance", "the open topic is marked in the tree")
tree_text = s.page.inner_text("#settings-tree")
for title in ("General", "Appearance", "Web access", "Host"):
    check(title in tree_text, f"tree: node '{title}'")
s.shot("settings-appearance-desktop-light")

s.page.click("#settings-tree a[data-topic='web-access']")
s.page.wait_for_selector("#settings-content[data-topic='web-access']")
check(s.page.url.endswith("/settings/web-access"), "selecting a topic puts it into the URL")
check(s.page.is_visible("#access-state"), "web access: the token switch is shown")
s.page.go_back()
s.page.wait_for_selector("#settings-content[data-topic='appearance']")
check(True, "back button returns to the previous topic")

s.goto("/settings/host")
check(s.page.get_attribute("#settings-content", "data-topic") == "host" and s.page.is_visible("text=Data folder"), "deep link /settings/host opens the host topic")
s.goto("/settings/general")
check(s.page.get_attribute("#settings-content", "data-topic") == "appearance", "a parent id opens its first child")
s.goto("/settings/does-not-exist")
check(s.page.get_attribute("#settings-content", "data-topic") == "appearance", "an unknown id falls back to the first topic")

# collapse / expand a parent
s.page.click("#settings-tree button[data-topic='general']")
check(s.wait_count("#settings-tree a[data-topic='appearance']", 0), "collapsing General hides its children")
s.page.click("#settings-tree button[data-topic='general']")
check(s.wait_count("#settings-tree a[data-topic='appearance']", 1), "expanding shows them again")

# search: topics by title or by the words of their settings
s.page.fill("#settings-search", "token")
check(s.wait_count("#settings-tree a.st-leaf", 1), "search 'token' leaves the Web access topic")
s.shot("settings-search-desktop-light")
s.page.fill("#settings-search", "zzzz")
s.page.wait_for_selector("#settings-tree .st-none")
check(True, "search without a hit says so")
s.page.fill("#settings-search", "")
check(s.wait_count("#settings-tree a.st-leaf", 3), "clearing the search restores the tree")
s.assert_no_errors("settings tree desktop")
s.close()

# --- phone: drop-down instead of the tree ------------------------------------------------------------------------------------
s = Session(base, token, shots, "phone", "dark")
s.goto("/settings")
check(s.page.is_visible("#settings-topic-select") and not s.page.is_visible("#settings-tree"), "phone: a drop-down replaces the tree")
s.page.select_option("#settings-topic-select", "host")
s.page.wait_for_selector("#settings-content[data-topic='host']")
check(s.page.url.endswith("/settings/host"), "phone: the drop-down navigates to the topic")
check(s.page.evaluate("document.documentElement.scrollWidth <= window.innerWidth"), "phone: no horizontal page scroll")
s.shot("settings-host-phone-dark")
s.assert_no_errors("settings tree phone")
s.close()

for name, path in (("settings-appearance", "/settings"), ("settings-web-access", "/settings/web-access"), ("settings-host", "/settings/host")):
    sweep(base, token, shots, name, path)
print("M10 settings tree OK")
