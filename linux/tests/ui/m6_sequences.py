#!/usr/bin/env python3
"""
M6 spec: sequences (create, edit steps, validation, copy), export download, import by paste and by file, name conflicts.

Usage: m6_sequences.py <base-url> <token> <screenshot-dir>
"""
import json
import os
import tempfile

from ui_common import Session, check, main_args, set_range, sweep

base, token, shots = main_args()
s = Session(base, token, shots, "desktop", "light")

s.goto("/sequences")
check(s.page.is_visible("text=No sequences yet"), "sequences: empty state")
s.page.click("#add-sequence")
s.page.wait_for_selector(".modal input")
s.page.fill(".modal input", "Wave")
s.page.keyboard.press("Enter")
s.page.wait_for_selector("#seq-save")
s.page.click("#seq-add-step")
s.page.click("#seq-add-step")
s.page.wait_for_selector("#seq-value-1")
set_range(s.page, "#seq-value-0", 50)
set_range(s.page, "#seq-value-1", -25)
s.page.fill("#seq-dur-1", "100")
s.page.dispatch_event("#seq-dur-1", "change")
s.page.click("#seq-save")
s.page.wait_for_selector("#seq-error")
check("Step 2" in s.page.inner_text("#seq-error"), "sequence editor: a too short duration is rejected")
s.page.fill("#seq-dur-1", "2000")
s.page.dispatch_event("#seq-dur-1", "change")
s.page.check("#seq-loop")
s.page.check("#seq-interp")
s.shot("sequence-editor-desktop-light")
s.page.click("#seq-save")
s.page.wait_for_selector(".sequence[data-name='Wave']")
check("2 steps" in s.page.inner_text(".sequence") and "loop" in s.page.inner_text(".sequence"), "sequences: the list shows steps and flags")

# edit again: values persisted
s.page.click(".sequence a:has-text('Edit')")
s.page.wait_for_selector("#seq-save")
check(s.page.input_value("#seq-value-0") == "50" and s.page.input_value("#seq-value-1") == "-25" and s.page.input_value("#seq-dur-1") == "2000", "sequence editor: the saved steps come back")
s.page.click("button:has-text('Cancel')")
s.page.wait_for_selector(".sequence")

# copy
s.page.locator(".sequence").get_by_role("button", name="Copy").click()
s.page.wait_for_selector(".modal input")
s.page.fill(".modal input", "Wave B")
s.page.keyboard.press("Enter")
check(s.wait_count(".sequence", 2), "sequences: copy")

# export download, then import of the downloaded text
with s.page.expect_download() as info:
    s.page.locator(".sequence[data-name='Wave']").get_by_role("button", name="Export").click()
download = info.value
check(download.suggested_filename == "Wave.bc2s.json", "export: file name")
path = os.path.join(tempfile.mkdtemp(), "Wave.bc2s.json")
download.save_as(path)
exported = open(path).read()
check(json.loads(exported)["ct"] == "bc2s", "export: JSON with the sequence content type")

s.goto("/share")
# the page is prerendered first; give the circuit a moment to attach the event handlers
s.page.wait_for_timeout(1500)
s.page.fill("#import-text", "this is not json")
s.page.wait_for_selector("#import-kind:has-text('not recognised')")
check(s.page.is_disabled("#import-go"), "import: unknown text cannot be imported")
s.page.set_input_files("#import-file", path)
s.page.wait_for_selector("#import-kind:has-text('Sequence')")
s.shot("import-desktop-light")
s.page.click("#import-go")
s.page.wait_for_selector("#import-done")
check("Wave 1" in s.page.inner_text("#import-done"), "import: a taken name gets a suffix")

# a creation as pasted text
creation = {"ct": "bc2c", "p": {"Name": "Shared car", "ControllerProfiles": [{"Name": "P1", "ControllerEvents": []}]}}
s.page.fill("#import-text", json.dumps(creation))
s.page.wait_for_selector("#import-kind:has-text('Creation')")
s.page.click("#import-go")
s.page.wait_for_selector("#import-done:has-text('Shared car')")
s.goto("/creations")
check(s.page.locator(".creation[data-name='Shared car']").count() == 1, "import: the creation shows up in the list")
s.assert_no_errors("sequences and import")
s.close()

sweep(base, token, shots, "sequences", "/sequences")
sweep(base, token, shots, "import", "/share")
print("M6 sequences OK")
