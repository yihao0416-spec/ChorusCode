"""Verify in-app GitHub Release updater UI states."""

import re
from pathlib import Path

from playwright.sync_api import Page, sync_playwright
from module_fixture import install_module


ROOT = Path(__file__).resolve().parents[2]


def install_fixture(page: Page) -> None:
    html = (ROOT / "src/AgentCollab.Server/wwwroot/index.html").read_text(encoding="utf-8")
    html = re.sub(r'<script type="module" src="/app\.js"></script>', "", html)
    css = (ROOT / "src/AgentCollab.Server/wwwroot/styles.css").read_text(encoding="utf-8")
    ws_css = (ROOT / "src/AgentCollab.Server/wwwroot/workspace.css").read_text(encoding="utf-8")

    def serve_fixture(route):
        url = route.request.url
        if url == "http://chorus.fixture/":
            route.fulfill(content_type="text/html", body=html)
        elif url == "http://chorus.fixture/styles.css":
            route.fulfill(content_type="text/css", body=css)
        elif url == "http://chorus.fixture/workspace.css":
            route.fulfill(content_type="text/css", body=ws_css)
        else:
            route.abort()

    page.route("**/*", serve_fixture)
    page.set_viewport_size({"width": 1280, "height": 840})
    page.goto("http://chorus.fixture/", wait_until="domcontentloaded", timeout=15000)

    install_module(page)
    page.evaluate(
        """() => {
          if (!crypto.randomUUID) {
            let id = 0;
            Object.defineProperty(crypto, 'randomUUID', { value: () => `fixture-${++id}` });
          }
          window.EventSource = class { addEventListener() {} close() {} };
          state.settings.defaultWorkspace = 'C:/fixture';
          state.heroWorkspace = 'C:/fixture';
          bindEvents();
        }"""
    )


def verify_update_available_downloading_and_ready_states(page: Page) -> None:
    install_fixture(page)
    page.evaluate(
        """() => renderUpdateState({
          currentVersion: '0.3.0',
          status: 'available',
          latestVersion: '0.4.0',
          releaseNotes: '- Added GitHub Release auto-updater\\n- Bugfixes',
          releaseUrl: 'https://github.com/yihao0416-spec/ChorusCode/releases/tag/v0.4.0',
          canAutoUpdate: true,
          message: '发现新版本 v0.4.0'
        })"""
    )
    pill = page.locator("#btnUpdatePill")
    assert pill.is_visible()
    assert "v0.4.0" in pill.inner_text()
    pill.click()

    assert page.locator("#modalSettings").is_visible()
    assert page.locator("#settingsTabAbout").evaluate("el => el.classList.contains('active')")
    assert page.locator("#btnDownloadUpdate").is_visible()
    assert page.locator("#btnOpenReleasePage").is_visible()
    assert page.locator("#btnApplyUpdate").is_hidden()
    assert "Added GitHub Release auto-updater" in page.locator("#updateNotesBox").inner_text()

    page.evaluate(
        """() => renderUpdateState({
          currentVersion: '0.3.0',
          status: 'downloading',
          latestVersion: '0.4.0',
          downloadedBytes: 52428800,
          totalBytes: 104857600,
          percent: 50,
          canAutoUpdate: true,
          message: '正在下载 v0.4.0…'
        })"""
    )
    assert page.locator("#updateProgressWrap").is_visible()
    assert "50%" in page.locator("#updateProgressText").inner_text()
    assert page.locator("#btnDownloadUpdate").is_hidden()

    page.evaluate(
        """() => renderUpdateState({
          currentVersion: '0.3.0',
          status: 'ready',
          latestVersion: '0.4.0',
          downloadedBytes: 104857600,
          totalBytes: 104857600,
          percent: 100,
          verifiedSha256: 'abcdef1234567890',
          releaseUrl: 'https://github.com/yihao0416-spec/ChorusCode/releases/tag/v0.4.0',
          canAutoUpdate: true,
          message: '准备就绪'
        })"""
    )
    assert page.locator("#btnApplyUpdate").is_visible()
    assert "abcdef123456" in page.locator("#updateProgressText").inner_text()


