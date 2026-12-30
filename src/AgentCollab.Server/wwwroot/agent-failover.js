// 备用智能体（故障转移）设置面板。
// 接入契约：
//   import { createFailoverSettings } from './agent-failover.js';
//   const failoverSettings = createFailoverSettings({ state, escapeHtml, getExecutableAgents });
//   - openSettingsModal() 中调用 failoverSettings.render()：从 state.settings.agentFailover 重新初始化草稿并渲染到 #agentFailoverSettings；
//   - saveSettingsFromModal() 中把 failoverSettings.read() 作为 payload.agentFailover 提交（字段与后端 AgentFailoverSettings 一致）。
// 本模块不直接请求接口，也不修改 state.settings。

import { agentIdKey, isExecutableAgent, isModelProviderAgent } from './model-efforts.js';

export const FAILOVER_TRIGGERS = Object.freeze([
  { key: 'quota', label: '额度用尽', desc: '用量 / 套餐额度耗尽（usage limit、quota exceeded）' },
  { key: 'balance', label: '余额不足', desc: '账户余额 / 点数不足、欠费或 402' },
  { key: 'auth', label: '认证失败', desc: '未登录、密钥无效、401 / 403' },
  { key: 'rate', label: '限速 / 过载', desc: '429、频率限制、服务过载' },
  { key: 'network', label: '网络中断', desc: '连接失败、DNS、断流、TLS 错误' },
  { key: 'timeout', label: '请求超时', desc: '请求或进程执行超时' },
  { key: 'failures', label: '连续失败', desc: '同一角色使用同一智能体连续两次执行失败' },
  { key: 'model', label: '模型不可用', desc: '模型不存在、不支持或不可用' },
  { key: 'context', label: '上下文超限', desc: '上下文窗口 / 提示词过长' },
]);

const TRIGGER_KEYS = FAILOVER_TRIGGERS.map((item) => item.key);
const TRIGGER_SET = new Set(TRIGGER_KEYS);
const DEFAULT_TRIGGERS = ['quota', 'balance'];
const keyOf = agentIdKey;
const TOGGLES = {
  automatic: {
    title: '自动切换，不询问',
    desc: '勾选后遇到所选情况直接切换到下一个可用备用智能体并续做；不勾选时先询问你是否切换。',
  },
  notify: {
    title: '切换时通知我',
    desc: '发生切换，或所有备用智能体都不可用时给出提示。',
  },
  preserveSession: {
    title: '切回时复用原生会话',
    desc: '切回相同智能体和模型时尝试恢复其 CLI 会话。关闭后使用新会话，仍会交接任务、固定要求和近期对话。',
  },
};
const TOGGLE_KEYS = ['enabled', ...Object.keys(TOGGLES)];
const TOGGLE_SET = new Set(TOGGLE_KEYS);

export function normalizeFailoverSettings(raw) {
  const source = raw && typeof raw === 'object' && !Array.isArray(raw) ? raw : {};
  const agentIds = [];
  const seenIds = new Set();
  for (const entry of Array.isArray(source.agentIds) ? source.agentIds : []) {
    const id = String(entry ?? '').trim();
    const key = keyOf(id);
    if (!key || seenIds.has(key)) continue;
    seenIds.add(key);
    agentIds.push(id);
  }
  const picked = new Set();
  for (const entry of Array.isArray(source.triggers) ? source.triggers : []) {
    const key = keyOf(entry);
    if (TRIGGER_SET.has(key)) picked.add(key);
  }
  const triggers = TRIGGER_KEYS.filter((key) => picked.has(key));
  return {
    ...source,
    enabled: source.enabled === true,
    automatic: source.automatic === true,
    agentIds,
    triggers: triggers.length ? triggers : [...DEFAULT_TRIGGERS],
    notify: source.notify !== false,
    preserveSession: source.preserveSession !== false,
  };
}

function defaultEscapeHtml(value) {
  return String(value ?? '').replace(/[&<>"']/g, (ch) => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;',
  }[ch]));
}

function safeColor(color) {
  return /^#[0-9a-f]{3,8}$/i.test(String(color || '')) ? color : '#6e778b';
}

