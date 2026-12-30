"""Exercise team role identity in an isolated DOM without a server."""

import re
from pathlib import Path

from playwright.sync_api import Page, sync_playwright
from module_fixture import install_module


ROOT = Path(__file__).resolve().parents[2]


def load_ui(page: Page) -> None:
    html = (ROOT / "src/AgentCollab.Server/wwwroot/index.html").read_text(encoding="utf-8")
    html = re.sub(r'<script type="module" src="/app\.js"></script>', "", html)
    html = re.sub(r'<link rel="stylesheet" href="/styles\.css" />', "", html)
    def serve_fixture(route):
        if route.request.url == "http://chorus.fixture/":
            route.fulfill(content_type="text/html", body=html)
        else:
            route.abort()
    page.route("**/*", serve_fixture)
    page.goto("http://chorus.fixture/", wait_until="domcontentloaded", timeout=15000)
    install_ui(page)


def install_ui(page: Page) -> None:
    page.evaluate(
        """() => {
          if (!crypto.randomUUID) {
            let id = 0;
            Object.defineProperty(crypto, 'randomUUID', { value: () => `fixture-${++id}` });
          }
        }"""
    )
    install_module(page)
    page.evaluate(
        """() => {
          state.agents = [
            { id: 'ready', name: 'Ready Agent', handle: 'ready', installed: true,
              enabled: true, color: '#111111', availableModels: [] },
            { id: 'offline', name: 'Offline Agent', handle: 'offline', installed: false,
              enabled: true, color: '#222222', defaultModel: 'offline-model',
              availableModels: [{ id: 'offline-model', label: 'Offline model' }] }
          ];
          state.presets = [{
            id: 'mixed-team', name: 'Mixed Team', groupMode: 'mention', maxAutoHops: 3,
            roles: [
              { roleTitle: 'Explicit role', handle: 'explicit', agentId: 'offline',
                modelOverride: 'offline-model', isModerator: true },
              { roleTitle: 'Automatic role', handle: 'automatic', agentId: '',
                modelOverride: '', isModerator: false }
            ]
          }];
          state.settings.defaultWorkspace = 'C:/fixture';
          state.heroWorkspace = 'C:/fixture';
          bindEvents();
        }"""
    )


def verify_editor_preserves_explicit_identity(page: Page) -> None:
    load_ui(page)
    page.evaluate("loadTeamIntoEditor(state.presets[0], false)")
    page.locator("#modalTeams").evaluate("element => { element.hidden = false; }")
    selects = page.locator("#teamMembersEditor [data-slot-agent]")
    assert selects.nth(0).input_value() == "offline"
    assert "不可用" in selects.nth(0).locator("option:checked").inner_text()
    assert selects.nth(1).input_value() == ""
    roles = page.evaluate("collectRoleSlotsFrom(document.getElementById('teamMembersEditor'), 'team')")
    assert [role["agentId"] for role in roles] == ["offline", ""]
    trigger = page.locator("#teamMembersEditor .team-role-slot").nth(0).locator(".cselect-wrap:has([data-slot-agent]) .cselect-trigger")
    assert "不可用" in trigger.inner_text()
    trigger.click()
    page.locator(".cselect-menu [role=option]").filter(has_text="Ready Agent").click()
    assert page.evaluate("collectRoleSlotsFrom(document.getElementById('teamMembersEditor'), 'team')[0].agentId") == "ready"


def verify_team_launch_preserves_explicit_identity(page: Page) -> None:
    load_ui(page)
    page.evaluate("renderHeroState()")
    page.locator('[data-hero-team="mixed-team"]').click()
    members = page.evaluate("state.draftRoom.members.map(m => ({ agentId: m.agentId, agentName: m.agentName, modelOverride: m.modelOverride }))")
    assert members[0] == {"agentId": "offline", "agentName": "Offline Agent", "modelOverride": "offline-model"}
    assert members[1]["agentId"] == "ready"
    member_select = page.locator('[data-draft-agent-idx="0"]')
    assert member_select.input_value() == "offline"
    assert "不可用" in member_select.locator("option:checked").inner_text()

    # A model chosen on a preset must be sent with the edited roles on first launch.
    page.evaluate("""() => {
      state.agents[0].availableModels = [{id: 'override', label: 'Override'}];
      window.api = async () => state.settings;
      document.querySelector('[data-roster-idx="1"]').click();
      document.querySelector('#rosterModelPopover [data-cascade-model="override"]').click();
    }""")
    assert page.evaluate("state.draftRoom.members[1].modelOverride") == "override"
    assert page.evaluate("state.draftRoom.customized")


