// In-place agent switching for single chat and group chat.
// Self-contained ES module: owns its modal DOM (mounted on document.body so it does
// not interfere with app.js modal bookkeeping), delegated click handling for
// error-card actions, focus/keyboard management, and all network/refresh flows.

const MODAL_ID = 'modalAgentSwitch';

const EFFORT_ORDER = ['minimal', 'low', 'medium', 'high', 'xhigh', 'max', 'ultra'];
const EFFORT_LABELS = {
  auto: '自动（跟随模型默认）',
  minimal: '极简 (minimal)',
  low: '低 (low)',
  medium: '中 (medium)',
  high: '高 (high)',
  xhigh: '极高 (xhigh)',
  max: '最大 (max)',
  ultra: '极限 (ultra)'
};
const VALID_MODES = new Set(['switch', 'continue', 'once']);
const MODE_LABELS = { continue: '切换并继续', switch: '仅切换', once: '仅本次' };
const MODE_CONFIRM_LABELS = { continue: '切换并继续', switch: '仅切换', once: '仅本次切换' };
const REASON_LABELS = {
  quota: '额度不足',
  balance: '余额不足',
  auth: '登录失效或未授权',
  rate: '触发限流',
  network: '网络异常',
  timeout: '响应超时',
  failures: '执行失败',
  model: '模型不可用',
  context: '上下文超限',
  unknown: '执行失败',
  cancelled: '已取消',
  manual: '手动切换',
  user: '手动切换'
};
const QUOTA_KINDS = new Set(['quota', 'balance']);
const SCARCITY_KINDS = new Set(['quota', 'balance', 'rate']);
const FAILURE_META = {
  quota: { badge: '额度不足', desc: '当前智能体额度已用尽，可切换到其他智能体继续这一轮。' },
  balance: { badge: '余额不足', desc: '当前智能体账户余额不足，可切换到其他智能体继续这一轮。' },
  auth: { badge: '登录失效', desc: '当前智能体登录已失效或未授权，可切换智能体，或重新登录后再试。' },
  rate: { badge: '触发限流', desc: '当前智能体请求被限流，可稍后重试或切换到其他智能体。' },
  network: { badge: '网络异常', desc: '执行过程中网络异常中断，可重试或切换智能体继续。' },
  timeout: { badge: '响应超时', desc: '当前智能体响应超时，可重试或切换智能体继续。' },
  failures: { badge: '执行失败', desc: '本轮执行出错，可切换到备用智能体继续。' },
  model: { badge: '模型不可用', desc: '当前模型不可用，可切换智能体或更换模型后继续。' },
  context: { badge: '上下文超限', desc: '当前会话上下文超出模型限制，切换智能体可基于交接摘要继续。' },
  cancelled: { badge: '已取消', desc: '这一轮执行已取消，可由其他智能体继续或重新发送。' },
  unknown: { badge: '执行失败', desc: '执行未完成，可重试或切换到其他智能体继续。' }
};

const WIDGET_HTML = `
<div id="modalAgentSwitch" class="as-backdrop" data-as-root="1" hidden>
  <div class="as-dialog" data-as-dialog="1" role="dialog" aria-modal="true" aria-labelledby="agentSwitchTitle" aria-describedby="agentSwitchSubtitle" tabindex="-1">
    <div class="as-header">
      <div class="as-heading">
        <h2 id="agentSwitchTitle">切换智能体</h2>
        <div id="agentSwitchSubtitle" class="as-subtitle"></div>
      </div>
      <button class="icon-btn as-close" id="agentSwitchCloseBtn" type="button" aria-label="关闭切换智能体窗口" data-as-close="1">✕</button>
    </div>
    <div class="as-body" id="agentSwitchBody">
      <div id="agentSwitchCurrent" class="as-current"></div>
      <div id="agentSwitchError" class="as-alert as-alert-error" role="alert" hidden></div>
      <section class="as-section" aria-labelledby="agentSwitchTargetTitle">
        <h3 id="agentSwitchTargetTitle" class="as-section-title">目标智能体</h3>
        <div class="as-field">
          <label class="field-label" for="agentSwitchAgent">选择要切换到的智能体</label>
          <select id="agentSwitchAgent" class="select-full"></select>
          <div id="agentSwitchAgentStatus" class="as-status"></div>
        </div>
        <div class="as-grid-2">
          <div class="as-field">
            <label class="field-label" for="agentSwitchModel">模型</label>
            <select id="agentSwitchModel" class="select-full"></select>
            <input id="agentSwitchCustomModel" class="input-compact as-custom-model" type="text" placeholder="输入自定义模型 ID（留空跟随默认）" aria-label="自定义模型 ID" autocomplete="off" spellcheck="false" hidden />
            <div id="agentSwitchModelHint" class="as-hint"></div>
          </div>
          <div class="as-field">
            <label class="field-label" for="agentSwitchEffort">思考强度</label>
            <select id="agentSwitchEffort" class="select-full"></select>
            <div id="agentSwitchEffortHint" class="as-hint"></div>
          </div>
        </div>
        <div id="agentSwitchBackup" class="as-backup" hidden></div>
        <div id="agentSwitchQuotaWarn" class="as-alert as-alert-warn" role="status" hidden></div>
        <div id="agentSwitchAuthWarn" class="as-alert as-alert-warn" role="alert" hidden></div>
      </section>
      <section class="as-section" aria-labelledby="agentSwitchModeTitle">
        <h3 id="agentSwitchModeTitle" class="as-section-title">切换方式</h3>
        <div class="as-mode-grid" role="radiogroup" aria-label="切换方式">
          <label class="as-choice">
            <input type="radio" name="agentSwitchMode" value="continue" />
            <span class="as-choice-body"><span class="as-choice-title">切换并继续</span><span class="as-choice-desc" id="agentSwitchContinueDesc">永久切换到新智能体，并立即继续当前任务</span></span>
          </label>
          <label class="as-choice">
            <input type="radio" name="agentSwitchMode" value="switch" />
            <span class="as-choice-body"><span class="as-choice-title">仅切换</span><span class="as-choice-desc">只更换该成员绑定的智能体/模型/强度，不触发新的回复</span></span>
          </label>
          <label class="as-choice">
            <input type="radio" name="agentSwitchMode" value="once" />
            <span class="as-choice-body"><span class="as-choice-title">仅本次</span><span class="as-choice-desc" id="agentSwitchOnceDesc">只由新智能体处理最近一轮一次，完成后自动恢复原智能体</span></span>
          </label>
        </div>
      </section>
      <section class="as-section as-busy-section" id="agentSwitchBusySection" aria-labelledby="agentSwitchBusyTitle" hidden>
        <h3 id="agentSwitchBusyTitle" class="as-section-title">当前会话正在执行</h3>
        <div class="as-alert as-alert-warn" id="agentSwitchBusyBanner">原智能体仍在输出或执行工具，请选择如何处理当前这一轮。</div>
        <div class="as-busy-grid" role="radiogroup" aria-label="忙时处理方式">
          <label class="as-choice as-choice-compact">
            <input type="radio" name="agentSwitchBusy" value="wait" />
            <span class="as-choice-body"><span class="as-choice-title">等待本轮结束再切换</span><span class="as-choice-desc">不打断当前输出，本轮结束后再应用切换</span></span>
          </label>
          <label class="as-choice as-choice-compact">
            <input type="radio" name="agentSwitchBusy" value="stop" />
            <span class="as-choice-body"><span class="as-choice-title">停止当前执行并切换</span><span class="as-choice-desc">立即停止正在进行的输出或工具调用，再应用切换</span></span>
          </label>
        </div>
      </section>
      <section class="as-section" aria-labelledby="agentSwitchPreviewTitle">
        <div class="as-section-head">
          <h3 id="agentSwitchPreviewTitle" class="as-section-title">交接预览</h3>
          <div id="agentSwitchStats" class="as-stats" role="status" aria-live="polite"></div>
        </div>
        <div class="as-search-row">
          <label class="as-sr-only" for="agentSwitchSearch">搜索要纳入交接的历史消息</label>
          <input id="agentSwitchSearch" class="input-compact" type="search" placeholder="搜索要纳入交接的历史消息…" autocomplete="off" />
          <button id="agentSwitchSearchBtn" class="btn btn-secondary btn-xs" type="button">搜索</button>
        </div>
        <div id="agentSwitchMatches" class="as-matches" aria-live="polite" hidden></div>
        <div id="agentSwitchPreviewError" class="as-alert as-alert-error" role="alert" hidden>
          <span id="agentSwitchPreviewErrorText"></span>
          <button id="agentSwitchPreviewRetry" class="btn btn-secondary btn-xs" type="button">重试加载</button>
        </div>
        <label class="field-label" for="agentSwitchSummary">交接摘要（可编辑）</label>
        <textarea id="agentSwitchSummary" class="textarea-compact" rows="5" placeholder="加载交接预览后，可在此修改要交给新智能体的摘要…" aria-describedby="agentSwitchSummaryHint"></textarea>
        <div id="agentSwitchSummaryHint" class="as-hint"></div>
      </section>
      <section class="as-section" id="agentSwitchHistorySection" aria-labelledby="agentSwitchHistoryTitle">
        <h3 id="agentSwitchHistoryTitle" class="as-section-title">切换历史</h3>
        <div id="agentSwitchHistory" class="as-history"></div>
      </section>
    </div>
    <div class="as-footer">
      <div class="as-footer-hint" id="agentSwitchFooterHint" aria-live="polite"></div>
      <div class="as-footer-actions">
        <button class="btn btn-ghost" id="agentSwitchCancelBtn" type="button" data-as-close="1">取消</button>
        <button class="btn btn-primary" id="btnAgentSwitchConfirm" type="button">切换并继续</button>
      </div>
    </div>
  </div>
</div>`;

