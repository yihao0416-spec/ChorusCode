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
    assert corner.inner_text() == "v0.1.54"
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


def install_update_api_stub(page: Page, check: dict, downloading: dict | None = None,
                            ready: dict | None = None, applying: dict | None = None) -> None:
    page.evaluate(
        """(snapshots) => {
          window.updateTestCalls = [];
          window.api = async (path) => {
            window.updateTestCalls.push(path);
            if (path === '/api/update/check') return snapshots.check;
            if (path === '/api/update/download') return snapshots.downloading || snapshots.check;
            if (path === '/api/update/status') return snapshots.ready || snapshots.check;
            if (path === '/api/update/apply') return snapshots.applying || snapshots.check;
            throw new Error(`unexpected api: ${path}`);
          };
        }""",
        {"check": check, "downloading": downloading, "ready": ready, "applying": applying},
    )


def available_update(version: str = "0.4.0") -> dict:
    return {
        "currentVersion": "0.1.54",
        "status": "available",
        "latestVersion": version,
        "releaseNotes": "- test: 内部记录\n- chore: 内部记录\n- feat: 可读的旧版更新",
        "highlights": {
            "purpose": "让更新提醒更清楚。",
            "features": ["启动更新弹窗", "应用内下载"],
            "fixes": ["修复轮询"],
            "improvements": ["整理公告"],
        },
        "releaseUrl": f"https://github.com/yihao0416-spec/ChorusCode/releases/tag/v{version}",
        "canAutoUpdate": True,
        "downloadUrl": f"https://github.com/yihao0416-spec/ChorusCode/releases/download/v{version}/ChorusCode-win-x64.zip",
        "message": f"发现新版本 v{version}",
    }


def verify_startup_update_prompt_actions_and_red_dots(page: Page) -> None:
    install_fixture(page)
    install_update_api_stub(page, available_update())
    page.evaluate("async () => { await checkAppUpdates({ silent: true, allowStartupPrompt: true }); }")

    prompt = page.locator("#modalUpdatePrompt")
    assert prompt.is_visible()
    assert "发现新版本 v0.4.0" in page.locator("#updatePromptTitle").inner_text()
    details = page.locator("#updatePromptDetails")
    assert details.locator('[data-update-section="purpose"]').inner_text().find("让更新提醒更清楚") >= 0
    assert details.locator('[data-update-section="features"]').inner_text().find("启动更新弹窗") >= 0
    assert details.locator('[data-update-section="fixes"]').inner_text().find("修复轮询") >= 0
    assert details.locator('[data-update-section="improvements"]').inner_text().find("整理公告") >= 0
    assert "test:" not in details.inner_text() and "chore:" not in details.inner_text()
    assert page.locator("#btnUpdatePromptPrimary").inner_text() == "立即更新"
    assert page.locator("#btnUpdatePromptLater").is_visible()
    assert page.locator("#btnUpdatePromptSkip").is_visible()
    assert page.locator("#settingsEntryUpdateDot").is_visible()
    assert not page.locator("#settingsAboutDot").evaluate("el => el.hidden")

    # 稍后更新：关闭弹窗，但设置入口和关于页的红点都必须保留。
    page.locator("#btnUpdatePromptLater").click()
    assert prompt.is_hidden()
    assert page.locator("#settingsEntryUpdateDot").is_visible()
    assert page.locator("#btnUpdatePill").is_visible()

    page.locator("#btnOpenSettings").click()
    assert page.locator("#modalSettings").is_visible()
    assert page.locator("#settingsAboutDot").is_visible()
    page.locator('.settings-nav-item[data-settings-tab="about"]').click()
    assert page.locator("#settingsTabAbout").evaluate("el => el.classList.contains('active')")
    about_details = page.locator("#updateNotesBox")
    assert about_details.locator('[data-update-section="purpose"]').is_visible()
    assert about_details.locator('[data-update-section="features"]').inner_text().find("应用内下载") >= 0
    assert "test:" not in about_details.inner_text() and "chore:" not in about_details.inner_text()
    assert page.locator("#settingsAboutDot").is_visible()

    page.locator("#modalSettings [data-close]").first.click()
    assert page.locator("#modalSettings").is_hidden()
    # 同一次启动中后续的静默检查不应再次弹窗打扰。
    page.evaluate("async () => { await checkAppUpdates({ silent: true, allowStartupPrompt: true }); }")
    assert prompt.is_hidden()
    assert page.locator("#settingsEntryUpdateDot").is_visible()


def verify_startup_check_retries_prompt_after_error(page: Page) -> None:
    install_fixture(page)
    failed = {**available_update(), "status": "error", "error": "检查更新失败：网络不可用"}
    install_update_api_stub(page, failed)
    page.evaluate("async () => { await checkAppUpdates({ silent: true, allowStartupPrompt: true }); }")
    assert page.locator("#modalUpdatePrompt").is_hidden()

    install_update_api_stub(page, available_update())
    page.evaluate("async () => { await checkAppUpdates({ silent: true, allowStartupPrompt: true }); }")
    assert page.locator("#modalUpdatePrompt").is_visible()
    assert "发现新版本 v0.4.0" in page.locator("#updatePromptTitle").inner_text()


