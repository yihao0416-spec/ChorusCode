"""Exercise the in-place agent switch module against an isolated DOM fixture (no server).

The fixture loads the real wwwroot/agent-switch.js + agent-switch.css (plus the
app stylesheet for shared controls) and injects stub dependencies that mirror
the contract app.js passes to createAgentSwitch().
"""

from pathlib import Path
from urllib.parse import parse_qs, urlsplit

from playwright.sync_api import Page, sync_playwright


WEB = Path(__file__).resolve().parents[2] / "src/AgentCollab.Server/wwwroot"

HTML = """<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Agent Switch Fixture</title>
  <link rel="stylesheet" href="/styles.css" />
  <link rel="stylesheet" href="/agent-switch.css" />
  <link rel="stylesheet" href="/agent-failover.css" />
</head>
<body>
  <div id="appShell">
    <button id="entrySwitch" type="button" data-agent-switch-open="member-1">切换智能体</button>
    <div id="timeline"></div>
    <textarea id="composerInput"></textarea>
  </div>
  <div id="toastHost" class="toast-host" role="status" aria-live="polite"></div>
</body>
</html>
"""

FIXTURE_SCRIPT = r"""async () => {
  window.__calls = [];
  window.__toasts = [];
  window.__previewResponder = null;
  window.__switchResponder = null;
  window.__previewRunning = false;
  window.__refreshCount = 0;
  window.__loadConversationsCount = 0;
  window.__executableCalls = 0;
  window.__refreshHook = null;

  window.state = {
    activeId: 'conv-1',
    isRunning: false,
    detail: {
      conversation: { id: 'conv-1', kind: 'group', title: '交付群聊' },
      members: [
        { id: 'member-1', agentId: 'claude', agentName: 'Claude Code', agentHandle: 'claude',
          effectiveName: 'Claude Code', effectiveHandle: 'claude', agentColor: '#f97316',
          modelOverride: 'claude-sonnet-4-5', reasoningEffortOverride: 'high' },
        { id: 'member-2', agentId: 'codex', agentName: 'Codex CLI', agentHandle: 'codex',
          effectiveName: 'Codex CLI', effectiveHandle: 'codex', modelOverride: '', reasoningEffortOverride: '' }
      ],
      messages: [
        { id: 41, senderType: 'agent', senderMemberId: 'member-1', senderAgentId: 'claude',
          senderName: 'Claude Code', content: '正在处理这一轮', status: 'error', failureKind: 'quota' }
      ]
    },
    agents: [
      { id: 'claude', name: 'Claude Code', handle: 'claude', driver: 'Claude', installed: true, enabled: true,
        authStatus: 'logged_in', authSummary: '已通过 Claude 原生登录', version: '2.1.0',
        defaultModel: 'claude-sonnet-4-5',
        availableModels: [{ id: 'claude-sonnet-4-5', label: 'Sonnet 4.5' }, { id: 'claude-opus-4-1', label: 'Opus 4.1' }] },
      { id: 'codex', name: 'Codex CLI', handle: 'codex', driver: 'Codex', installed: true, enabled: true,
        authStatus: 'logged_in', defaultModel: 'gpt-5-codex', cliDefaultModel: 'gpt-5-codex',
        availableModels: [{ id: 'gpt-5-codex', label: 'GPT-5 Codex' }, { id: 'gpt-5', label: 'GPT-5' }] },
      { id: 'qwen', name: 'Qwen Code', handle: 'qwen', driver: 'Acp', installed: true, enabled: true,
        authStatus: 'logged_in', defaultModel: 'qwen3-coder', availableModels: [{ id: 'qwen3-coder', label: 'Qwen3 Coder' }] },
      { id: 'deepseek', name: 'DeepSeek Harness', handle: 'deepseek', driver: 'StreamJson', installed: true, enabled: true,
        authStatus: 'logged_out', supportsNativeLogin: false, defaultModel: '', availableModels: [] },
      { id: 'gemini', name: 'Gemini CLI', handle: 'gemini', driver: 'Acp', installed: false, enabled: true,
        authStatus: 'logged_in', defaultModel: '', availableModels: [] },
      { id: 'relay', name: 'Relay Provider', handle: 'relay', driver: 'OpenAiCompatible', installed: true, enabled: true,
        authStatus: 'custom_api', defaultModel: 'gpt-5', availableModels: [{ id: 'gpt-5', label: 'GPT-5' }] },
      { id: 'robot', name: 'Robot Agent', handle: 'robot', driver: 'Acp', installed: true, enabled: false,
        authStatus: 'unknown', defaultModel: '', availableModels: [] }
    ],
    settings: {
      modelDefaultEfforts: {},
      agentFailover: {
        enabled: true, automatic: false, agentIds: ['codex', 'deepseek'],
        triggers: ['quota', 'balance'], notify: true, preserveSession: true
      }
    }
  };

  window.__defaultPreview = () => ({
    summary: '系统摘要：继续完成交付并运行测试。',
    messageCount: 12, fileCount: 3, attachmentCount: 1, throughId: 41,
    running: window.__previewRunning === true,
    history: [
      { id: 'h-1', fromName: 'Old Agent', toName: 'Claude Code', createdAt: '2026-12-16T10:20:00', mode: 'continue', reason: 'quota' }
    ],
    matches: []
  });

  window.api = async (url, options = {}) => {
    const method = (options.method || 'GET').toUpperCase();
    const body = options.body ? JSON.parse(options.body) : null;
    window.__calls.push({ url, method, body, hasSignal: !!options.signal });
    if (url.includes('/switch-preview')) {
      if (window.__previewResponder) return await window.__previewResponder(url, options);
      const q = new URL(url, location.href).searchParams.get('query') || '';
      const data = window.__defaultPreview();
      if (q) data.matches = [{ id: 7, senderName: '用户', content: `关于 ${q} 的历史消息` }];
      return data;
    }
    if (url.endsWith('/switch') && method === 'POST') {
      if (window.__switchResponder) return await window.__switchResponder(url, body, options.signal);
      return { started: true, agentName: window.state.agents.find(a => a.id === body.agentId)?.name || body.agentId };
    }
    throw new Error(`unexpected request ${method} ${url}`);
  };

  window.escapeHtml = (s) => String(s ?? '')
    .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  window.showToast = (message, type = 'info') => { window.__toasts.push({ message, type }); };
  window.getExecutableAgents = () => {
    window.__executableCalls += 1;
    return window.state.agents.filter((a) => a.installed && a.enabled && a.driver !== 'OpenAiCompatible');
  };
  window.buildAgentModelOptionsHtml = (a, currentModel, includeCustomOpt = true) => {
    const avail = Array.isArray(a?.availableModels) ? a.availableModels : [];
    const cur = String(currentModel || '').trim();
    const lower = cur.toLowerCase();
    const inList = !cur || avail.some((m) => String(m.id || '').toLowerCase() === lower);
    const defLabel = a?.cliDefaultModel ? `跟随 CLI 默认 (${window.escapeHtml(a.cliDefaultModel)})` : '跟随 CLI 默认';
    let html = `<option value="" ${!cur ? 'selected' : ''}>${defLabel}</option>`;
    html += avail.map((m) => `<option value="${window.escapeHtml(m.id)}" ${cur && m.id.toLowerCase() === lower ? 'selected' : ''}>${window.escapeHtml(m.label || m.id)}</option>`).join('');
    if (includeCustomOpt) html += `<option value="__custom__" ${cur && !inList ? 'selected' : ''}>✎ 手动输入自定义模型 ID…</option>`;
    return { html, isCustomSelected: !!(cur && !inList) };
  };
  window.refreshActiveConversation = async () => {
    window.__refreshCount += 1;
    if (window.__refreshHook) await window.__refreshHook();
  };
  window.loadConversations = async () => { window.__loadConversationsCount += 1; };

  const mod = await import('/agent-switch.js');
  window.agentSwitch = mod.createAgentSwitch({
    state: window.state,
    api: window.api,
    escapeHtml: window.escapeHtml,
    showToast: window.showToast,
    getExecutableAgents: window.getExecutableAgents,
    buildAgentModelOptionsHtml: window.buildAgentModelOptionsHtml,
    refreshActiveConversation: window.refreshActiveConversation,
    loadConversations: window.loadConversations
  });
  window.agentSwitch.bind();
  window.__moduleReady = true;
}"""


def load_ui(page: Page) -> None:
    assert (WEB / "agent-switch.js").is_file()
    assert (WEB / "agent-switch.css").is_file()

    def serve(route):
        path = urlsplit(route.request.url).path
        if path in ("", "/", "/index.html"):
            route.fulfill(content_type="text/html", body=HTML)
            return
        if path in (
            "/agent-switch.js", "/agent-failover.js", "/model-efforts.js",
            "/agent-switch.css", "/agent-failover.css", "/styles.css",
        ):
            file = WEB / path.lstrip("/")
            if not file.is_file():
                route.abort()
                return
            content_type = "text/javascript" if path.endswith(".js") else "text/css"
            route.fulfill(content_type=content_type, body=file.read_text(encoding="utf-8"))
            return
        route.abort()

    page.route("**/*", serve)
    page.goto("http://chorus.fixture/", wait_until="domcontentloaded", timeout=15000)
    page.evaluate(FIXTURE_SCRIPT)
    page.wait_for_function("window.__moduleReady === true", timeout=3000)


PREVIEW_READY = """() => {
  const modal = document.getElementById('modalAgentSwitch');
  if (!modal || modal.hidden) return false;
  const summary = document.getElementById('agentSwitchSummary');
  const stats = document.getElementById('agentSwitchStats')?.textContent || '';
  const matchesHead = document.getElementById('agentSwitchMatches')?.textContent || '';
  return !!summary && !summary.disabled && !stats.includes('正在加载') && !stats.includes('正在搜索')
    && !matchesHead.includes('正在搜索');
}"""


def open_modal(page: Page, member_id: str = "member-1", options: dict | None = None) -> None:
    page.evaluate("([m, o]) => window.agentSwitch.open(m, o)", [member_id, options or {}])
    page.wait_for_function(PREVIEW_READY, timeout=3000)


def last_call(page: Page, needle: str) -> dict:
    calls = page.evaluate("window.__calls")
    matches = [c for c in calls if needle in c["url"]]
    assert matches, f"no call matching {needle!r} in {[c['url'] for c in calls]}"
    return matches[-1]


def toast_texts(page: Page) -> list[str]:
    return [t["message"] for t in page.evaluate("window.__toasts")]


def close_modal(page: Page) -> None:
    page.keyboard.press("Escape")
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")


# ---------------------------------------------------------------------------
# Tests
# ---------------------------------------------------------------------------


