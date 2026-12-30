"""Verify Model Providers UI: Option A exclusion, protocol-filtered CLI model pickers, and settings UI."""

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
          state.agents = [
            {
              id: 'codex', name: 'Codex CLI', handle: 'codex', driver: 'Codex',
              installed: true, enabled: true, color: '#4ade80', defaultModel: 'gpt-5',
              cliDefaultModel: 'gpt-5', authStatus: 'logged_in',
              availableModels: [{ id: 'gpt-5', label: 'gpt-5', isCliDefault: true }]
            },
            {
              id: 'claude', name: 'Claude Code', handle: 'claude', driver: 'Claude',
              installed: true, enabled: true, color: '#e08a5e', defaultModel: 'claude-sonnet-4-6',
              cliDefaultModel: 'claude-sonnet-4-6', authStatus: 'logged_in',
              availableModels: [{ id: 'claude-sonnet-4-6', label: 'Claude Sonnet 4.6', isCliDefault: true }]
            },
            {
              id: 'deepseek-harness', name: 'DeepSeek Harness', handle: 'deepseek-harness', driver: 'Acp',
              installed: true, enabled: true, color: '#38bdf8', defaultModel: 'deepseek-chat',
              cliDefaultModel: 'deepseek-chat', authStatus: 'logged_in',
              availableModels: [{ id: 'deepseek-chat', label: 'DeepSeek V3', isCliDefault: true }]
            },
            {
              id: 'gemini', name: 'Gemini CLI', handle: 'gemini', driver: 'StreamJson',
              installed: true, enabled: true, color: '#818cf8', defaultModel: 'gemini-2.5-pro',
              cliDefaultModel: 'gemini-2.5-pro', authStatus: 'logged_in',
              availableModels: [{ id: 'gemini-2.5-pro', label: 'Gemini 2.5 Pro', isCliDefault: true }]
            },
            {
              id: 'copilot', name: 'GitHub Copilot', handle: 'copilot', driver: 'Acp',
              installed: true, enabled: true, color: '#94a3b8', defaultModel: '',
              authStatus: 'logged_in', availableModels: []
            },
            {
              id: 'prov-oai', name: 'OpenAI Relay', handle: 'oai-relay', driver: 'OpenAiCompatible',
              protocol: 'openai-responses', installed: true, enabled: true, color: '#8b5cf6',
              customBaseUrl: 'https://oai.example.com/v1', hasCustomApiKey: true, defaultModel: 'gpt-5.4',
              availableModels: [{ id: 'gpt-5.4', label: 'gpt-5.4' }]
            },
            {
              id: 'prov-ant', name: 'Anthropic Relay', handle: 'ant-relay', driver: 'OpenAiCompatible',
              protocol: 'anthropic-messages', installed: true, enabled: true, color: '#8b5cf6',
              customBaseUrl: 'https://ant.example.com', hasCustomApiKey: true, defaultModel: 'claude-opus-4-6',
              availableModels: [{ id: 'claude-opus-4-6', label: 'claude-opus-4-6' }]
            },
            {
              id: 'prov-gem', name: 'Gemini Relay', handle: 'gem-relay', driver: 'OpenAiCompatible',
              protocol: 'gemini', installed: true, enabled: true, color: '#8b5cf6',
              customBaseUrl: 'https://gem.example.com', hasCustomApiKey: true, defaultModel: 'gemini-3-pro',
              availableModels: [{ id: 'gemini-3-pro', label: 'gemini-3-pro' }]
            },
            {
              id: 'prov-disabled', name: 'Disabled Relay', handle: 'disabled-relay', driver: 'OpenAiCompatible',
              protocol: 'openai-completions', installed: true, enabled: false, color: '#8b5cf6',
              customBaseUrl: 'https://off.example.com/v1', hasCustomApiKey: false, defaultModel: 'off-model',
              availableModels: [{ id: 'off-model', label: 'off-model' }]
            }
          ];
          state.presets = [{
            id: 'legacy-team', name: 'Legacy Relay Team', groupMode: 'moderator', maxAutoHops: 3,
            roles: [
              { roleTitle: '主持', handle: 'lead', agentId: 'prov-oai', modelOverride: '', isModerator: true },
              { roleTitle: '实现', handle: 'coder', agentId: 'codex', modelOverride: 'relay::prov-oai::gpt-5.4', isModerator: false }
            ]
          }];
          state.settings.defaultWorkspace = 'C:/fixture';
          state.heroWorkspace = 'C:/fixture';
          bindEvents();
          renderAgentSelects();
          renderHeroState();
        }"""
    )


def verify_providers_never_appear_as_executable_agents(page: Page) -> None:
    install_fixture(page)
    exec_ids = page.evaluate("getExecutableAgents().map(a => a.id)")
    assert set(exec_ids) == {"codex", "claude", "deepseek-harness", "gemini", "copilot"}, exec_ids

    hero_vals = page.evaluate("[...document.getElementById('heroDirectAgent').options].map(o => o.value)")
    assert "prov-oai" not in hero_vals and "prov-ant" not in hero_vals and "prov-gem" not in hero_vals, hero_vals

    add_vals = page.evaluate("[...document.getElementById('addMemberSelect').options].map(o => o.value)")
    assert "prov-oai" not in add_vals, add_vals

    status_txt = page.locator("#heroReadyStatus").inner_text()
    assert "本地 CLI 5" in status_txt and "模型提供方 3" in status_txt, status_txt

    page.evaluate("openCreateModal('direct')")
    direct_radios = page.evaluate("[...document.querySelectorAll('input[name=\"pickAgent\"]')].map(r => r.value)")
    assert "prov-oai" not in direct_radios, direct_radios


def verify_protocol_filtering_and_optgroup_rendering(page: Page) -> None:
    install_fixture(page)

    def option_values_for(agent_id: str) -> list[str]:
        return page.evaluate(
            f"""() => {{
              const ag = state.agents.find(a => a.id === '{agent_id}');
              const sel = document.createElement('select');
              sel.innerHTML = buildAgentModelOptionsHtml(ag, '', false, '默认模型').html;
              return [...sel.options].map(o => o.value);
            }}"""
        )

    codex_vals = option_values_for("codex")
    assert "relay::prov-oai::gpt-5.4" in codex_vals, codex_vals
    assert "relay::prov-ant::claude-opus-4-6" not in codex_vals, codex_vals
    assert "relay::prov-gem::gemini-3-pro" not in codex_vals, codex_vals
    assert "relay::prov-disabled::off-model" not in codex_vals, codex_vals

    claude_vals = option_values_for("claude")
    assert "relay::prov-ant::claude-opus-4-6" in claude_vals, claude_vals
    assert "relay::prov-oai::gpt-5.4" not in claude_vals, claude_vals
    assert "relay::prov-gem::gemini-3-pro" not in claude_vals, claude_vals

    dsh_vals = option_values_for("deepseek-harness")
    assert "relay::prov-oai::gpt-5.4" in dsh_vals, dsh_vals
    assert "relay::prov-ant::claude-opus-4-6" in dsh_vals, dsh_vals
    assert "relay::prov-gem::gemini-3-pro" not in dsh_vals, dsh_vals

    gemini_vals = option_values_for("gemini")
    assert "relay::prov-gem::gemini-3-pro" in gemini_vals, gemini_vals
    assert "relay::prov-oai::gpt-5.4" not in gemini_vals, gemini_vals

    copilot_vals = option_values_for("copilot")
    assert all(not v.startswith("relay::") for v in copilot_vals), copilot_vals

    # Test cselect group label rendering on create modal's model select
    page.evaluate("openCreateModal('group'); applyTeamPreset('legacy-team')")
    role_select = page.locator("#createMembersPicker .team-role-slot").nth(1).locator('[data-slot-model]')
    assert role_select.input_value() == "relay::prov-oai::gpt-5.4"
    trigger = page.locator("#createMembersPicker .team-role-slot").nth(1).locator(".cselect-wrap:has([data-slot-model]) .cselect-trigger")
    trigger.click()
    labels = page.locator(".cselect-menu .cselect-group-label").all_inner_texts()
    assert any("提供方 · OpenAI Relay" in lbl for lbl in labels), labels
    page.keyboard.press("Escape")


def verify_partial_discovery_keeps_available_agents(page: Page) -> None:
    install_fixture(page)
    for button in ['btnQuickRediscover', 'btnRediscoverAgents']:
        calls, hint, agents = page.evaluate("""async button => {
          const calls = [];
          window.api = async path => {
            calls.push(path);
            if (path === '/api/agents/discovery-status') return {pending:[],error:'one probe failed'};
            return state.agents;
          };
          await document.getElementById(button).onclick();
          return [calls, document.getElementById('probeStatus').textContent, state.agents.length];
        }""", button)
        assert agents > 0 and '失败' in hint, (hint, calls)
        assert calls == ['/api/agents/discover', '/api/agents/discovery-status'], calls


def verify_max_effort_in_model_picker(page: Page) -> None:
    install_fixture(page)
    page.evaluate("""() => {
        state.settings.modelDefaultEfforts = { 'other::model': 'high' };
        window.api = async (path, options) => {
            window.delta = JSON.parse(options.body);
            return { modelDefaultEfforts: { ...state.settings.modelDefaultEfforts, ...delta.modelDefaultEfforts } };
        };
        const provider = state.agents.find(a => a.id === 'prov-ant');
        provider.availableModels[0].supportedEfforts = ['high', 'xhigh'];
        const picker = document.getElementById('heroDirectAgent');
        picker.value = 'claude';
        picker.dispatchEvent(new Event('change'));
        initCustomSelects();
    }""")
    page.locator('.cselect-wrap:has(#heroDirectModel) .cselect-trigger').click()
    page.locator('[data-cascade-model="relay::prov-ant::claude-opus-4-6"]').click()
    levels = page.locator('#modelEffortSubPane [data-pick-effort]').evaluate_all('els => els.map(el => el.dataset.pickEffort)')
    assert levels == ['high', 'xhigh'], levels
    page.locator('[data-cascade-model="claude-sonnet-4-6"]').click()
    page.locator('#modelEffortSubPane [data-pick-effort="max"]').click()
    assert page.evaluate('state.heroDirectEffort') == 'max'
    assert page.evaluate("window.delta") == {'modelDefaultEfforts': {'claude::claude-sonnet-4-6': 'max'}}
    assert page.evaluate("state.settings.modelDefaultEfforts['claude::claude-sonnet-4-6']") == 'max'
    assert page.evaluate("state.settings.modelDefaultEfforts['other::model']") == 'high'


def verify_settings_only_save_user_edits(page: Page) -> None:
    install_fixture(page)
    page.evaluate("""() => {
        window.api = async (path, options) => {
            if (path !== '/api/settings') return {};
            window.patch = JSON.parse(options.body);
            return { ...state.settings, ...patch };
        };
        document.querySelector('#btnOpenSettings').click();
        // A separate save can refresh local settings while the old form is still open.
        state.settings.defaultWorkspace = 'C:/other';
        state.settings.sendOnEnter = false;
        document.querySelector('#settingCompactMessages').checked = true;
        document.querySelector('#btnSaveSettings').click();
    }""")
    page.wait_for_function("document.querySelector('#modalSettings').hidden && !!window.patch")
    assert page.evaluate("window.patch") == {'compactMessages': True}
    assert page.evaluate("state.settings.defaultWorkspace") == 'C:/other'
    assert not page.evaluate("state.settings.sendOnEnter")

    # A reply to a save from a previous opening must not close the new form.
    page.evaluate("""() => {
        window.api = async (path, options) => {
            if (path !== '/api/settings') return {};
            await new Promise(resolve => { window.completeSave = resolve; });
            return { ...state.settings, ...JSON.parse(options.body) };
        };
        document.querySelector('#btnOpenSettings').click();
        document.querySelector('#settingCompactMessages').checked = false;
        document.querySelector('#btnSaveSettings').click();
    }""")
    page.wait_for_function("!!window.completeSave")
    page.evaluate("""() => {
        document.querySelector('[data-close="modalSettings"]').click();
        document.querySelector('#btnOpenSettings').click();
        document.querySelector('#settingCompactMessages').checked = false;
        window.completeSave();
    }""")
    page.wait_for_function("state.settings.compactMessages === false")
    assert page.locator('#modalSettings').is_visible()


def verify_latest_effort_survives_slow_save(page: Page) -> None:
    install_fixture(page)
    page.evaluate("""() => {
        window.saves = [];
        window.api = async (path, options) => {
            const snapshot = JSON.parse(options.body);
            saves.push(snapshot.reasoningEffort);
            if (saves.length === 1) await new Promise(resolve => window.releaseSave = resolve);
            return snapshot;
        };
        state.settings.reasoningEffort = 'auto';
    }""")
    page.locator('[data-open-effort]:visible').first.click()
    page.locator('.effort-tick-btn[data-effort-pick="low"]').click()
    page.wait_for_function('window.releaseSave !== undefined')
    page.locator('.effort-tick-btn[data-effort-pick="max"]').click()
    page.evaluate('releaseSave()')
    page.wait_for_function("saves.length === 2")
    assert page.evaluate("saves") == ['low', 'max']
    assert page.evaluate("state.settings.reasoningEffort") == 'max'
    page.locator('.effort-pop-reset').click()
    page.wait_for_function("saves.at(-1) === 'auto'")
    assert page.locator('.effort-pop-reset').is_hidden()
    page.evaluate("""() => {
        window.api = async () => { throw new Error('test write failed'); };
    }""")
    page.locator('.effort-tick-btn[data-effort-pick="high"]').click()
    assert page.evaluate("state.settings.reasoningEffort") == 'auto'
    assert page.locator('.effort-pop-reset').is_hidden()


def verify_agy_max_variant_in_model_picker(page: Page) -> None:
    install_fixture(page)
    page.evaluate("""() => {
        window.api = async (path, options) => JSON.parse(options.body);
        state.agents.push({
            id: 'antigravity', name: 'Antigravity', driver: 'StreamJson', enabled: true, installed: true,
            defaultModel: 'gemini-high', availableModels: [{ id: 'gemini-high' }, { id: 'gemini-max' }]
        });
        renderAgentSelects();
        const picker = document.getElementById('heroDirectAgent');
        picker.value = 'antigravity';
        picker.dispatchEvent(new Event('change'));
        initCustomSelects();
    }""")
    page.locator('.cselect-wrap:has(#heroDirectModel) .cselect-trigger').click()
    page.locator('[data-cascade-model="gemini"]').click()
    levels = page.locator('#modelEffortSubPane [data-pick-effort]').evaluate_all('els => els.map(el => el.dataset.pickEffort)')
    assert levels == ['high', 'max'], levels
    page.locator('#modelEffortSubPane [data-pick-effort="max"]').click()
    assert page.locator('#heroDirectModel').input_value() == 'gemini-max'
    assert page.evaluate("state.settings.modelDefaultEfforts['antigravity::gemini']") == 'max'


def verify_settings_provider_tab_and_legacy_warning(page: Page) -> None:
    install_fixture(page)
    page.evaluate("renderAgentManagerList(); document.getElementById('modalSettings').hidden = false; switchSettingsTab('relays');")

    assert page.locator(".cselect-wrap:has(#relayProtocol) .cselect-trigger").is_visible()
    oai_card = page.locator('#relayManagerList [data-mgr-agent="prov-oai"]')
    assert oai_card.locator("[data-mgr-protocol]").input_value() == "openai-responses"
    compat_pills = oai_card.locator(".provider-compat-pill").all_inner_texts()
    assert "Codex CLI" in compat_pills and "DeepSeek Harness" in compat_pills, compat_pills
    assert "Claude Code" not in compat_pills, compat_pills

    # Changing protocol dynamically updates compatible CLI pills without server call
    oai_card.locator(".cselect-wrap:has([data-mgr-protocol]) .cselect-trigger").click()
    page.locator(".cselect-menu [role=option]").filter(has_text="Anthropic Messages").click()
    updated_pills = oai_card.locator(".provider-compat-pill").all_inner_texts()
    assert "Claude Code" in updated_pills and "Codex CLI" not in updated_pills, updated_pills

    # Legacy conversation referencing an OpenAiCompatible provider shows migration warning
    page.evaluate(
        """() => {
          document.getElementById('modalSettings').hidden = true;
          renderMembersPaneFromList([{
            id: 'm1', agentId: 'prov-oai', displayName: 'Old Relay', memberHandle: 'old',
            effectiveName: 'Old Relay', effectiveHandle: 'old', rolePrompt: '',
            isModerator: true, modelOverride: '', agentName: 'OpenAI Relay',
            agentHandle: 'oai-relay', agentColor: '#8b5cf6', agentAuthStatus: 'logged_in'
          }], true);
        }"""
    )
    first_member_opt = page.locator('#memberList [data-draft-agent-idx="0"] option:checked').inner_text()
    assert "仅作模型提供方，请改选本地 CLI" in first_member_opt, first_member_opt


def verify_relay_results_follow_the_configuration(page: Page) -> None:
    install_fixture(page)
    page.evaluate("""() => {
        window.api = async (path, opts = {}) => {
          if (path === '/api/agents' && opts.method !== 'POST') return state.agents;
          if (opts.method === 'PUT') {
            const { customApiKey, ...fields } = JSON.parse(opts.body);
            return { ...state.agents.find(a => a.id === 'prov-oai'), ...fields };
          }
          window.lastProbe = JSON.parse(opts.body);
          return new Promise(resolve => { window.finishProbe = resolve; });
        };
        renderAgentManagerList();
        $('modalSettings').hidden = false;
        switchSettingsTab('relays');
    }""")
    card = page.locator('[data-mgr-agent="prov-oai"]')
    status = card.locator('[data-relay-card-status]')
    button = card.locator('[data-mgr-test-relay]')
    button.click()
    page.evaluate("finishProbe({ok:true, recorded:true, message:'first check', model:'gpt-5.4'})")
    page.wait_for_function("document.querySelector('[data-relay-card-status=\"prov-oai\"]').textContent === 'first check'")
    card.locator('[data-mgr-apikey]').fill('new-test-value')
    card.locator('[data-mgr-save]').click()
    page.wait_for_function("!state.dirtyAgentIds.has('prov-oai')")
    assert '未测试' in status.text_content(), status.text_content()
    button.click()
    card.locator('[data-mgr-baseurl]').fill('https://new.example.test/v1')
    page.evaluate("finishProbe({ok:true, recorded:true, message:'stale result'})")
    assert 'stale result' not in status.text_content()
    card.locator('[data-mgr-clear-key]').check()
    button.click()
    preview = page.evaluate('lastProbe')
    assert not preview.get('agentId') and not preview.get('customApiKey')
    page.evaluate("finishProbe({ok:true, recorded:false})")
    page.locator('#relayEndpoint').fill('https://preview.example.test/v1')
    page.locator('#btnProbeRelayModels').click()
    page.locator('#relayEndpoint').fill('https://other.example.test/v1')
    page.evaluate("finishProbe({ok:true, models:[{id:'stale-model'}]})")
    assert page.locator('#relayModel').input_value() == ''
    page.locator('#btnAddRelay').click()
    page.locator('#relayEndpoint').fill('https://next.example.test/v1')
    page.locator('#relayName').fill('Next provider')
    page.evaluate("finishProbe({name:'Saved provider', defaultModel:'first'})")
    page.wait_for_function("!$('btnAddRelay').disabled")
    assert page.locator('#relayEndpoint').input_value() == 'https://next.example.test/v1'
    assert page.locator('#relayName').input_value() == 'Next provider'
    page.locator('#btnAddRelay').click()
    page.evaluate("finishProbe({name:'Next provider', defaultModel:'second'})")
    page.wait_for_function("!$('btnAddRelay').disabled")
    assert page.locator('#relayName').input_value() == ''


def verify_group_roster_always_visible(page: Page) -> None:
    install_fixture(page)
    page.locator('[data-hero-team="legacy-team"]').click()
    assert page.locator("#groupBannerRoster").is_visible()
    assert "▾" not in page.locator("#groupBannerMeta").inner_text()
    pills = page.locator("#groupBannerRoster .group-roster-pill").all_inner_texts()
    assert len(pills) == 2 and any("@coder" in p for p in pills), pills


def verify_sidebar_conv_item_no_hover_shift(page: Page) -> None:
    install_fixture(page)
    page.evaluate(
        """() => {
          document.documentElement.style.setProperty('--sidebar-width', '260px');
          state.conversations = [{
            conversation: {
              id: 'conv_long_1',
              title: '敏捷交付团队（主持人调度）· 看看当前项目为什么会变形',
              kind: 'group',
              groupMode: 'moderator',
              workspacePath: 'C:/fixture/tigan',
              updatedAt: '2026-12-14T08:00:00Z'
            },
            members: [
              { agentId: 'codex', agentName: 'Codex CLI', handle: 'lead', effectiveHandle: 'lead', agentColor: '#4ade80' },
              { agentId: 'claude', agentName: 'Claude Code', handle: 'coder', effectiveHandle: 'coder', agentColor: '#e08a5e' },
              { agentId: 'gemini', agentName: 'Gemini CLI', handle: 'reviewer', effectiveHandle: 'reviewer', agentColor: '#818cf8' }
            ],
            running: false
          }];
          renderConversationLists();
        }"""
    )
    item = page.locator('#workspacesTree .conv-item[data-conv-id="conv_long_1"]')
    main = item.locator(".conv-item-main")
    sub = item.locator(".conv-item-sub")
    actions = item.locator(".conv-item-actions")
    before_item = item.bounding_box()
    before_main = main.bounding_box()
    before_sub = sub.bounding_box()
    assert before_item is not None and before_main is not None and before_sub is not None

    item.hover()
    page.wait_for_function(
        "() => getComputedStyle(document.querySelector('#workspacesTree .conv-item[data-conv-id=\"conv_long_1\"] .conv-item-actions')).opacity === '1'",
        timeout=2000,
    )
    after_item = item.bounding_box()
    after_main = main.bounding_box()
    after_sub = sub.bounding_box()
    assert after_item is not None and after_main is not None and after_sub is not None
    assert round(after_item["height"], 2) == round(before_item["height"], 2), (before_item, after_item)
    assert round(after_main["width"], 2) == round(before_main["width"], 2), (before_main, after_main)
    assert round(after_sub["height"], 2) == round(before_sub["height"], 2), (before_sub, after_sub)
    assert actions.evaluate("el => getComputedStyle(el).position") == "absolute"


def verify_failover_reorder_and_isolation(page: Page) -> None:
    install_fixture(page)
    page.evaluate("""async () => {
      const {createFailoverSettings} = await import('/agent-failover.js');
      const root = document.getElementById('agentFailoverSettings');
      document.body.replaceChildren(root);
      const setup = ids => createFailoverSettings({
        state:{settings:{agentFailover:{enabled:true,agentIds:ids}}},
        getExecutableAgents:()=>[' one ', 'two', 'three'].map(id=>({id,name:id}))
      });
      window.panel = setup(['one', 'two', 'three']);
      panel.render();
      window.unopened = setup(['two']);
      const rows = root.querySelectorAll('[data-af-row]');
      const dataTransfer = new DataTransfer();
      const drag = (el, name, y) => el.dispatchEvent(new DragEvent(name, {
        bubbles:true, cancelable:true, clientY:y, dataTransfer
      }));
      drag(rows[2], 'dragstart', 0);
      drag(rows[0], 'dragover', rows[0].getBoundingClientRect().top);
      drag(rows[0], 'drop', rows[0].getBoundingClientRect().bottom + 1);
    }""")
    assert page.evaluate('panel.read().agentIds') == ['three', 'one', 'two']
    assert page.evaluate("document.activeElement.closest('[data-af-row]')?.dataset.failoverId") == 'three'
    assert page.locator('.af-row.is-unavailable').count() == 0
    page.click('[data-failover-id="three"] [data-af-move="down"]')
    assert page.evaluate('panel.read().agentIds') == ['one', 'three', 'two']
    assert page.evaluate('[unopened.read().agentIds, unopened.read().agentIds]') == [['two'], ['two']]


def main() -> None:
    tests = [
        verify_providers_never_appear_as_executable_agents,
        verify_protocol_filtering_and_optgroup_rendering,
        verify_max_effort_in_model_picker,
        verify_partial_discovery_keeps_available_agents,
        verify_latest_effort_survives_slow_save,
        verify_settings_only_save_user_edits,
        verify_agy_max_variant_in_model_picker,
        verify_settings_provider_tab_and_legacy_warning,
        verify_relay_results_follow_the_configuration,
        verify_failover_reorder_and_isolation,
        verify_group_roster_always_visible,
        verify_sidebar_conv_item_no_hover_shift,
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