export function createFailoverSettings({ state, escapeHtml, getExecutableAgents } = {}) {
  const esc = typeof escapeHtml === 'function' ? escapeHtml : defaultEscapeHtml;
  let draft = normalizeFailoverSettings(state?.settings?.agentFailover);
  let statusMessage = '';
  const drag = { id: '', source: null, target: null, after: false };
  let boundRoot = null;

  function getRoot() {
    try {
      return typeof document !== 'undefined' ? document.getElementById('agentFailoverSettings') : null;
    } catch {
      return null;
    }
  }

  function executableAgents() {
    try {
      const fromCatalog = typeof getExecutableAgents !== 'function';
      const list = fromCatalog
        ? (Array.isArray(state?.agents) ? state.agents : [])
        : getExecutableAgents();
      if (!Array.isArray(list)) return [];
      const seen = new Set();
      const result = [];
      for (const agent of list) {
        if (fromCatalog && !isExecutableAgent(agent)) continue;
        const id = String(agent?.id ?? '').trim();
        const key = keyOf(id);
        if (!key || seen.has(key)) continue;
        seen.add(key);
        result.push(agent.id === id ? agent : { ...agent, id });
      }
      return result;
    } catch {
      return [];
    }
  }

  function allAgents() {
    try {
      return Array.isArray(state?.agents) ? state.agents.filter((agent) => keyOf(agent?.id)) : [];
    } catch {
      return [];
    }
  }

  function labelOf(agent, fallbackId) {
    return String(agent?.name || agent?.handle || fallbackId || '');
  }

  function unavailableReason(agent) {
    if (!agent) return '已从本机智能体列表移除';
    if (isModelProviderAgent(agent)) return '模型提供方不能作为执行智能体';
    if (!agent.installed) return '未安装或未探测到';
    if (!agent.enabled) return '已停用';
    return '当前不可用';
  }

  function viewModel() {
    const exec = executableAgents();
    const execById = new Map(exec.map((agent) => [keyOf(agent.id), agent]));
    const allById = new Map(allAgents().map((agent) => [keyOf(agent.id), agent]));
    const rows = draft.agentIds.map((id, index) => {
      const available = execById.get(keyOf(id));
      const known = available || allById.get(keyOf(id));
      return {
        id,
        index,
        available: !!available,
        name: labelOf(known, id),
        handle: String(known?.handle || ''),
        color: safeColor(known?.color),
        reason: available ? '' : unavailableReason(known),
      };
    });
    const chosen = new Set(draft.agentIds.map((id) => keyOf(id)));
    const addable = exec.filter((agent) => !chosen.has(keyOf(agent.id)));
    return { rows, addable, hasExecutable: exec.length > 0, hasUnavailable: rows.some((row) => !row.available) };
  }

  function rowsHtml(vm) {
    if (!vm.rows.length) {
      return '<div class="af-empty">尚未添加备用智能体。主智能体不可用时不会切换；请从下方选择已安装并启用的智能体加入列表。</div>';
    }
    return vm.rows.map((row) => {
      const name = esc(row.name);
      const meta = row.available
        ? `${row.handle ? '@' + esc(row.handle) + ' · ' : ''}已安装并启用`
        : `${esc(row.reason)} · 运行时会被跳过，可删除`;
      return `<div class="af-row${row.available ? '' : ' is-unavailable'}" role="listitem" draggable="true" data-af-row data-failover-id="${esc(row.id)}" data-af-index="${row.index}">` +
        '<span class="af-grip" aria-hidden="true" title="按住拖动调整顺序">⋮⋮</span>' +
        `<span class="af-order">${row.index + 1}</span>` +
        `<span class="af-dot" style="background:${esc(row.color)}"></span>` +
        `<div class="af-info"><div class="af-name">${name}${row.available ? '' : ' <span class="af-badge">不可用</span>'}</div>` +
        `<div class="af-meta">${meta}</div></div>` +
        '<div class="af-row-actions">' +
        `<button type="button" class="btn btn-ghost btn-xs af-icon-btn" data-af-move="up"${row.index === 0 ? ' disabled' : ''} aria-label="上移 ${name}" title="上移">↑</button>` +
        `<button type="button" class="btn btn-ghost btn-xs af-icon-btn" data-af-move="down"${row.index === vm.rows.length - 1 ? ' disabled' : ''} aria-label="下移 ${name}" title="下移">↓</button>` +
        `<button type="button" class="btn btn-ghost btn-xs af-icon-btn af-remove-btn" data-af-remove aria-label="删除 ${name}" title="删除">✕</button>` +
        '</div></div>';
    }).join('');
  }

  function addRowHtml(vm) {
    if (!vm.addable.length) {
      const text = vm.hasExecutable ? '已把全部可执行智能体加入备用列表' : '暂无可添加的可执行智能体（需已安装并启用，且不是模型提供方）';
      return `<div class="af-add-row"><select class="select-full af-add-select" data-af-add-select disabled aria-label="添加备用智能体"><option value="">${esc(text)}</option></select>` +
        '<button type="button" class="btn btn-secondary btn-xs" data-af-add disabled>添加</button></div>';
    }
    const options = vm.addable.map((agent) => {
      const name = esc(labelOf(agent, agent.id));
      const handle = agent.handle ? ` (@${esc(agent.handle)})` : '';
      return `<option value="${esc(agent.id)}">${name}${handle}</option>`;
    }).join('');
    return '<div class="af-add-row">' +
      `<select class="select-full af-add-select" data-af-add-select aria-label="选择要添加的备用智能体">${options}</select>` +
      '<button type="button" class="btn btn-secondary btn-xs" data-af-add>添加</button></div>';
  }

  function triggersHtml() {
    return FAILOVER_TRIGGERS.map((trigger) => {
      const on = draft.triggers.includes(trigger.key);
      return `<label class="af-trigger${on ? ' is-checked' : ''}" title="${esc(trigger.desc)}">` +
        `<input type="checkbox" data-af-trigger="${trigger.key}"${on ? ' checked' : ''}>` +
        `<span class="af-trigger-text"><span class="af-trigger-name">${esc(trigger.label)}</span>` +
        `<span class="af-trigger-desc">${esc(trigger.desc)}</span></span></label>`;
    }).join('');
  }

  function toggleHtml(key) {
    const info = TOGGLES[key];
    return '<label class="af-toggle"><span class="af-toggle-text">' +
      `<span class="rc-title">${esc(info.title)}</span><span class="rc-desc">${esc(info.desc)}</span></span>` +
      `<input type="checkbox" data-af-toggle="${key}"${draft[key] ? ' checked' : ''}></label>`;
  }

  function sectionHtml(vm) {
    return `<div class="af-section${draft.enabled ? '' : ' is-off'}" data-af-section tabindex="-1">` +
      '<div class="af-head"><div class="af-head-text">' +
      '<div class="settings-group-title af-title">备用智能体（故障转移）</div>' +
      '<div class="rc-desc">主智能体指当前角色绑定的智能体。主智能体因所选原因不可用时，按下面顺序尝试备用智能体；主智能体自身与不可用项会被跳过。</div>' +
      '</div>' +
      `<label class="af-enable"><input type="checkbox" data-af-toggle="enabled"${draft.enabled ? ' checked' : ''}><span>启用备用智能体</span></label>` +
      '</div>' +
      '<div class="af-off-hint">当前未启用：下面这些配置会随设置一起保存，但主智能体失败时不会自动切换。</div>' +
      '<div class="af-block">' +
      '<div class="af-block-title">备用顺序 <span class="af-hint">拖动行或使用 ↑ ↓ 调整优先级，排在前面的优先尝试</span></div>' +
      `<div class="af-list" data-af-list role="list">${rowsHtml(vm)}</div>` +
      `<div class="af-add-row-wrap">${addRowHtml(vm)}` +
      (vm.hasUnavailable ? '<button type="button" class="btn btn-ghost btn-xs af-clean-btn" data-af-clean>清理不可用项</button>' : '') +
      '</div>' +
      '<div class="af-note">主智能体由当前角色绑定决定，不需要也不能加进本列表；添加后可随时拖动、上移、下移或点 ✕ 删除。</div>' +
      '</div>' +
      '<div class="af-block">' +
      '<div class="af-block-title">触发条件 <span class="af-hint">仅在勾选的情况发生时切换，至少保留一项</span></div>' +
      `<div class="af-triggers">${triggersHtml()}</div>` +
      '</div>' +
      '<div class="af-block">' +
      '<div class="af-block-title">切换方式</div>' +
      Object.keys(TOGGLES).map((key) => toggleHtml(key)).join('') +
      '</div>' +
      `<div class="af-status" data-af-status role="status" aria-live="polite">${esc(statusMessage)}</div>` +
      '</div>';
  }

  function findRow(root, id) {
    if (!root || !id) return null;
    for (const row of root.querySelectorAll('[data-af-row]')) {
      if (row.dataset.failoverId === id) return row;
    }
    return null;
  }

  function rowName(id) {
    const key = keyOf(id);
    const match = executableAgents().find((agent) => keyOf(agent.id) === key) ||
      allAgents().find((agent) => keyOf(agent.id) === key);
    return labelOf(match, id);
  }

  function setStatus(text) {
    statusMessage = text || '';
    const el = boundRoot?.querySelector('[data-af-status]');
    if (el) el.textContent = statusMessage;
  }

  function restoreFocus(root, focus) {
    if (!focus?.selector) return;
    const host = focus.id ? findRow(root, focus.id) : root;
    if (!host) return;
    let el = host.querySelector(focus.selector);
    if (el?.disabled && focus.fallback) el = host.querySelector(focus.fallback);
    if (el && !el.disabled && typeof el.focus === 'function') el.focus({ preventScroll: true });
  }

  function paint(focus) {
    const root = boundRoot;
    if (!root) return;
    root.innerHTML = sectionHtml(viewModel());
    restoreFocus(root, focus);
  }

  function moveItem(id, toIndex, moveKey) {
    const key = keyOf(id);
    const from = draft.agentIds.findIndex((item) => keyOf(item) === key);
    if (from < 0 || toIndex < 0 || toIndex >= draft.agentIds.length || toIndex === from) return false;
    const next = draft.agentIds.slice();
    const [moved] = next.splice(from, 1);
    next.splice(toIndex, 0, moved);
    draft.agentIds = next;
    statusMessage = `已将 ${rowName(moved)} 移到第 ${toIndex + 1} 位`;
    paint({
      id: moved,
      selector: `[data-af-move="${moveKey}"]`,
      fallback: `[data-af-move="${moveKey === 'up' ? 'down' : 'up'}"]`,
    });
    return true;
  }

  function onClick(event) {
    const root = boundRoot;
    const button = event.target?.closest?.('button');
    if (!root || !button || button.disabled || !root.contains(button)) return;
    const row = button.closest('[data-af-row]');
    const move = button.dataset.afMove;

    if (move === 'up' || move === 'down') {
      const id = row?.dataset.failoverId;
      if (!id) return;
      const index = draft.agentIds.findIndex((item) => keyOf(item) === keyOf(id));
      if (index < 0) return;
      moveItem(id, index + (move === 'up' ? -1 : 1), move);
      return;
    }

    if (button.hasAttribute('data-af-remove')) {
      const id = row?.dataset.failoverId || '';
      const key = keyOf(id);
      if (!key || !draft.agentIds.some((item) => keyOf(item) === key)) return;
      const name = rowName(id);
      draft.agentIds = draft.agentIds.filter((item) => keyOf(item) !== key);
      statusMessage = `已删除 ${name}`;
      paint({ selector: '[data-af-section]' });
      return;
    }

    if (button.hasAttribute('data-af-clean')) {
      const exec = new Set(executableAgents().map((agent) => keyOf(agent.id)));
      const next = draft.agentIds.filter((id) => exec.has(keyOf(id)));
      const removed = draft.agentIds.length - next.length;
      if (!removed) return;
      draft.agentIds = next;
      statusMessage = `已清理 ${removed} 个不可用项`;
      paint({ selector: '[data-af-section]' });
      return;
    }

    if (button.hasAttribute('data-af-add')) {
      const key = keyOf(root.querySelector('[data-af-add-select]')?.value);
      if (!key || draft.agentIds.some((item) => keyOf(item) === key)) return;
      const match = executableAgents().find((agent) => keyOf(agent.id) === key);
      if (!match) return;
      draft.agentIds = [...draft.agentIds, String(match.id)];
      statusMessage = `已添加 ${labelOf(match, match.id)}`;
      paint({ selector: '[data-af-add-select]' });
    }
  }

  function onChange(event) {
    const root = boundRoot;
    const input = event.target;
    if (!root || !input || input.type !== 'checkbox' || !root.contains(input)) return;
    const { afToggle: toggleKey, afTrigger: triggerKey } = input.dataset;

    if (toggleKey) {
      if (!TOGGLE_SET.has(toggleKey)) return;
      draft[toggleKey] = input.checked;
      if (toggleKey === 'enabled') {
        input.closest('[data-af-section]')?.classList.toggle('is-off', !draft.enabled);
      }
      return;
    }

    if (triggerKey && TRIGGER_SET.has(triggerKey)) {
      const selected = new Set(draft.triggers);
      if (input.checked) selected.add(triggerKey);
      else selected.delete(triggerKey);
      if (!selected.size) {
        input.checked = true;
        selected.add(triggerKey);
        setStatus('至少保留一个触发条件');
      } else if (statusMessage === '至少保留一个触发条件') {
        setStatus('');
      }
      draft.triggers = TRIGGER_KEYS.filter((key) => selected.has(key));
      input.closest('.af-trigger')?.classList.toggle('is-checked', input.checked);
    }
  }

  function isAfterPointer(event, row) {
    const rect = row.getBoundingClientRect();
    return Number(event.clientY) >= rect.top + rect.height / 2;
  }

  function markDropTarget(row, after) {
    const next = row || null;
    if (drag.target === next && (!next || drag.after === after)) return;
    drag.target?.classList.remove('drag-over-before', 'drag-over-after');
    drag.target = next;
    drag.after = !!after;
    if (drag.target) {
      drag.target.classList.toggle('drag-over-after', drag.after);
      drag.target.classList.toggle('drag-over-before', !drag.after);
    }
  }

  function resetDrag() {
    drag.source?.classList.remove('is-dragging');
    drag.target?.classList.remove('drag-over-before', 'drag-over-after');
    drag.id = '';
    drag.source = null;
    drag.target = null;
    drag.after = false;
  }

  function onDragStart(event) {
    const root = boundRoot;
    const row = event.target?.closest?.('[data-af-row]');
    if (!root || !row || !root.contains(row)) return;
    if (event.target.closest?.('button, input, select, textarea, a')) {
      event.preventDefault();
      return;
    }
    const key = keyOf(row.dataset.failoverId);
    const id = draft.agentIds.find((item) => keyOf(item) === key);
    if (!id) return;
    resetDrag();
    drag.id = id;
    drag.source = row;
    row.classList.add('is-dragging');
    if (event.dataTransfer) {
      event.dataTransfer.effectAllowed = 'move';
      try { event.dataTransfer.setData('text/plain', id); } catch { /* 某些环境禁止写入 dataTransfer */ }
    }
  }

  function onDragOver(event) {
    const root = boundRoot;
    if (!root || !drag.id) return;
    const row = event.target?.closest?.('[data-af-row]');
    if (!row || !root.contains(row)) {
      markDropTarget(null, false);
      return;
    }
    event.preventDefault();
    if (event.dataTransfer) event.dataTransfer.dropEffect = 'move';
    if (keyOf(row.dataset.failoverId) === keyOf(drag.id)) {
      markDropTarget(null, false);
      return;
    }
    markDropTarget(row, isAfterPointer(event, row));
  }

  function onDragLeave(event) {
    const root = boundRoot;
    if (!root || (event.relatedTarget && root.contains(event.relatedTarget))) return;
    markDropTarget(null, false);
  }

  function onDrop(event) {
    const root = boundRoot;
    if (!root || !drag.id) return;
    event.preventDefault();
    const id = drag.id;
    const row = event.target?.closest?.('[data-af-row]');
    const targetRow = row && root.contains(row) ? row : drag.target;
    const targetId = targetRow?.dataset.failoverId || '';
    const after = targetRow
      ? (targetRow === drag.target ? drag.after : isAfterPointer(event, targetRow))
      : false;
    resetDrag();

    const key = keyOf(id);
    const tKey = keyOf(targetId);
    if (!tKey || key === tKey) return;
    const ids = draft.agentIds;
    const fromIndex = ids.findIndex((item) => keyOf(item) === key);
    const targetIndex = ids.findIndex((item) => keyOf(item) === tKey);
    if (fromIndex < 0 || targetIndex < 0) return;
    const toIndex = after
      ? targetIndex + (fromIndex < targetIndex ? 0 : 1)
      : targetIndex - (fromIndex < targetIndex ? 1 : 0);
    moveItem(id, toIndex, 'up');
  }

  function onDragEnd() {
    resetDrag();
  }

  const handlers = {
    click: onClick,
    change: onChange,
    dragstart: onDragStart,
    dragover: onDragOver,
    dragleave: onDragLeave,
    drop: onDrop,
    dragend: onDragEnd,
  };

  function bind(root) {
    if (!root || boundRoot === root) return;
    for (const [type, handler] of Object.entries(handlers)) {
      boundRoot?.removeEventListener(type, handler);
      root.addEventListener(type, handler);
    }
    boundRoot = root;
  }

  function render() {
    draft = normalizeFailoverSettings(state?.settings?.agentFailover);
    statusMessage = '';
    resetDrag();
    const root = getRoot();
    if (!root) return;
    bind(root);
    paint();
  }

  function read() {
    const value = boundRoot ? draft : normalizeFailoverSettings(state?.settings?.agentFailover);
    return { ...value, agentIds: [...value.agentIds], triggers: [...value.triggers] };
  }

  return { render, read };
}