def verify_open_preview_status_and_direct_context(page: Page) -> None:
    load_ui(page)
    page.locator("#entrySwitch").focus()
    open_modal(page, "member-1", {"agentId": "codex"})

    assert page.locator("#modalAgentSwitch").is_visible()
    subtitle = page.locator("#agentSwitchSubtitle").inner_text()
    assert "群聊" in subtitle and "交付群聊" in subtitle and "@claude" in subtitle
    current = page.locator("#agentSwitchCurrent").inner_text()
    assert "Claude Code" in current and "claude-sonnet-4-5" in current and "高 (high)" in current
    assert page.locator("#agentSwitchAgent").input_value() == "codex"
    # A plain roster entry defaults to switch-only (no surprise auto-turn).
    assert page.locator('input[name="agentSwitchMode"][value="switch"]').is_checked()
    assert page.locator("#btnAgentSwitchConfirm").inner_text() == "仅切换"

    stats = page.locator("#agentSwitchStats").inner_text()
    assert "12 条消息" in stats and "3 个文件" in stats and "1 个附件" in stats and "#41" in stats
    assert page.locator("#agentSwitchSummary").input_value() == "系统摘要：继续完成交付并运行测试。"
    history = page.locator("#agentSwitchHistory").inner_text()
    assert "Old Agent" in history and "Claude Code" in history and "切换并继续" in history
    assert "额度不足" in history and "2026-12-16 10:20" in history
    status = page.locator("#agentSwitchAgentStatus").inner_text()
    assert "已安装" in status and "已登录" in status

    preview_call = last_call(page, "/api/conversations/conv-1/members/member-1/switch-preview")
    assert preview_call["method"] == "GET" and "query=" not in preview_call["url"]
    assert page.evaluate("document.activeElement.id") == "agentSwitchAgent"
    assert page.locator("#appShell").evaluate("el => el.inert && el.getAttribute('aria-hidden') === 'true'")

    close_modal(page)
    assert page.locator("#appShell").evaluate("el => !el.inert && !el.hasAttribute('aria-hidden')")
    assert page.evaluate("document.activeElement.id") == "entrySwitch"

    # Direct chat context.
    page.evaluate(
        """() => {
          state.detail.conversation = { id: 'conv-1', kind: 'direct', title: '交付单聊' };
          state.detail.members = [state.detail.members[0]];
        }"""
    )
    open_modal(page, "member-1")
    assert "单聊" in page.locator("#agentSwitchSubtitle").inner_text()
    assert "不新建会话" in page.locator("#agentSwitchCurrent").inner_text()
    assert page.locator('input[name="agentSwitchMode"][value="switch"]').is_checked()
    assert page.locator("#btnAgentSwitchConfirm").inner_text() == "仅切换"
    close_modal(page)


def verify_agent_status_options_and_backups(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"agentId": "codex"})

    options = page.locator("#agentSwitchAgent option").evaluate_all(
        "els => els.map(e => ({ value: e.value, text: e.textContent, disabled: e.disabled }))"
    )
    by_value = {o["value"]: o for o in options}
    assert "relay" not in by_value  # model provider is not a switch target
    assert "已登录" in by_value["codex"]["text"] and "@codex" in by_value["codex"]["text"]
    assert "未配置 API Key" in by_value["deepseek"]["text"] and not by_value["deepseek"]["disabled"]
    assert "未安装" in by_value["gemini"]["text"] and by_value["gemini"]["disabled"]
    assert "已停用" in by_value["robot"]["text"] and by_value["robot"]["disabled"]
    assert "当前" in by_value["claude"]["text"]

    # Effort levels mirror the selected agent/model (Codex defaults to low..xhigh).
    efforts = page.locator("#agentSwitchEffort option").evaluate_all("els => els.map(e => e.value)")
    assert efforts == ["auto", "low", "medium", "high", "xhigh"]
    assert page.locator("#agentSwitchModel").input_value() == ""

    backups = page.locator("#agentSwitchBackup [data-as-pick-agent]").evaluate_all(
        "els => els.map(e => e.getAttribute('data-as-pick-agent'))"
    )
    # Current + selected agents are excluded; ready backups outrank logged-out ones.
    assert backups[0] == "qwen" and "claude" not in backups and "codex" not in backups

    page.locator('#agentSwitchBackup [data-as-pick-agent="qwen"]').click()
    assert page.locator("#agentSwitchAgent").input_value() == "qwen"
    assert "Qwen Code" in page.locator("#agentSwitchAgent option:checked").inner_text()
    assert "已登录" in page.locator("#agentSwitchAgentStatus").inner_text()
    assert page.evaluate("document.activeElement.id") == "agentSwitchAgent"
    backups_after = page.locator("#agentSwitchBackup [data-as-pick-agent]").evaluate_all(
        "els => els.map(e => e.getAttribute('data-as-pick-agent'))"
    )
    assert "qwen" not in backups_after and "claude" not in backups_after

    # Custom model input opens when selecting the custom option, and is sent verbatim.
    page.locator("#agentSwitchModel").select_option("__custom__")
    assert page.locator("#agentSwitchCustomModel").is_visible()
    page.locator("#agentSwitchCustomModel").fill("my-custom-model-v2")
    page.locator('input[name="agentSwitchMode"][value="continue"]').check()
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    post = last_call(page, "/api/conversations/conv-1/members/member-1/switch")
    assert post["method"] == "POST"
    assert post["body"] == {
        "agentId": "qwen", "expectedAgentId": "claude", "model": "my-custom-model-v2",
        "expectedModel": "claude-sonnet-4-5", "expectedReasoningEffort": "high",
        "reasoningEffort": "", "mode": "continue", "busy": "wait", "throughId": 41,
    }
    assert page.evaluate("window.__refreshCount") == 1
    assert page.evaluate("window.__loadConversationsCount") == 1
    assert any("Qwen Code" in t for t in toast_texts(page))


def verify_search_scopes_matches_and_edited_summary(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"agentId": "codex"})
    assert page.locator("#agentSwitchMatches").is_hidden()

    page.locator("#agentSwitchSearch").fill("部署 <script>")
    page.locator("#agentSwitchSearch").press("Enter")
    page.wait_for_selector(".as-match-item")
    search_call = last_call(page, "/switch-preview")
    assert "query=" in search_call["url"] and "%3Cscript%3E" in search_call["url"]
    matches_html = page.locator("#agentSwitchMatches").evaluate("el => el.innerHTML")
    assert "<script>" not in matches_html and "&lt;script&gt;" in matches_html
    assert "匹配到 1 条历史消息" in page.locator("#agentSwitchMatches").inner_text()

    summary = page.locator("#agentSwitchSummary")
    summary.fill("人工编辑的交接摘要")
    assert "已编辑摘要" in page.locator("#agentSwitchSummaryHint").inner_text()

    page.locator("#agentSwitchSearch").fill("测试")
    page.locator("#agentSwitchSearchBtn").click()
    page.wait_for_function("document.querySelector('.as-match-content')?.textContent.includes('测试')")
    assert summary.input_value() == "人工编辑的交接摘要"

    page.locator("#agentSwitchModel").select_option("gpt-5")
    page.locator("#agentSwitchEffort").select_option("high")
    page.locator('input[name="agentSwitchMode"][value="continue"]').check()
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    post = last_call(page, "/switch")
    assert post["body"] == {
        "agentId": "codex", "expectedAgentId": "claude", "model": "gpt-5",
        "expectedModel": "claude-sonnet-4-5", "expectedReasoningEffort": "high",
        "reasoningEffort": "high", "mode": "continue", "busy": "wait",
        "throughId": 41, "summary": "人工编辑的交接摘要",
    }

    # Unedited summary must not be sent at all.
    open_modal(page, "member-1", {"agentId": "codex"})
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    second = last_call(page, "/switch")
    assert "summary" not in second["body"]
    assert second["body"]["mode"] == "switch" and second["body"]["model"] == ""
    assert second["body"]["reasoningEffort"] == ""


def verify_modes_and_error_card_defaults(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"messageId": 41, "reason": "quota"})

    # Error-card entry preselects the recommended backup and defaults to continue.
    assert page.locator("#agentSwitchAgent").input_value() == "codex"
    assert page.locator('input[name="agentSwitchMode"][value="continue"]').is_checked()
    assert "这条失败/取消消息" in page.locator("#agentSwitchOnceDesc").inner_text()
    quota_warn = page.locator("#agentSwitchQuotaWarn")
    assert quota_warn.is_visible()
    assert "额度不足" in quota_warn.inner_text() and "原智能体「Claude Code」" in quota_warn.inner_text()

    page.locator('input[name="agentSwitchMode"][value="once"]').check()
    assert page.locator("#btnAgentSwitchConfirm").inner_text() == "仅本次切换"
    assert "仅本次，完成后自动恢复原智能体" in page.locator("#agentSwitchFooterHint").inner_text()
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    post = last_call(page, "/switch")
    assert post["body"]["mode"] == "once" and post["body"]["messageId"] == 41
    assert post["body"]["agentId"] == "codex"
    assert any("完成后自动恢复原智能体" in t for t in toast_texts(page))

    # Requested switch-only mode from an error card keeps messageId context.
    open_modal(page, "member-1", {"messageId": 41, "reason": "quota", "mode": "switch"})
    assert page.locator('input[name="agentSwitchMode"][value="switch"]').is_checked()
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    second = last_call(page, "/switch")
    assert second["body"]["mode"] == "switch" and second["body"]["messageId"] == 41


def verify_busy_wait_and_stop_choices(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"agentId": "codex"})
    assert page.locator("#agentSwitchBusySection").is_hidden()

    page.evaluate("window.__previewRunning = true")
    close_modal(page)
    open_modal(page, "member-1", {"agentId": "codex"})
    assert page.locator("#agentSwitchBusySection").is_visible()
    assert page.locator('input[name="agentSwitchBusy"][value="wait"]').is_checked()
    assert "等待本轮结束" in page.locator("#agentSwitchFooterHint").inner_text()

    page.locator('input[name="agentSwitchBusy"][value="stop"]').check()
    assert "停止当前执行" in page.locator("#agentSwitchFooterHint").inner_text()
    assert "停止当前执行" in page.locator("#agentSwitchBusySection").inner_text()
    page.locator('input[name="agentSwitchMode"][value="continue"]').check()
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    assert last_call(page, "/switch")["body"]["busy"] == "stop"

    # Default wait choice when busy.
    open_modal(page, "member-1", {"agentId": "codex"})
    assert page.locator('input[name="agentSwitchBusy"][value="wait"]').is_checked()
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    assert last_call(page, "/switch")["body"]["busy"] == "wait"

    open_modal(page, "member-1", {"agentId": "codex"})
    page.evaluate("""() => {
        window.__switchResponder = (_, body, signal) => new Promise((resolve, reject) => {
            signal.addEventListener('abort', () => {
                window.__cancelledWait = true;
                reject(new DOMException('Cancelled', 'AbortError'));
            });
        });
    }""")
    page.locator("#btnAgentSwitchConfirm").click()
    page.get_by_role("button", name="取消等待").click()
    page.wait_for_function("window.__cancelledWait && document.getElementById('modalAgentSwitch').hidden")
    assert not page.evaluate("window.__toasts.some(t => t.type === 'error')")
    open_modal(page, "member-1", {"agentId": "codex"})
    page.evaluate("window.__cancelledWait = false")
    page.locator("#btnAgentSwitchConfirm").click()
    page.evaluate("document.getElementById('modalAgentSwitch').hidden = true")
    page.wait_for_function("window.__cancelledWait")
    open_modal(page, "member-1", {"agentId": "codex"})
    assert page.locator("#btnAgentSwitchConfirm").is_enabled()


