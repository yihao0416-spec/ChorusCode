"""Verify Teams Manager modal layout, independent pane scrolling, and duplicate UX."""

import re
from pathlib import Path

from playwright.sync_api import Page, expect, sync_playwright


ROOT = Path(__file__).resolve().parents[2]


def install_fixture(page: Page) -> None:
    html = (ROOT / "src/AgentCollab.Server/wwwroot/index.html").read_text(encoding="utf-8")
    html = re.sub(r'<script type="module" src="/app\.js"></script>', "", html)
    css = (ROOT / "src/AgentCollab.Server/wwwroot/styles.css").read_text(encoding="utf-8")

    def serve_fixture(route):
        url = route.request.url
        if url == "http://chorus.fixture/":
            route.fulfill(content_type="text/html", body=html)
        elif url == "http://chorus.fixture/styles.css":
            route.fulfill(content_type="text/css", body=css)
        else:
            route.abort()

    page.route("**/*", serve_fixture)
    page.set_viewport_size({"width": 1280, "height": 800})
    page.goto("http://chorus.fixture/", wait_until="domcontentloaded", timeout=15000)

    source = (ROOT / "src/AgentCollab.Server/wwwroot/app.js").read_text(encoding="utf-8")
    source = re.sub(r"\r?\ninit\(\);\s*$", "\n", source, count=1)
    page.add_script_tag(content=source)

    page.evaluate(
        """() => {
          if (!crypto.randomUUID) {
            let id = 0;
            Object.defineProperty(crypto, 'randomUUID', { value: () => `fixture-${++id}` });
          }
          window.EventSource = class { addEventListener() {} close() {} };
          state.agents = [
            { id: 'agy', name: 'Antigravity (AGY)', handle: 'agy', installed: true,
              enabled: true, color: '#6366f1', defaultModel: 'gemini-4',
              availableModels: [{ id: 'gemini-4', label: 'Gemini 4 Neon (High)' }] },
            { id: 'codex', name: 'Codex CLI', handle: 'codex', installed: true,
              enabled: true, color: '#10b981', defaultModel: 'gpt-6',
              availableModels: [{ id: 'gpt-6', label: 'GPT-6' }] }
          ];
          state.settings.defaultWorkspace = 'C:/fixture';
          state.heroWorkspace = 'C:/fixture';

          const fiveRoles = [
            { roleTitle: '主持分工', handle: 'lead', agentId: 'agy', modelOverride: 'gemini-4',
              rolePrompt: '负责需求拆解与技术协调', isModerator: true },
            { roleTitle: '架构调研', handle: 'architect', agentId: 'codex', modelOverride: 'gpt-6',
              rolePrompt: '通读代码库并输出实现方案', isModerator: false },
            { roleTitle: '代码实现', handle: 'coder', agentId: 'codex', modelOverride: 'gpt-6',
              rolePrompt: '负责具体功能开发与重构', isModerator: false },
            { roleTitle: '代码审查', handle: 'reviewer', agentId: 'agy', modelOverride: 'gemini-4',
              rolePrompt: '审查边界条件与并发安全', isModerator: false },
            { roleTitle: '测试验证', handle: 'tester', agentId: 'codex', modelOverride: 'gpt-6',
              rolePrompt: '编写并执行回归测试', isModerator: false }
          ];

          const fullStackRoles = [
            fiveRoles[0], fiveRoles[1],
            { ...fiveRoles[2], handle: 'frontend', roleTitle: '前端开发', rolePrompt: '负责界面、交互和视觉设计' },
            { ...fiveRoles[2], handle: 'backend', roleTitle: '后端开发', rolePrompt: '负责业务逻辑、数据与接口' },
            fiveRoles[3], { ...fiveRoles[4], handle: 'qa' }
          ];

          window.fixturePresets = [
            {
              id: 'team_moderator_core',
              name: '敏捷交付团队（主持人调度）',
              description: '3人精简闭环：主持分工 -> 专人写代码 -> 专人审查与验证，适合全自动接力交付。',
              groupMode: 'moderator',
              maxAutoHops: 5,
              useWorktree: false,
              isBuiltIn: true,
              isOverridden: true,
              isCustom: false,
              roles: fiveRoles.slice(0, 3)
            },
            {
              id: 'team_mention_full',
              name: '全栈研发团队',
              description: '前端与后端分工开发，架构、审查和测试按任务参与。',
              groupMode: 'moderator',
              maxAutoHops: 3,
              useWorktree: false,
              isBuiltIn: true,
              isOverridden: true,
              isCustom: false,
              roles: fullStackRoles
            },
            {
              id: 'pre_custom_1',
              name: '全栈研发团队（主持人调度）',
              description: '5人全角色阵容：主持人自动推进各阶段开发与验证任务。',
              groupMode: 'moderator',
              maxAutoHops: 3,
              useWorktree: false,
              isBuiltIn: false,
              isCustom: true,
              roles: fiveRoles
            },
            {
              id: 'pre_custom_2',
              name: '快速缺陷排查双人组',
              description: '定位复现 + 最小化补丁修复，适合线上紧急回归问题。',
              groupMode: 'round-robin',
              maxAutoHops: 2,
              useWorktree: true,
              isBuiltIn: false,
              isCustom: true,
              roles: fiveRoles.slice(0, 2)
            },
            {
              id: 'pre_custom_3',
              name: '并发与安全专项审计小组',
              description: '专项检查竞态条件、权限校验与边界输入处理。',
              groupMode: 'broadcast',
              maxAutoHops: 1,
              useWorktree: false,
              isBuiltIn: false,
              isCustom: true,
              roles: fiveRoles.slice(0, 4)
            }
          ];

          window.fixtureCalls = [];
          let nextCustomIdx = 10;
          api = async (url, options = {}) => {
            const method = (options.method || 'GET').toUpperCase();
            const body = options.body ? JSON.parse(options.body) : null;
            window.fixtureCalls.push({ url, method, body });

            if (url === '/api/presets' && method === 'GET') {
              return JSON.parse(JSON.stringify(window.fixturePresets));
            }
            if (url === '/api/presets' && method === 'POST') {
              const created = {
                id: `pre_copy_${++nextCustomIdx}`,
                name: body.name,
                description: body.description || '',
                groupMode: body.groupMode || 'mention',
                maxAutoHops: body.maxAutoHops ?? 3,
                useWorktree: !!body.useWorktree,
                isBuiltIn: false,
                isCustom: true,
                roles: body.roles || []
              };
              window.fixturePresets.push(created);
              return JSON.parse(JSON.stringify(created));
            }
            if (url.startsWith('/api/presets/') && method === 'PUT') {
              const id = decodeURIComponent(url.slice('/api/presets/'.length));
              const idx = window.fixturePresets.findIndex((p) => p.id === id);
              if (idx >= 0) {
                window.fixturePresets[idx] = {
                  ...window.fixturePresets[idx],
                  name: body.name,
                  description: body.description || '',
                  groupMode: body.groupMode,
                  maxAutoHops: body.maxAutoHops,
                  useWorktree: !!body.useWorktree,
                  isOverridden: !!window.fixturePresets[idx].isBuiltIn,
                  roles: body.roles || []
                };
                return JSON.parse(JSON.stringify(window.fixturePresets[idx]));
              }
            }
            if (url.startsWith('/api/presets/') && method === 'DELETE') {
              const id = decodeURIComponent(url.slice('/api/presets/'.length));
              window.fixturePresets = window.fixturePresets.filter((p) => p.id !== id);
              return null;
            }
            return {};
          };
          bindEvents();
        }"""
    )