def verify_create_flow_preserves_explicit_metadata(page: Page) -> None:
    load_ui(page)
    page.evaluate("openCreateModal('group'); applyTeamPreset('mixed-team')")
    page.locator("#btnConfirmCreate").click()
    member = page.evaluate("state.draftRoom.members[0]")
    assert member["agentId"] == "offline"
    assert member["agentName"] == "Offline Agent"
    assert member["agentHandle"] == "offline"
    assert member["modelOverride"] == "offline-model"


def verify_last_persisted_member_cannot_be_removed(page: Page) -> None:
    load_ui(page)
    page.evaluate(
        """() => {
          state.activeId = 'room';
          state.draftRoom = null;
          state.detail = {
            conversation: { id: 'room', kind: 'group', title: 'Room', groupMode: 'mention', maxAutoHops: 3 },
            members: [{ id: 'member-1', agentId: 'ready', agentName: 'Ready Agent',
              agentHandle: 'ready', effectiveName: 'Ready Agent', effectiveHandle: 'ready' }]
          };
          renderMembersPane();
        }"""
    )
    remove = page.locator('[data-remove-member="member-1"]')
    assert remove.is_disabled()
    assert "至少" in remove.get_attribute("title")


def verify_dirty_member_fields_survive_redraw_and_save(page: Page) -> None:
    load_ui(page)
    page_errors = []
    page.on("pageerror", lambda error: page_errors.append(str(error)))
    page.evaluate(
        """() => {
          state.activeId = 'room';
          window.savedFields = {};
          window.nameSaveRequested = false;
          const nameSaveGate = new Promise(resolve => { window.releaseNameSave = resolve; });
          api = async (url, options) => {
            const prefix = '/api/conversations/room/members/';
            if (!url.startsWith(prefix)) return null;
            const id = url.slice(prefix.length);
            const body = JSON.parse(options.body);
            if (Object.hasOwn(body, 'displayName')) {
              window.nameSaveRequested = true;
              await nameSaveGate;
            }
            Object.assign(state.detail.members.find(member => member.id === id), body);
            Object.assign(savedFields, body);
            return state.detail.members;
          };
          state.detail = {
            conversation: { id: 'room', kind: 'group', title: 'Room', groupMode: 'mention', maxAutoHops: 3 },
            messages: [], tasks: [], checkpoints: [], pendingApprovals: [], running: false,
            members: [{ id: 'member-1', agentId: 'ready', agentName: 'Ready Agent',
              agentHandle: 'ready', effectiveName: 'old', effectiveHandle: 'ready', displayName: 'old', rolePrompt: 'old role' }]
          };
          renderMembersPane();
        }"""
    )
    page.evaluate(
        """() => {
          state.detail.members[0].displayName = 'server name';
          state.detail.members[0].rolePrompt = 'server role';
          renderMembersPane();
        }"""
    )
    assert page.locator('[data-name-member="member-1"]').input_value() == "server name"
    assert page.locator('[data-role-member="member-1"]').input_value() == "server role"
    name = page.locator('[data-name-member="member-1"]')
    role = page.locator('[data-role-member="member-1"]')
    name.fill("unsaved")
    name.evaluate("element => element.setSelectionRange(2, 5, 'backward')")
    page.evaluate("state.detail.members[0].displayName = 'other server name'; renderMembersPane()")
    assert name.input_value() == "unsaved"
    assert name.evaluate("element => element === document.activeElement")
    assert name.evaluate("element => [element.selectionStart, element.selectionEnd, element.selectionDirection]") == [2, 5, "backward"]

    # Blur the dirty name into a clean role editor, then hold its PATCH response.
    role.focus()
    role.evaluate("element => element.setSelectionRange(2, 6, 'backward')")
    page.wait_for_function("nameSaveRequested")
    assert "displayName" not in page.evaluate("savedFields")
    assert page.evaluate("pendingMemberFields.has('room:member-1:name')")
    assert role.input_value() == "server role"
    assert role.evaluate("element => element === document.activeElement")
    assert role.evaluate("element => [element.selectionStart, element.selectionEnd, element.selectionDirection]") == [2, 6, "backward"]

    # The save redraw must restore the currently focused clean role, not the old name draft.
    page.evaluate("releaseNameSave()")
    page.wait_for_function("savedFields.displayName === 'unsaved'")
    page.wait_for_function("!pendingMemberFields.has('room:member-1:name')")
    assert name.input_value() == "unsaved"
    assert role.input_value() == "server role"
    assert role.evaluate("element => element === document.activeElement")
    assert role.evaluate("element => [element.selectionStart, element.selectionEnd, element.selectionDirection]") == [2, 6, "backward"]

    # Role prompts use the same dirty-value, focus and selection preservation path.
    role.fill("unsaved role")
    role.evaluate("element => element.setSelectionRange(1, 3, 'backward')")
    page.evaluate("state.detail.members[0].rolePrompt = 'other server role'; renderMembersPane()")
    assert role.input_value() == "unsaved role"
    assert role.evaluate("element => element === document.activeElement")
    assert role.evaluate("element => [element.selectionStart, element.selectionEnd, element.selectionDirection]") == [1, 3, "backward"]
    role.evaluate("element => element.blur()")
    page.wait_for_function("savedFields.rolePrompt === 'unsaved role'")
    assert page.evaluate("pendingMemberFields.size") == 0
    page.evaluate("renderMembersPane()")
    assert role.input_value() == "unsaved role"
    assert page_errors == []