def verify_blocked_environment_shows_manual_download(page: Page) -> None:
    install_fixture(page)
    page.evaluate(
        """() => {
          document.getElementById('modalSettings').hidden = false;
          switchSettingsTab('about');
          renderUpdateState({
            currentVersion: '0.3.0',
            status: 'available',
            latestVersion: '0.4.0',
            releaseUrl: 'https://github.com/yihao0416-spec/ChorusCode/releases/tag/v0.4.0',
            canAutoUpdate: false,
            autoUpdateBlockedReason: '当前以浏览器模式运行，请前往 GitHub Releases 手动下载更新。',
            message: '发现新版本 v0.4.0'
          });
        }"""
    )
    assert page.locator("#updateBlockedHint").is_visible()
    assert "浏览器模式" in page.locator("#updateBlockedHint").inner_text()
    assert page.locator("#btnDownloadUpdate").is_hidden()
    assert page.locator("#btnApplyUpdate").is_hidden()
    assert page.locator("#btnOpenReleasePage").is_visible()


def verify_corner_version_badge_and_interval_setting(page: Page) -> None:
    install_fixture(page)
    corner = page.locator("#cornerVersionTag")
    assert corner.is_visible()
    assert corner.inner_text() == "v0.1.2"
    box = corner.bounding_box()
    assert box is not None and box["x"] > 1000 and box["y"] > 780, box

    page.evaluate(
        """() => renderUpdateState({
          currentVersion: '0.3.0',
          status: 'available',
          latestVersion: '0.4.0',
          releaseUrl: 'https://github.com/yihao0416-spec/ChorusCode/releases/tag/v0.4.0',
          canAutoUpdate: true
        })"""
    )
    assert corner.evaluate("el => el.classList.contains('has-update')")
    corner.click()
    assert page.locator("#modalSettings").is_visible()
    assert page.locator("#settingsTabAbout").evaluate("el => el.classList.contains('active')")
    assert page.locator("#settingUpdateCheckInterval").input_value() == "3600"


def verify_permission_popover_only_controls_permissions(page: Page) -> None:
    install_fixture(page)
    captured = []

    def handle_api(route):
        req = route.request
        if req.url.endswith("/api/settings") and req.method == "PUT":
            body = req.post_data_json
            captured.append(body)
            route.fulfill(content_type="application/json", json=body)
        else:
            route.fallback()

    page.route("http://chorus.fixture/api/**", handle_api)
    page.evaluate("() => renderHeroState()")
    pill = page.locator("#heroView [data-toggle-perm]")
    assert pill.is_visible()
    pill.click()

    pop = page.locator("#permPopover")
    assert pop.is_visible()
    assert page.locator("#modalProject").is_hidden()
    pop_text = pop.inner_text()
    assert "安全审批" in pop_text and "完全访问" in pop_text, pop_text
    assert "默认智能体" not in pop_text and "默认模型" not in pop_text and "草稿" not in pop_text, pop_text
    assert pop.locator("select").count() == 0

    pop.locator('[data-perm-pick="safe"]').click()
    page.wait_for_function("() => document.getElementById('permPopover').hidden === true", timeout=2000)
    assert len(captured) == 1 and captured[0]["permissionPolicy"] == "safe", captured
    assert "安全审批" in pill.inner_text()

    pill.click()
    assert pop.is_visible()
    page.keyboard.press("Escape")
    assert pop.is_hidden()


def main() -> None:
    tests = [
        verify_update_available_downloading_and_ready_states,
        verify_blocked_environment_shows_manual_download,
        verify_corner_version_badge_and_interval_setting,
        verify_permission_popover_only_controls_permissions,
    ]
    failures = []
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(channel="msedge")
        for test in tests:
            page = browser.new_page()
            page.set_default_timeout(4000)
            try:
                test(page)
                print(f"PASS {test.__name__}")
            except Exception as error:
                failures.append(test.__name__)
                print(f"FAIL {test.__name__}: {error}")
            finally:
                page.close()
        browser.close()
    if failures:
        raise AssertionError("Failed: " + ", ".join(failures))


if __name__ == "__main__":
    main()