def verify_failure_restores_form_and_retries(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"agentId": "codex"})
    page.locator("#agentSwitchModel").select_option("gpt-5")
    page.locator("#agentSwitchEffort").select_option("high")
    page.locator('input[name="agentSwitchMode"][value="once"]').check()
    page.locator("#agentSwitchSummary").fill("保留我的摘要")

    page.evaluate(
        """() => {
          window.__failOnce = true;
          window.__switchResponder = async () => {
            if (window.__failOnce) {
              window.__failOnce = false;
              const err = new Error('模拟切换失败');
              err.reported = true;
              throw err;
            }
            return { started: true, agentName: 'Codex CLI' };
          };
        }"""
    )
    preview_calls_before = len([c for c in page.evaluate("window.__calls") if "/switch-preview" in c["url"]])
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_selector("#agentSwitchError:not([hidden])")
    error_text = page.locator("#agentSwitchError").inner_text()
    assert "切换失败" in error_text and "模拟切换失败" in error_text and "已还原为原智能体" in error_text
    assert page.locator("#modalAgentSwitch").is_visible()
    page.wait_for_function("!document.getElementById('btnAgentSwitchConfirm').disabled")

    # 失败还原: all form choices survive and state is resynced before retrying.
    assert page.locator("#agentSwitchAgent").input_value() == "codex"
    assert page.locator("#agentSwitchModel").input_value() == "gpt-5"
    assert page.locator("#agentSwitchEffort").input_value() == "high"
    assert page.locator('input[name="agentSwitchMode"][value="once"]').is_checked()
    assert page.locator("#agentSwitchSummary").input_value() == "保留我的摘要"
    assert page.evaluate("window.__refreshCount") >= 1
    preview_calls_after = len([c for c in page.evaluate("window.__calls") if "/switch-preview" in c["url"]])
    assert preview_calls_after == preview_calls_before + 1

    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    posts = [c for c in page.evaluate("window.__calls") if c["url"].endswith("/switch")]
    assert len(posts) == 2 and posts[0]["body"] == posts[1]["body"]
    assert posts[1]["body"]["mode"] == "once" and posts[1]["body"]["summary"] == "保留我的摘要"
    assert page.evaluate("window.__refreshCount") == 2
    assert page.evaluate("window.__loadConversationsCount") == 1


def verify_conflict_and_busy_errors_resync(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"agentId": "codex"})
    page.evaluate(
        """() => {
          window.__conflictOnce = true;
          window.__switchResponder = async () => {
            if (window.__conflictOnce) {
              window.__conflictOnce = false;
              const err = new Error('成员已被其他操作切换');
              err.reported = true;
              throw err;
            }
            return { started: true, agentName: 'Codex CLI' };
          };
          state.detail.members[0].agentId = 'qwen';
          state.detail.members[0].agentName = 'Qwen Code';
          state.detail.members[0].agentHandle = 'qwen';
          state.detail.members[0].effectiveName = 'Qwen Code';
          state.detail.members[0].effectiveHandle = 'qwen';
        }"""
    )
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_selector("#agentSwitchError:not([hidden])")
    assert "并发冲突" in page.locator("#agentSwitchError").inner_text()
    page.wait_for_function("!document.getElementById('btnAgentSwitchConfirm').disabled")
    # Expected agent id was refreshed from the member state after the conflict.
    assert "Qwen Code" in page.locator("#agentSwitchCurrent").inner_text()
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    posts = [c for c in page.evaluate("window.__calls") if c["url"].endswith("/switch")]
    assert posts[0]["body"]["expectedAgentId"] == "claude"
    assert posts[1]["body"]["expectedAgentId"] == "qwen"
    assert posts[1]["body"]["agentId"] == "codex"

    # Busy rejection surfaces the wait/stop guidance and keeps the busy section visible.
    page.evaluate(
        """() => {
          window.__busyOnce = true;
          window.__switchResponder = async () => {
            if (window.__busyOnce) {
              window.__busyOnce = false;
              const err = new Error('会话正在执行中，无法立即切换');
              err.reported = true;
              throw err;
            }
            return { started: true, agentName: 'Codex CLI' };
          };
        }"""
    )
    open_modal(page, "member-1", {"agentId": "codex"})
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_selector("#agentSwitchError:not([hidden])")
    assert "等待本轮结束再切换" in page.locator("#agentSwitchError").inner_text()
    page.wait_for_function("!document.getElementById('btnAgentSwitchConfirm').disabled")
    assert page.locator("#agentSwitchBusySection").is_visible()
    page.locator('input[name="agentSwitchBusy"][value="stop"]').check()
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    posts = [c for c in page.evaluate("window.__calls") if c["url"].endswith("/switch")]
    assert posts[-1]["body"]["busy"] == "stop"


def verify_concurrency_guards_and_stale_preview(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"agentId": "codex"})
    page.evaluate(
        """() => {
          window.__switchResponder = () => new Promise(resolve => { window.__releaseSwitch = resolve; });
        }"""
    )
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('btnAgentSwitchConfirm').textContent.includes('正在切换')")
    assert page.locator("#btnAgentSwitchConfirm").is_disabled()
    assert page.locator("#agentSwitchCancelBtn").is_disabled()
    assert page.locator("#agentSwitchCloseBtn").is_disabled()
    assert page.locator("#agentSwitchAgent").is_disabled()

    # Double submit + dismissal attempts are ignored while the request is in flight.
    page.evaluate("document.getElementById('btnAgentSwitchConfirm').click(); document.getElementById('btnAgentSwitchConfirm').click();")
    page.keyboard.press("Escape")
    page.mouse.click(4, 4)
    assert page.locator("#modalAgentSwitch").is_visible()
    assert page.evaluate("window.agentSwitch.open('member-2', {})") is False
    assert any("正在切换智能体" in t for t in toast_texts(page))
    assert len([c for c in page.evaluate("window.__calls") if c["url"].endswith("/switch")]) == 1
    assert "Claude Code" in page.locator("#agentSwitchCurrent").inner_text()

    page.evaluate("window.__releaseSwitch({ started: true, agentName: 'Codex CLI' })")
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    assert len([c for c in page.evaluate("window.__calls") if c["url"].endswith("/switch")]) == 1

    # Stale preview responses from a superseded open() are ignored.
    page.evaluate(
        """() => {
          window.__previewResponder = async (url) => {
            if (url.includes('/members/member-1/')) {
              await new Promise(resolve => { window.__releaseFirstPreview = resolve; });
              return { summary: 'STALE PREVIEW', messageCount: 99, fileCount: 0, attachmentCount: 0,
                throughId: 999, running: false, history: [], matches: [] };
            }
            return { summary: 'FRESH MEMBER TWO', messageCount: 2, fileCount: 0, attachmentCount: 0,
              throughId: 42, running: false, history: [], matches: [] };
          };
          window.agentSwitch.open('member-1', { agentId: 'codex' });
          window.agentSwitch.open('member-2', { agentId: 'claude' });
        }"""
    )
    page.wait_for_function("document.getElementById('agentSwitchSummary').value === 'FRESH MEMBER TWO'")
    page.evaluate("window.__releaseFirstPreview()")
    page.wait_for_timeout(80)
    assert page.locator("#agentSwitchSummary").input_value() == "FRESH MEMBER TWO"
    assert "#42" in page.locator("#agentSwitchStats").inner_text()
    assert "Codex CLI" in page.locator("#agentSwitchCurrent").inner_text()
    assert page.locator("#agentSwitchAgent").input_value() == "claude"


def verify_quota_risk_auth_hints_and_failover_note(page: Page) -> None:
    load_ui(page)
    page.evaluate(
        """() => {
          window.__defaultPreview = () => ({
            summary: '摘要', messageCount: 4, fileCount: 0, attachmentCount: 0, throughId: 41, running: false,
            history: [
              { id: 'h-2', fromName: 'Codex CLI', toName: 'Claude Code', createdAt: '2026-12-16T11:00:00', mode: 'continue', reason: 'balance' }
            ], matches: []
          });
        }"""
    )
    open_modal(page, "member-1", {"agentId": "codex", "reason": "quota"})
    warn = page.locator("#agentSwitchQuotaWarn")
    assert warn.is_visible()
    text = warn.inner_text()
    assert "原智能体「Claude Code」" in text and "额度不足" in text
    assert "新智能体额度提示" in text and "Codex CLI" in text and "余额不足" in text
    assert "Qwen Code" in text  # healthy fallback recommended
    chips = page.locator("#agentSwitchBackup .as-backup-chip.is-risk").count()
    assert chips == 0

    # Choosing the healthy backup only keeps the original scarcity notice.
    page.locator("#agentSwitchAgent").select_option("qwen")
    text = page.locator("#agentSwitchQuotaWarn").inner_text()
    assert "原智能体「Claude Code」" in text and "新智能体额度提示" not in text

    # Logged-out target shows the auth warning.
    page.locator("#agentSwitchAgent").select_option("deepseek")
    assert page.locator("#agentSwitchAuthWarn").is_visible()
    assert "未配置 API Key" in page.locator("#agentSwitchAuthWarn").inner_text()
    assert "未配置 API Key" in page.locator("#agentSwitchAgentStatus").inner_text()

    # Automatic failover trigger note.
    page.evaluate("state.settings.agentFailover.automatic = true")
    close_modal(page)
    open_modal(page, "member-1", {"agentId": "qwen", "reason": "quota"})
    assert "已开启自动备援" in page.locator("#agentSwitchQuotaWarn").inner_text()
    close_modal(page)

    # Uninstalled target cannot be submitted and recommends alternatives.
    open_modal(page, "member-1", {"agentId": "gemini"})
    auth = page.locator("#agentSwitchAuthWarn").inner_text()
    assert "目标智能体不可用" in auth and "尚未安装" in auth
    assert page.locator("#btnAgentSwitchConfirm").is_disabled()
    assert "当前不可用" in page.locator("#agentSwitchFooterHint").inner_text()
    close_modal(page)


def verify_error_actions_html_safety_and_delegation(page: Page) -> None:
    load_ui(page)
    page.evaluate(
        """() => {
          state.agents.push({ id: 'evil', name: '<img src=x onerror=alert(1)>', handle: 'evil', driver: 'Acp',
            installed: true, enabled: true, authStatus: 'logged_in', defaultModel: '', availableModels: [] });
          state.settings.agentFailover.agentIds = ['codex', 'evil'];
        }"""
    )
    html = page.evaluate(
        """() => window.agentSwitch.errorActions({
          id: 41, senderType: 'agent', status: 'error', failureKind: 'quota',
          senderMemberId: null, senderAgentId: 'claude', senderName: '<script>alert(1)</script>',
          content: '<img src=x onerror=alert(2)>'
        })"""
    )
    assert '<script' not in html and '<img' not in html
    assert '&lt;img src=x onerror=alert(1)&gt;' in html
    assert 'data-switch-member="member-1"' in html and 'data-switch-message="41"' in html
    assert 'data-switch-reason="quota"' in html and 'data-switch-mode="once"' in html
    assert 'data-switch-agent="codex"' in html and 'data-switch-agent="evil"' in html
    assert page.evaluate("window.agentSwitch.errorActions({ id: 1, senderType: 'agent', status: 'completed' })") == ""
    assert page.evaluate("window.agentSwitch.errorActions({ id: 1, senderType: 'user', status: 'error' })") == ""
    assert page.evaluate("window.agentSwitch.errorActions(null)") == ""
    cancelled = page.evaluate("window.agentSwitch.errorActions({ id: 5, senderType: 'agent', status: 'cancelled' })")
    assert 'data-switch-reason="cancelled"' in cancelled and '已取消' in cancelled

    page.evaluate(
        """(html) => {
          document.getElementById('timeline').innerHTML = `<article class="msg-card" data-msg-id="41">${html}</article>`;
        }""",
        html,
    )
    assert page.locator("#timeline .as-error-actions").is_visible()
    page.locator('#timeline [data-agent-switch-open][data-switch-mode="continue"]').first.click()
    page.wait_for_function(PREVIEW_READY, timeout=3000)
    assert page.locator("#modalAgentSwitch").is_visible()
    assert page.locator("#agentSwitchAgent").input_value() == "codex"
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    post = last_call(page, "/switch")
    assert post["body"]["messageId"] == 41 and post["body"]["mode"] == "continue"
    assert post["body"]["agentId"] == "codex"

    # Backup chip on the card opens the modal with that agent preselected.
    page.locator('#timeline .as-backup-chip[data-switch-agent="evil"]').click()
    page.wait_for_function(PREVIEW_READY, timeout=3000)
    assert page.locator("#agentSwitchAgent").input_value() == "evil"
    close_modal(page)

    # Unresolvable group member: no member attribute and a friendly toast on click.
    ambiguous = page.evaluate(
        """() => window.agentSwitch.errorActions({ id: 77, senderType: 'agent', status: 'error', failureKind: 'unknown' })"""
    )
    assert 'data-switch-member=' not in ambiguous
    page.evaluate(
        """(html) => {
          document.getElementById('timeline').innerHTML = `<div id="ambiguousCard">${html}</div>`;
          window.__toasts = [];
        }""",
        ambiguous,
    )
    page.locator('#ambiguousCard [data-agent-switch-open]').first.click()
    assert page.locator("#modalAgentSwitch").is_hidden()
    assert any("未找到对应的会话成员" in t for t in toast_texts(page))

    # Direct chat can still resolve the single member when the message carries no sender info.
    page.evaluate(
        """() => {
          state.detail.conversation.kind = 'direct';
          state.detail.members = [state.detail.members[0]];
        }"""
    )
    direct_html = page.evaluate(
        """() => window.agentSwitch.errorActions({ id: 78, senderType: 'agent', status: 'error', failureKind: 'network' })"""
    )
    assert 'data-switch-member="member-1"' in direct_html