def verify_edit_resend_preserves_existing_draft(page: Page) -> None:
    load_ui(page)
    install_message_fixture(page)
    page.locator("#composerInput").fill("existing draft")
    page.locator('[data-edit-resend="1"]').click()
    assert page.locator("#composerInput").input_value() == "existing draft\n\ncopy me"


def verify_file_choice_preserves_surrounding_whitespace(page: Page) -> None:
    load_ui(page)
    page.evaluate(
        """() => {
          const textarea = document.getElementById('heroInput');
          textarea.value = 'hello @doc';
          textarea.setSelectionRange(10, 10);
          state.pendingFiles = [];
          applyPopupChoice(textarea, document.getElementById('heroMentionPopup'), {
            open: true, startIndex: 6,
            items: [{ kind: 'file', path: 'docs/note.txt' }]
          }, 0);
        }"""
    )
    assert page.locator("#heroInput").input_value() == "hello "
    assert page.evaluate("state.pendingFiles") == ["docs/note.txt"]


def verify_pending_file_search_follows_composer(page: Page) -> None:
    load_ui(page)
    page.evaluate("""() => {
        window.api = path => path.startsWith('/api/workspace/files?')
            ? new Promise(resolve => { window.filesReady = resolve; }) : Promise.resolve({});
    }""")
    field = page.locator('#heroInput')
    popup = page.locator('#heroMentionPopup')
    field.fill('@doc')
    field.press('Escape')
    page.evaluate("filesReady([{relativePath:'docs/old.txt'}])")
    assert popup.is_hidden()
    field.fill('@')
    assert '@ready' in popup.inner_text()
    field.press('ArrowDown')
    page.evaluate("filesReady([{relativePath:'docs/new.txt'}])")
    assert '@all' in popup.locator('.active').inner_text()
    field.press('Tab')
    assert field.input_value() == '@all '
    field.fill('/mo')
    assert '/model' in popup.inner_text()
    field.fill('@rea')
    field.press('Tab')
    page.evaluate("filesReady([{relativePath:'readme.md'}])")
    assert field.input_value() == '@ready ' and popup.is_hidden()


def verify_home_draft_survives_reload(page: Page) -> None:
    load_ui(page)
    page.locator("#heroInput").fill("home draft")
    page.evaluate(
        """() => {
          state.pendingFiles.push('docs/note.txt');
          state.pendingAttachments.push({ id: 'att-1', fileName: 'paste.png',
            localPath: 'C:/fixture/paste.png', url: '/attachments/paste.png', kind: 'image' });
          renderAttachmentStrips();
        }"""
    )
    page.reload(wait_until="domcontentloaded", timeout=15000)
    install_ui(page)
    assert page.locator("#heroInput").input_value() == "home draft"
    assert page.evaluate("state.pendingFiles") == ["docs/note.txt"]
    assert page.evaluate("state.pendingAttachments.map(a => a.id)") == ["att-1"]
    assert page.locator("#heroAttachRow").get_by_text("paste.png").count() == 1