def verify_teams_modal_layout_and_scroll(page: Page) -> None:
    install_fixture(page)
    page.evaluate("openTeamsModal('team_mention_full')")
    expect(page.locator("#modalTeams")).to_be_visible()

    metrics = page.evaluate(
        """() => {
          const card = document.querySelector('#modalTeams .modal-card').getBoundingClientRect();
          const listPane = document.querySelector('#modalTeams .teams-list-pane').getBoundingClientRect();
          const list = document.getElementById('teamsManagerList').getBoundingClientRect();
          const saveBtn = document.getElementById('btnSaveTeam').getBoundingClientRect();
          const resetBtn = document.getElementById('btnResetTeamForm').getBoundingClientRect();
          const badges = [...document.querySelectorAll('#teamsManagerList .recipe-cat-badge')]
            .map(el => ({ text: el.textContent, height: el.getBoundingClientRect().height }));
          return { card, listPane, list, saveBtn, resetBtn, badges };
        }"""
    )

    assert metrics["list"]["height"] > 460, f"Expected list height > 460, got {metrics['list']['height']}"
    assert abs(metrics["listPane"]["bottom"] - metrics["list"]["bottom"]) <= 24, metrics
    for badge in metrics["badges"]:
        assert badge["height"] <= 26, f"Badge wrapped onto multiple lines: {badge}"

    assert metrics["saveBtn"]["bottom"] <= metrics["card"]["bottom"], metrics
    assert metrics["resetBtn"]["bottom"] <= metrics["card"]["bottom"], metrics

    # Scroll the right editor independently and confirm left list does not move
    list_top_before = page.locator("#teamsManagerList").bounding_box()["y"]
    page.evaluate("document.getElementById('teamEditorScroll').scrollTop = 300")
    scroll_top = page.evaluate("document.getElementById('teamEditorScroll').scrollTop")
    list_top_after = page.locator("#teamsManagerList").bounding_box()["y"]
    assert scroll_top > 0, "Expected #teamEditorScroll to scroll independently"
    assert abs(list_top_before - list_top_after) < 1, "Left list moved when scrolling right pane"