def verify_keyboard_focus_cycle_and_modal_dismissal(page: Page) -> None:
    load_ui(page)
    page.locator("#entrySwitch").focus()
    page.locator("#entrySwitch").click()
    page.wait_for_function(PREVIEW_READY, timeout=3000)
    assert page.evaluate("document.activeElement.id") == "agentSwitchAgent"
    assert page.locator("#modalAgentSwitch").evaluate(
        "(modal) => modal.contains(document.activeElement)"
    )

    # App-level command shortcuts must not open another modal behind this one.
    page.evaluate(
        """() => {
          window.__appShortcutFired = false;
          document.addEventListener('keydown', (e) => {
            if ((e.ctrlKey || e.metaKey) && !e.altKey && e.key.toLowerCase() === 'k') {
              window.__appShortcutFired = true;
            }
          });
        }"""
    )
    page.keyboard.press("Control+k")
    assert page.evaluate("window.__appShortcutFired") is False
    assert page.locator("#modalAgentSwitch").is_visible()

    items = page.evaluate(
        """() => [...document.querySelector('.as-dialog').querySelectorAll('button, input, select, textarea')]
          .filter(el => !el.disabled && el.tabIndex >= 0 && !el.closest('[hidden]') && el.getClientRects().length > 0)
          .map(el => ({ id: el.id, name: el.name || '', value: el.value || '', tag: el.tagName }))"""
    )
    assert len(items) > 4
    page.evaluate(
        """(item) => {
          const all = [...document.querySelector('.as-dialog').querySelectorAll('button, input, select, textarea')]
            .filter(el => !el.disabled && el.tabIndex >= 0 && !el.closest('[hidden]') && el.getClientRects().length > 0);
          all.find(e => e.id === item.id && (e.name || '') === item.name && e.tagName === item.tag && (e.value || '') === item.value).focus();
        }""",
        items[0],
    )
    page.keyboard.press("Shift+Tab")
    assert page.evaluate("document.activeElement.id") == items[-1]["id"]
    page.keyboard.press("Tab")
    assert page.evaluate("document.activeElement.id") == items[0]["id"]

    for _ in range(len(items) + 2):
        page.keyboard.press("Tab")
        assert page.locator("#modalAgentSwitch").evaluate("(modal) => modal.contains(document.activeElement)")

    # Focus escaping to the background is pulled back into the dialog.
    page.evaluate("document.getElementById('entrySwitch').focus()")
    page.wait_for_function("document.getElementById('modalAgentSwitch').contains(document.activeElement)")

    # Enter in the search field runs the scoped search without closing the dialog.
    page.locator("#agentSwitchSearch").focus()
    page.locator("#agentSwitchSearch").fill("关键消息")
    page.locator("#agentSwitchSearch").press("Enter")
    page.wait_for_function("document.querySelector('.as-match-content')?.textContent.includes('关键消息')")
    assert page.locator("#modalAgentSwitch").is_visible()

    page.keyboard.press("Escape")
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    assert page.evaluate("document.activeElement.id") == "entrySwitch"

    # Backdrop click closes; clicking inside the dialog keeps it open.
    page.evaluate("window.agentSwitch.open('member-1', { agentId: 'codex' })")
    page.wait_for_function(PREVIEW_READY, timeout=3000)
    page.locator("#agentSwitchTitle").click()
    assert page.locator("#modalAgentSwitch").is_visible()
    page.mouse.click(4, 4)
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")


def verify_responsive_wide_and_narrow_layouts(page: Page) -> None:
    load_ui(page)
    page.set_viewport_size({"width": 1440, "height": 900})
    open_modal(page, "member-1", {"agentId": "codex", "reason": "quota"})
    page.wait_for_timeout(220)  # let the dialog entrance animation settle before measuring

    def box(selector: str) -> dict:
        return page.locator(selector).evaluate("el => { const r = el.getBoundingClientRect(); return {x:r.x,y:r.y,w:r.width,h:r.height,right:r.right,bottom:r.bottom}; }")

    dialog = box(".as-dialog")
    assert 740 <= dialog["w"] <= 762 and dialog["x"] >= 0 and dialog["right"] <= 1440
    model = box("#agentSwitchModel")
    effort = box("#agentSwitchEffort")
    assert model["right"] <= effort["x"] + 1 and abs(model["y"] - effort["y"]) < 2
    choices = page.locator(".as-mode-grid .as-choice").evaluate_all(
        "els => els.map(e => { const r = e.getBoundingClientRect(); return { x: r.x, y: r.y, w: r.width }; })"
    )
    assert len(choices) == 3 and abs(choices[0]["y"] - choices[1]["y"]) < 2 and abs(choices[1]["y"] - choices[2]["y"]) < 2
    assert choices[0]["w"] > 150
    assert page.locator(".as-dialog").evaluate("el => el.scrollWidth <= el.clientWidth + 1")
    close_modal(page)

    for width, height in ((390, 720), (600, 480)):
        page.set_viewport_size({"width": width, "height": height})
        open_modal(page, "member-1", {"agentId": "codex"})
        page.wait_for_timeout(220)
        dialog = box(".as-dialog")
        confirm = box("#btnAgentSwitchConfirm")
        cancel = box("#agentSwitchCancelBtn")
        assert dialog["x"] >= -1 and dialog["right"] <= width + 1
        assert dialog["y"] >= -1 and dialog["bottom"] <= height + 1
        assert confirm["bottom"] <= height and confirm["y"] >= 0 and confirm["w"] > 80
        assert cancel["bottom"] <= height and cancel["x"] >= 0
        model = box("#agentSwitchModel")
        effort = box("#agentSwitchEffort")
        assert effort["y"] >= model["bottom"] - 1  # stacked on narrow screens
        assert page.locator(".as-dialog").evaluate("el => el.scrollWidth <= el.clientWidth + 1")
        assert page.locator("#btnAgentSwitchConfirm").is_visible()
        assert page.locator("#agentSwitchBody").evaluate("el => el.scrollHeight >= el.clientHeight")
        close_modal(page)
    page.set_viewport_size({"width": 1280, "height": 800})


def verify_dark_and_light_theme_tokens(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"agentId": "codex"})
    dark = page.locator(".as-dialog").evaluate(
        "el => ({ color: getComputedStyle(el).color, bg: getComputedStyle(el).backgroundColor })"
    )
    assert dark["color"] == "rgb(241, 243, 247)"

    page.evaluate(
        """() => {
          const root = document.documentElement.style;
          root.setProperty('--bg-canvas', '#f4f6fb');
          root.setProperty('--bg-elevated', '#ffffff');
          root.setProperty('--text-primary', '#1f2937');
          root.setProperty('--text-secondary', '#4b5563');
          root.setProperty('--text-muted', '#6b7280');
          root.setProperty('--border', 'rgba(15, 23, 42, 0.10)');
          root.setProperty('--border-strong', 'rgba(15, 23, 42, 0.18)');
        }"""
    )
    light = page.locator(".as-dialog").evaluate(
        "el => ({ color: getComputedStyle(el).color, bg: getComputedStyle(el).backgroundColor })"
    )
    assert light["color"] == "rgb(31, 41, 55)"
    assert light["bg"] != dark["bg"]
    bg = light["bg"]
    if bg.startswith("color("):
        nums = [float(x) for x in bg[bg.index("(") + 1:bg.index(")")].split() if x.replace(".", "", 1).isdigit()]
        avg = sum(nums[:3]) / 3 * 255
    else:
        rgb = [int(part) for part in bg[bg.index("(") + 1:bg.index(")")].split(",")[:3]]
        avg = sum(rgb) / 3
    assert avg > 180  # light surface follows the theme variables
    select_color = page.locator("#agentSwitchAgent").evaluate("el => getComputedStyle(el).color")
    assert select_color == "rgb(31, 41, 55)"
    page.evaluate(
        """() => {
          document.getElementById('timeline').innerHTML = window.agentSwitch.errorActions({
            id: 41, senderType: 'agent', status: 'error', failureKind: 'quota', senderMemberId: 'member-1'
          });
        }"""
    )
    note_color = page.locator("#timeline .as-error-note").evaluate("el => getComputedStyle(el).color")
    assert note_color == "rgb(31, 41, 55)"


def verify_reopen_reset_and_custom_model_context(page: Page) -> None:
    load_ui(page)
    page.evaluate(
        """() => {
          state.detail.members[0].agentId = 'codex';
          state.detail.members[0].agentName = 'Codex CLI';
          state.detail.members[0].agentHandle = 'codex';
          state.detail.members[0].effectiveName = 'Codex CLI';
          state.detail.members[0].effectiveHandle = 'codex';
          state.detail.members[0].modelOverride = '';
          state.detail.members[0].reasoningEffortOverride = '';
        }"""
    )
    open_modal(page, "member-1", {"agentId": "claude", "model": "claude-custom-preview", "reason": "auth"})
    assert "Codex CLI" in page.locator("#agentSwitchCurrent").inner_text()
    assert page.locator("#agentSwitchAgent").input_value() == "claude"
    assert page.locator("#agentSwitchModel").input_value() == "__custom__"
    assert page.locator("#agentSwitchCustomModel").is_visible()
    assert page.locator("#agentSwitchCustomModel").input_value() == "claude-custom-preview"
    page.locator("#agentSwitchEffort").select_option("max")
    assert page.locator("#agentSwitchQuotaWarn").is_hidden()
    assert page.locator("#agentSwitchAuthWarn").is_hidden()
    page.locator('input[name="agentSwitchMode"][value="continue"]').check()
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    post = last_call(page, "/switch")
    assert post["body"]["agentId"] == "claude" and post["body"]["model"] == "claude-custom-preview"
    assert post["body"]["reasoningEffort"] == "max"
    assert post["body"]["expectedAgentId"] == "codex" and post["body"]["mode"] == "continue"

    # Reopening resets previous edits and an unknown preferred agent falls back safely.
    open_modal(page, "member-1", {"agentId": "does-not-exist"})
    assert page.locator("#agentSwitchAgent").input_value() == "codex"
    assert page.locator("#agentSwitchCustomModel").is_hidden()
    assert page.locator("#agentSwitchSummary").input_value() == "系统摘要：继续完成交付并运行测试。"
    assert page.locator("#agentSwitchSearch").input_value() == ""
    assert page.locator('input[name="agentSwitchMode"][value="switch"]').is_checked()
    close_modal(page)