def verify_skip_version_is_scoped_and_persisted(page: Page) -> None:
    install_fixture(page)
    install_update_api_stub(page, available_update())
    page.evaluate("async () => { await checkAppUpdates({ silent: true, allowStartupPrompt: true }); }")
    assert page.locator("#modalUpdatePrompt").is_visible()

    page.locator("#btnUpdatePromptSkip").click()
    assert page.locator("#modalUpdatePrompt").is_hidden()
    assert page.evaluate("() => localStorage.getItem('ac_update_skipped_version')") == "0.4.0"
    assert page.locator("#settingsEntryUpdateDot").is_hidden()
    assert page.locator("#settingsAboutDot").evaluate("el => el.hidden")
    assert page.locator("#btnUpdatePill").is_hidden()

    # 新开的窗口共用 localStorage，相当于下次启动；被跳过的版本不再弹窗或亮红点。
    same_version_page = page.context.new_page()
    same_version_page.set_default_timeout(4000)
    try:
        install_fixture(same_version_page)
        install_update_api_stub(same_version_page, available_update())
        same_version_page.evaluate("async () => { await checkAppUpdates({ silent: true, allowStartupPrompt: true }); }")
        assert same_version_page.locator("#modalUpdatePrompt").is_hidden()
        assert same_version_page.locator("#settingsEntryUpdateDot").is_hidden()
    finally:
        same_version_page.close()

    newer_version_page = page.context.new_page()
    newer_version_page.set_default_timeout(4000)
    try:
        install_fixture(newer_version_page)
        install_update_api_stub(newer_version_page, available_update("0.5.0"))
        newer_version_page.evaluate("async () => { await checkAppUpdates({ silent: true, allowStartupPrompt: true }); }")
        assert newer_version_page.locator("#modalUpdatePrompt").is_visible()
        assert "v0.5.0" in newer_version_page.locator("#updatePromptTitle").inner_text()
        assert newer_version_page.locator("#settingsEntryUpdateDot").is_visible()
    finally:
        newer_version_page.close()


def verify_prompt_downloads_and_installs_in_app(page: Page) -> None:
    install_fixture(page)
    available = available_update()
    downloading = {
        **available, "status": "downloading", "downloadedBytes": 52428800,
        "totalBytes": 104857600, "percent": 50,
    }
    ready = {
        **available, "status": "ready", "downloadedBytes": 104857600,
        "totalBytes": 104857600, "percent": 100, "verifiedSha256": "abcdef1234567890",
    }
    applying = {**available, "status": "applying"}
    install_update_api_stub(page, available, downloading, ready, applying)
    page.evaluate("async () => { await checkAppUpdates({ silent: true, allowStartupPrompt: true }); }")

    primary = page.locator("#btnUpdatePromptPrimary")
    primary.click()
    page.wait_for_function(
        "() => window.updateTestCalls.filter(path => path === '/api/update/download').length === 1"
    )
    page.wait_for_function(
        "() => document.getElementById('btnUpdatePromptPrimary').textContent === '立即安装并重启'"
    )
    assert page.locator("#updatePromptProgressWrap").is_visible()
    assert "校验通过" in page.locator("#updatePromptProgressText").inner_text()
    assert "abcdef123456" in page.locator("#updatePromptProgressText").inner_text()
    assert not page.locator("#btnUpdatePromptPrimary").is_disabled()

    page.evaluate("""() => {
        const api = window.api;
        window.api = async (path, opts) => {
            if (path === '/api/update/apply') await new Promise(resolve => window.resumeInstall = resolve);
            return api(path, opts);
        };
    }""")
    primary.click()
    primary.click()
    page.evaluate("window.resumeInstall()")
    page.wait_for_function(
        "() => window.updateTestCalls.filter(path => path === '/api/update/apply').length === 1"
    )
    page.wait_for_function(
        "() => document.getElementById('btnUpdatePromptPrimary').textContent === '正在安装并重启…'"
    )
    assert page.locator("#modalUpdatePrompt").is_visible()
    page.evaluate("""() => {
        window.api = async () => ({ ...state.updateState, status:'error', error:'安装未完成' });
    }""")
    page.wait_for_function("() => state.updateState.status === 'error'", timeout=5000)
    assert not primary.is_disabled()
    assert "安装未完成" in page.locator("#updatePromptSub").inner_text()


def verify_permission_popover_only_controls_permissions(page: Page) -> None:
    install_fixture(page)
    captured = []

    def handle_api(route):
        req = route.request
        if req.url.endswith("/api/settings") and req.method == "PATCH":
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
    assert captured == [{"permissionPolicy": "safe"}], captured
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
        verify_startup_update_prompt_actions_and_red_dots,
        verify_startup_check_retries_prompt_after_error,
        verify_skip_version_is_scoped_and_persisted,
        verify_prompt_downloads_and_installs_in_app,
        verify_permission_popover_only_controls_permissions,
    ]
    failures = []
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(channel="msedge")
        for test in tests:
            context = browser.new_context()
            context.set_default_timeout(4000)
            try:
                test(context.new_page())
                print(f"PASS {test.__name__}")
            except Exception as error:
                failures.append(test.__name__)
                print(f"FAIL {test.__name__}: {error}")
            finally:
                context.close()
        browser.close()
    if failures:
        raise AssertionError("Failed: " + ", ".join(failures))


if __name__ == "__main__":
    main()