def install_conversation_fixture(page: Page) -> None:
    page.evaluate(
        """() => {
          window.EventSource = class { addEventListener() {} close() {} };
          window.fixtureDetail = {
            conversation: { id: 'room', kind: 'direct', title: 'Room', workspacePath: 'C:/fixture' },
            members: [{ id: 'member-1', agentId: 'ready', agentName: 'Ready Agent',
              agentHandle: 'ready', effectiveName: 'Ready Agent', effectiveHandle: 'ready' }],
            messages: [], tasks: [], checkpoints: [], pendingApprovals: [], running: false
          };
        }"""
    )


def verify_conversation_draft_survives_reload(page: Page) -> None:
    load_ui(page)
    install_conversation_fixture(page)
    page.evaluate("selectConversation('room', false, fixtureDetail)")
    page.locator("#composerInput").fill("room draft")
    page.evaluate(
        """() => {
          state.pendingFiles.push('src/room.txt');
          state.pendingAttachments.push({ id: 'att-room', fileName: 'room.txt',
            localPath: 'C:/fixture/room.txt', url: '/attachments/room.txt', kind: 'file' });
          renderAttachmentStrips();
        }"""
    )
    page.locator("#btnSlashTrigger").click()
    page.locator("#composerInput").press("m")
    page.locator("#composerInput").press("Escape")
    assert page.locator("#composerInput").input_value() == "room draft"
    page.reload(wait_until="domcontentloaded", timeout=15000)
    install_ui(page)
    install_conversation_fixture(page)
    page.evaluate(
        """() => {
          window.EventSource = class { addEventListener() {} close() {} };
          api = async (url) => {
            if (url === '/api/system/info') return { isDesktop: false, version: 'test', userProfileDir: '' };
            if (url === '/api/settings') return { ...state.settings };
            if (url === '/api/agents') return state.agents;
            if (url === '/api/presets') return [];
            if (url === '/api/conversations') return [{ conversation: fixtureDetail.conversation, members: fixtureDetail.members }];
            if (url === '/api/conversations/room') return fixtureDetail;
            if (url === '/api/agents/discovery-status') return { pending: [] };
            return null;
          };
        }"""
    )
    page.evaluate("loadStartup(true)")
    assert page.evaluate("state.activeId") == "room"
    assert page.locator("#composerInput").input_value() == "room draft"
    assert page.evaluate("state.pendingFiles") == ["src/room.txt"]
    assert page.evaluate("state.pendingAttachments.map(a => a.id)") == ["att-room"]
    assert page.locator("#heroView").is_hidden()


def verify_legacy_and_inactive_drafts(page: Page) -> None:
    load_ui(page)
    page.evaluate("""() => {
        const draft = text => ({ text, files: ['test.txt'], attachments: [] });
        window.addEventListener('pagehide', () => sessionStorage.setItem('choruscode:composer-drafts:v1', JSON.stringify({
            version: 1, composerKey: 'room-a',
            drafts: { 'room-a': draft('old A'), 'room-b': draft('old B') }
        })), {once: true});
    }""")
    for text in ['old A', 'new A']:
        page.reload(wait_until="domcontentloaded", timeout=15000)
        install_ui(page)
        page.evaluate("switchComposer('room-a')")
        assert page.locator("#composerInput").input_value() == text
        page.evaluate("document.getElementById('composerInput').value = 'new A'; persistComposerSession()")
        page.evaluate("switchComposer('room-b')")
        assert page.locator("#composerInput").input_value() == "old B"
        assert page.evaluate("state.pendingFiles") == ["test.txt"]


def verify_altgr_does_not_trigger_global_shortcuts(page: Page) -> None:
    load_ui(page)
    composer = page.locator("#heroInput")
    composer.focus()
    for key, shift in (("k", False), (",", False), ("f", True)):
        accepted = composer.evaluate(
            """(element, { key, shift }) => element.dispatchEvent(new KeyboardEvent('keydown', {
              key, ctrlKey: true, altKey: true, shiftKey: shift, bubbles: true, cancelable: true
            }))""",
            {"key": key, "shift": shift},
        )
        assert accepted
        assert page.evaluate("document.activeElement.id") == "heroInput"
        assert page.locator("#modalSettings").is_hidden()
        assert page.locator("#modalSearch").is_hidden()
    composer.evaluate("element => element.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true, cancelable: true }))")
    assert page.evaluate("document.activeElement.id") == "convSearchInput"