def verify_full_stack_draft_mode(page: Page) -> None:
    install_fixture(page)
    page.evaluate("async () => { await loadPresets(); renderHeroState(); }")
    page.locator('[data-hero-team="team_mention_full"]').click()
    composer = page.locator("#composerInput")
    composer.fill("先检查一下页面布局")
    picker = page.locator("#groupRoomBanner").get_by_role("button", name="群聊协作模式，主持人调度")
    expect(picker).to_be_visible()
    picker.focus()
    page.keyboard.press("ArrowDown")
    page.get_by_role("option", name="@点名协作", exact=True).click()
    expect(page.locator("#groupModeSelect")).to_have_value("mention")
    expect(composer).to_have_value("先检查一下页面布局")
    assert page.evaluate("state.draftRoom.groupMode") == "mention"
    assert page.evaluate("state.presets.find(t => t.id === 'team_mention_full').groupMode") == "moderator"
    assert {"frontend", "backend"} <= set(page.evaluate("state.draftRoom.members.map(m => m.memberHandle)"))


def verify_duplicate_team_ux(page: Page) -> None:
    install_fixture(page)
    page.evaluate("openTeamsModal('team_moderator_core')")
    expect(page.locator("#modalTeams")).to_be_visible()

    page.evaluate(
        """() => {
          window.__confirmCount = 0;
          window.confirm = () => { window.__confirmCount++; return true; };
        }"""
    )

    # 1. Click 复制 on built-in team
    page.locator('[data-team-clone="team_moderator_core"]').click()

    expected_copy_name = "敏捷交付团队（主持人调度） (副本)"
    expect(page.locator("#teamEditName")).to_have_value(expected_copy_name)

    post_calls = page.evaluate("window.fixtureCalls.filter(c => c.url === '/api/presets' && c.method === 'POST')")
    assert len(post_calls) == 1, post_calls
    assert post_calls[0]["body"]["name"] == expected_copy_name
    assert len(post_calls[0]["body"]["roles"]) == 3

    new_id = page.evaluate("state.editingTeamId")
    assert new_id and new_id.startswith("pre_copy_"), new_id
    assert page.evaluate("state.teamEditorDirty") is False

    active_card = page.locator(f'#teamsManagerList [data-team-select="{new_id}"]')
    expect(active_card).to_have_class(re.compile(r"\bactive\b"))
    expect(active_card).to_contain_text(expected_copy_name)

    focus_info = page.evaluate(
        """() => {
          const el = document.getElementById('teamEditName');
          return {
            isFocused: document.activeElement === el,
            selectedText: el.value.slice(el.selectionStart, el.selectionEnd),
            toast: document.getElementById('toastHost')?.textContent || ''
          };
        }"""
    )
    assert focus_info["isFocused"] is True, focus_info
    assert focus_info["selectedText"] == expected_copy_name, focus_info
    assert "已复制为新团队" in focus_info["toast"], focus_info

    # 2. Clicking another card immediately after duplicate should not trigger confirm()
    page.locator('#teamsManagerList [data-team-select="team_mention_full"]').click()
    assert page.evaluate("window.__confirmCount") == 0
    expect(page.locator("#teamEditName")).to_have_value("全栈研发团队")

    # 3. Duplicating the "(副本)" card should produce "(副本 2)" without stacking "(副本) (副本)"
    page.locator(f'[data-team-clone="{new_id}"]').click()
    expected_second_name = "敏捷交付团队（主持人调度） (副本 2)"
    expect(page.locator("#teamEditName")).to_have_value(expected_second_name)

    # 4. Edit name -> dirty indicator & enabled reset -> Save -> clean state & '保存团队'
    page.locator("#teamEditName").fill("我的定制交付团队")
    assert page.evaluate("state.teamEditorDirty") is True
    expect(page.locator("#teamEditorStatus")).to_be_visible()
    expect(page.locator("#teamEditorStatus")).to_have_text("有未保存修改")
    expect(page.locator("#btnResetTeamForm")).to_be_enabled()

    page.locator("#btnSaveTeam").click()
    expect(page.locator("#teamEditorStatus")).to_be_hidden()
    expect(page.locator("#btnSaveTeam")).to_have_text("保存团队")
    assert page.evaluate("state.teamEditorDirty") is False
    put_calls = page.evaluate("window.fixtureCalls.filter(c => c.method === 'PUT')")
    assert len(put_calls) == 1 and put_calls[0]["body"]["name"] == "我的定制交付团队", put_calls

    # 5. Dirty guard: cancelling confirm() prevents duplicate POST
    page.locator("#teamEditDesc").fill("未保存的新描述")
    assert page.evaluate("state.teamEditorDirty") is True
    page.evaluate("window.confirm = () => false")
    post_count_before = page.evaluate("window.fixtureCalls.filter(c => c.url === '/api/presets' && c.method === 'POST').length")
    page.locator('[data-team-clone="team_mention_full"]').click()
    post_count_after = page.evaluate("window.fixtureCalls.filter(c => c.url === '/api/presets' && c.method === 'POST').length")
    assert post_count_after == post_count_before


def main() -> None:
    tests = [verify_teams_modal_layout_and_scroll, verify_full_stack_draft_mode, verify_duplicate_team_ux]
    failures = []
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(channel="msedge")
        for test in tests:
            page = browser.new_page()
            page.set_default_timeout(5000)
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