def verify_native_selects_survive_global_custom_select_init(page: Page) -> None:
    load_ui(page)
    # app.js initCustomSelects() scans every <select> in the document, including
    # the hidden switch modal. The module must unwrap its own controls immediately.
    page.evaluate(
        """() => {
          document.querySelectorAll('#modalAgentSwitch select').forEach((sel) => {
            const wrap = document.createElement('div');
            wrap.className = 'cselect-wrap full';
            const trigger = document.createElement('button');
            trigger.type = 'button';
            trigger.className = 'cselect-trigger';
            trigger.textContent = 'wrapped';
            sel.parentNode.insertBefore(wrap, sel);
            wrap.append(sel, trigger);
            sel.classList.add('cselect-native-hidden');
          });
        }"""
    )
    page.wait_for_function(
        """() => {
          const modal = document.getElementById('modalAgentSwitch');
          return !!modal && !modal.querySelector('.cselect-wrap')
            && !modal.querySelector('.cselect-native-hidden');
        }"""
    )
    open_modal(page, "member-1", {"agentId": "codex"})
    assert page.locator("#agentSwitchAgent").is_visible()
    assert page.locator("#agentSwitchModel").is_visible()
    assert page.locator("#agentSwitchEffort").is_visible()
    page.locator("#agentSwitchAgent").select_option("qwen")
    assert page.locator("#agentSwitchAgent").input_value() == "qwen"
    close_modal(page)


def verify_missing_preview_range_blocks_confirm(page: Page) -> None:
    load_ui(page)
    page.evaluate(
        """() => {
          state.detail.messages = [];
          window.__previewResponder = async () => ({
            summary: '空会话摘要', messageCount: 0, fileCount: 0, attachmentCount: 0,
            throughId: null, running: false, history: [], matches: []
          });
        }"""
    )
    open_modal(page, "member-1", {"agentId": "codex"})
    assert page.locator("#agentSwitchSummary").input_value() == "空会话摘要"
    stats = page.locator("#agentSwitchStats").inner_text()
    assert "#0" not in stats and "截至" not in stats
    assert page.locator("#btnAgentSwitchConfirm").is_disabled()
    assert "缺少有效范围" in page.locator("#agentSwitchFooterHint").inner_text()
    close_modal(page)


def verify_multi_role_paging_and_retry_targeting(page: Page) -> None:
    load_ui(page)
    html_fe, html_be, html_ambiguous = page.evaluate(
        """() => {
          state.detail.members = [
            { id: 'member-fe', agentId: 'codex', agentName: 'Codex CLI', agentHandle: 'codex',
              displayName: '前端', effectiveName: '前端', memberHandle: 'fe', effectiveHandle: 'fe',
              modelOverride: 'gpt-5', reasoningEffortOverride: '' },
            { id: 'member-be', agentId: 'codex', agentName: 'Codex CLI', agentHandle: 'codex',
              displayName: '后端', effectiveName: '后端', memberHandle: 'be', effectiveHandle: 'be',
              modelOverride: 'gpt-5-codex', reasoningEffortOverride: '' }
          ];
          const feMsg = { id: 101, senderType: 'agent', senderMemberId: 'member-fe', senderAgentId: 'codex',
            senderName: '前端 (Codex CLI)', status: 'error', failureKind: 'rate' };
          const beLegacy = { id: 102, senderType: 'agent', senderMemberId: null, senderAgentId: 'codex',
            senderName: '后端 (Codex CLI)', status: 'error', failureKind: 'quota' };
          const ambiguous = { id: 103, senderType: 'agent', senderMemberId: null, senderAgentId: 'codex',
            senderName: 'Codex CLI', status: 'error', failureKind: 'network' };
          state.detail.messages = [feMsg, beLegacy];
          return [window.agentSwitch.errorActions(feMsg), window.agentSwitch.errorActions(beLegacy),
            window.agentSwitch.errorActions(ambiguous)];
        }"""
    )
    assert 'data-switch-member="member-fe"' in html_fe
    assert 'data-switch-member="member-be"' in html_be
    assert 'data-switch-member=' not in html_ambiguous

    # Same-agent multi-role retry must target the exact role of the failed message.
    page.evaluate(
        """(html) => {
          document.getElementById('timeline').innerHTML = `<article class="msg-card">${html}</article>`;
        }""",
        html_be,
    )
    page.locator('#timeline [data-agent-switch-open][data-switch-mode="once"]').first.click()
    page.wait_for_function(PREVIEW_READY)
    last_call(page, "/members/member-be/switch-preview")
    assert "后端" in page.locator("#agentSwitchCurrent").inner_text()
    page.locator("#agentSwitchAgent").select_option("qwen")
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    post = last_call(page, "/members/member-be/switch")
    assert post["body"]["messageId"] == 102
    assert post["body"]["mode"] == "once"
    assert post["body"]["agentId"] == "qwen"
    assert post["body"]["expectedAgentId"] == "codex"

    # Paging away the original message still resolves it from the bounded sender cache.
    page.evaluate(
        """() => {
          state.detail.hasOlder = true;
          state.detail.hasNewer = true;
          state.detail.messages = [{ id: 201, senderType: 'user', senderName: '用户', content: 'newer page', status: 'completed' }];
        }"""
    )
    open_modal(page, "", {"messageId": 102, "agentId": "qwen"})
    last_call(page, "/members/member-be/switch-preview")
    assert "后端" in page.locator("#agentSwitchCurrent").inner_text()

    # A paged history window is not the latest message; never substitute its max id.
    page.evaluate(
        """() => {
          window.__previewResponder = async () => ({
            summary: '无范围摘要', messageCount: 1, fileCount: 0, attachmentCount: 0,
            throughId: null, running: false, history: [], matches: []
          });
        }"""
    )
    open_modal(page, "", {"messageId": 102, "agentId": "qwen"})
    assert page.locator("#btnAgentSwitchConfirm").is_disabled()

    page.evaluate(
        """() => {
          window.__previewResponder = async () => ({
            summary: '服务端最新范围', messageCount: 100, fileCount: 0, attachmentCount: 0,
            throughId: 500, running: false, history: [], matches: []
          });
        }"""
    )
    page.locator("#agentSwitchSearch").press("Enter")
    page.wait_for_function("!document.getElementById('btnAgentSwitchConfirm').disabled")
    assert "#500" in page.locator("#agentSwitchStats").inner_text()
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    assert last_call(page, "/switch")["body"]["throughId"] == 500

    # Removed role's senderMemberId must not fall back to the sole remaining role
    # (backend ResolveRetryMember rejects it), while legacy null senderMemberId can.
    removed_role_html, legacy_html = page.evaluate(
        """() => {
          state.detail.members = [state.detail.members[0]];
          return [
            window.agentSwitch.errorActions({ id: 301, senderType: 'agent', status: 'error', failureKind: 'network',
              senderMemberId: 'member-removed', senderAgentId: 'codex', senderName: '已移除 (Codex CLI)' }),
            window.agentSwitch.errorActions({ id: 302, senderType: 'agent', status: 'error', failureKind: 'network',
              senderMemberId: null, senderAgentId: 'codex', senderName: 'Codex CLI' })
          ];
        }"""
    )
    assert "data-switch-member=" not in removed_role_html
    assert 'data-switch-member="member-fe"' in legacy_html


def verify_search_debounce_dedupe_abort_and_cancel(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"agentId": "codex"})
    base_calls = len([c for c in page.evaluate("window.__calls") if "/switch-preview" in c["url"]])

    # Debounce immediately locks Confirm so a stale preview cannot be submitted.
    page.locator("#agentSwitchSearch").fill("未提交关键词")
    assert page.locator("#btnAgentSwitchConfirm").is_disabled()
    assert "未提交关键词" in page.locator("#agentSwitchStats").inner_text()

    # Enter during IME composition must not trigger a search.
    prevented = page.evaluate(
        """() => {
          const e = new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true, isComposing: true });
          document.getElementById('agentSwitchSearch').dispatchEvent(e);
          return e.defaultPrevented;
        }"""
    )
    assert prevented is False
    assert len([c for c in page.evaluate("window.__calls") if "/switch-preview" in c["url"]]) == base_calls
    page.wait_for_timeout(350)
    debounced = [c for c in page.evaluate("window.__calls") if "/switch-preview" in c["url"]]
    assert len(debounced) == base_calls + 1
    assert parse_qs(urlsplit(debounced[-1]["url"]).query)["query"] == ["未提交关键词"]

    # Explicit Enter cancels the pending debounce and issues exactly one request.
    page.locator("#agentSwitchSearch").fill("立即检索词")
    page.locator("#agentSwitchSearch").press("Enter")
    page.wait_for_function(PREVIEW_READY)
    page.wait_for_timeout(350)
    preview_calls = [c for c in page.evaluate("window.__calls") if "/switch-preview" in c["url"]]
    assert len(preview_calls) == base_calls + 2
    assert parse_qs(urlsplit(preview_calls[-1]["url"]).query)["query"] == ["立即检索词"]
    assert page.locator("#btnAgentSwitchConfirm").is_enabled()

    # Repeated Enter on the same in-flight query dedupes; a new query aborts the old one.
    page.evaluate(
        """() => {
          window.__previewLog = [];
          window.__rawResolvers = [];
          window.__abortedCount = 0;
          window.__previewResponder = (url, options) => new Promise((resolve, reject) => {
            const entry = { url, signalAborted: false };
            window.__previewLog.push(entry);
            window.__rawResolvers.push(resolve);
            options.signal.addEventListener('abort', () => {
              entry.signalAborted = true;
              window.__abortedCount += 1;
              reject(new DOMException('Aborted', 'AbortError'));
            }, { once: true });
          });
          document.getElementById('agentSwitchSearch').value = '同一个词';
          for (let i = 0; i < 4; i++) {
            document.getElementById('agentSwitchSearch').dispatchEvent(
              new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })
            );
          }
        }"""
    )
    assert len(page.evaluate("window.__previewLog")) == 1
    assert page.evaluate("window.__abortedCount") == 0
    assert page.locator("#agentSwitchSearchBtn").inner_text() == "取消加载"
    assert page.locator("#btnAgentSwitchConfirm").is_disabled()

    page.locator("#agentSwitchSearch").fill("第二个词")
    page.locator("#agentSwitchSearch").press("Enter")
    assert len(page.evaluate("window.__previewLog")) == 2
    assert page.evaluate("window.__abortedCount") == 1
    assert page.evaluate("window.__previewLog[0].signalAborted") is True

    # Even a non-cooperative late resolve from the aborted request cannot win.
    page.evaluate(
        """() => {
          window.__rawResolvers[0]({ summary: '过期结果不应覆盖', messageCount: 99, fileCount: 0, attachmentCount: 0,
            throughId: 999, running: false, history: [], matches: [] });
        }"""
    )
    page.wait_for_timeout(50)
    assert page.locator("#agentSwitchSummary").input_value() != "过期结果不应覆盖"
    page.evaluate(
        """() => {
          window.__rawResolvers[1]({ summary: '最新交接摘要', messageCount: 8, fileCount: 1, attachmentCount: 0,
            throughId: 88, running: false, history: [], matches: [] });
        }"""
    )
    page.wait_for_function("document.getElementById('agentSwitchSummary').value === '最新交接摘要'")
    assert "#88" in page.locator("#agentSwitchStats").inner_text()
    assert page.locator("#btnAgentSwitchConfirm").is_enabled()

    # Cancelling a non-initial search keeps the modal and restores loaded query/preview.
    page.locator("#agentSwitchSearch").fill("第三次检索")
    page.locator("#agentSwitchSearch").press("Enter")
    assert len(page.evaluate("window.__previewLog")) == 3
    assert page.locator("#agentSwitchSearchBtn").inner_text() == "取消加载"
    page.locator("#agentSwitchSearchBtn").click()
    assert page.locator("#modalAgentSwitch").is_visible()
    assert page.evaluate("window.__abortedCount") == 2
    assert page.locator("#agentSwitchSearch").input_value() == "第二个词"
    assert page.locator("#agentSwitchStats").inner_text() == "已取消加载"
    assert page.locator("#agentSwitchSummary").input_value() == "最新交接摘要"
    assert page.locator("#btnAgentSwitchConfirm").is_enabled()

    # Cancelling the initial load disables Confirm and guides reload via 搜索.
    close_modal(page)
    page.evaluate("window.agentSwitch.open('member-1', { agentId: 'codex' })")
    page.wait_for_function("document.getElementById('agentSwitchSearchBtn').textContent === '取消加载'")
    page.locator("#agentSwitchSearchBtn").click()
    assert page.locator("#agentSwitchStats").inner_text() == "已取消加载"
    assert page.locator("#btnAgentSwitchConfirm").is_disabled()
    assert "「搜索」" in page.locator("#agentSwitchFooterHint").inner_text()
    page.evaluate("window.__previewResponder = null")
    page.locator("#agentSwitchSearchBtn").click()
    page.wait_for_function(PREVIEW_READY)
    assert page.locator("#btnAgentSwitchConfirm").is_enabled()

    # Backend clamps query to 180 chars; client caps before sending too.
    page.locator("#agentSwitchSearch").fill("x" * 300)
    page.locator("#agentSwitchSearch").press("Enter")
    page.wait_for_function(PREVIEW_READY)
    last_url = last_call(page, "/switch-preview")["url"]
    assert len(parse_qs(urlsplit(last_url).query)["query"][0]) == 180
    assert page.locator("#agentSwitchSearch").input_value() == "x" * 180