export function createAgentSwitch(deps = {}) {
  const D = deps || {};

  const ui = {
    open: false,
    bound: false,
    submitting: false,
    submitError: '',
    conversationId: '',
    memberId: '',
    member: null,
    options: {},
    expectedAgentId: '',
    currentName: '',
    currentHandle: '',
    currentAgent: null,
    conversationKind: 'direct',
    conversationTitle: '',
    dialogAgents: [],
    targetAgentId: '',
    model: '',
    customModel: false,
    modelOptionsHtml: '',
    modelOptionsKey: '',
    modelOptionsAppliedKey: '',
    modelIsCustom: false,
    effort: 'auto',
    effortLevels: [],
    effortAppliedKey: '',
    mode: 'switch',
    busy: 'wait',
    preview: null,
    previewLoading: false,
    previewError: '',
    previewRunning: false,
    forceBusy: false,
    throughId: null,
    history: [],
    matches: [],
    query: '',
    originalSummary: '',
    summary: '',
    summaryEdited: false,
    openSeq: 0,
    previewSeq: 0,
    previousFocus: null,
    lastFocus: null,
    agentOptionsKey: '',
    agentStatusKey: '',
    backupKey: '',
    modeKey: '',
    busyKey: '',
    alertsKey: '',
    statsKey: '',
    matchesKey: '',
    historyKey: '',
    footerKey: ''
  };

  const quotaRisk = new Map();
  let els = null;
  let modalObserver = null;
  let wrapGuardObserver = null;
  let unwrappingSelects = false;
  let isolated = null;
  let searchTimer = 0;
  let waitingRequest = null;

  // ---- Small utilities -------------------------------------------------

  function esc(value) {
    if (typeof D.escapeHtml === 'function') {
      try { return String(D.escapeHtml(value) ?? ''); } catch { /* fall through */ }
    }
    return String(value ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  function toast(message, type = 'info') {
    if (typeof D.showToast === 'function') {
      try { D.showToast(message, type); return; } catch { /* ignore */ }
    }
  }

  function api(url, options) {
    if (typeof D.api !== 'function') throw new Error('API 不可用');
    return options === undefined ? D.api(url) : D.api(url, options);
  }

  function state() {
    return D.state || {};
  }

  function normalizeFailureKind(raw) {
    const s = String(raw ?? '').trim().toLowerCase();
    if (!s) return 'unknown';
    if (Object.prototype.hasOwnProperty.call(REASON_LABELS, s)) return s;
    if (/quota|credit|额度/.test(s)) return 'quota';
    if (/balance|余额/.test(s)) return 'balance';
    if (/auth|login|unauthor|token|登录|授权/.test(s)) return 'auth';
    if (/rate|limit|throttl|限流/.test(s)) return 'rate';
    if (/network|connect|dns|网络/.test(s)) return 'network';
    if (/timeout|timed out|超时/.test(s)) return 'timeout';
    if (/context|token limit|上下文/.test(s)) return 'context';
    if (/model|模型/.test(s)) return 'model';
    if (/fail|连续/.test(s)) return 'failures';
    return 'unknown';
  }

  function reasonLabel(raw) {
    const kind = normalizeFailureKind(raw);
    return REASON_LABELS[kind] || REASON_LABELS.unknown;
  }

  function normalizeEffortId(v) {
    const s = String(v ?? '').trim().toLowerCase();
    if (!s || s === 'auto') return 'auto';
    if (s === 'none' || s === 'off') return 'minimal';
    return EFFORT_ORDER.includes(s) ? s : 'auto';
  }

  function effortLabel(id) {
    const norm = normalizeEffortId(id);
    return EFFORT_LABELS[norm] || String(id || '');
  }

  function formatHistoryTime(raw) {
    const s = String(raw ?? '').trim();
    if (!s) return '';
    const cleaned = s.replace('T', ' ').replace(/\.\d+/, '').replace(/(Z|[+-]\d{2}:?\d{2})$/, '');
    return cleaned.length > 24 ? `${cleaned.slice(0, 24)}…` : cleaned;
  }

  function clipText(value, max) {
    const s = String(value ?? '').replace(/\s+/g, ' ').trim();
    return s.length > max ? `${s.slice(0, max - 1)}…` : s;
  }

  function authInfo(agent) {
    const st = String(agent?.authStatus || 'unknown').toLowerCase();
    if (st === 'logged_in') return { key: 'logged_in', label: '已登录', cls: 'is-ok' };
    if (st === 'custom_api') return { key: 'custom_api', label: 'API 直连', cls: 'is-ok' };
    if (st === 'logged_out') {
      return {
        key: 'logged_out',
        label: agent?.supportsNativeLogin === false ? '未配置 API Key' : '未登录',
        cls: 'is-bad'
      };
    }
    return { key: 'unknown', label: '登录状态未知', cls: 'is-muted' };
  }

  function failoverInfo() {
    const f = state().settings?.agentFailover || {};
    return {
      enabled: !!f.enabled,
      automatic: !!f.automatic,
      agentIds: Array.isArray(f.agentIds) ? f.agentIds.map((x) => String(x)) : [],
      triggers: Array.isArray(f.triggers) ? f.triggers.map((x) => String(x).toLowerCase()) : [],
      notify: !!f.notify,
      preserveSession: !!f.preserveSession
    };
  }

  // ---- Agent catalog helpers ------------------------------------------

  function getExecutableList() {
    if (typeof D.getExecutableAgents === 'function') {
      try {
        const list = D.getExecutableAgents();
        if (Array.isArray(list)) return list.filter(Boolean);
      } catch { /* fall through */ }
    }
    const agents = Array.isArray(state().agents) ? state().agents : [];
    return agents.filter((a) => a && a.id && a.installed !== false && a.enabled !== false && a.driver !== 'OpenAiCompatible');
  }

  function collectDialogAgents() {
    const all = Array.isArray(state().agents) ? state().agents.slice() : [];
    const exec = getExecutableList();
    const execIds = new Set(exec.map((a) => a && a.id).filter(Boolean));
    const hasExecFn = typeof D.getExecutableAgents === 'function';
    const member = ui.member;
    if (member?.agentId && !all.some((a) => a && a.id === member.agentId)) {
      all.push({
        id: member.agentId,
        name: member.agentName || member.agentId,
        handle: member.agentHandle || '',
        installed: member.agentInstalled !== false,
        enabled: member.agentEnabled !== false,
        authStatus: member.agentAuthStatus || 'unknown',
        defaultModel: member.agentDefaultModel || '',
        cliDefaultModel: member.agentCliDefaultModel || '',
        availableModels: []
      });
    }
    const rows = [];
    for (const a of all) {
      if (!a || !a.id || a.driver === 'OpenAiCompatible') continue;
      const installed = a.installed !== false;
      const enabled = a.enabled !== false;
      const usable = hasExecFn ? execIds.has(a.id) : (installed && enabled);
      const auth = authInfo(a);
      const rank = usable ? ((auth.key === 'logged_in' || auth.key === 'custom_api') ? 0 : 1) : 2;
      rows.push({ agent: a, usable: usable && installed && enabled, installed, enabled, auth, rank });
    }
    return rows
      .map((row, idx) => ({ row, idx }))
      .sort((x, y) => x.row.rank - y.row.rank || x.idx - y.idx)
      .map((x) => x.row);
  }

  function rebuildDialogAgents() {
    ui.dialogAgents = collectDialogAgents();
    if (!ui.dialogAgents.some((x) => x.agent.id === ui.targetAgentId)) {
      const usable = ui.dialogAgents.find((x) => x.usable);
      ui.targetAgentId = usable?.agent.id || ui.dialogAgents[0]?.agent.id || '';
    }
  }

  function dialogItem(agentId) {
    return ui.dialogAgents.find((x) => x.agent.id === agentId) || null;
  }

  function findDialogAgent(agentId) {
    return dialogItem(agentId)?.agent || null;
  }

  function credentialFileAgentNameMatches(rawName, agent) {
    if (!agent) return false;
    const raw = String(rawName ?? '').trim().toLowerCase().replace(/^@/, '');
    if (!raw) return false;
    const candidates = [agent.name, agent.handle, agent.id, agent.displayName]
      .filter(Boolean)
      .map((x) => String(x).trim().toLowerCase().replace(/^@/, ''));
    return candidates.some((c) => c && (c === raw || raw.startsWith(`${c} (`) || c.startsWith(`${raw} (`)));
  }

  function agentQuotaRisk(agent) {
    if (!agent) return null;
    const byId = agent.id ? quotaRisk.get(`id:${agent.id}`) : null;
    const byName = agent.name ? quotaRisk.get(`name:${String(agent.name).trim().toLowerCase()}`) : null;
    const local = byId || byName;
    if (local) return { kind: normalizeFailureKind(local.kind), fromHistory: false };
    for (const h of ui.history) {
      const kind = normalizeFailureKind(h?.reason);
      if (!QUOTA_KINDS.has(kind)) continue;
      if (credentialFileAgentNameMatches(h?.fromName, agent)) return { kind, fromHistory: true };
    }
    return null;
  }

  function rememberQuotaRisk(agentId, agentName, kind) {
    const normalized = normalizeFailureKind(kind);
    if (!QUOTA_KINDS.has(normalized)) return;
    const at = Date.now();
    if (agentId) quotaRisk.set(`id:${agentId}`, { kind: normalized, at });
    if (agentName) quotaRisk.set(`name:${String(agentName).trim().toLowerCase()}`, { kind: normalized, at });
  }

  function rememberHistoryQuotaRisks(history) {
    const agents = Array.isArray(state().agents) ? state().agents : [];
    for (const h of (Array.isArray(history) ? history : [])) {
      const kind = normalizeFailureKind(h?.reason);
      if (!QUOTA_KINDS.has(kind)) continue;
      let matched = false;
      for (const a of agents) {
        if (!a || !credentialFileAgentNameMatches(h?.fromName, a)) continue;
        rememberQuotaRisk(a.id, a.name, kind);
        matched = true;
      }
      if (!matched && h?.fromName) rememberQuotaRisk('', h.fromName, kind);
    }
  }

  function getRecommendedBackups({ excludeIds = [], limit = 3, includeRisk = true, onlySafe = false } = {}) {
    const exclude = new Set(excludeIds.filter((x) => x != null && x !== '').map(String));
    const seen = new Set();
    const exec = [];
    for (const a of getExecutableList()) {
      if (!a || !a.id || a.driver === 'OpenAiCompatible') continue;
      if (exclude.has(String(a.id)) || seen.has(String(a.id))) continue;
      seen.add(String(a.id));
      exec.push(a);
    }
    const failoverIds = failoverInfo().agentIds;
    const rankOf = (a) => {
      const idx = failoverIds.indexOf(String(a.id));
      const auth = authInfo(a).key;
      let score = idx >= 0 ? 1000 - idx : 0;
      if (auth === 'logged_in' || auth === 'custom_api') score += 100;
      else if (auth === 'unknown') score += 20;
      else score -= 50;
      return score;
    };
    const sortByRank = (list) => list.slice().sort((x, y) => rankOf(y) - rankOf(x));
    const safe = exec.filter((a) => !agentQuotaRisk(a));
    const risky = exec.filter((a) => !!agentQuotaRisk(a));
    const ready = safe.filter((a) => authInfo(a).key !== 'logged_out');
    const notReady = safe.filter((a) => authInfo(a).key === 'logged_out');
    const ordered = [...sortByRank(ready), ...sortByRank(notReady)];
    if (!onlySafe && includeRisk) ordered.push(...sortByRank(risky));
    return ordered.slice(0, limit);
  }

  // ---- Reasoning effort helpers ---------------------------------------

  function supportedEfforts(agent, modelId) {
    if (typeof D.getAgentSupportedEfforts === 'function') {
      try {
        const res = D.getAgentSupportedEfforts(agent, modelId);
        if (res && Array.isArray(res.levels)) return { mode: res.mode || 'fixed', levels: res.levels };
      } catch { /* fall through */ }
    }
    if (!agent) return { mode: 'none', levels: [] };
    const rawModel = String(modelId || agent.defaultModel || agent.cliDefaultModel || '').trim();
    const route = /^relay::([^:]+)::(.+)$/.exec(rawModel);
    const bareModel = route ? route[2].trim() : rawModel;
    const avail = Array.isArray(agent.availableModels) ? agent.availableModels : [];
    const opt = avail.find((m) => String(m?.id || '').toLowerCase() === bareModel.toLowerCase())
      || avail.find((m) => String(m?.id || '').toLowerCase() === rawModel.toLowerCase());
    const explicit = Array.isArray(opt?.supportedEfforts) ? opt.supportedEfforts.map((x) => String(x).toLowerCase()) : [];
    const driver = String(agent.driver || '');
    const idLower = String(agent.id || '').toLowerCase();
    if (driver === 'Codex' || idLower === 'codex') {
      return { mode: 'fixed', levels: explicit.length ? explicit : ['low', 'medium', 'high', 'xhigh'] };
    }
    if (driver === 'Claude' || idLower === 'claude') {
      const levels = bareModel.toLowerCase().includes('opus') ? ['low', 'medium', 'high', 'max'] : ['low', 'medium', 'high'];
      return { mode: 'fixed', levels: explicit.length ? explicit : levels };
    }
    if (driver === 'OpenCode' || idLower === 'opencode') {
      return { mode: 'fixed', levels: explicit.length ? explicit : ['minimal', 'low', 'medium', 'high', 'max'] };
    }
    if (driver === 'OpenAiCompatible') {
      const lower = bareModel.toLowerCase();
      const highRange = ['opus', 'max', 'o3', 'o4', 'r1', 'gpt-5', 'gpt-6'].some((kw) => lower.includes(kw));
      return { mode: 'fixed', levels: explicit.length ? explicit : (highRange ? ['low', 'medium', 'high', 'xhigh', 'max'] : ['low', 'medium', 'high', 'xhigh']) };
    }
    if (driver === 'Acp') return { mode: explicit.length ? 'fixed' : 'dynamic', levels: explicit.length ? explicit : EFFORT_ORDER };
    return { mode: 'none', levels: [] };
  }

  function rememberedEffort(agent, modelId) {
    if (!agent) return '';
    const map = state().settings?.modelDefaultEfforts || {};
    const raw = String(modelId || agent.defaultModel || agent.cliDefaultModel || '').trim().toLowerCase();
    if (!raw) return '';
    const id = String(agent.id || '').toLowerCase();
    const hit = map[`${id}::${raw}`] || map[`${id}::${raw.replace(/-(ultra|max|xhigh|high|medium|low|minimal)$/, '')}`];
    if (!hit) return '';
    const norm = normalizeEffortId(hit);
    return norm === 'auto' ? '' : norm;
  }

  function effectiveModel(agent) {
    if (!agent) return '';
    return String(ui.model || '').trim() || agent.defaultModel || agent.cliDefaultModel || '';
  }

  function syncEffortOptions() {
    const agent = findDialogAgent(ui.targetAgentId);
    if (!agent) {
      ui.effortLevels = [];
      ui.effort = 'auto';
      return;
    }
    const cap = supportedEfforts(agent, effectiveModel(agent));
    const levels = cap.mode === 'none'
      ? []
      : cap.levels.map((x) => String(x || '').trim().toLowerCase()).filter((x, i, arr) => x && EFFORT_ORDER.includes(x) && arr.indexOf(x) === i);
    levels.sort((a, b) => EFFORT_ORDER.indexOf(a) - EFFORT_ORDER.indexOf(b));
    ui.effortLevels = levels;
    const allowed = new Set(['auto', ...levels]);
    if (!allowed.has(ui.effort)) ui.effort = 'auto';
  }

  function buildModelOptions(agent, currentModel) {
    const cur = String(currentModel || '').trim();
    if (typeof D.buildAgentModelOptionsHtml === 'function') {
      try {
        const res = D.buildAgentModelOptionsHtml(agent, cur, true, null);
        if (res && typeof res.html === 'string' && res.html.trim()) {
          return { html: res.html, isCustomSelected: !!res.isCustomSelected };
        }
      } catch { /* fall through */ }
    }
    const avail = Array.isArray(agent?.availableModels) ? agent.availableModels : [];
    const defLabel = agent?.cliDefaultModel
      ? `跟随 CLI 默认 (${esc(agent.cliDefaultModel)})`
      : '跟随 CLI 默认';
    const lower = cur.toLowerCase();
    const inList = !cur || avail.some((m) => String(m?.id || '').toLowerCase() === lower);
    let html = `<option value="" ${!cur ? 'selected' : ''}>${defLabel}</option>`;
    html += avail.map((m) => {
      const id = String(m?.id || '');
      const label = m?.label && m.label !== id ? m.label : id;
      const sel = cur && id.toLowerCase() === lower ? 'selected' : '';
      return `<option value="${esc(id)}" ${sel}>${esc(label)}</option>`;
    }).join('');
    html += `<option value="__custom__" ${cur && !inList ? 'selected' : ''}>✎ 手动输入自定义模型 ID…</option>`;
    return { html, isCustomSelected: !!(cur && !inList) };
  }

  function syncModelOptions() {
    const agent = findDialogAgent(ui.targetAgentId);
    if (!agent) {
      ui.modelOptionsHtml = '<option value="">—</option>';
      ui.modelOptionsKey = `none:${ui.targetAgentId}`;
      ui.modelIsCustom = false;
      return;
    }
    const res = buildModelOptions(agent, ui.model);
    ui.modelOptionsHtml = res.html;
    ui.modelOptionsKey = `${ui.targetAgentId}|${res.html}`;
    ui.modelIsCustom = !!res.isCustomSelected;
    if (ui.modelIsCustom) ui.customModel = true;
  }

  // ---- Modal DOM & lifecycle ------------------------------------------

  function ensureModal() {
    if (els && els.modal && els.modal.isConnected) return;
    if (typeof document === 'undefined' || !document.body) return;
    const existing = document.getElementById(MODAL_ID);
    let modal;
    if (existing && existing.dataset && existing.dataset.asRoot === '1') {
      modal = existing;
    } else {
      const host = document.createElement('div');
      host.innerHTML = WIDGET_HTML.trim();
      modal = host.firstElementChild;
      if (existing) modal.id = `${MODAL_ID}-widget`;
      document.body.appendChild(modal);
    }
    const byId = (id) => modal.querySelector(`#${id}`);
    els = {
      modal,
      dialog: modal.querySelector('[data-as-dialog]'),
      header: modal.querySelector('.as-header'),
      title: byId('agentSwitchTitle'),
      subtitle: byId('agentSwitchSubtitle'),
      closeBtn: byId('agentSwitchCloseBtn'),
      body: byId('agentSwitchBody'),
      current: byId('agentSwitchCurrent'),
      error: byId('agentSwitchError'),
      agent: byId('agentSwitchAgent'),
      agentStatus: byId('agentSwitchAgentStatus'),
      model: byId('agentSwitchModel'),
      customModel: byId('agentSwitchCustomModel'),
      modelHint: byId('agentSwitchModelHint'),
      effort: byId('agentSwitchEffort'),
      effortHint: byId('agentSwitchEffortHint'),
      backup: byId('agentSwitchBackup'),
      quotaWarn: byId('agentSwitchQuotaWarn'),
      authWarn: byId('agentSwitchAuthWarn'),
      continueDesc: byId('agentSwitchContinueDesc'),
      onceDesc: byId('agentSwitchOnceDesc'),
      busySection: byId('agentSwitchBusySection'),
      busyBanner: byId('agentSwitchBusyBanner'),
      stats: byId('agentSwitchStats'),
      search: byId('agentSwitchSearch'),
      searchBtn: byId('agentSwitchSearchBtn'),
      matches: byId('agentSwitchMatches'),
      previewError: byId('agentSwitchPreviewError'),
      previewErrorText: byId('agentSwitchPreviewErrorText'),
      previewRetry: byId('agentSwitchPreviewRetry'),
      summary: byId('agentSwitchSummary'),
      summaryHint: byId('agentSwitchSummaryHint'),
      history: byId('agentSwitchHistory'),
      footerHint: byId('agentSwitchFooterHint'),
      cancelBtn: byId('agentSwitchCancelBtn'),
      confirmBtn: byId('btnAgentSwitchConfirm')
    };
    modal.addEventListener('click', onModalClick);
    modal.addEventListener('change', onModalChange);
    modal.addEventListener('input', onModalInput);
    if (typeof MutationObserver === 'function') {
      wrapGuardObserver?.disconnect();
      modalObserver?.disconnect();
      modalObserver = new MutationObserver(() => {
        if (modal.hidden && ui.open) onExternalHide();
      });
      modalObserver.observe(modal, { attributes: true, attributeFilter: ['hidden'] });
      // app.js runs initCustomSelects() globally and may wrap our native selects
      // into .cselect-wrap. Its focus trap / portal would fight this modal (our
      // focusin/keydown handlers live on document in capture phase), so keep the
      // controls native by immediately unwrapping only the selects we own.
      wrapGuardObserver = new MutationObserver(() => unwrapOwnedSelects());
      wrapGuardObserver.observe(modal, { childList: true, subtree: true });
    }
    unwrapOwnedSelects();
  }

  function unwrapOwnedSelects() {
    if (unwrappingSelects || !els?.modal) return;
    const pairs = [];
    for (const sel of [els.agent, els.model, els.effort]) {
      if (!sel) continue;
      const wrap = sel.closest('.cselect-wrap');
      if (wrap && els.modal.contains(wrap)) pairs.push([sel, wrap]);
    }
    if (!pairs.length) return;
    unwrappingSelects = true;
    try {
      for (const [sel, wrap] of pairs) {
        if (wrap.parentNode) wrap.parentNode.insertBefore(sel, wrap);
        sel.classList.remove('cselect-native-hidden');
        wrap.remove();
      }
    } finally {
      unwrappingSelects = false;
    }
  }

  function modalFocusable() {
    if (!els?.dialog) return [];
    return [...els.dialog.querySelectorAll('button, input, select, textarea, a[href], [tabindex]')].filter((el) => {
      if (el.disabled || el.tabIndex < 0) return false;
      if (el.closest('[hidden]')) return false;
      return el.getClientRects().length > 0;
    });
  }

  function isolateBackground() {
    restoreIsolation();
    isolated = new Map();
    for (const el of Array.from(document.body.children)) {
      if (el === els.modal || el.id === 'toastHost') continue;
      const tag = el.tagName;
      if (tag === 'SCRIPT' || tag === 'STYLE' || tag === 'LINK' || tag === 'TEMPLATE') continue;
      isolated.set(el, { inert: !!el.inert, ariaHidden: el.getAttribute('aria-hidden') });
      el.inert = true;
      el.setAttribute('aria-hidden', 'true');
    }
  }

  function restoreIsolation() {
    if (!isolated) return;
    for (const [el, old] of isolated) {
      el.inert = old.inert;
      if (old.ariaHidden === null) el.removeAttribute('aria-hidden');
      else el.setAttribute('aria-hidden', old.ariaHidden);
    }
    isolated = null;
  }

  function restoreFocus() {
    const target = ui.previousFocus;
    ui.previousFocus = null;
    ui.lastFocus = null;
    if (target && target.isConnected && target.getClientRects().length && !target.closest('[inert]')) {
      try { target.focus({ preventScroll: true }); return; } catch { /* fall through */ }
    }
    for (const id of ['composerInput', 'heroInput']) {
      const fallback = document.getElementById(id);
      if (fallback && fallback.getClientRects().length && !fallback.closest('[inert]')) {
        try { fallback.focus({ preventScroll: true }); return; } catch { /* ignore */ }
      }
    }
  }

  function onExternalHide() {
    ui.open = false;
    ui.openSeq += 1;
    ui.previewSeq += 1;
    clearTimeout(searchTimer);
    restoreIsolation();
    restoreFocus();
  }

  function closeModal() {
    if (!els?.modal) return false;
    if (ui.submitting && !waitingRequest) return false;
    if (waitingRequest) {
      waitingRequest.abort();
      waitingRequest = null;
      ui.submitting = false;
    }
    if (!ui.open && els.modal.hidden) return false;
    ui.open = false;
    ui.openSeq += 1;
    ui.previewSeq += 1;
    clearTimeout(searchTimer);
    els.modal.hidden = true;
    restoreIsolation();
    restoreFocus();
    return true;
  }

  function showModal() {
    const modal = els.modal;
    modal.hidden = false;
    isolateBackground();
    const target = els.agent && !els.agent.disabled ? els.agent : (modalFocusable()[0] || els.dialog);
    try { target.focus({ preventScroll: true }); } catch { /* ignore */ }
    ui.lastFocus = document.activeElement;
  }

  // ---- Open / selection state -----------------------------------------

  function normalizeOpenOptions(raw) {
    const o = raw && typeof raw === 'object' ? raw : {};
    const out = {};
    if (o.agentId != null && String(o.agentId).trim()) out.agentId = String(o.agentId).trim();
    if (o.messageId != null && o.messageId !== '' && Number.isFinite(Number(o.messageId))) out.messageId = Number(o.messageId);
    if (o.reason != null && String(o.reason).trim()) out.reason = String(o.reason).trim().toLowerCase();
    if (o.model != null && String(o.model).trim()) out.model = String(o.model).trim();
    if (o.mode != null && VALID_MODES.has(String(o.mode))) out.mode = String(o.mode);
    if (o.busy === 'stop' || o.busy === 'wait') out.busy = o.busy;
    return out;
  }

  function matchMessageToMember(msg, members) {
    if (!msg || !Array.isArray(members) || !members.length) return null;
    if (msg.senderMemberId != null && msg.senderMemberId !== '') {
      return members.find((m) => m && String(m.id) === String(msg.senderMemberId)) || null;
    }
    if (msg.senderName) {
      const named = members.filter(m => m?.displayName && msg.senderName.startsWith(m.displayName + ' ('));
      if (named.length === 1) return named[0];
    }
    if (msg.senderAgentId) {
      const candidates = members.filter(m => m && m.agentId === msg.senderAgentId);
      if (candidates.length === 1) return candidates[0];
    }
    return null;
  }

  function resolveMember(memberId, opts, detail) {
    const members = Array.isArray(detail?.members) ? detail.members : [];
    if (memberId !== undefined && memberId !== null && memberId !== '') {
      return members.find((m) => m && String(m.id) === String(memberId)) || null;
    }
    let member = null;
    if (opts?.messageId != null) {
      const msg = (Array.isArray(detail?.messages) ? detail.messages : []).find((m) => m && String(m.id) === String(opts.messageId));
      member = matchMessageToMember(msg, members);
    }
    if (!member && detail?.conversation?.kind === 'direct' && members.length) member = members[0];
    if (!member && members.length === 1) member = members[0];
    return member || null;
  }

  function resolveMemberForMessage(message) {
    const detail = state().detail;
    const members = Array.isArray(detail?.members) ? detail.members : [];
    let member = matchMessageToMember(message, members);
    if (!member && detail?.conversation?.kind === 'direct' && members.length) member = members[0];
    if (!member && members.length === 1) member = members[0];
    return member || null;
  }

  function pickInitialTarget(opts, member) {
    if (opts.agentId && ui.dialogAgents.some((x) => x.agent.id === opts.agentId)) return opts.agentId;
    if (opts.messageId != null || opts.reason) {
      const rec = getRecommendedBackups({ excludeIds: member.agentId ? [member.agentId] : [], limit: 1, includeRisk: false });
      if (rec.length) return rec[0].id;
    }
    if (member.agentId && ui.dialogAgents.some((x) => x.agent.id === member.agentId)) return member.agentId;
    const usable = ui.dialogAgents.find((x) => x.usable);
    return usable?.agent.id || ui.dialogAgents[0]?.agent.id || '';
  }

  function selectAgentInternal(agentId, { preferredModel, initial = false } = {}) {
    ui.targetAgentId = String(agentId || '');
    const agent = findDialogAgent(ui.targetAgentId);
    const sameAsCurrent = !!(agent && ui.expectedAgentId && agent.id === ui.expectedAgentId);
    if (!initial) ui.customModel = false;
    if (preferredModel !== undefined && preferredModel !== null) {
      ui.model = String(preferredModel).trim();
      ui.customModel = false;
    } else {
      ui.model = sameAsCurrent ? String(ui.member?.modelOverride || '') : '';
    }
    ui.effort = sameAsCurrent ? normalizeEffortId(ui.member?.reasoningEffortOverride) : 'auto';
    if (ui.effort === 'auto' && agent) {
      const rem = rememberedEffort(agent, ui.model || agent.defaultModel || agent.cliDefaultModel || '');
      if (rem) ui.effort = rem;
    }
    syncModelOptions();
    syncEffortOptions();
  }

  function open(memberId, options = {}) {
    if (ui.submitting) {
      toast('正在切换智能体，请稍候…', 'info');
      return false;
    }
    const st = state();
    const detail = st.detail;
    const convId = st.activeId || detail?.conversation?.id;
    if (!convId || !detail?.conversation) {
      toast('请先打开一个会话，再切换智能体', 'error');
      return false;
    }
    const opts = normalizeOpenOptions(options);
    const member = resolveMember(memberId, opts, detail);
    if (!member) {
      toast('未找到对应的会话成员，无法打开切换面板', 'error');
      return false;
    }
    ensureModal();
    if (!els?.modal) return false;
    const priorFocus = (ui.open && ui.previousFocus) ? ui.previousFocus : (document.activeElement instanceof HTMLElement ? document.activeElement : null);
    const currentAgent = (Array.isArray(st.agents) ? st.agents : []).find((a) => a && a.id === member.agentId) || null;
    const reasonKind = normalizeFailureKind(opts.reason);

    ui.open = true;
    ui.openSeq += 1;
    ui.previewSeq += 1;
    ui.submitting = false;
    ui.submitError = '';
    ui.conversationId = String(convId);
    ui.memberId = member.id != null ? String(member.id) : '';
    ui.member = member;
    ui.options = opts;
    ui.expectedAgentId = String(member.agentId || '');
    ui.currentAgent = currentAgent;
    ui.currentName = member.effectiveName || member.displayName || member.agentName || member.agentId || '原智能体';
    ui.currentHandle = member.effectiveHandle || member.memberHandle || member.agentHandle || '';
    ui.conversationKind = detail.conversation.kind === 'group' ? 'group' : 'direct';
    ui.conversationTitle = String(detail.conversation.title || '');
    ui.previousFocus = priorFocus;
    ui.preview = null;
    ui.previewLoading = true;
    ui.previewError = '';
    ui.previewRunning = false;
    ui.forceBusy = false;
    ui.throughId = null;
    ui.history = [];
    ui.matches = [];
    ui.query = '';
    ui.originalSummary = '';
    ui.summary = '';
    ui.summaryEdited = false;
    ui.modelOptionsHtml = '';
    ui.modelOptionsKey = '';
    ui.modelOptionsAppliedKey = '';
    ui.modelIsCustom = false;
    ui.customModel = false;
    ui.agentOptionsKey = '';
    ui.agentStatusKey = '';
    ui.backupKey = '';
    ui.modeKey = '';
    ui.busyKey = '';
    ui.alertsKey = '';
    ui.statsKey = '';
    ui.matchesKey = '';
    ui.historyKey = '';
    ui.footerKey = '';
    ui.effortAppliedKey = '';
    ui.mode = opts.mode && VALID_MODES.has(opts.mode)
      ? opts.mode
      : ((opts.messageId != null || opts.reason) ? 'continue' : 'switch');
    ui.busy = opts.busy === 'stop' ? 'stop' : 'wait';
    if (QUOTA_KINDS.has(reasonKind)) {
      rememberQuotaRisk(member.agentId, member.agentName || member.effectiveName || '', reasonKind);
    }
    ui.dialogAgents = collectDialogAgents();
    selectAgentInternal(pickInitialTarget(opts, member), { preferredModel: opts.model, initial: true });
    if (els.search) els.search.value = '';
    if (els.summary) els.summary.value = '';
    render();
    showModal();
    loadPreview({ initial: true });
    return true;
  }

  // ---- Preview loading / search ---------------------------------------

  function fallbackThroughId() {
    const messages = Array.isArray(state().detail?.messages) ? state().detail.messages : [];
    let max = null;
    for (const m of messages) {
      const id = Number(m?.id);
      if (Number.isFinite(id) && (max === null || id > max)) max = id;
    }
    return max;
  }

  function previewUrl() {
    const base = `/api/conversations/${encodeURIComponent(ui.conversationId)}/members/${encodeURIComponent(ui.memberId)}/switch-preview`;
    return ui.query ? `${base}?query=${encodeURIComponent(ui.query)}` : base;
  }

  async function loadPreview({ initial = false } = {}) {
    if (!ui.open) return;
    const seq = ++ui.previewSeq;
    ui.previewLoading = true;
    ui.previewError = '';
    if (initial) {
      ui.preview = null;
      ui.throughId = null;
      ui.history = [];
      ui.matches = [];
      ui.originalSummary = '';
      ui.summary = '';
      ui.summaryEdited = false;
      ui.previewRunning = false;
    }
    render();
    try {
      const data = await api(previewUrl());
      if (seq !== ui.previewSeq || !ui.open) return;
      applyPreview(data);
      render();
    } catch (err) {
      if (seq !== ui.previewSeq || !ui.open) return;
      ui.previewLoading = false;
      ui.previewError = String(err?.message || '加载交接预览失败');
      if (initial) ui.preview = null;
      render();
    }
  }

  function applyPreview(data) {
    const obj = data && typeof data === 'object' ? data : {};
    const wasEdited = ui.summaryEdited;
    ui.preview = obj;
    const rawThrough = obj.throughId;
    const through = (rawThrough === null || rawThrough === undefined || rawThrough === '') ? NaN : Number(rawThrough);
    ui.throughId = Number.isFinite(through) ? through : fallbackThroughId();
    ui.previewRunning = obj.running === true;
    ui.history = Array.isArray(obj.history) ? obj.history.filter((x) => x && typeof x === 'object') : [];
    rememberHistoryQuotaRisks(ui.history);
    ui.matches = Array.isArray(obj.matches) ? obj.matches.filter((x) => x && typeof x === 'object') : [];
    const summary = typeof obj.summary === 'string' ? obj.summary : '';
    if (!wasEdited) {
      ui.originalSummary = summary;
      ui.summary = summary;
      ui.summaryEdited = false;
    }
    ui.previewError = '';
    ui.previewLoading = false;
    ui.forceBusy = obj.running === true ? false : ui.forceBusy;
  }

  function runSearch(rawQuery) {
    if (!ui.open) return;
    clearTimeout(searchTimer);
    const q = String(rawQuery ?? els?.search?.value ?? '').trim();
    ui.query = q;
    loadPreview({ initial: false });
  }

  // ---- Rendering -------------------------------------------------------

  function isBusyNow() {
    if (ui.preview && typeof ui.preview.running === 'boolean') return ui.preview.running || ui.forceBusy;
    return ui.previewRunning || ui.forceBusy || state().isRunning === true;
  }

  function renderHeader() {
    const kindLabel = ui.conversationKind === 'group' ? '群聊' : '单聊';
    const titlePart = ui.conversationTitle ? ` · ${ui.conversationTitle}` : '';
    const handlePart = ui.currentHandle ? ` · 成员 @${ui.currentHandle}` : '';
    els.subtitle.textContent = `${kindLabel}${titlePart}${handlePart}`;
    const curModel = String(ui.member?.modelOverride || ui.currentAgent?.defaultModel || ui.currentAgent?.cliDefaultModel || '').trim() || '默认';
    const curEffort = ui.member?.reasoningEffortOverride ? effortLabel(ui.member.reasoningEffortOverride) : '自动';
    const groupNote = ui.conversationKind === 'group' ? '仅调整该成员，不影响群内其他成员。' : '在当前会话内直接切换，不新建会话。';
    els.current.innerHTML =
      `<div class="as-current-main">` +
        `<span class="as-current-tag">当前智能体</span>` +
        `<span class="as-current-name">${esc(ui.currentName)}</span>` +
        (ui.currentHandle ? `<span class="as-current-handle">@${esc(ui.currentHandle)}</span>` : '') +
      `</div>` +
      `<div class="as-current-meta"><span>模型：${esc(curModel)}</span><span>强度：${esc(curEffort)}</span><span>${esc(groupNote)}</span></div>`;
  }

  function renderError() {
    const text = String(ui.submitError || '').trim();
    els.error.hidden = !text;
    els.error.textContent = text;
  }

  function renderAgentSelect() {
    const rows = ui.dialogAgents.map((item) => {
      const a = item.agent;
      const isCur = a.id === ui.expectedAgentId;
      const parts = [];
      if (isCur) parts.push('当前');
      parts.push(item.auth.label);
      if (!item.installed) parts.push('未安装');
      if (!item.enabled) parts.push('已停用');
      if (!item.usable && item.installed && item.enabled) parts.push('不可用');
      const label = `${a.name || a.id}${a.handle ? ` (@${a.handle})` : ''} · ${parts.join(' · ')}`;
      return `<option value="${esc(a.id)}"${item.usable ? '' : ' disabled'}>${esc(label)}</option>`;
    });
    const key = rows.join('|');
    if (key !== ui.agentOptionsKey) {
      ui.agentOptionsKey = key;
      els.agent.innerHTML = rows.length ? rows.join('') : '<option value="">暂无可用智能体</option>';
    }
    if (ui.targetAgentId && Array.from(els.agent.options).some((o) => o.value === ui.targetAgentId)) {
      if (els.agent.value !== ui.targetAgentId) els.agent.value = ui.targetAgentId;
    }
    els.agent.disabled = ui.submitting || !rows.length;
  }

  function renderAgentStatus() {
    const item = dialogItem(ui.targetAgentId);
    let html = '';
    if (item) {
      const a = item.agent;
      const chips = [
        `<span class="as-pill ${item.installed ? 'is-ok' : 'is-bad'}">${item.installed ? '已安装' : '未安装'}</span>`,
        item.enabled ? '' : '<span class="as-pill is-bad">已停用</span>',
        `<span class="as-pill ${item.auth.cls}">${esc(item.auth.label)}</span>`,
        a.version ? `<span class="as-pill is-muted">v${esc(a.version)}</span>` : ''
      ].filter(Boolean).join('');
      const note = a.authSummary ? `<span class="as-status-note">${esc(a.authSummary)}</span>` : '';
      html = `<span class="as-status-title">目标状态</span>${chips}${note}`;
    }
    if (html !== ui.agentStatusKey) {
      ui.agentStatusKey = html;
      els.agentStatus.innerHTML = html;
    }
    els.agentStatus.hidden = !html;
  }

  function renderModelAndEffort() {
    const agent = findDialogAgent(ui.targetAgentId);
    if (!agent) {
      els.model.innerHTML = '<option value="">—</option>';
      ui.modelOptionsAppliedKey = ui.modelOptionsKey;
      els.model.disabled = true;
      els.customModel.hidden = true;
      els.modelHint.textContent = '';
      const fallbackHtml = `<option value="auto">${EFFORT_LABELS.auto}</option>`;
      if (ui.effortAppliedKey !== fallbackHtml) {
        ui.effortAppliedKey = fallbackHtml;
        els.effort.innerHTML = fallbackHtml;
      }
      els.effort.disabled = true;
      els.effortHint.textContent = '';
      return;
    }
    if (ui.modelOptionsAppliedKey !== ui.modelOptionsKey) {
      els.model.innerHTML = ui.modelOptionsHtml || '<option value="">跟随 CLI 默认</option>';
      ui.modelOptionsAppliedKey = ui.modelOptionsKey;
    }
    const optionValues = Array.from(els.model.options).map((o) => o.value);
    const hasCustomOption = optionValues.includes('__custom__');
    const showCustom = ui.customModel || (hasCustomOption && els.model.value === '__custom__');
    if (showCustom) {
      if (hasCustomOption && els.model.value !== '__custom__') els.model.value = '__custom__';
      els.customModel.hidden = false;
      if (document.activeElement !== els.customModel && els.customModel.value !== (ui.model || '')) {
        els.customModel.value = ui.model || '';
      }
      els.modelHint.textContent = '手动输入模型 ID；留空则跟随该智能体默认模型。';
    } else {
      const desired = ui.model || '';
      if (els.model.value !== desired) {
        if (optionValues.includes(desired)) els.model.value = desired;
        else if (hasCustomOption) els.model.value = '__custom__';
      }
      els.customModel.hidden = true;
      els.modelHint.textContent = desired ? '' : '跟随该智能体默认模型。';
    }
    els.model.disabled = ui.submitting;
    els.customModel.disabled = ui.submitting;

    const effortOptions = [`<option value="auto">${EFFORT_LABELS.auto}</option>`]
      .concat(ui.effortLevels.map((lv) => `<option value="${esc(lv)}">${esc(effortLabel(lv))}</option>`))
      .join('');
    if (ui.effortAppliedKey !== effortOptions) {
      ui.effortAppliedKey = effortOptions;
      els.effort.innerHTML = effortOptions;
    }
    if (els.effort.value !== ui.effort) els.effort.value = ui.effort;
    els.effort.disabled = ui.submitting || ui.effortLevels.length === 0;
    let hint = '';
    if (!ui.effortLevels.length) {
      hint = '该智能体/模型不支持调整思考强度，将使用模型默认。';
    } else if (ui.effort === 'auto') {
      const rem = rememberedEffort(agent, effectiveModel(agent));
      hint = rem ? `自动：跟随该模型已记住的默认强度（${effortLabel(rem)}）。` : '自动：由智能体与模型决定默认思考强度。';
    } else {
      hint = `已指定思考强度：${effortLabel(ui.effort)}。`;
    }
    els.effortHint.textContent = hint;
  }

  function renderBackup() {
    const exclude = [ui.expectedAgentId, ui.targetAgentId].filter(Boolean);
    const backups = getRecommendedBackups({ excludeIds: exclude, limit: 3, includeRisk: true });
    if (!backups.length) {
      els.backup.hidden = true;
      if (ui.backupKey !== '') { ui.backupKey = ''; els.backup.innerHTML = ''; }
      return;
    }
    const items = backups.map((a) => {
      const auth = authInfo(a);
      const risk = agentQuotaRisk(a);
      const title = `切换到 ${a.name || a.id}（${auth.label}${risk ? `，曾出现${REASON_LABELS[risk.kind] || '故障'}` : ''}）`;
      return `<button type="button" class="as-backup-chip${risk ? ' is-risk' : ''}" data-as-pick-agent="${esc(a.id)}" title="${esc(title)}"${ui.submitting ? ' disabled' : ''}>` +
        `<span class="as-backup-name">${esc(a.name || a.id)}</span>` +
        `<span class="as-chip-status ${auth.cls}">${esc(auth.label)}</span>` +
        (risk ? '<span class="as-chip-status is-warn">额度风险</span>' : '') +
      `</button>`;
    }).join('');
    const html = `<span class="as-backup-label">推荐备用</span>${items}`;
    if (html !== ui.backupKey) {
      ui.backupKey = html;
      els.backup.innerHTML = html;
    }
    els.backup.hidden = false;
  }

  function renderAlerts() {
    const parts = [];
    const reasonKind = normalizeFailureKind(ui.options.reason);
    if (ui.options.reason && SCARCITY_KINDS.has(reasonKind)) {
      const label = REASON_LABELS[reasonKind];
      parts.push(`<p><strong>${esc(label)}</strong>：原智能体「${esc(ui.currentName)}」本次因${esc(label)}未能完成；切换后由新智能体使用自身的额度/余额继续处理。</p>`);
      const fo = failoverInfo();
      if (fo.enabled && fo.triggers.includes(reasonKind)) {
        parts.push(fo.automatic
          ? `<p class="as-alert-sub">设置中已开启自动备援（触发条件包含「${esc(label)}」）；本次仍以你确认的手动切换为准。</p>`
          : `<p class="as-alert-sub">设置中已启用故障备援（先询问模式，触发条件包含「${esc(label)}」）；可按推荐备用选择后继续。</p>`);
      }
    }
    const target = findDialogAgent(ui.targetAgentId);
    if (target) {
      const risk = agentQuotaRisk(target);
      if (risk) {
        const label = REASON_LABELS[risk.kind] || '额度不足';
        if (target.id === ui.expectedAgentId) {
          parts.push(`<p><strong>新智能体额度提示</strong>：当前选中的仍是原智能体「${esc(target.name || target.id)}」，${risk.fromHistory ? '曾' : '刚刚'}出现${esc(label)}，若额度尚未恢复可能再次失败；建议改选推荐备用。</p>`);
        } else {
          const safe = getRecommendedBackups({ excludeIds: [ui.expectedAgentId, ui.targetAgentId].filter(Boolean), limit: 2, includeRisk: false, onlySafe: true })
            .filter((a) => authInfo(a).key !== 'logged_out');
          const names = safe.map((a) => a.name || a.id).join('、');
          parts.push(`<p><strong>新智能体额度提示</strong>：「${esc(target.name || target.id)}」${risk.fromHistory ? '在切换历史中' : '刚刚'}出现过${esc(label)}，额度可能仍然不足${names ? `；推荐改用 ${esc(names)}` : '，建议改选推荐备用'}。</p>`);
        }
      }
    }
    const quotaHtml = parts.length ? parts.join('') : '';
    if (quotaHtml !== ui.alertsKey) {
      ui.alertsKey = quotaHtml;
      els.quotaWarn.innerHTML = quotaHtml;
    }
    els.quotaWarn.hidden = !quotaHtml;

    const authParts = [];
    const targetItem = dialogItem(ui.targetAgentId);
    if (targetItem) {
      const a = targetItem.agent;
      if (!targetItem.usable) {
        const why = !targetItem.installed ? '尚未安装' : !targetItem.enabled ? '已停用' : '当前不在可执行列表中';
        authParts.push(`<p><strong>目标智能体不可用</strong>：「${esc(a.name || a.id)}」${why}，请改选其他智能体或推荐备用。</p>`);
      } else if (targetItem.auth.key === 'logged_out') {
        const supportsNative = a.supportsNativeLogin !== false;
        authParts.push(`<p><strong>未登录提示</strong>：目标智能体「${esc(a.name || a.id)}」${supportsNative ? '尚未登录原生 CLI' : '尚未配置 API Key'}，切换后可能无法调用；建议先完成登录或改选推荐备用。</p>`);
      } else if (targetItem.auth.key === 'unknown') {
        authParts.push(`<p class="as-alert-sub">登录状态未知：未能确认「${esc(a.name || a.id)}」的登录状态，若调用失败可再次切换或重试。</p>`);
      }
    }
    const authHtml = authParts.join('');
    if (els.authWarn.dataset.asHtml !== authHtml) {
      els.authWarn.dataset.asHtml = authHtml;
      els.authWarn.innerHTML = authHtml;
    }
    els.authWarn.hidden = !authHtml;
  }

  function renderModes() {
    const hasMessage = ui.options.messageId != null;
    els.continueDesc.textContent = hasMessage
      ? '永久切换到新智能体，并立即接管这条消息继续处理'
      : '永久切换到新智能体，并立即继续当前任务';
    els.onceDesc.textContent = hasMessage
      ? '只由新智能体处理这条失败/取消消息一次，完成后自动恢复原智能体'
      : '只由新智能体处理最近一轮一次，完成后自动恢复原智能体';
    const radios = [...els.modal.querySelectorAll('input[name="agentSwitchMode"]')];
    for (const radio of radios) {
      radio.checked = radio.value === ui.mode;
      radio.disabled = ui.submitting;
      radio.closest('.as-choice')?.classList.toggle('is-checked', radio.checked);
    }
  }

  function renderBusy() {
    const busy = isBusyNow();
    els.busySection.hidden = !busy;
    const radios = [...els.modal.querySelectorAll('input[name="agentSwitchBusy"]')];
    for (const radio of radios) {
      radio.checked = radio.value === ui.busy;
      radio.disabled = ui.submitting;
      radio.closest('.as-choice')?.classList.toggle('is-checked', radio.checked);
    }
    if (busy) {
      const label = ui.busy === 'stop'
        ? '已选择：停止当前执行后再切换。'
        : '已选择：等待本轮结束后再切换。';
      if (els.busyBanner.dataset.text !== label) {
        els.busyBanner.dataset.text = label;
        els.busyBanner.textContent = `原智能体仍在输出或执行工具。${label}`;
      }
    }
  }

  function countOf(v) {
    const n = Number(v);
    return Number.isFinite(n) && n > 0 ? Math.floor(n) : 0;
  }

  function updateSummaryHint() {
    let hint = '';
    if (!ui.preview) {
      hint = ui.previewLoading ? '正在生成交接摘要…' : (ui.previewError ? '交接预览加载失败，重试后可编辑摘要。' : '加载交接预览后即可编辑摘要。');
    } else if (ui.summaryEdited) {
      hint = '已编辑摘要，切换时将发送你的修改内容。';
    } else {
      hint = '可编辑摘要。交接时还会附上近期对话、当前任务的附件和项目规则。';
    }
    if (els.summaryHint.textContent !== hint) els.summaryHint.textContent = hint;
  }

  function renderPreview() {
    const hasPreview = !!ui.preview;
    let stats = '';
    if (ui.previewLoading) {
      stats = ui.query ? `正在搜索「${ui.query}」…` : '正在加载交接预览…';
    } else if (ui.previewError) {
      stats = '交接预览加载失败';
    } else if (hasPreview) {
      const parts = [
        `${countOf(ui.preview.messageCount)} 条消息`,
        `${countOf(ui.preview.fileCount)} 个文件`,
        `${countOf(ui.preview.attachmentCount)} 个附件`
      ];
      if (ui.throughId != null) parts.push(`截至 #${ui.throughId}`);
      stats = parts.join(' · ');
    } else {
      stats = '尚未加载交接预览';
    }
    if (stats !== ui.statsKey) {
      ui.statsKey = stats;
      els.stats.textContent = stats;
    }

    els.summary.disabled = ui.submitting || !hasPreview;
    if (els.summary.value !== ui.summary) els.summary.value = ui.summary;
    els.summary.placeholder = (!hasPreview && ui.previewLoading)
      ? '正在加载交接预览…'
      : '交接摘要将随切换一起交给新智能体，可在此编辑…';
    updateSummaryHint();

    const errText = ui.previewError ? `交接预览加载失败：${ui.previewError}` : '';
    els.previewError.hidden = !errText;
    if (els.previewErrorText.textContent !== errText) els.previewErrorText.textContent = errText;
    els.previewRetry.disabled = ui.submitting || ui.previewLoading;

    els.search.disabled = ui.submitting;
    els.searchBtn.disabled = ui.submitting || ui.previewLoading;

    let matchesHtml = '';
    if (ui.query) {
      if (ui.previewLoading) {
        matchesHtml = `<div class="as-matches-head">正在搜索「${esc(ui.query)}」…</div>`;
      } else if (ui.previewError) {
        matchesHtml = '<div class="as-matches-head">搜索失败，请重试加载。</div>';
      } else if (!ui.matches.length) {
        matchesHtml = `<div class="as-matches-head">未找到与「${esc(ui.query)}」匹配的历史消息</div>`;
      } else {
        const shown = ui.matches.slice(0, 10);
        matchesHtml = `<div class="as-matches-head">匹配到 ${ui.matches.length} 条历史消息${ui.matches.length > shown.length ? '（展示前 10 条）' : ''}</div>` +
          '<ul class="as-match-list">' + shown.map((m) =>
            `<li class="as-match-item"><span class="as-match-sender">${esc(m.senderName || '历史消息')}</span><span class="as-match-content">${esc(clipText(m.content || '', 180))}</span></li>`
          ).join('') + '</ul>';
      }
    }
    const matchesKey = matchesHtml;
    if (matchesKey !== ui.matchesKey) {
      ui.matchesKey = matchesKey;
      els.matches.innerHTML = matchesHtml;
    }
    els.matches.hidden = !matchesHtml;
  }

  function renderHistory() {
    let html = '';
    if (!ui.history.length) {
      html = `<div class="as-empty">暂无切换历史${ui.previewLoading && !ui.preview ? '（加载中）' : ''}</div>`;
    } else {
      html = '<ul class="as-history-list">' + ui.history.map((h) => {
        const modeKey = String(h.mode || '').toLowerCase();
        const modeLabel = MODE_LABELS[modeKey] || (h.mode ? String(h.mode) : '切换');
        const reason = h.reason ? reasonLabel(h.reason) : '';
        const time = formatHistoryTime(h.createdAt);
        const fromName = h.fromName || '原智能体';
        const toName = h.toName || '新智能体';
        return `<li class="as-history-item">` +
          `<div class="as-history-row"><span class="as-history-path"><strong>${esc(fromName)}</strong><span class="as-history-arrow" aria-hidden="true">→</span><strong>${esc(toName)}</strong></span><span class="as-history-mode">${esc(modeLabel)}</span></div>` +
          `<div class="as-history-meta">${reason ? esc(reason) : '未记录原因'}${time ? ` · ${esc(time)}` : ''}</div>` +
        `</li>`;
      }).join('') + '</ul>';
    }
    if (html !== ui.historyKey) {
      ui.historyKey = html;
      els.history.innerHTML = html;
    }
  }

  function renderFooter() {
    const busy = isBusyNow();
    const item = dialogItem(ui.targetAgentId);
    const targetName = item?.agent?.name || item?.agent?.id || '';
    const ready = !ui.submitting
      && !!ui.preview
      && !ui.previewLoading
      && !ui.previewError
      && !!item
      && item.usable
      && ui.throughId != null
      && Number.isFinite(Number(ui.throughId));
    let hint = '';
    if (waitingRequest) hint = '正在等待本轮结束。取消等待后，原任务会继续执行。';
    else if (ui.submitting) hint = '正在应用切换，请稍候…';
    else if (busy) hint = ui.busy === 'stop' ? '将先停止当前执行，再应用切换。' : '将等待本轮结束后再应用切换。';
    else if (ui.previewLoading) hint = ui.query ? '正在搜索相关历史消息…' : '正在生成交接预览…';
    else if (ui.previewError) hint = '交接预览加载失败，重试后才能切换。';
    else if (!item) hint = '请选择目标智能体。';
    else if (!item.usable) hint = `「${targetName}」当前不可用，请改选其他智能体或推荐备用。`;
    else if (ui.throughId == null || !Number.isFinite(Number(ui.throughId))) hint = '交接预览缺少有效范围，请重试加载交接预览。';
    else hint = `将从原智能体切换至「${targetName}」${ui.mode === 'once' ? '（仅本次，完成后自动恢复原智能体）' : '（永久生效）'}`;
    if (els.footerHint.textContent !== hint) els.footerHint.textContent = hint;
    const confirmText = ui.submitting ? '正在切换…' : (MODE_CONFIRM_LABELS[ui.mode] || '切换并继续');
    if (els.confirmBtn.textContent !== confirmText) els.confirmBtn.textContent = confirmText;
    if (els.confirmBtn.disabled === ready) els.confirmBtn.disabled = !ready;
    els.confirmBtn.setAttribute('aria-busy', ui.submitting ? 'true' : 'false');
    const lock = ui.submitting && !waitingRequest;
    els.cancelBtn.textContent = waitingRequest ? '取消等待' : '取消';
    for (const btn of [els.closeBtn, els.cancelBtn]) {
      if (btn.disabled !== lock) btn.disabled = lock;
    }
    els.dialog.setAttribute('aria-busy', ui.submitting ? 'true' : 'false');
    els.modal.classList.toggle('is-submitting', ui.submitting);
  }

  function render() {
    if (!els?.modal || !ui.open) return;
    renderHeader();
    renderError();
    renderAgentSelect();
    renderAgentStatus();
    renderModelAndEffort();
    renderBackup();
    renderAlerts();
    renderModes();
    renderBusy();
    renderPreview();
    renderHistory();
    renderFooter();
  }

  // ---- Submit & post-switch flows -------------------------------------

  function setSubmitError(text) {
    ui.submitError = String(text || '');
    renderError();
    renderFooter();
  }

  function buildPayload(target) {
    const payload = {
      agentId: target.id,
      expectedAgentId: ui.expectedAgentId || '',
      model: String(ui.model || '').trim(),
      reasoningEffort: ui.effort === 'auto' ? '' : ui.effort,
      mode: VALID_MODES.has(ui.mode) ? ui.mode : 'continue',
      busy: ui.busy === 'stop' ? 'stop' : 'wait',
      throughId: Number(ui.throughId)
    };
    if (ui.options.messageId != null) payload.messageId = Number(ui.options.messageId);
    const summary = String(ui.summary ?? '');
    if (ui.query || (ui.summaryEdited && summary.trim() !== String(ui.originalSummary ?? '').trim())) {
      payload.summary = summary.trim();
    }
    return payload;
  }

  function looksBusyError(raw) {
    return /忙|正在(?:执行|运行|生成|处理|输出|回复)|执行中|运行中|进行中|生成中|输出中|busy|running|in[ -]?progress/i
      .test(String(raw || ''));
  }

  function describeSwitchError(raw) {
    const msg = String(raw || '未知错误').trim();
    const lower = msg.toLowerCase();
    if (/并发|冲突|过期|已变更|已变化|已切换|不一致|已被.*?(?:其他|操作|修改|变更|切换|更新)|expected|stale|conflict|mismatch|modified|409|412/.test(lower)) {
      return `并发冲突：${msg}。已刷新最新成员与交接范围，你的选择已保留，请确认后重试。`;
    }
    if (looksBusyError(lower)) {
      return `当前会话仍在执行中（${msg}）。请选择「等待本轮结束再切换」或「停止当前执行并切换」后重试。`;
    }
    return `切换失败：${msg}。已还原为原智能体，你的选择已保留，可直接重试。`;
  }

  async function refreshAfterSwitch(convId) {
    const jobs = [];
    if (typeof D.refreshActiveConversation === 'function' && D.state?.activeId === convId) {
      jobs.push(Promise.resolve()
        .then(() => D.refreshActiveConversation())
        .catch(() => { toast('切换已生效，但刷新当前会话失败，请稍后重新打开会话。', 'error'); }));
    }
    if (typeof D.loadConversations === 'function') {
      jobs.push(Promise.resolve().then(() => D.loadConversations()).catch(() => {}));
    }
    await Promise.allSettled(jobs);
  }

  async function resyncAfterFailure(convId, memberId, requestOpenSeq) {
    try {
      if (D.state?.activeId === convId && typeof D.refreshActiveConversation === 'function') {
        await D.refreshActiveConversation();
      }
    } catch { /* keep the previous member snapshot */ }
    if (!ui.open || requestOpenSeq !== ui.openSeq) return;
    const members = Array.isArray(state().detail?.members) ? state().detail.members : [];
    const fresh = members.find((m) => m && String(m.id) === String(memberId));
    if (fresh) {
      ui.member = fresh;
      ui.expectedAgentId = String(fresh.agentId || '');
      ui.currentName = fresh.effectiveName || fresh.displayName || fresh.agentName || fresh.agentId || ui.currentName;
      ui.currentHandle = fresh.effectiveHandle || fresh.memberHandle || fresh.agentHandle || ui.currentHandle;
      ui.currentAgent = (Array.isArray(state().agents) ? state().agents : []).find((a) => a && a.id === fresh.agentId) || ui.currentAgent;
    }
    const priorTarget = ui.targetAgentId;
    ui.dialogAgents = collectDialogAgents();
    renderAgentSelect();
    if (priorTarget && ui.dialogAgents.some((x) => x.agent.id === priorTarget)) {
      ui.targetAgentId = priorTarget;
    } else if (!ui.dialogAgents.some((x) => x.agent.id === ui.targetAgentId)) {
      const usable = ui.dialogAgents.find((x) => x.usable);
      ui.targetAgentId = usable?.agent.id || ui.dialogAgents[0]?.agent.id || '';
    }
    if (ui.submitting) return;
    await loadPreview({ initial: false });
  }

  async function submit() {
    if (!ui.open || ui.submitting || !els?.modal) return;
    if (ui.previewLoading) {
      setSubmitError('正在加载交接预览，请稍候…');
      return;
    }
    if (ui.previewError) {
      setSubmitError('交接预览加载失败，请先点击「重试加载」后再切换。');
      return;
    }
    if (ui.throughId == null || !Number.isFinite(Number(ui.throughId))) {
      setSubmitError('交接预览尚未就绪，请重试加载交接预览。');
      return;
    }
    const item = dialogItem(ui.targetAgentId);
    if (!item) {
      setSubmitError('请选择要切换到的智能体。');
      if (els.agent && !els.agent.disabled) els.agent.focus({ preventScroll: true });
      return;
    }
    const target = item.agent;
    if (!item.usable) {
      setSubmitError(`「${target.name || target.id}」当前不可用（未安装、已停用或不在可执行列表中），请改选其他智能体或推荐备用。`);
      if (els.agent && !els.agent.disabled) els.agent.focus({ preventScroll: true });
      return;
    }
    const payload = buildPayload(target);
    const convId = ui.conversationId;
    const memberId = ui.memberId;
    const requestOpenSeq = ui.openSeq;
    waitingRequest = payload.busy === 'wait' && isBusyNow() ? new AbortController() : null;
    ui.submitting = true;
    ui.submitError = '';
    render();
    let res = null;
    try {
      res = await api(`/api/conversations/${encodeURIComponent(convId)}/members/${encodeURIComponent(memberId)}/switch`, {
        method: 'POST',
        signal: waitingRequest?.signal,
        body: JSON.stringify(payload)
      });
    } catch (err) {
      if (requestOpenSeq !== ui.openSeq) return;
      waitingRequest = null;
      ui.submitting = false;
      const rawMsg = String(err?.message || '请求失败');
      if (looksBusyError(rawMsg)) ui.forceBusy = true;
      ui.submitError = describeSwitchError(rawMsg);
      render();
      if (!err?.reported) toast(ui.submitError, 'error');
      await resyncAfterFailure(convId, memberId, requestOpenSeq);
      return;
    }
    if (requestOpenSeq !== ui.openSeq) return;
    waitingRequest = null;
    ui.submitting = false;
    const agentName = String(res?.agentName || target.name || target.id);
    const started = !!res?.started;
    const mode = payload.mode;
    closeModal();
    let message;
    if (mode === 'switch') {
      message = started ? `已切换到 ${agentName} 并开始继续执行` : `已切换到 ${agentName}`;
    } else if (mode === 'once') {
      message = started ? `本次由 ${agentName} 接手，完成后自动恢复原智能体` : `已设置本次由 ${agentName} 接手（未触发自动执行）`;
    } else {
      message = started ? `已切换到 ${agentName}，正在继续…` : `已切换到 ${agentName}（未触发自动继续）`;
    }
    toast(message, 'info');
    await refreshAfterSwitch(convId);
  }

  // ---- Modal event handlers -------------------------------------------

  function onModalClick(event) {
    const target = event.target instanceof Element ? event.target : null;
    if (!target) return;
    if (target === els.modal) {
      if (!ui.submitting) closeModal();
      return;
    }
    const closeBtn = target.closest('[data-as-close]');
    if (closeBtn) {
      event.preventDefault();
      closeModal();
      return;
    }
    if (target.closest('#agentSwitchPreviewRetry')) {
      event.preventDefault();
      if (!ui.submitting && !ui.previewLoading) loadPreview({ initial: !ui.preview && !ui.summaryEdited });
      return;
    }
    if (target.closest('#agentSwitchSearchBtn')) {
      event.preventDefault();
      if (!ui.submitting) runSearch(els.search.value);
      return;
    }
    const pick = target.closest('[data-as-pick-agent]');
    if (pick) {
      event.preventDefault();
      if (ui.submitting) return;
      const id = pick.getAttribute('data-as-pick-agent') || '';
      if (!findDialogAgent(id)) return;
      ui.submitError = '';
      selectAgentInternal(id);
      render();
      if (els.agent && !els.agent.disabled) els.agent.focus({ preventScroll: true });
      return;
    }
    if (target.closest('#btnAgentSwitchConfirm')) {
      event.preventDefault();
      submit();
    }
  }

  function onModalChange(event) {
    const t = event.target;
    if (!(t instanceof HTMLElement)) return;
    if (t.id === 'agentSwitchAgent') {
      if (ui.submitting) return;
      ui.submitError = '';
      selectAgentInternal(t.value);
      render();
      return;
    }
    if (t.id === 'agentSwitchModel') {
      if (ui.submitting) return;
      ui.submitError = '';
      const value = t.value;
      if (value === '__custom__') {
        ui.customModel = true;
      } else {
        ui.customModel = false;
        ui.model = value || '';
        const agent = findDialogAgent(ui.targetAgentId);
        if (ui.effort === 'auto' && agent) {
          const rem = rememberedEffort(agent, effectiveModel(agent));
          if (rem) ui.effort = rem;
        }
      }
      syncEffortOptions();
      render();
      if (ui.customModel) {
        try { els.customModel.focus({ preventScroll: true }); } catch { /* ignore */ }
      }
      return;
    }
    if (t.id === 'agentSwitchCustomModel') {
      return;
    }
    if (t.id === 'agentSwitchEffort') {
      if (ui.submitting) return;
      ui.submitError = '';
      ui.effort = t.value === 'auto' || ui.effortLevels.includes(t.value) ? t.value : 'auto';
      render();
      return;
    }
    if (t.name === 'agentSwitchMode') {
      if (ui.submitting) return;
      ui.submitError = '';
      ui.mode = VALID_MODES.has(t.value) ? t.value : 'continue';
      render();
      return;
    }
    if (t.name === 'agentSwitchBusy') {
      if (ui.submitting) return;
      ui.submitError = '';
      ui.busy = t.value === 'stop' ? 'stop' : 'wait';
      render();
    }
  }

  function onModalInput(event) {
    const t = event.target;
    if (!(t instanceof HTMLElement)) return;
    if (t.id === 'agentSwitchSummary') {
      ui.summary = t.value;
      ui.summaryEdited = t.value !== ui.originalSummary;
      updateSummaryHint();
      if (ui.submitError) { ui.submitError = ''; renderError(); }
      return;
    }
    if (t.id === 'agentSwitchCustomModel') {
      ui.customModel = true;
      ui.model = String(t.value || '').trim();
      if (ui.submitError) { ui.submitError = ''; renderError(); }
      syncEffortOptions();
      renderModelAndEffort();
      renderAlerts();
      renderFooter();
      return;
    }
    if (t.id === 'agentSwitchSearch') {
      clearTimeout(searchTimer);
      const q = t.value.trim();
      if (q === ui.query) return;
      searchTimer = setTimeout(() => {
        if (!ui.open || !els?.search || ui.submitting) return;
        if (els.search.value.trim() !== q) return;
        ui.query = q;
        loadPreview({ initial: false });
      }, 300);
    }
  }

  function onModalKeydown(event) {
    if (!ui.open || event.isComposing || event.keyCode === 229) return;
    if (event.key === 'Enter' && event.target === els.search) {
      event.preventDefault();
      event.stopPropagation();
      if (!ui.submitting) runSearch(els.search.value);
    }
  }

  // ---- Global (delegated) bindings ------------------------------------

  function onDocumentClick(event) {
    const target = event.target instanceof Element ? event.target : null;
    const trigger = target?.closest?.('[data-agent-switch-open]');
    if (!trigger) return;
    event.preventDefault();
    if (trigger.disabled) return;
    const attrValue = trigger.getAttribute('data-agent-switch-open');
    const memberId = trigger.getAttribute('data-switch-member')
      || (attrValue && attrValue !== '1' && attrValue !== 'true' ? attrValue : '');
    const opts = {};
    const agentId = trigger.getAttribute('data-switch-agent');
    if (agentId) opts.agentId = agentId;
    const msgRaw = trigger.getAttribute('data-switch-message');
    if (msgRaw != null && msgRaw !== '' && Number.isFinite(Number(msgRaw))) opts.messageId = Number(msgRaw);
    const reason = trigger.getAttribute('data-switch-reason');
    if (reason) opts.reason = reason;
    const mode = trigger.getAttribute('data-switch-mode');
    if (mode) opts.mode = mode;
    const model = trigger.getAttribute('data-switch-model');
    if (model) opts.model = model;
    open(memberId, opts);
  }

  function onDocumentKeydown(event) {
    if (!ui.open || !els?.modal || els.modal.hidden) return;
    if (event.isComposing || event.keyCode === 229) return;
    const commandModifier = (event.ctrlKey || event.metaKey) && !event.altKey;
    if (commandModifier) {
      const key = String(event.key || '').toLowerCase();
      // Keep app-level shortcuts (search / settings) from opening another modal
      // behind the inert background while this dialog owns the screen.
      if (key === 'k' || key === ',' || (event.shiftKey && key === 'f')) {
        event.preventDefault();
        event.stopPropagation();
        return;
      }
    }
    if (event.target === els.search) {
      onModalKeydown(event);
      if (event.defaultPrevented) return;
    }
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      closeModal();
      return;
    }
    if (event.key === 'Tab') {
      const items = modalFocusable();
      if (!items.length) {
        event.preventDefault();
        els.dialog.focus({ preventScroll: true });
        return;
      }
      const index = items.indexOf(document.activeElement);
      let next;
      if (index < 0) next = event.shiftKey ? items[items.length - 1] : items[0];
      else if (event.shiftKey) next = items[(index - 1 + items.length) % items.length];
      else next = items[(index + 1) % items.length];
      event.preventDefault();
      event.stopPropagation();
      try { next.focus({ preventScroll: false }); } catch { /* ignore */ }
    }
  }

  function onDocumentFocusIn(event) {
    if (!ui.open || !els?.dialog) return;
    const target = event.target;
    if (target instanceof Node && els.dialog.contains(target)) {
      ui.lastFocus = target;
      return;
    }
    if (target instanceof Element && target.closest('#toastHost')) return;
    const items = modalFocusable();
    const fallback = (ui.lastFocus && els.dialog.contains(ui.lastFocus) && !ui.lastFocus.disabled)
      ? ui.lastFocus
      : (items[0] || els.dialog);
    try { fallback.focus({ preventScroll: true }); } catch { /* ignore */ }
  }

  // ---- Error-card action HTML -----------------------------------------

  function errorActions(message) {
    if (!message || typeof message !== 'object') return '';
    const status = String(message.status || '').toLowerCase();
    if (status && status !== 'error' && status !== 'cancelled') return '';
    if (message.senderType && message.senderType !== 'agent') return '';
    const rawKind = String(message.failureKind || '').trim().toLowerCase();
    if (!rawKind && status !== 'error' && status !== 'cancelled') return '';
    const kind = normalizeFailureKind(rawKind || (status === 'cancelled' ? 'cancelled' : 'unknown'));
    const meta = FAILURE_META[kind] || FAILURE_META.unknown;
    const member = resolveMemberForMessage(message);
    if (QUOTA_KINDS.has(kind)) {
      rememberQuotaRisk(
        message.senderAgentId || member?.agentId || '',
        message.senderName || member?.agentName || '',
        kind
      );
    }
    const memberAttr = (member && member.id != null) ? ` data-switch-member="${esc(member.id)}"` : '';
    const msgId = Number(message.id);
    const msgAttr = Number.isFinite(msgId) && msgId > 0 ? ` data-switch-message="${msgId}"` : '';
    const reasonAttr = ` data-switch-reason="${esc(kind)}"`;
    const currentAgentId = member?.agentId || message.senderAgentId || '';
    const backups = getRecommendedBackups({ excludeIds: currentAgentId ? [currentAgentId] : [], limit: 2, includeRisk: false });
    const baseAttrs = `data-agent-switch-open${memberAttr}${msgAttr}${reasonAttr}`;
    const backupHtml = backups.map((a) => {
      const auth = authInfo(a);
      return `<button type="button" class="as-backup-chip" ${baseAttrs} data-switch-agent="${esc(a.id)}" data-switch-mode="continue" title="${esc(`使用备用智能体 ${a.name || a.id}（${auth.label}）切换并继续`)}">` +
        `<span class="as-backup-name">备用 · ${esc(a.name || a.id)}</span>` +
        `<span class="as-chip-status ${auth.cls}">${esc(auth.label)}</span>` +
      `</button>`;
    }).join('');
    return `<div class="as-error-actions" data-agent-switch-error-actions="1" data-switch-kind="${esc(kind)}" role="group" aria-label="智能体切换操作">` +
      `<div class="as-error-note"><span class="as-error-badge">${esc(meta.badge)}</span><span>${esc(meta.desc)}</span></div>` +
      `<div class="as-error-buttons">` +
        `<button type="button" class="btn btn-primary btn-xs" ${baseAttrs} data-switch-mode="continue">切换并继续</button>` +
        `<button type="button" class="btn btn-secondary btn-xs" ${baseAttrs} data-switch-mode="once">仅本次切换</button>` +
        backupHtml +
      `</div>` +
    `</div>`;
  }

  // ---- Public bind() ---------------------------------------------------

  function bind() {
    ensureModal();
    if (ui.bound) return;
    ui.bound = true;
    document.addEventListener('click', onDocumentClick);
    document.addEventListener('keydown', onDocumentKeydown, true);
    document.addEventListener('focusin', onDocumentFocusIn, true);
  }

  // Create the modal root early so styling/DOM is ready even before first open.
  ensureModal();

  return { open, errorActions, bind };
}