def install_message_fixture(page: Page) -> None:
    page.evaluate(
        """() => {
          state.activeId = 'room';
          state.draftRoom = null;
          state.detail = {
            conversation: { id: 'room', kind: 'direct', title: 'Room' }, members: [], checkpoints: [],
            messages: [{ id: 1, senderType: 'user', senderName: 'User', content: 'copy me', status: 'completed' }]
          };
          document.getElementById('timeline').innerHTML = renderMessageCard(state.detail.messages[0]);
          document.getElementById('heroView').hidden = true;
          document.getElementById('timelineWrap').hidden = false;
        }"""
    )


def verify_clipboard_fallback_restores_focus(page: Page) -> None:
    load_ui(page)
    install_message_fixture(page)
    page.evaluate(
        """() => {
          Object.defineProperty(navigator, 'clipboard', { configurable: true, value: undefined });
          document.execCommand = command => {
            window.fixtureCopiedText = document.activeElement.value;
            return command === 'copy';
          };
        }"""
    )
    button = page.locator('[data-copy-msg="1"]')
    button.hover()
    button.click()
    page.wait_for_function("window.fixtureCopiedText === 'copy me'")
    assert button.evaluate("element => element === document.activeElement")
    assert page.locator("#toastHost").get_by_text("已复制消息文本").count() == 1


def verify_clipboard_failure_is_reported(page: Page) -> None:
    load_ui(page)
    install_message_fixture(page)
    page.evaluate(
        """() => {
          Object.defineProperty(navigator, 'clipboard', { configurable: true,
            value: { writeText: () => Promise.reject(new Error('denied')) } });
          document.execCommand = () => false;
        }"""
    )
    button = page.locator('[data-copy-msg="1"]')
    button.hover()
    button.click()
    page.wait_for_function("document.getElementById('toastHost').textContent.includes('复制失败')")
    assert page.locator("#toastHost").get_by_text("已复制消息文本").count() == 0


def verify_older_messages_start_at_page_top(page: Page) -> None:
    load_ui(page)
    page.add_style_tag(content="#timeline { height: 160px; overflow-y: auto; flex: none; } .msg-card { min-height: 80px; }")
    page.evaluate(
        """() => {
          state.activeId = 'room';
          state.detail = {
            conversation: { id: 'room', kind: 'direct' }, members: [], checkpoints: [], hasOlder: true, hasNewer: false,
            messages: Array.from({ length: 12 }, (_, i) => ({ id: 100 + i, senderType: 'user', content: `message ${100 + i}` }))
          };
          renderTimeline();
          document.getElementById('heroView').hidden = true;
          document.getElementById('timelineWrap').hidden = false;
          document.getElementById('timeline').scrollTop = 160;
          api = async () => ({
            messages: Array.from({ length: 10 }, (_, i) => ({ id: 90 + i, senderType: 'user', content: `message ${90 + i}` })),
            checkpoints: [], hasOlder: false, hasNewer: true
          });
        }"""
    )
    page.evaluate("async () => { await loadMessagePage('before', 100); }")
    assert page.locator("#timeline").evaluate("element => element.scrollTop") == 0
    assert page.locator('[data-msg-id="90"]').is_visible()
    assert page.locator('[data-history="after"]').count() == 1


def verify_replaced_install_retains_cancel_control(page: Page) -> None:
    load_ui(page)
    page.evaluate(
        """() => {
          fetch = (_url, { signal }) => new Promise((_resolve, reject) => {
            signal.addEventListener('abort', () => reject(new DOMException('aborted', 'AbortError')));
          });
          window.firstInstall = runCliInstallStream('ready', true);
          window.secondInstall = runCliInstallStream('offline', false);
        }"""
    )
    page.evaluate("firstInstall")
    assert page.evaluate("state.installAbortCtrl !== null")
    assert page.locator("#btnCancelInstall").evaluate("element => !element.hidden")
    page.evaluate("state.installAbortCtrl.abort(); secondInstall")
    assert page.evaluate("state.installAbortCtrl === null")