def verify_non_wait_submit_external_hide_and_late_success(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"agentId": "codex"})
    assert page.locator("#agentSwitchBusySection").is_hidden()
    page.evaluate(
        """() => {
          window.__switchResponder = (_, body, signal) => new Promise((resolve, reject) => {
            window.__submitSignal = signal;
            signal.addEventListener('abort', () => {
              window.__submitAborted = true;
              reject(new DOMException('Cancelled', 'AbortError'));
            }, { once: true });
          });
        }"""
    )
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("!!window.__submitSignal")
    assert page.locator("#agentSwitchCancelBtn").is_disabled()
    assert page.locator("#agentSwitchCancelBtn").inner_text() == "取消"

    page.evaluate("document.getElementById('modalAgentSwitch').hidden = true")
    page.wait_for_function("window.__submitAborted === true")
    assert page.evaluate("document.getElementById('appShell').inert") is False
    assert not page.evaluate("window.__toasts.some(t => t.type === 'error')")

    # Non-cooperative server still commits after external close + reopen on another
    # member: late success reconciles room state without closing the new modal.
    open_modal(page, "member-1", {"agentId": "codex"})
    page.evaluate(
        """() => {
          window.__switchResponder = () => new Promise(resolve => { window.__resolveLateSwitch = resolve; });
        }"""
    )
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("typeof window.__resolveLateSwitch === 'function'")
    page.evaluate("document.getElementById('modalAgentSwitch').hidden = true")
    open_modal(page, "member-2", {"agentId": "claude"})
    refresh_before = page.evaluate("window.__refreshCount")
    page.evaluate("window.__toasts = []; window.__resolveLateSwitch({ started: true, agentName: 'Codex CLI' })")
    page.wait_for_function(f"window.__refreshCount > {refresh_before}")
    assert page.locator("#modalAgentSwitch").is_visible()
    assert "Codex CLI" in page.locator("#agentSwitchCurrent").inner_text()
    assert page.locator("#agentSwitchAgent").input_value() == "claude"
    assert not any("已切换到 Codex CLI" in t for t in toast_texts(page))


def verify_recovery_submit_lock_and_draft_preservation(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"agentId": "codex"})
    page.locator("#agentSwitchAgent").select_option("qwen")
    page.locator('input[name="agentSwitchMode"][value="once"]').check()
    page.locator("#agentSwitchSummary").fill("用户改过的摘要")
    preview_base = len([c for c in page.evaluate("window.__calls") if "/switch-preview" in c["url"]])

    page.evaluate(
        """() => {
          window.__recoveryCalls = 0;
          window.__refreshHook = () => {
            window.__recoveryCalls += 1;
            if (window.__recoveryCalls === 1) {
              return new Promise(resolve => { window.__releaseRecovery = resolve; });
            }
            return Promise.resolve();
          };
          let failOnce = true;
          window.__switchResponder = () => {
            if (failOnce) {
              failOnce = false;
              return Promise.reject(new Error('并发冲突：成员已被其他操作修改'));
            }
            return Promise.resolve({ started: true, agentName: 'Qwen Code' });
          };
        }"""
    )
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("typeof window.__releaseRecovery === 'function'")

    # While recovery refresh is still pending, Confirm stays locked and form choices stay intact.
    assert page.locator("#btnAgentSwitchConfirm").is_disabled()
    assert page.locator("#agentSwitchAgent").is_enabled()
    assert page.locator("#agentSwitchAgent").input_value() == "qwen"
    assert page.locator("#agentSwitchSummary").input_value() == "用户改过的摘要"
    page.evaluate("document.getElementById('btnAgentSwitchConfirm').click()")
    assert len([c for c in page.evaluate("window.__calls") if c["url"].endswith("/switch")]) == 1

    # A search draft typed during recovery is searched once (debounce cancelled by resync).
    page.locator("#agentSwitchSearch").fill("恢复期间检索词")
    page.evaluate("window.__releaseRecovery()")
    page.wait_for_function("!document.getElementById('btnAgentSwitchConfirm').disabled")
    page.wait_for_timeout(400)
    search_calls = [
        c for c in page.evaluate("window.__calls")
        if "/switch-preview" in c["url"] and "query=" in c["url"]
    ]
    assert len(search_calls) == 1
    assert parse_qs(urlsplit(search_calls[0]["url"]).query)["query"] == ["恢复期间检索词"]
    assert len([c for c in page.evaluate("window.__calls") if "/switch-preview" in c["url"]]) == preview_base + 1
    assert page.locator("#agentSwitchAgent").input_value() == "qwen"
    assert page.locator("#agentSwitchSummary").input_value() == "用户改过的摘要"

    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    posts = [c for c in page.evaluate("window.__calls") if c["url"].endswith("/switch")]
    assert len(posts) == 2
    assert posts[-1]["body"]["agentId"] == "qwen"
    assert posts[-1]["body"]["mode"] == "once"
    assert posts[-1]["body"]["summary"] == "用户改过的摘要"


def verify_dom_write_budget_and_backup_cache(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"agentId": "codex"})
    page.locator("#agentSwitchModel").select_option("__custom__")
    budget = page.evaluate(
        """async () => {
          const modal = document.getElementById('modalAgentSwitch');
          const input = document.getElementById('agentSwitchCustomModel');
          input.focus();
          let records = 0, added = 0;
          const observer = new MutationObserver(list => {
            records += list.length;
            for (const item of list) added += item.addedNodes.length;
          });
          observer.observe(modal, { childList: true, subtree: true, characterData: true, attributes: true });
          for (let i = 1; i <= 40; i++) {
            input.value = 'my-custom-model-' + i;
            input.dispatchEvent(new Event('input', { bubbles: true }));
          }
          await new Promise(resolve => setTimeout(resolve, 0));
          observer.disconnect();
          return { records, added };
        }"""
    )
    assert budget["added"] == 0, budget
    assert budget["records"] < 15, budget

    page.locator("#agentSwitchCustomModel").fill("  my-final-model  ")
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    assert last_call(page, "/switch")["body"]["model"] == "my-final-model"

    # One timeline render calls errorActions many times synchronously. Backups and
    # risk scans should be computed once per microtask, then refresh on later ticks.
    page.evaluate(
        """() => {
          for (let i = 0; i < 45; i++) {
            state.agents.push({ id: 'bulk-' + i, name: 'Bulk Agent ' + i, handle: 'bulk-' + i, driver: 'Acp',
              installed: true, enabled: true, authStatus: 'logged_in', defaultModel: '', availableModels: [] });
          }
          window.__previewResponder = async () => ({
            summary: '带历史风险的摘要', messageCount: 500, fileCount: 0, attachmentCount: 0,
            throughId: 41, running: false, matches: [],
            history: Array.from({ length: 50 }, (_, i) => ({
              id: 'h-' + i, fromName: 'Removed Historical Agent ' + i, toName: 'Qwen Code',
              reason: 'quota', mode: 'switch'
            }))
          });
        }"""
    )
    open_modal(page, "member-1", {})
    close_modal(page)

    batch = page.evaluate(
        """() => {
          window.__executableCalls = 0;
          const msg = { id: 901, senderType: 'agent', status: 'error', failureKind: 'quota',
            senderMemberId: 'member-1', senderAgentId: 'claude', senderName: 'Claude Code' };
          const first = window.agentSwitch.errorActions(msg);
          const identical = Array.from({ length: 200 }, () => window.agentSwitch.errorActions(msg)).every(h => h === first);
          return { calls: window.__executableCalls, first, identical };
        }"""
    )
    assert batch["identical"] is True
    assert batch["calls"] <= 2, batch["calls"]
    assert 'data-switch-agent="qwen"' in batch["first"]
    assert "as-backup-chip" in batch["first"]

    # Next tick recomputes against updated auth status (cache does not go stale).
    fresh = page.evaluate(
        """() => {
          state.agents.find(a => a.id === 'qwen').authStatus = 'logged_out';
          return window.agentSwitch.errorActions({ id: 902, senderType: 'agent', status: 'error', failureKind: 'rate',
            senderMemberId: 'member-1', senderAgentId: 'claude', senderName: 'Claude Code' });
        }"""
    )
    assert 'data-switch-agent="qwen"' not in fresh
    assert 'data-switch-agent="bulk-0"' in fresh


