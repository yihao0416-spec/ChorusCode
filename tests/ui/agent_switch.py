"""Exercise the in-place agent switch module against an isolated DOM fixture (no server).

The fixture loads the real wwwroot/agent-switch.js + agent-switch.css (plus the
app stylesheet for shared controls) and injects stub dependencies that mirror
the contract app.js passes to createAgentSwitch().
"""

from pathlib import Path
from urllib.parse import urlsplit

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
    window.__calls.push({ url, method, body });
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
  window.getExecutableAgents = () => window.state.agents.filter((a) => a.installed && a.enabled && a.driver !== 'OpenAiCompatible');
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
  window.refreshActiveConversation = async () => { window.__refreshCount += 1; };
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
        if path in ("/agent-switch.js", "/model-efforts.js", "/agent-switch.css", "/styles.css"):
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