def verify_drag_double_click_ignores_interactive_roles(page: Page) -> None:
    load_ui(page)
    page.evaluate(
        """() => {
          window.desktopMessages = [];
          window.chrome = { webview: { postMessage: message => desktopMessages.push(message) } };
          const action = document.createElement('div');
          action.id = 'fixtureHeaderAction';
          action.setAttribute('role', 'button');
          action.tabIndex = 0;
          action.textContent = 'Interactive header action';
          document.querySelector('.sidebar-brand').appendChild(action);
        }"""
    )
    page.locator("#fixtureHeaderAction").dblclick()
    assert page.evaluate("desktopMessages.filter(message => message.type === 'window-toggle-max')") == []
    page.locator(".sidebar-brand").dblclick(position={"x": 200, "y": 10})
    assert page.evaluate("desktopMessages.some(message => message.type === 'window-toggle-max')")


def verify_modal_contains_dynamic_tab_focus(page: Page) -> None:
    load_ui(page)
    page.evaluate(
        """() => {
          window.backgroundFocusAttempts = [];
          document.addEventListener('focusin', event => {
            const modal = document.getElementById('modalSettings');
            if (!modal.hidden && !modal.contains(event.target)) {
              backgroundFocusAttempts.push(event.target.id || event.target.tagName);
            }
          });
        }"""
    )
    install_modal_focus(page)
    page.evaluate("document.getElementById('modalSettings').hidden = false")
    page.wait_for_function("document.getElementById('modalSettings').contains(document.activeElement)")
    assert page.locator("#appShell").evaluate("element => element.inert && element.getAttribute('aria-hidden') === 'true'")
    last = page.locator("#modalSettings button:not([disabled])").last
    last.focus()
    last.evaluate("element => { element.disabled = true; }")
    page.keyboard.press("Tab")
    assert page.evaluate("backgroundFocusAttempts") == []
    assert page.evaluate("document.getElementById('modalSettings').contains(document.activeElement)")


def verify_escape_closes_most_recent_modal(page: Page) -> None:
    load_ui(page)
    page.evaluate("window.escapeDiagnosis = []; document.addEventListener('focusin', event => escapeDiagnosis.push(event.target.tagName));")
    install_modal_focus(page)
    page.evaluate(
        """() => {
          initCustomSelects();
          document.getElementById('modalSettings').hidden = false;
        }"""
    )
    page.wait_for_timeout(0)
    page.evaluate("document.getElementById('modalCreate').hidden = false")
    page.wait_for_timeout(0)
    page.locator(".cselect-wrap:has(#createGroupMode) .cselect-trigger").click()
    assert page.locator(".cselect-menu").evaluate("element => !element.inert && element.contains(document.activeElement)")
    page.keyboard.press("Escape")
    assert page.locator("#modalCreate").is_visible()
    page.keyboard.press("Escape")
    page.wait_for_timeout(0)
    assert page.locator("#modalCreate").is_hidden()
    assert page.locator("#modalSettings").is_visible()


def install_modal_focus(page: Page) -> None:
    page.evaluate("bindModalFocus()")


def main() -> None:
    tests = [
        verify_editor_preserves_explicit_identity,
        verify_team_launch_preserves_explicit_identity,
        verify_create_flow_preserves_explicit_metadata,
        verify_last_persisted_member_cannot_be_removed,
        verify_dirty_member_fields_survive_redraw_and_save,
        verify_edit_resend_preserves_existing_draft,
        verify_file_choice_preserves_surrounding_whitespace,
        verify_pending_file_search_follows_composer,
        verify_home_draft_survives_reload,
        verify_conversation_draft_survives_reload,
        verify_legacy_and_inactive_drafts,
        verify_altgr_does_not_trigger_global_shortcuts,
        verify_clipboard_fallback_restores_focus,
        verify_clipboard_failure_is_reported,
        verify_older_messages_start_at_page_top,
        verify_replaced_install_retains_cancel_control,
        verify_drag_double_click_ignores_interactive_roles,
        verify_modal_contains_dynamic_tab_focus,
        verify_escape_closes_most_recent_modal,
    ]
    failures = []
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(channel="msedge")
        for test in tests:
            page = browser.new_page()
            page.set_default_timeout(3000)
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