def verify_old_session_races_are_closed(page: Page) -> None:
    load_ui(page)
    # A preview from a session that is no longer active must not populate the
    # modal or borrow the newly active session's messages as its fallback range.
    page.evaluate(
        """() => {
          window.__previewResponder = () => new Promise(resolve => { window.__lateOldPreview = resolve; });
          window.agentSwitch.open('member-1', { agentId: 'codex' });
        }"""
    )
    page.wait_for_function("typeof window.__lateOldPreview === 'function'")
    page.evaluate(
        """() => {
          state.activeId = 'conv-2';
          state.detail = {
            conversation: { id: 'conv-2', kind: 'group', title: '新会话' },
            members: [{ id: 'member-1', agentId: 'deepseek', agentName: 'DeepSeek Harness' }],
            messages: [{ id: 999, senderType: 'user', content: '另一会话的最新消息' }]
          };
          window.__lateOldPreview({ summary: '旧会话迟到预览', messageCount: 1, throughId: null,
            running: false, history: [], matches: [] });
        }"""
    )
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    assert page.locator("#agentSwitchSummary").input_value() != "旧会话迟到预览"

    # A transient activeId/detail mismatch must not open a switch target bound
    # to one session with a member snapshot from another.
    calls_before = len(page.evaluate("window.__calls"))
    opened = page.evaluate(
        """() => {
          state.detail.conversation.id = 'conv-1';
          return window.agentSwitch.open('member-1', { agentId: 'codex' });
        }"""
    )
    assert opened is False
    assert len(page.evaluate("window.__calls")) == calls_before

    # Conflict recovery refresh racing a session switch cannot merge the new
    # session's member or restart preview loads for the old session.
    page.evaluate(
        """() => {
          state.activeId = 'conv-1';
          state.detail = {
            conversation: { id: 'conv-1', kind: 'group', title: '交付群聊' },
            members: [{ id: 'member-1', agentId: 'claude', agentName: 'Claude Code', agentHandle: 'claude' }],
            messages: [{ id: 41 }]
          };
          window.__previewResponder = null;
        }"""
    )
    open_modal(page, "member-1", {"agentId": "codex"})
    preview_calls = len([c for c in page.evaluate("window.__calls") if "/switch-preview" in c["url"]])
    page.evaluate(
        """() => {
          window.__switchResponder = async () => { throw new Error('成员已被其他操作切换'); };
          window.__refreshHook = () => new Promise(resolve => { window.__releaseOldRecovery = resolve; });
        }"""
    )
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("typeof window.__releaseOldRecovery === 'function'")
    page.evaluate(
        """() => {
          state.activeId = 'conv-2';
          state.detail.conversation = { id: 'conv-2', kind: 'group', title: '新会话' };
          state.detail.members[0].agentId = 'deepseek';
          state.detail.members[0].agentName = 'DeepSeek Harness';
          window.__releaseOldRecovery();
        }"""
    )
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    assert len([c for c in page.evaluate("window.__calls") if "/switch-preview" in c["url"]]) == preview_calls
    assert not any("已切换到" in t for t in toast_texts(page))


def verify_recovery_blocks_search_and_overlap(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"agentId": "codex"})
    page.evaluate(
        """() => {
          window.__previewUrls = [];
          window.__previewResponder = (url) => {
            window.__previewUrls.push(url);
            return Promise.resolve(window.__defaultPreview());
          };
          window.__switchCalls = 0;
          window.__switchResponder = () => {
            window.__switchCalls += 1;
            if (window.__switchCalls === 1) return Promise.reject(new Error('成员已被其他操作切换'));
            return new Promise(() => {});
          };
          window.__refreshHook = () => new Promise(resolve => { window.__releaseRecovery = resolve; });
        }"""
    )
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("typeof window.__releaseRecovery === 'function'")
    assert page.locator("#btnAgentSwitchConfirm").is_disabled()
    assert page.locator("#agentSwitchSearchBtn").is_disabled()

    # Neither Enter nor the debounce may start preview requests against a room
    # whose recovery refresh has not finished yet.
    page.locator("#agentSwitchSearch").fill("恢复期草稿")
    page.locator("#agentSwitchSearch").press("Enter")
    page.locator("#agentSwitchSearch").fill("恢复期最终词")
    page.wait_for_timeout(400)
    assert page.evaluate("window.__previewUrls.length") == 0
    assert page.locator("#btnAgentSwitchConfirm").is_disabled()

    page.evaluate("document.getElementById('btnAgentSwitchConfirm').click()")
    assert page.evaluate("window.__switchCalls") == 1

    page.evaluate("window.__releaseRecovery()")
    page.wait_for_function(PREVIEW_READY)
    assert len(page.evaluate("window.__previewUrls")) == 1
    assert parse_qs(
        urlsplit(page.evaluate("window.__previewUrls[0]")).query
    )["query"] == ["恢复期最终词"]
    assert page.locator("#btnAgentSwitchConfirm").is_enabled()


def verify_modal_recovers_hidden_focus_and_stale_session(page: Page) -> None:
    load_ui(page)
    page.evaluate("window.__previewRunning = true")
    open_modal(page, "member-1", {"agentId": "codex"})
    page.locator('input[name="agentSwitchBusy"][value="wait"]').focus()
    page.evaluate("window.__previewRunning = false")
    page.evaluate("""() => {
      const search = document.getElementById('agentSwitchSearch');
      search.value = '触发刷新';
      search.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    }""")
    page.wait_for_function("document.getElementById('agentSwitchBusySection').hidden")
    assert page.evaluate(
        """() => {
          const active = document.activeElement;
          const dialog = document.querySelector('#modalAgentSwitch [role="dialog"]');
          return !!active && dialog.contains(active) && !active.closest('[hidden]');
        }"""
    )

    # Switching rooms while the preview is idle must not leave the old modal
    # interactive (and the new room inert) until another network callback runs.
    page.evaluate(
        """() => {
          state.activeId = 'conv-2';
          state.detail = {
            conversation: { id: 'conv-2', kind: 'group', title: '另一会话' },
            members: [{ id: 'member-2', agentId: 'qwen', agentName: 'Qwen Code' }],
            messages: []
          };
        }"""
    )
    page.evaluate("""() => {
      const input = document.getElementById('agentSwitchSummary');
      input.dispatchEvent(new Event('input', { bubbles: true }));
    }""")
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    assert page.evaluate("document.getElementById('appShell').inert") is False


def verify_shared_model_capabilities_and_provider_sources(page: Page) -> None:
    load_ui(page)
    result = page.evaluate(
        """async () => {
          const me = await import('/model-efforts.js');
          const nativeAgent = {
            id: 'cli', driver: 'Claude', defaultModel: 'shared',
            availableModels: [
              { id: 'shared', supportedEfforts: ['low'] },
              { id: 'invalid-only', supportedEfforts: ['low'] },
              { id: 'native-only', supportedEfforts: ['medium'] }
            ]
          };
          const provider = {
            id: 'relay', driver: 'OpenAiCompatible', enabled: true,
            availableModels: [
              { id: 'shared', supportedEfforts: ['high', 'xhigh'] },
              { id: 'invalid-only', supportedEfforts: ['not-an-effort'] }
            ]
          };
          const nonProvider = {
            id: 'fake-relay', driver: 'Codex',
            availableModels: [{ id: 'borrowed', supportedEfforts: ['minimal'] }]
          };
          const agents = [nativeAgent, provider, nonProvider];
          const agy = {
            id: 'antigravity', driver: 'StreamJson', defaultModel: 'gemini-high',
            availableModels: [{ id: 'gemini-high', supportedEfforts: ['low'] }, { id: 'gemini-max' }]
          };
          return {
            providerLevels: me.resolveModelEfforts(nativeAgent, 'relay::relay::shared', agents),
            invalidProviderLevels: me.resolveModelEfforts(nativeAgent, 'relay::relay::invalid-only', agents),
            nativeFallbackLevels: me.resolveModelEfforts(nativeAgent, 'relay::relay::native-only', agents),
            nonProviderRoute: me.resolveModelEfforts(nativeAgent, 'relay::fake-relay::borrowed', agents),
            agyLevels: me.resolveModelEfforts(agy, 'gemini-high', [agy]),
            savedExact: me.savedModelEffort(
              { modelDefaultEfforts: { 'CLI::Shared-High': 'high', 'cli::shared': 'low' } },
              { id: 'cli' }, 'shared-high'
            )
          };
        }"""
    )
    assert result["providerLevels"] == {"mode": "fixed", "levels": ["high", "xhigh"]}
    # A declared non-empty provider list wins over native models even if its values
    # normalize to nothing (backend inserts it into AvailableModels first).
    assert result["invalidProviderLevels"] == {"mode": "fixed", "levels": []}
    assert result["nativeFallbackLevels"] == {"mode": "fixed", "levels": ["medium"]}
    # A non-provider agent ID in relay::... must not donate its model catalog.
    assert result["nonProviderRoute"] == {
        "mode": "fixed", "levels": ["low", "medium", "high", "xhigh", "max"]
    }
    # AGY native variants are sibling model IDs, not static SupportedEfforts metadata.
    assert result["agyLevels"] == {"mode": "fixed", "levels": ["high", "max"]}
    assert result["savedExact"] == "high"


def verify_model_effort_auto_and_failover_normalization(page: Page) -> None:
    load_ui(page)
    page.evaluate(
        """() => {
          state.settings.modelDefaultEfforts = { 'claude::claude-opus-4-1': 'max' };
          state.detail.members[0].modelOverride = '';
          state.detail.members[0].reasoningEffortOverride = '';
        }"""
    )
    open_modal(page, "member-1", {"agentId": "claude", "model": "CLAUDE-OPUS-4-1"})
    # Case-insensitive catalog match selects the canonical option without opening custom mode.
    assert page.locator("#agentSwitchModel").input_value() == "claude-opus-4-1"
    assert page.locator("#agentSwitchCustomModel").is_hidden()
    # Remembered model defaults stay 'auto' so the server keeps resolving model defaults,
    # and never leak into a different model as a member-level explicit override.
    assert page.locator("#agentSwitchEffort").input_value() == "auto"
    assert "最大 (max)" in page.locator("#agentSwitchEffortHint").inner_text()
    page.locator("#agentSwitchModel").select_option("claude-sonnet-4-5")
    assert page.locator("#agentSwitchEffort").input_value() == "auto"
    assert "最大 (max)" not in page.locator("#agentSwitchEffortHint").inner_text()
    page.locator("#agentSwitchModel").select_option("claude-opus-4-1")
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function("document.getElementById('modalAgentSwitch').hidden")
    body = last_call(page, "/switch")["body"]
    assert body["model"] == "claude-opus-4-1"
    assert body["reasoningEffort"] == ""

    page.evaluate(
        """() => {
          state.settings.agentFailover = {
            enabled: true, automatic: false, agentIds: [' QWEN ', 'codex'],
            triggers: [' QUOTA '], notify: true, preserveSession: true
          };
        }"""
    )
    open_modal(page, "member-1", {"agentId": "claude", "reason": "quota"})
    assert "故障备援" in page.locator("#agentSwitchQuotaWarn").inner_text()
    first_backup = page.locator("#agentSwitchBackup [data-as-pick-agent]").first
    assert first_backup.get_attribute("data-as-pick-agent") == "qwen"
    close_modal(page)

    shared = page.evaluate(
        """async () => {
          await new Promise(resolve => setTimeout(resolve, 0));
          const html = window.agentSwitch.errorActions({
            id: 950, senderType: 'agent', status: 'error', failureKind: 'quota',
            senderMemberId: 'member-1', senderAgentId: 'CLAUDE', senderName: 'Claude Code'
          });
          const chipIds = [...html.matchAll(/data-switch-agent="([^"]+)"/g)].map(m => m[1]);
          const { createFailoverSettings } = await import('/agent-failover.js');
          const host = document.createElement('div');
          host.id = 'agentFailoverSettings';
          document.body.appendChild(host);
          const panel = createFailoverSettings({ state, escapeHtml: window.escapeHtml });
          panel.render();
          const addValues = [...host.querySelectorAll('[data-af-add-select] option')].map(o => o.value);
          const unavailableRows = host.querySelectorAll('.af-row.is-unavailable').length;
          const read = panel.read();
          host.remove();
          return { chipIds, addValues, unavailableRows, read };
        }"""
    )
    assert shared["chipIds"][0] == "qwen"
    assert all(keyOf not in shared["chipIds"] for keyOf in ("claude", "CLAUDE"))
    assert "claude" in shared["addValues"]
    assert not {"relay", "gemini", "robot"}.intersection(shared["addValues"])
    assert shared["unavailableRows"] == 0
    assert shared["read"]["agentIds"] == ["QWEN", "codex"]


