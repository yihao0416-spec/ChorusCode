// In-place agent switching for single chat and group chat.
// Self-contained ES module: owns its modal DOM (mounted on document.body so it does
// not interfere with app.js modal bookkeeping), delegated click handling for
// error-card actions, focus/keyboard management, and all network/refresh flows.

import {
  REASONING_ORDER as EFFORT_ORDER, agentIdKey, isExecutableAgent, isModelProviderAgent,
  normalizeEffortId, resolveModelEfforts, savedModelEffort
} from './model-efforts.js';
import { normalizeFailoverSettings } from './agent-failover.js';

const MODAL_ID = 'modalAgentSwitch';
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
// Keep the request URL bounded; the preview endpoint clamps queries to 180 chars too.
const MAX_SEARCH_QUERY = 180;
const SEARCH_DEBOUNCE_MS = 300;
const SENDER_CACHE_LIMIT = 256;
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
          <input id="agentSwitchSearch" class="input-compact" type="search" maxlength="180" placeholder="搜索要纳入交接的历史消息…" autocomplete="off" />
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
    conversationKind: 'direct',
    conversationTitle: '',
    dialogAgents: [],
    targetAgentId: '',
    model: '',
    customModel: false,
    modelOptionsHtml: '',
    effort: 'auto',
    effortLevels: [],
    mode: 'switch',
    busy: 'wait',
    preview: null,
    previewLoading: false,
    resyncing: false,
    previewError: '',
    previewCancelled: false,
    forceBusy: false,
    query: '',
    searchPending: false,
    summary: '',
    originalSummary: '',
    openSeq: 0,
    previewSeq: 0,
    previousFocus: null,
    lastFocus: null,
  };

  const quotaRisk = new Map();
  const htmlCache = new WeakMap();
  const senderCache = new Map();
  const backupCache = new Map();
  let backupCacheResetQueued = false;
  let unmatchedHistoryRisks = [];
  let dialogAgentsById = new Map();
  let renderCache = {};
  let loadedQuery = '';
  let els = null;
  let modalObserver = null;
  let wrapGuardObserver = null;
  let unwrappingSelects = false;
  let isolated = null;
  let searchTimer = 0;
  let activePreview = null;
  let submitRequest = null;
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

  function isSessionActive(convId = ui.conversationId) {
    const st = state();
    const detailId = st.detail?.conversation?.id;
    return String(st.activeId || detailId || '') === String(convId)
      && (!detailId || String(detailId) === String(convId));
  }

  function closeStaleSession() {
    if (!ui.open || isSessionActive()) return false;
    closeSession();
    if (els?.modal) els.modal.hidden = true;
    restoreIsolation();
    restoreFocus();
    return true;
  }

  function currentName() {
    const m = ui.member || {};
    return m.effectiveName || m.displayName || m.agentName || m.agentId || '原智能体';
  }

  function setText(el, value) {
    const text = String(value ?? '');
    if (el && el.textContent !== text) el.textContent = text;
  }

  function setHtml(el, html) {
    if (!el || htmlCache.get(el) === html) return;
    htmlCache.set(el, html);
    el.innerHTML = html;
  }

  function setHidden(el, hidden) {
    if (el && el.hidden !== hidden) el.hidden = hidden;
  }

  function setDisabled(el, disabled) {
    if (el && el.disabled !== disabled) el.disabled = disabled;
  }

  function setAriaBusy(el, busy) {
    if (el && el.getAttribute('aria-busy') !== busy) el.setAttribute('aria-busy', busy);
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
    return normalizeFailoverSettings(state().settings?.agentFailover);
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
    return agents.filter(isExecutableAgent);
  }

  function collectDialogAgents() {
    const all = Array.isArray(state().agents) ? state().agents.slice() : [];
    const exec = getExecutableList();
    const execIds = new Set(exec.map((a) => agentIdKey(a?.id)).filter(Boolean));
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
      if (!a || !a.id || isModelProviderAgent(a)) continue;
      const installed = a.installed !== false;
      const enabled = a.enabled !== false;
      const usable = hasExecFn ? execIds.has(agentIdKey(a.id)) : (installed && enabled);
      const auth = authInfo(a);
      const rank = usable ? ((auth.key === 'logged_in' || auth.key === 'custom_api') ? 0 : 1) : 2;
      rows.push({ agent: a, usable: usable && installed && enabled, installed, enabled, auth, rank });
    }
    return rows.sort((x, y) => x.rank - y.rank);
  }

  function rebuildDialogAgents() {
    ui.dialogAgents = collectDialogAgents();
    dialogAgentsById = new Map(ui.dialogAgents.map((item) => [agentIdKey(item.agent.id), item]));
    const current = dialogItem(ui.targetAgentId);
    if (current) {
      ui.targetAgentId = current.agent.id;
    } else {
      const usable = ui.dialogAgents.find((x) => x.usable);
      ui.targetAgentId = usable?.agent.id || ui.dialogAgents[0]?.agent.id || '';
    }
  }

  function dialogItem(agentId) {
    return dialogAgentsById.get(agentIdKey(agentId)) || null;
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
    for (const item of unmatchedHistoryRisks) {
      if (credentialFileAgentNameMatches(item.name, agent)) return { kind: item.kind, fromHistory: true };
    }
    return null;
  }

  function rememberQuotaRisk(agentId, agentName, kind) {
    const normalized = normalizeFailureKind(kind);
    if (!QUOTA_KINDS.has(normalized)) return;
    const keys = [];
    if (agentId) keys.push(`id:${agentId}`);
    if (agentName) keys.push(`name:${String(agentName).trim().toLowerCase()}`);
    let changed = false;
    for (const key of keys) {
      if (quotaRisk.get(key)?.kind === normalized) continue;
      quotaRisk.set(key, { kind: normalized });
      changed = true;
    }
    if (changed) backupCache.clear();
  }

  function rememberHistoryQuotaRisks(history) {
    const agents = Array.isArray(state().agents) ? state().agents : [];
    const unmatched = [];
    for (const h of (Array.isArray(history) ? history : [])) {
      const kind = normalizeFailureKind(h?.reason);
      if (!QUOTA_KINDS.has(kind)) continue;
      let matched = false;
      for (const a of agents) {
        if (!a || !credentialFileAgentNameMatches(h?.fromName, a)) continue;
        rememberQuotaRisk(a.id, a.name, kind);
        matched = true;
      }
      if (!matched && h?.fromName) unmatched.push({ name: String(h.fromName), kind });
    }
    unmatchedHistoryRisks = unmatched;
    backupCache.clear();
  }

  function getRecommendedBackups({ excludeIds = [], limit = 3, includeRisk = true, onlySafe = false } = {}) {
    const excludeList = excludeIds.filter((x) => x != null && x !== '').map(String);
    const cacheKey = JSON.stringify([excludeList, limit, includeRisk, onlySafe]);
    if (backupCache.has(cacheKey)) return backupCache.get(cacheKey);
    if (!backupCacheResetQueued) {
      backupCacheResetQueued = true;
      queueMicrotask(() => {
        backupCache.clear();
        backupCacheResetQueued = false;
      });
    }

    const exclude = new Set(excludeList.map(agentIdKey));
    const seen = new Set();
    const failoverOrder = new Map(failoverInfo().agentIds.map((id, index) => [agentIdKey(id), index]));
    const ready = [];
    const notReady = [];
    const risky = [];
    for (const a of getExecutableList()) {
      if (!a || !a.id || isModelProviderAgent(a)) continue;
      const id = agentIdKey(a.id);
      if (exclude.has(id) || seen.has(id)) continue;
      seen.add(id);
      const authKey = authInfo(a).key;
      const risk = agentQuotaRisk(a);
      if (risk && (onlySafe || !includeRisk)) continue;
      const failoverIndex = failoverOrder.get(id);
      let score = failoverIndex !== undefined ? 1000 - failoverIndex : 0;
      if (authKey === 'logged_in' || authKey === 'custom_api') score += 100;
      else if (authKey === 'unknown') score += 20;
      else score -= 50;
      const entry = { agent: a, score };
      if (risk) risky.push(entry);
      else if (authKey === 'logged_out') notReady.push(entry);
      else ready.push(entry);
    }

    const byScore = (x, y) => y.score - x.score;
    ready.sort(byScore);
    notReady.sort(byScore);
    risky.sort(byScore);
    const ordered = [...ready, ...notReady].map((entry) => entry.agent);
    if (!onlySafe && includeRisk) {
      for (const entry of risky) ordered.push(entry.agent);
    }
    const result = ordered.slice(0, limit);
    if (backupCache.size < 64) backupCache.set(cacheKey, result);
    return result;
  }

  // ---- Reasoning effort helpers ---------------------------------------

  function supportedEfforts(agent, modelId) {
    if (typeof D.getAgentSupportedEfforts === 'function') {
      try {
        const res = D.getAgentSupportedEfforts(agent, modelId);
        if (res && Array.isArray(res.levels)) return { mode: res.mode || 'fixed', levels: res.levels };
      } catch { /* fall through */ }
    }
    return resolveModelEfforts(agent, modelId, state().agents);
  }

  function rememberedEffort(agent, modelId) {
    return savedModelEffort(state().settings, agent, modelId);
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
    const modelIdOf = (m) => (typeof m === 'string' ? m : String(m?.id || m?.name || ''));
    const defLabel = agent?.cliDefaultModel
      ? `跟随 CLI 默认 (${esc(agent.cliDefaultModel)})`
      : '跟随 CLI 默认';
    const lower = cur.toLowerCase();
    const inList = !cur || avail.some((m) => modelIdOf(m).toLowerCase() === lower);
    let html = `<option value="" ${!cur ? 'selected' : ''}>${defLabel}</option>`;
    html += avail.map((m) => {
      const id = modelIdOf(m);
      if (!id) return '';
      const label = typeof m !== 'string' && m?.label && m.label !== id ? m.label : id;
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
      return;
    }
    const res = buildModelOptions(agent, ui.model);
    ui.modelOptionsHtml = res.html;
    if (res.isCustomSelected) ui.customModel = true;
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
    renderCache = {};
    els = {
      modal,
      dialog: modal.querySelector('[data-as-dialog]'),
      subtitle: byId('agentSwitchSubtitle'),
      closeBtn: byId('agentSwitchCloseBtn'),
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
      confirmBtn: byId('btnAgentSwitchConfirm'),
      radioGroups: {
        agentSwitchMode: [...modal.querySelectorAll('input[name="agentSwitchMode"]')].map((input) => [input, input.closest('.as-choice')]),
        agentSwitchBusy: [...modal.querySelectorAll('input[name="agentSwitchBusy"]')].map((input) => [input, input.closest('.as-choice')])
      }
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

  function closeSession() {
    cancelActivePreview();
    if (submitRequest) {
      submitRequest.abort();
      submitRequest = null;
    }
    waitingRequest = null;
    ui.submitting = false;
    ui.resyncing = false;
    ui.open = false;
    ui.openSeq += 1;
    clearTimeout(searchTimer);
    searchTimer = 0;
    ui.searchPending = false;
  }

  function onExternalHide() {
    closeSession();
    restoreIsolation();
    restoreFocus();
  }

  function closeModal() {
    if (!els?.modal) return false;
    if (ui.submitting && !waitingRequest) return false;
    if (!ui.open && els.modal.hidden && !waitingRequest) return false;
    closeSession();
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
    // Mirror the server's ResolveRetryMember order so cards never target a role
    // that RequireFailedMessage will reject.
    if (members.length === 1) return members[0];
    if (msg.senderName) {
      const senderName = String(msg.senderName);
      const named = members.filter((m) => m?.displayName && senderName.startsWith(m.displayName + ' ('));
      if (named.length === 1) return named[0];
    }
    if (msg.senderAgentId) {
      const candidates = members.filter((m) => m && m.agentId === msg.senderAgentId);
      if (candidates.length === 1) return candidates[0];
    }
    return null;
  }

  function rememberMessageSender(message) {
    if (!message || message.id == null) return;
    const detail = state().detail;
    const convId = detail?.conversation?.id || message.conversationId || '';
    const key = `${convId}:${message.id}`;
    senderCache.delete(key);
    senderCache.set(key, {
      id: message.id,
      senderMemberId: message.senderMemberId ?? null,
      senderName: message.senderName || '',
      senderAgentId: message.senderAgentId || ''
    });
    while (senderCache.size > SENDER_CACHE_LIMIT) {
      senderCache.delete(senderCache.keys().next().value);
    }
  }

  function findMessageSender(messageId, detail) {
    const messages = Array.isArray(detail?.messages) ? detail.messages : [];
    const loaded = messages.find((m) => m && String(m.id) === String(messageId));
    if (loaded) return loaded;
    const convId = detail?.conversation?.id || state().activeId || '';
    return senderCache.get(`${convId}:${messageId}`) || null;
  }

  function resolveMember(memberId, opts, detail) {
    const members = Array.isArray(detail?.members) ? detail.members : [];
    if (memberId !== undefined && memberId !== null && memberId !== '') {
      return members.find((m) => m && String(m.id) === String(memberId)) || null;
    }
    if (opts?.messageId != null) {
      const msg = findMessageSender(opts.messageId, detail);
      if (msg) return matchMessageToMember(msg, members);
      return members.length === 1 ? members[0] : null;
    }
    if (!members.length) return null;
    return detail?.conversation?.kind === 'direct' || members.length === 1 ? members[0] : null;
  }

  function pickInitialTarget(opts, member) {
    const requested = opts.agentId ? dialogItem(opts.agentId) : null;
    if (requested) return requested.agent.id;
    if (opts.messageId != null || opts.reason) {
      const rec = getRecommendedBackups({ excludeIds: member.agentId ? [member.agentId] : [], limit: 1, includeRisk: false });
      if (rec.length) return rec[0].id;
    }
    const current = member.agentId ? dialogItem(member.agentId) : null;
    if (current) return current.agent.id;
    const usable = ui.dialogAgents.find((x) => x.usable);
    return usable?.agent.id || ui.dialogAgents[0]?.agent.id || '';
  }

  function selectAgentInternal(agentId, { preferredModel, initial = false } = {}) {
    const agent = findDialogAgent(agentId);
    ui.targetAgentId = agent ? agent.id : String(agentId || '');
    const sameAsCurrent = !!(agent && ui.expectedAgentId && agent.id === ui.expectedAgentId);
    if (!initial) ui.customModel = false;
    if (preferredModel !== undefined && preferredModel !== null) {
      ui.model = String(preferredModel).trim();
      ui.customModel = false;
    } else {
      ui.model = sameAsCurrent ? String(ui.member?.modelOverride || '') : '';
    }
    ui.effort = sameAsCurrent ? normalizeEffortId(ui.member?.reasoningEffortOverride) : 'auto';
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
    if (!convId || !detail?.conversation || !isSessionActive(convId)) {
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
    const reasonKind = normalizeFailureKind(opts.reason);

    ui.open = true;
    ui.openSeq += 1;
    cancelActivePreview();
    ui.submitting = false;
    ui.submitError = '';
    ui.conversationId = String(convId);
    ui.memberId = member.id != null ? String(member.id) : '';
    ui.member = { ...member };
    ui.options = opts;
    ui.expectedAgentId = String(member.agentId || '');
    ui.conversationKind = detail.conversation.kind === 'group' ? 'group' : 'direct';
    ui.conversationTitle = String(detail.conversation.title || '');
    ui.previousFocus = priorFocus;
    resetPreview();
    ui.forceBusy = false;
    ui.query = '';
    ui.modelOptionsHtml = '';
    ui.customModel = false;
    ui.mode = opts.mode && VALID_MODES.has(opts.mode)
      ? opts.mode
      : ((opts.messageId != null || opts.reason) ? 'continue' : 'switch');
    ui.busy = opts.busy === 'stop' ? 'stop' : 'wait';
    if (QUOTA_KINDS.has(reasonKind)) {
      rememberQuotaRisk(member.agentId, member.agentName || member.effectiveName || '', reasonKind);
    }
    rebuildDialogAgents();
    selectAgentInternal(pickInitialTarget(opts, member), { preferredModel: opts.model, initial: true });
    if (els.search) els.search.value = '';
    if (els.summary) els.summary.value = '';
    showModal();
    loadPreview();
    return true;
  }

  // ---- Preview loading / search ---------------------------------------

  function fallbackThroughId() {
    const detail = state().detail;
    // A paged window looking at older history does not reach the latest message.
    if (!isSessionActive() || detail?.hasNewer) return null;
    const messages = Array.isArray(detail?.messages) ? detail.messages : [];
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

  function cancelActivePreview() {
    if (activePreview) {
      activePreview.controller?.abort();
      activePreview = null;
    }
    ui.previewSeq += 1;
  }

  function resetPreview() {
    ui.preview = null;
    ui.previewLoading = true;
    ui.resyncing = false;
    ui.previewError = '';
    ui.previewCancelled = false;
    ui.searchPending = false;
    ui.originalSummary = '';
    ui.summary = '';
    loadedQuery = '';
    unmatchedHistoryRisks = [];
    backupCache.clear();
  }

  function loadPreview() {
    if (!ui.open || ui.resyncing || closeStaleSession()) return Promise.resolve();
    clearTimeout(searchTimer);
    searchTimer = 0;
    ui.searchPending = false;
    const url = previewUrl();
    if (activePreview?.url === url) {
      renderPreviewAndFooter();
      return activePreview.promise;
    }

    cancelActivePreview();
    const seq = ui.previewSeq;
    const controller = new AbortController();
    const request = { url, controller, promise: null };
    ui.previewLoading = true;
    ui.previewError = '';
    ui.previewCancelled = false;
    activePreview = request;
    render();

    request.promise = (async () => {
      try {
        const data = await api(url, { signal: controller.signal, silent: true });
        if (closeStaleSession() || seq !== ui.previewSeq || !ui.open) return;
        applyPreview(data);
      } catch (err) {
        if (closeStaleSession() || seq !== ui.previewSeq || !ui.open || err?.name === 'AbortError') return;
        ui.previewLoading = false;
        ui.previewError = String(err?.message || '加载交接预览失败');
      } finally {
        if (activePreview === request) activePreview = null;
        if (seq === ui.previewSeq && ui.open) renderPreviewState();
      }
    })();
    return request.promise;
  }

  function applyPreview(data) {
    const obj = data && typeof data === 'object' ? data : {};
    const wasEdited = ui.summary !== ui.originalSummary;
    const history = Array.isArray(obj.history) ? obj.history.filter((x) => x && typeof x === 'object') : [];
    const rawThrough = obj.throughId;
    const through = (rawThrough === null || rawThrough === undefined || rawThrough === '') ? NaN : Number(rawThrough);
    ui.preview = {
      ...obj,
      throughId: Number.isFinite(through) ? through : fallbackThroughId(),
      history,
      matches: Array.isArray(obj.matches) ? obj.matches.filter((x) => x && typeof x === 'object') : []
    };
    rememberHistoryQuotaRisks(history);
    const summary = typeof obj.summary === 'string' ? obj.summary : '';
    if (!wasEdited) {
      ui.originalSummary = summary;
      ui.summary = summary;
    }
    ui.previewError = '';
    ui.previewLoading = false;
    ui.previewCancelled = false;
    loadedQuery = ui.query;
    ui.forceBusy = obj.running === true ? false : ui.forceBusy;
  }

  function runSearch(rawQuery) {
    if (!ui.open || ui.submitting) return;
    clearTimeout(searchTimer);
    searchTimer = 0;
    const q = String(rawQuery ?? els?.search?.value ?? '').trim().slice(0, MAX_SEARCH_QUERY);
    if (els?.search && els.search.value !== q) els.search.value = q;
    if (ui.resyncing) {
      ui.searchPending = false;
      renderPreviewAndFooter();
      return;
    }
    ui.query = q;
    ui.previewCancelled = false;
    ui.searchPending = false;
    return loadPreview();
  }

  function queueSearch(rawQuery) {
    clearTimeout(searchTimer);
    searchTimer = 0;
    if (ui.resyncing) {
      ui.searchPending = false;
      ui.previewCancelled = false;
      renderPreviewAndFooter();
      return;
    }
    const q = String(rawQuery ?? '').trim().slice(0, MAX_SEARCH_QUERY);
    ui.searchPending = q !== ui.query;
    ui.previewCancelled = false;
    if (ui.searchPending) {
      searchTimer = setTimeout(() => {
        searchTimer = 0;
        if (!ui.open || ui.submitting || !els?.search) return;
        const next = els.search.value.trim().slice(0, MAX_SEARCH_QUERY);
        ui.searchPending = false;
        if (next === ui.query) {
          renderPreviewAndFooter();
          return;
        }
        ui.query = next;
        loadPreview();
      }, SEARCH_DEBOUNCE_MS);
    }
    renderPreviewAndFooter();
  }

  function cancelPreviewLoad() {
    if (!ui.open || ui.submitting || ui.resyncing || !ui.previewLoading || ui.searchPending) return;
    cancelActivePreview();
    ui.previewLoading = false;
    ui.previewError = '';
    ui.previewCancelled = true;
    ui.query = loadedQuery;
    if (els?.search) els.search.value = loadedQuery;
    renderPreviewState();
  }

  // ---- Rendering -------------------------------------------------------

  function isPreviewBusy() {
    return ui.previewLoading || ui.searchPending || ui.resyncing;
  }

  function hasPreviewRange() {
    return ui.preview?.throughId != null && Number.isFinite(Number(ui.preview.throughId));
  }

  function renderPreviewAndFooter() {
    renderPreview();
    renderFooter();
  }

  function renderPreviewState() {
    renderBackup();
    renderAlerts();
    renderBusy();
    renderPreview();
    renderHistory();
    renderFooter();
  }

  function isBusyNow() {
    if (ui.preview && typeof ui.preview.running === 'boolean') return ui.preview.running || ui.forceBusy;
    return ui.forceBusy || state().isRunning === true;
  }

  function renderHeader() {
    const kindLabel = ui.conversationKind === 'group' ? '群聊' : '单聊';
    const titlePart = ui.conversationTitle ? ` · ${ui.conversationTitle}` : '';
    const handle = ui.member?.effectiveHandle || ui.member?.memberHandle || ui.member?.agentHandle || '';
    const handlePart = handle ? ` · 成员 @${handle}` : '';
    setText(els.subtitle, `${kindLabel}${titlePart}${handlePart}`);
    const currentAgent = findDialogAgent(ui.expectedAgentId);
    const curModel = String(ui.member?.modelOverride || currentAgent?.defaultModel || currentAgent?.cliDefaultModel || '').trim() || '默认';
    const curEffort = ui.member?.reasoningEffortOverride ? effortLabel(ui.member.reasoningEffortOverride) : '自动';
    const groupNote = ui.conversationKind === 'group' ? '仅调整该成员，不影响群内其他成员。' : '在当前会话内直接切换，不新建会话。';
    setHtml(els.current,
      `<div class="as-current-main">` +
        `<span class="as-current-tag">当前智能体</span>` +
        `<span class="as-current-name">${esc(currentName())}</span>` +
        (handle ? `<span class="as-current-handle">@${esc(handle)}</span>` : '') +
      `</div>` +
      `<div class="as-current-meta"><span>模型：${esc(curModel)}</span><span>强度：${esc(curEffort)}</span><span>${esc(groupNote)}</span></div>`);
  }

  function renderError() {
    const text = String(ui.submitError || '').trim();
    setHidden(els.error, !text);
    setText(els.error, text);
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
    setHtml(els.agent, rows.length ? rows.join('') : '<option value="">暂无可用智能体</option>');
    if (ui.targetAgentId && dialogItem(ui.targetAgentId) && els.agent.value !== ui.targetAgentId) {
      els.agent.value = ui.targetAgentId;
    }
    setDisabled(els.agent, ui.submitting || !rows.length);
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
    setHtml(els.agentStatus, html);
    setHidden(els.agentStatus, !html);
  }

  function renderModel() {
    const agent = findDialogAgent(ui.targetAgentId);
    if (!agent) {
      setHtml(els.model, '<option value="">—</option>');
      setDisabled(els.model, true);
      setHidden(els.customModel, true);
      setText(els.modelHint, '');
      renderCache.model = null;
      return;
    }
    const optsHtml = ui.modelOptionsHtml || '<option value="">跟随 CLI 默认</option>';
    setHtml(els.model, optsHtml);
    const desired = ui.model || '';
    const showCustom = ui.customModel;
    const prev = renderCache.model;
    let targetValue;
    if (prev && prev.optsHtml === optsHtml && prev.desired === desired && prev.showCustom === showCustom) {
      targetValue = prev.targetValue;
    } else {
      const options = els.model.options;
      const desiredKey = desired.toLowerCase();
      let hasCustomOption = false;
      let hasDesired = false;
      let matchedValue = '';
      for (let i = 0; i < options.length; i++) {
        const value = options[i].value;
        if (value === '__custom__') hasCustomOption = true;
        if (value === desired) {
          hasDesired = true;
          matchedValue = value;
        } else if (!hasDesired && desired && value !== '__custom__' && value.toLowerCase() === desiredKey) {
          hasDesired = true;
          matchedValue = value;
        }
      }
      targetValue = showCustom
        ? (hasCustomOption ? '__custom__' : null)
        : (hasDesired ? matchedValue : (hasCustomOption ? '__custom__' : ''));
      renderCache.model = { optsHtml, desired, showCustom, targetValue };
    }
    if (targetValue !== null && els.model.value !== targetValue) els.model.value = targetValue;
    if (showCustom) {
      setHidden(els.customModel, false);
      if (document.activeElement !== els.customModel && els.customModel.value !== (ui.model || '')) {
        els.customModel.value = ui.model || '';
      }
      setText(els.modelHint, '手动输入模型 ID；留空则跟随该智能体默认模型。');
    } else {
      setHidden(els.customModel, true);
      setText(els.modelHint, desired ? '' : '跟随该智能体默认模型。');
    }
    setDisabled(els.model, ui.submitting);
    setDisabled(els.customModel, ui.submitting);
  }

  function renderEffort() {
    const agent = findDialogAgent(ui.targetAgentId);
    if (!agent) {
      setHtml(els.effort, `<option value="auto">${EFFORT_LABELS.auto}</option>`);
      setDisabled(els.effort, true);
      setText(els.effortHint, '');
      renderCache.effortLevels = null;
      return;
    }
    let effortOptions = renderCache.effortHtml;
    if (renderCache.effortLevels !== ui.effortLevels || typeof effortOptions !== 'string') {
      effortOptions = [`<option value="auto">${EFFORT_LABELS.auto}</option>`]
        .concat(ui.effortLevels.map((lv) => `<option value="${esc(lv)}">${esc(effortLabel(lv))}</option>`))
        .join('');
      renderCache.effortLevels = ui.effortLevels;
      renderCache.effortHtml = effortOptions;
    }
    setHtml(els.effort, effortOptions);
    if (els.effort.value !== ui.effort) els.effort.value = ui.effort;
    setDisabled(els.effort, ui.submitting || ui.effortLevels.length === 0);
    let hint = '';
    if (!ui.effortLevels.length) {
      hint = '该智能体/模型不支持调整思考强度，将使用模型默认。';
    } else if (ui.effort === 'auto') {
      const rem = rememberedEffort(agent, effectiveModel(agent));
      hint = rem ? `自动：跟随该模型已记住的默认强度（${effortLabel(rem)}）。` : '自动：由智能体与模型决定默认思考强度。';
    } else {
      hint = `已指定思考强度：${effortLabel(ui.effort)}。`;
    }
    setText(els.effortHint, hint);
  }

  function renderModelAndEffort() {
    renderModel();
    renderEffort();
  }

  function renderBackup() {
    const exclude = [ui.expectedAgentId, ui.targetAgentId].filter(Boolean);
    const backups = getRecommendedBackups({ excludeIds: exclude, limit: 3, includeRisk: true });
    if (!backups.length) {
      setHidden(els.backup, true);
      setHtml(els.backup, '');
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
    setHtml(els.backup, html);
    setHidden(els.backup, false);
  }

  function renderAlerts() {
    const parts = [];
    const reasonKind = normalizeFailureKind(ui.options.reason);
    if (ui.options.reason && SCARCITY_KINDS.has(reasonKind)) {
      const label = REASON_LABELS[reasonKind];
      parts.push(`<p><strong>${esc(label)}</strong>：原智能体「${esc(currentName())}」本次因${esc(label)}未能完成；切换后由新智能体使用自身的额度/余额继续处理。</p>`);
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
    setHtml(els.quotaWarn, quotaHtml);
    setHidden(els.quotaWarn, !quotaHtml);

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
    setHtml(els.authWarn, authHtml);
    setHidden(els.authWarn, !authHtml);
  }

  function renderModes() {
    const hasMessage = ui.options.messageId != null;
    setText(els.continueDesc, hasMessage
      ? '永久切换到新智能体，并立即接管这条消息继续处理'
      : '永久切换到新智能体，并立即继续当前任务');
    setText(els.onceDesc, hasMessage
      ? '只由新智能体处理这条失败/取消消息一次，完成后自动恢复原智能体'
      : '只由新智能体处理最近一轮一次，完成后自动恢复原智能体');
    syncRadioGroup('agentSwitchMode', ui.mode);
  }

  function syncRadioGroup(name, value) {
    for (const [radio, label] of (els.radioGroups[name] || [])) {
      const checked = radio.value === value;
      if (radio.checked !== checked) radio.checked = checked;
      setDisabled(radio, ui.submitting);
      label?.classList.toggle('is-checked', checked);
    }
  }

  function renderBusy() {
    const busy = isBusyNow();
    const focusHidden = !busy && els.busySection.contains(document.activeElement);
    setHidden(els.busySection, !busy);
    syncRadioGroup('agentSwitchBusy', ui.busy);
    if (busy) {
      const label = ui.busy === 'stop'
        ? '已选择：停止当前执行后再切换。'
        : '已选择：等待本轮结束后再切换。';
      setText(els.busyBanner, `原智能体仍在输出或执行工具。${label}`);
    }
    if (focusHidden) focusModalFallback();
  }

  function countOf(v) {
    const n = Number(v);
    return Number.isFinite(n) && n > 0 ? Math.floor(n) : 0;
  }

  function updateSummaryHint() {
    let hint = '';
    if (!ui.preview) {
      if (ui.previewLoading) hint = '正在生成交接摘要…';
      else if (ui.previewError) hint = '交接预览加载失败，重试后可编辑摘要。';
      else hint = ui.previewCancelled ? '预览加载已取消，点击「搜索」可重新加载。' : '加载交接预览后即可编辑摘要。';
    } else if (ui.summary !== ui.originalSummary) {
      hint = '已编辑摘要，切换时将发送你的修改内容。';
    } else {
      hint = '可编辑摘要。交接时还会附上近期对话、当前任务的附件和项目规则。';
    }
    if (els.summaryHint.textContent !== hint) els.summaryHint.textContent = hint;
  }

  function renderPreview() {
    const hasPreview = !!ui.preview;
    const searching = isPreviewBusy();
    const activeQuery = ui.searchPending && els?.search
      ? els.search.value.trim().slice(0, MAX_SEARCH_QUERY)
      : ui.query;
    let stats = '';
    if (searching) {
      stats = activeQuery ? `正在搜索「${activeQuery}」…` : '正在加载交接预览…';
    } else if (ui.previewError) {
      stats = '交接预览加载失败';
    } else if (ui.previewCancelled) {
      stats = '已取消加载';
    } else if (hasPreview) {
      const parts = [
        `${countOf(ui.preview.messageCount)} 条消息`,
        `${countOf(ui.preview.fileCount)} 个文件`,
        `${countOf(ui.preview.attachmentCount)} 个附件`
      ];
      if (ui.preview?.throughId != null) parts.push(`截至 #${ui.preview?.throughId}`);
      stats = parts.join(' · ');
    } else {
      stats = '尚未加载交接预览';
    }
    setText(els.stats, stats);

    setDisabled(els.summary, ui.submitting || !hasPreview);
    if (els.summary.value !== ui.summary) els.summary.value = ui.summary;
    const placeholder = (!hasPreview && searching)
      ? '正在加载交接预览…'
      : '交接摘要将随切换一起交给新智能体，可在此编辑…';
    if (els.summary.placeholder !== placeholder) els.summary.placeholder = placeholder;
    updateSummaryHint();

    const errText = ui.previewError ? `交接预览加载失败：${ui.previewError}` : '';
    setHidden(els.previewError, !errText);
    setText(els.previewErrorText, errText);
    setDisabled(els.previewRetry, ui.submitting || searching);

    const cancellingLoad = ui.previewLoading && !ui.searchPending && !ui.resyncing;
    setDisabled(els.search, ui.submitting);
    setText(els.searchBtn, cancellingLoad ? '取消加载' : '搜索');
    setDisabled(els.searchBtn, ui.submitting || ui.resyncing);

    let matchesHtml = '';
    if (activeQuery) {
      if (searching) {
        matchesHtml = `<div class="as-matches-head">正在搜索「${esc(activeQuery)}」…</div>`;
      } else if (ui.previewError) {
        matchesHtml = '<div class="as-matches-head">搜索失败，请重试加载。</div>';
      } else if (!ui.preview?.matches.length) {
        matchesHtml = `<div class="as-matches-head">未找到与「${esc(activeQuery)}」匹配的历史消息</div>`;
      } else {
        const matches = ui.preview.matches;
        const shown = matches.slice(0, 10);
        matchesHtml = `<div class="as-matches-head">匹配到 ${matches.length} 条历史消息${matches.length > shown.length ? '（展示前 10 条）' : ''}</div>` +
          '<ul class="as-match-list">' + shown.map((m) =>
            `<li class="as-match-item"><span class="as-match-sender">${esc(m.senderName || '历史消息')}</span><span class="as-match-content">${esc(clipText(m.content || '', 180))}</span></li>`
          ).join('') + '</ul>';
      }
    }
    setHtml(els.matches, matchesHtml);
    setHidden(els.matches, !matchesHtml);
  }

  function renderHistory() {
    const history = ui.preview?.history || null;
    const loadingEmpty = !!ui.previewLoading && !ui.preview;
    const prev = renderCache.history;
    if (prev && prev.history === history && prev.loadingEmpty === loadingEmpty) return;
    let html = '';
    if (!history?.length) {
      html = `<div class="as-empty">暂无切换历史${loadingEmpty ? '（加载中）' : ''}</div>`;
    } else {
      html = '<ul class="as-history-list">' + history.map((h) => {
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
    renderCache.history = { history, loadingEmpty };
    setHtml(els.history, html);
  }

  function renderFooter() {
    const busy = isBusyNow();
    const item = dialogItem(ui.targetAgentId);
    const targetName = item?.agent?.name || item?.agent?.id || '';
    const ready = !ui.submitting
      && !isPreviewBusy()
      && !!ui.preview
      && !ui.previewError
      && !!item
      && item.usable
      && hasPreviewRange();
    let hint = '';
    if (waitingRequest) hint = '正在等待本轮结束。取消等待后，原任务会继续执行。';
    else if (ui.submitting) hint = '正在应用切换，请稍候…';
    else if (ui.resyncing) hint = '正在同步最新成员与交接预览，搜索草稿会在同步后一次加载…';
    else if (ui.searchPending) hint = '搜索条件已更改，即将自动搜索（按 Enter 立即搜索）…';
    else if (ui.previewLoading) hint = ui.query ? '正在搜索相关历史消息…' : '正在生成交接预览…';
    else if (busy) hint = ui.busy === 'stop' ? '将先停止当前执行，再应用切换。' : '将等待本轮结束后再应用切换。';
    else if (ui.previewError) hint = '交接预览加载失败，重试后才能切换。';
    else if (!ui.preview && ui.previewCancelled) hint = '已取消加载，点击「搜索」重新加载交接预览。';
    else if (!ui.preview) hint = '交接预览尚未加载，请点击「搜索」加载。';
    else if (!item) hint = '请选择目标智能体。';
    else if (!item.usable) hint = `「${targetName}」当前不可用，请改选其他智能体或推荐备用。`;
    else if (!hasPreviewRange()) hint = '交接预览缺少有效范围，请重试加载交接预览。';
    else if (ui.previewCancelled) hint = '已取消本次加载，保留上一次交接预览。';
    else hint = `将从原智能体切换至「${targetName}」${ui.mode === 'once' ? '（仅本次，完成后自动恢复原智能体）' : '（永久生效）'}`;
    setText(els.footerHint, hint);
    const confirmText = ui.submitting ? '正在切换…' : (MODE_CONFIRM_LABELS[ui.mode] || '切换并继续');
    setText(els.confirmBtn, confirmText);
    setDisabled(els.confirmBtn, !ready);
    setAriaBusy(els.confirmBtn, ui.submitting ? 'true' : 'false');
    const lock = ui.submitting && !waitingRequest;
    setText(els.cancelBtn, waitingRequest ? '取消等待' : '取消');
    for (const btn of [els.closeBtn, els.cancelBtn]) {
      setDisabled(btn, lock);
    }
    setAriaBusy(els.dialog, ui.submitting ? 'true' : 'false');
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
  }

  function clearSubmitError() {
    if (!ui.submitError) return;
    ui.submitError = '';
    renderError();
  }

  function buildPayload(target) {
    const payload = {
      agentId: target.id,
      expectedAgentId: ui.expectedAgentId || '',
      expectedModel: ui.member.modelOverride || '',
      expectedReasoningEffort: ui.member.reasoningEffortOverride || '',
      model: String(ui.model || '').trim(),
      reasoningEffort: ui.effort === 'auto' ? '' : ui.effort,
      mode: VALID_MODES.has(ui.mode) ? ui.mode : 'continue',
      busy: ui.busy === 'stop' ? 'stop' : 'wait',
      throughId: Number(ui.preview.throughId)
    };
    if (ui.options.messageId != null) payload.messageId = Number(ui.options.messageId);
    const summary = String(ui.summary ?? '');
    if (ui.query || (ui.summary !== ui.originalSummary && summary.trim() !== String(ui.originalSummary ?? '').trim())) {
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
    if (typeof D.refreshActiveConversation === 'function' && isSessionActive(convId)) {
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
      if (isSessionActive(convId) && typeof D.refreshActiveConversation === 'function') {
        await D.refreshActiveConversation();
      }
    } catch { /* keep the previous member snapshot */ }
    if (!ui.open || requestOpenSeq !== ui.openSeq || closeStaleSession()) return;
    const members = Array.isArray(state().detail?.members) ? state().detail.members : [];
    const fresh = members.find((m) => m && String(m.id) === String(memberId));
    if (fresh) {
      ui.member = { ...fresh };
      ui.expectedAgentId = String(fresh.agentId || '');
    }
    const previousTarget = ui.targetAgentId;
    rebuildDialogAgents();
    if (agentIdKey(ui.targetAgentId) !== agentIdKey(previousTarget)) selectAgentInternal(ui.targetAgentId);
    else {
      syncModelOptions();
      syncEffortOptions();
    }
    clearTimeout(searchTimer);
    searchTimer = 0;
    ui.searchPending = false;
    if (els?.search) ui.query = els.search.value.trim().slice(0, MAX_SEARCH_QUERY);
    ui.resyncing = false;
    await loadPreview();
  }

  function clearSubmitRequest(controller) {
    if (submitRequest === controller) submitRequest = null;
    if (waitingRequest === controller) waitingRequest = null;
  }

  async function submit() {
    if (!ui.open || ui.submitting || ui.resyncing || !els?.modal) return;
    if (closeStaleSession()) {
      toast('会话已切换，已关闭原会话的切换窗口', 'info');
      return;
    }
    if (isPreviewBusy()) {
      setSubmitError(ui.searchPending ? '正在准备搜索交接历史，请稍候…' : '正在加载交接预览，请稍候…');
      return;
    }
    if (ui.previewError) {
      setSubmitError('交接预览加载失败，请先点击「重试加载」后再切换。');
      return;
    }
    if (!hasPreviewRange()) {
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
    const controller = new AbortController();
    submitRequest = controller;
    waitingRequest = payload.busy === 'wait' && isBusyNow() ? controller : null;
    ui.submitting = true;
    ui.submitError = '';
    render();
    let res = null;
    try {
      res = await api(`/api/conversations/${encodeURIComponent(convId)}/members/${encodeURIComponent(memberId)}/switch`, {
        method: 'POST',
        signal: controller.signal,
        body: JSON.stringify(payload)
      });
    } catch (err) {
      clearSubmitRequest(controller);
      if (requestOpenSeq !== ui.openSeq) return;
      if (closeStaleSession()) return;
      ui.submitting = false;
      const rawMsg = String(err?.message || '请求失败');
      if (looksBusyError(rawMsg)) ui.forceBusy = true;
      ui.submitError = describeSwitchError(rawMsg);
      ui.resyncing = true;
      render();
      if (!err?.reported) toast(ui.submitError, 'error');
      await resyncAfterFailure(convId, memberId, requestOpenSeq);
      return;
    }
    clearSubmitRequest(controller);
    if (requestOpenSeq !== ui.openSeq) {
      await refreshAfterSwitch(convId);
      return;
    }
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
    if (!ui.open || closeStaleSession()) return;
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
      if (!ui.submitting && !isPreviewBusy()) loadPreview();
      return;
    }
    if (target.closest('#agentSwitchSearchBtn')) {
      event.preventDefault();
      if (ui.submitting || ui.resyncing) return;
      if (ui.previewLoading && !ui.searchPending) cancelPreviewLoad();
      else runSearch(els.search.value);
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
    if (!ui.open || closeStaleSession() || !(t instanceof HTMLElement) || ui.submitting) return;
    if (t.id === 'agentSwitchAgent') {
      ui.submitError = '';
      selectAgentInternal(t.value);
      render();
      return;
    }
    if (t.id === 'agentSwitchModel') {
      if (t.value === '__custom__') {
        ui.customModel = true;
      } else {
        ui.customModel = false;
        ui.model = t.value || '';
      }
      clearSubmitError();
      syncEffortOptions();
      renderModelAndEffort();
      if (ui.customModel) {
        try { els.customModel.focus({ preventScroll: true }); } catch { /* ignore */ }
      }
      return;
    }
    if (t.id === 'agentSwitchEffort') {
      ui.effort = t.value === 'auto' || ui.effortLevels.includes(t.value) ? t.value : 'auto';
      clearSubmitError();
      renderEffort();
      return;
    }
    if (t.name === 'agentSwitchMode') {
      ui.mode = VALID_MODES.has(t.value) ? t.value : 'continue';
      clearSubmitError();
      syncRadioGroup('agentSwitchMode', ui.mode);
      renderFooter();
      return;
    }
    if (t.name === 'agentSwitchBusy') {
      ui.busy = t.value === 'stop' ? 'stop' : 'wait';
      clearSubmitError();
      renderBusy();
      renderFooter();
      return;
    }
  }

  function onModalInput(event) {
    const t = event.target;
    if (!ui.open || closeStaleSession() || !(t instanceof HTMLElement) || ui.submitting) return;
    if (t.id === 'agentSwitchSummary') {
      ui.summary = t.value;
      updateSummaryHint();
      clearSubmitError();
      return;
    }
    if (t.id === 'agentSwitchCustomModel') {
      ui.customModel = true;
      ui.model = String(t.value || '');
      clearSubmitError();
      syncEffortOptions();
      renderModelAndEffort();
      return;
    }
    if (t.id === 'agentSwitchSearch') {
      queueSearch(t.value);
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
    open(memberId, {
      agentId: trigger.getAttribute('data-switch-agent'),
      messageId: trigger.getAttribute('data-switch-message'),
      reason: trigger.getAttribute('data-switch-reason'),
      mode: trigger.getAttribute('data-switch-mode'),
      model: trigger.getAttribute('data-switch-model')
    });
  }

  function onDocumentKeydown(event) {
    if (!ui.open || !els?.modal || els.modal.hidden || closeStaleSession()) return;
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
    if (event.target === els.search && event.key === 'Enter') {
      event.preventDefault();
      event.stopPropagation();
      runSearch(els.search.value);
      return;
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

  function focusModalFallback() {
    if (!els?.dialog) return;
    const items = modalFocusable();
    const target = (ui.lastFocus && items.includes(ui.lastFocus)) ? ui.lastFocus : (items[0] || els.dialog);
    try { target.focus({ preventScroll: true }); } catch { /* ignore */ }
  }

  function onDocumentFocusIn(event) {
    if (!ui.open || !els?.dialog || closeStaleSession()) return;
    const target = event.target;
    if (target instanceof Node && els.dialog.contains(target)) {
      ui.lastFocus = target;
      return;
    }
    if (target instanceof Element && target.closest('#toastHost')) return;
    focusModalFallback();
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
    rememberMessageSender(message);
    const member = matchMessageToMember(message, state().detail?.members);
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

  return { open, errorActions, bind, matchMessageToMember };
}
