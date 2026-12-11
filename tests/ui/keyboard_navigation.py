"""Run against a local test instance with Python Playwright and Microsoft Edge.

    python tests/ui/keyboard_navigation.py http://127.0.0.1:PORT
"""

import sys

from playwright.sync_api import Page, expect, sync_playwright


def verify_keyboard_navigation(page: Page) -> None:
    page.locator("#btnBrandHome").click()
    composer = page.locator("#heroInput")
    composer.fill("/")
    popup = page.locator("#heroMentionPopup")
    expect(popup).to_be_visible()
    # Candidate confirmation belongs to the IME even when an autocomplete menu is open.
    accepted = composer.evaluate("""element => element.dispatchEvent(new KeyboardEvent(
        'keydown', {key: 'Enter', keyCode: 229, isComposing: true, cancelable: true, bubbles: true}
    ))""")
    assert accepted
    expect(composer).to_have_value("/")
    expect(popup).to_be_visible()
    composer.press("Escape")
    composer.fill("")

    settings_button = page.locator("#btnOpenSettings")
    settings_button.click()
    dialog = page.locator("#modalSettings")
    trigger = dialog.locator(".cselect-wrap").filter(has=page.locator("#settingStartupView")).get_by_role("button")
    trigger.focus()
    trigger.press("Enter")
    page.keyboard.press("ArrowDown")
    expect(page.locator(".cselect-menu [role=option]:focus")).to_have_count(1)
    page.keyboard.press("Escape")
    expect(dialog).to_be_visible()
    expect(trigger).to_be_focused()
    page.keyboard.press("Escape")
    expect(dialog).to_be_hidden()
    expect(settings_button).to_be_focused()


if __name__ == "__main__":
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(channel="msedge")
        page = browser.new_page()
        page.goto(sys.argv[1], wait_until="domcontentloaded")
        verify_keyboard_navigation(page)
        browser.close()
        print("PASS keyboard navigation and composition")