def verify_failover_priority_drag_and_preservation(page: Page) -> None:
    load_ui(page)
    setup = page.evaluate(
        """async () => {
          const { createFailoverSettings, normalizeFailoverSettings } = await import('/agent-failover.js');
          const host = document.createElement('div');
          host.id = 'agentFailoverSettings';
          document.body.appendChild(host);
          state.settings.agentFailover = {
            enabled: true, automatic: false,
            agentIds: ['qwen', 'offline-x', 'codex', 'gemini'],
            triggers: ['model', 'quota'], notify: false, preserveSession: true,
            retryBudget: 7, futureFlag: false
          };
          const panel = createFailoverSettings({
            state, escapeHtml: window.escapeHtml, getExecutableAgents: window.getExecutableAgents
          });
          const beforeRender = panel.read();
          const unopened = createFailoverSettings({
            state: { settings: { agentFailover: { enabled: true, agentIds: ['codex'] } } }
          });
          window.__fo = { panel, unopened, beforeRender };
          panel.render();
          return {
            beforeRender,
            legacy: normalizeFailoverSettings(undefined),
            dedup: normalizeFailoverSettings({ agentIds: [' A ', 'a', '', 'B'], triggers: [] })
          };
        }"""
    )
    assert setup["beforeRender"]["agentIds"] == ["qwen", "offline-x", "codex", "gemini"]
    assert setup["beforeRender"]["retryBudget"] == 7
    assert setup["beforeRender"]["futureFlag"] is False
    assert setup["beforeRender"]["triggers"] == ["quota", "model"]
    assert setup["legacy"] == {
        "enabled": False, "automatic": False, "agentIds": [],
        "triggers": ["quota", "balance"], "notify": True, "preserveSession": True,
    }
    assert setup["dedup"]["agentIds"] == ["A", "B"]
    assert setup["dedup"]["triggers"] == ["quota", "balance"]

    row_ids_js = "[...document.querySelectorAll('#agentFailoverSettings [data-af-row]')].map(r => r.dataset.failoverId)"

    def assert_order(expected):
        assert page.evaluate("window.__fo.panel.read().agentIds") == expected
        assert page.evaluate(row_ids_js) == expected
        # Offline/uninstalled entries stay rendered until explicitly cleaned.
        for oid in ("offline-x", "gemini"):
            if oid in expected:
                assert page.locator(f'[data-failover-id="{oid}"]').evaluate(
                    "el => el.classList.contains('is-unavailable')"
                ) is True

    assert_order(["qwen", "offline-x", "codex", "gemini"])
    assert page.locator('[data-failover-id="qwen"] [data-af-move="up"]').is_disabled()

    # Keyboard activation of priority buttons keeps DOM, draft and focus aligned.
    page.locator('[data-failover-id="codex"] [data-af-move="up"]').focus()
    page.keyboard.press("Enter")
    assert_order(["qwen", "codex", "offline-x", "gemini"])
    assert page.evaluate("document.activeElement.outerHTML").find('data-af-move="up"') >= 0
    assert page.evaluate("document.activeElement.closest('[data-af-row]').dataset.failoverId") == "codex"

    page.locator('[data-failover-id="offline-x"] [data-af-move="down"]').focus()
    page.keyboard.press("Space")
    assert_order(["qwen", "codex", "gemini", "offline-x"])
    # Moved to last row: disabled Down falls back to Up on the same row.
    active = page.evaluate(
        '() => ({ move: document.activeElement.dataset.afMove, id: document.activeElement.closest("[data-af-row]").dataset.failoverId })'
    )
    assert active == {"move": "up", "id": "offline-x"}

    def drag(kind, row_id, position=None):
        return page.evaluate(
            """([kind, rowId, position]) => {
              const el = document.querySelector(`[data-failover-id="${rowId}"]`);
              const r = el.getBoundingClientRect();
              const y = position === 'top' ? r.top + 2 : position === 'bottom' ? r.bottom - 2 : r.top + r.height / 2;
              const ev = new DragEvent(kind, { bubbles: true, cancelable: true, clientY: y, dataTransfer: window.__dt });
              el.dispatchEvent(ev);
              return ev.defaultPrevented;
            }""",
            [kind, row_id, position],
        )

    page.evaluate("window.__dt = new DataTransfer()")
    drag("dragstart", "offline-x")
    assert page.locator('[data-failover-id="offline-x"].is-dragging').count() == 1
    drag("dragover", "qwen", "top")
    assert page.locator('[data-failover-id="qwen"].drag-over-before').count() == 1
    # Drop clientY near bottom must still honor the indicator shown during dragover.
    drag("drop", "qwen", "bottom")
    assert_order(["offline-x", "qwen", "codex", "gemini"])
    assert page.evaluate("document.querySelectorAll('.is-dragging, .drag-over-before, .drag-over-after').length") == 0

    # Move qwen after last (offline) gemini via dragover/drop.
    drag("dragstart", "qwen")
    drag("dragover", "gemini", "bottom")
    assert page.locator('[data-failover-id="gemini"].drag-over-after').count() == 1
    drag("drop", "gemini", "bottom")
    assert_order(["offline-x", "codex", "gemini", "qwen"])

    # Self drop is a no-op and clears markers.
    drag("dragstart", "codex")
    drag("dragover", "codex", "top")
    assert page.evaluate("document.querySelectorAll('.drag-over-before, .drag-over-after').length") == 0
    drag("drop", "codex", "bottom")
    assert_order(["offline-x", "codex", "gemini", "qwen"])

    # External text drop matching an agent id must not reorder the list.
    external_prevented = page.evaluate(
        """() => {
          const dt = new DataTransfer();
          dt.setData('text/plain', 'gemini');
          const t = document.querySelector('[data-failover-id="offline-x"]');
          const r = t.getBoundingClientRect();
          const ev = new DragEvent('drop', { bubbles: true, cancelable: true, clientY: r.top + 2, dataTransfer: dt });
          t.dispatchEvent(ev);
          return ev.defaultPrevented;
        }"""
    )
    assert external_prevented is False
    assert_order(["offline-x", "codex", "gemini", "qwen"])

    # Aborted drag cleans markers without reordering.
    drag("dragstart", "codex")
    drag("dragover", "gemini", "bottom")
    drag("dragend", "codex")
    assert page.evaluate("document.querySelectorAll('.is-dragging, .drag-over-before, .drag-over-after').length") == 0
    assert_order(["offline-x", "codex", "gemini", "qwen"])

    # Add / remove / clean keep the same order contract with offline entries.
    page.locator("[data-af-add-select]").select_option("claude")
    page.locator("[data-af-add]").click()
    assert_order(["offline-x", "codex", "gemini", "qwen", "claude"])
    page.locator('[data-failover-id="codex"] [data-af-remove]').click()
    assert_order(["offline-x", "gemini", "qwen", "claude"])
    page.locator("[data-af-clean]").click()
    assert_order(["qwen", "claude"])
    assert page.locator("[data-af-clean]").count() == 0

    # Toggles and triggers stay in sync without losing focus or unknown fields.
    page.locator('[data-af-toggle="enabled"]').focus()
    page.keyboard.press("Space")
    assert page.evaluate("window.__fo.panel.read().enabled") is False
    assert page.locator("[data-af-section].is-off .af-off-hint").is_visible()
    assert page.evaluate("document.activeElement.dataset.afToggle") == "enabled"
    page.keyboard.press("Space")
    assert page.evaluate("window.__fo.panel.read().enabled") is True
    assert page.locator(".af-off-hint").is_visible() is False

    page.locator('[data-af-trigger="quota"]').uncheck()
    assert page.evaluate("window.__fo.panel.read().triggers") == ["model"]
    page.locator('[data-af-trigger="model"]').click()
    assert page.evaluate("window.__fo.panel.read().triggers") == ["model"]
    assert page.locator('[data-af-trigger="model"]').is_checked()
    assert page.locator("[data-af-status]").inner_text() == "至少保留一个触发条件"
    page.locator('[data-af-trigger="rate"]').check()
    assert page.evaluate("window.__fo.panel.read().triggers") == ["rate", "model"]
    assert page.locator("[data-af-status]").inner_text() == ""
    assert page.locator(".af-trigger.is-checked input").evaluate_all(
        "els => els.every(el => el.checked) && document.querySelectorAll('.af-trigger.is-checked').length === document.querySelectorAll('[data-af-trigger]:checked').length"
    )

    final = page.evaluate(
        """() => {
          const { panel, unopened } = window.__fo;
          panel.read().agentIds.push('mutate');
          panel.read().triggers.push('mutate');
          return {
            read: panel.read(),
            unopened: unopened.read(),
            saved: state.settings.agentFailover
          };
        }"""
    )
    read = final["read"]
    assert read["agentIds"] == ["qwen", "claude"]
    assert read["triggers"] == ["rate", "model"]
    assert read["retryBudget"] == 7 and read["futureFlag"] is False
    assert final["unopened"]["agentIds"] == ["codex"]
    # Draft edits never mutate state.settings directly.
    assert final["saved"]["agentIds"] == ["qwen", "offline-x", "codex", "gemini"]
    assert final["saved"]["triggers"] == ["model", "quota"]


def verify_target_casing_and_resync_preserves_custom_model(page: Page) -> None:
    load_ui(page)
    open_modal(page, "member-1", {"agentId": "CODEX"})
    assert page.locator("#agentSwitchAgent").input_value() == "codex"

    page.locator("#agentSwitchModel").select_option("__custom__")
    page.locator("#agentSwitchCustomModel").fill("custom-codex-model")
    page.evaluate(
        """() => {
          window.__switchResponder = () => Promise.reject(new Error('成员已被其他操作切换'));
        }"""
    )
    page.locator("#btnAgentSwitchConfirm").click()
    page.wait_for_function(
        """() => window.__calls.filter(c => c.url.includes('/switch-preview')).length >= 2
          && !document.getElementById('btnAgentSwitchConfirm').disabled""",
        timeout=3000,
    )
    assert page.locator("#agentSwitchAgent").input_value() == "codex"
    assert page.locator("#agentSwitchCustomModel").is_visible()
    assert page.locator("#agentSwitchCustomModel").input_value() == "custom-codex-model"
    close_modal(page)


def main() -> None:
    tests = [
        verify_open_preview_status_and_direct_context,
        verify_agent_status_options_and_backups,
        verify_search_scopes_matches_and_edited_summary,
        verify_modes_and_error_card_defaults,
        verify_busy_wait_and_stop_choices,
        verify_failure_restores_form_and_retries,
        verify_conflict_and_busy_errors_resync,
        verify_concurrency_guards_and_stale_preview,
        verify_quota_risk_auth_hints_and_failover_note,
        verify_error_actions_html_safety_and_delegation,
        verify_keyboard_focus_cycle_and_modal_dismissal,
        verify_responsive_wide_and_narrow_layouts,
        verify_dark_and_light_theme_tokens,
        verify_reopen_reset_and_custom_model_context,
        verify_native_selects_survive_global_custom_select_init,
        verify_missing_preview_range_blocks_confirm,
        verify_multi_role_paging_and_retry_targeting,
        verify_search_debounce_dedupe_abort_and_cancel,
        verify_non_wait_submit_external_hide_and_late_success,
        verify_recovery_submit_lock_and_draft_preservation,
        verify_dom_write_budget_and_backup_cache,
        verify_old_session_races_are_closed,
        verify_recovery_blocks_search_and_overlap,
        verify_modal_recovers_hidden_focus_and_stale_session,
        verify_shared_model_capabilities_and_provider_sources,
        verify_model_effort_auto_and_failover_normalization,
        verify_failover_priority_drag_and_preservation,
        verify_target_casing_and_resync_preserves_custom_model,
    ]
    failures = []
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(channel="msedge")
        for test in tests:
            page = browser.new_page()
            page.set_default_timeout(4000)
            errors = []
            page.on("pageerror", lambda error: errors.append(str(error)))
            try:
                test(page)
                assert not errors, f"page errors: {errors}"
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
