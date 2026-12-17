// 备用智能体（故障转移）设置面板。
// 接入契约：
//   import { createFailoverSettings } from './agent-failover.js';
//   const failoverSettings = createFailoverSettings({ state, escapeHtml, getExecutableAgents });
//   - openSettingsModal() 中调用 failoverSettings.render()：从 state.settings.agentFailover 重新初始化草稿并渲染到 #agentFailoverSettings；
//   - saveSettingsFromModal() 中把 failoverSettings.read() 作为 payload.agentFailover 提交（字段与后端 AgentFailoverSettings 一致）。
// 本模块不直接请求接口，也不修改 state.settings。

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
const TOGGLE_KEYS = ['enabled', 'automatic', 'notify', 'preserveSession'];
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

export function normalizeFailoverSettings(raw) {
  const source = raw && typeof raw === 'object' ? raw : {};
  const agentIds = [];
  const seenIds = new Set();
  for (const entry of Array.isArray(source.agentIds) ? source.agentIds : []) {
    const id = String(entry ?? '').trim();
    if (!id || seenIds.has(id.toLowerCase())) continue;
    seenIds.add(id.toLowerCase());
    agentIds.push(id);
  }
  const picked = new Set();
  for (const entry of Array.isArray(source.triggers) ? source.triggers : []) {
    const key = String(entry ?? '').trim().toLowerCase();
    if (TRIGGER_SET.has(key)) picked.add(key);
  }
  const triggers = TRIGGER_KEYS.filter((key) => picked.has(key));
  return {
    enabled: source.enabled === true,
    automatic: source.automatic === true,
    agentIds,
    triggers: triggers.length ? triggers : [...DEFAULT_TRIGGERS],
    notify: source.notify !== false,
    preserveSession: source.preserveSession !== false,
  };
}

function cloneSettings(value) {
  const settings = normalizeFailoverSettings(value);
  return { ...settings, agentIds: [...settings.agentIds], triggers: [...settings.triggers] };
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
  let draft = normalizeFailoverSettings(null);
  let statusMessage = '';
  let dragId = null;
  let boundRoot = null;
  let initialized = false;

  function getRoot() {
    try {
      return typeof document !== 'undefined' ? document.getElementById('agentFailoverSettings') : null;
    } catch {
      return null;
    }
  }

  function executableAgents() {
    try {
      const list = typeof getExecutableAgents === 'function' ? getExecutableAgents() : [];
      if (!Array.isArray(list)) return [];
      const seen = new Set();
      const result = [];
      for (const agent of list) {
        const id = String(agent?.id ?? '').trim();
        if (!id || seen.has(id.toLowerCase())) continue;
        seen.add(id.toLowerCase());
        result.push(agent);
      }
      return result;
    } catch {
      return [];
    }
  }

  function allAgents() {
    try {
      if (!Array.isArray(state?.agents)) return [];
      return state.agents.filter((agent) => agent && String(agent.id ?? '').trim());
    } catch {
      return [];
    }
  }

  function labelOf(agent, fallbackId) {
    return String(agent?.name || agent?.handle || fallbackId || '');
  }

  function unavailableReason(agent) {
    if (!agent) return '已从本机智能体列表移除';
    if (agent.driver === 'OpenAiCompatible') return '模型提供方不能作为执行智能体';
    if (!agent.installed) return '未安装或未探测到';
    if (!agent.enabled) return '已停用';
    return '当前不可用';
  }

  function viewModel() {
    const exec = executableAgents();
    const execById = new Map(exec.map((agent) => [String(agent.id).toLowerCase(), agent]));
    const allById = new Map(allAgents().map((agent) => [String(agent.id).toLowerCase(), agent]));
    const rows = draft.agentIds.map((id, index) => {
      const available = execById.get(id.toLowerCase());
      const known = available || allById.get(id.toLowerCase());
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
    const chosen = new Set(draft.agentIds.map((id) => id.toLowerCase()));
    const addable = exec.filter((agent) => !chosen.has(String(agent.id).toLowerCase()));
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
      return `<div class="af-row${row.available ? '' : ' is-unavailable'}" draggable="true" data-af-row data-failover-id="${esc(row.id)}" data-af-index="${row.index}">` +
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
      toggleHtml('automatic') + toggleHtml('notify') + toggleHtml('preserveSession') +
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
    const exec = executableAgents();
    const match = exec.find((agent) => String(agent.id).toLowerCase() === id.toLowerCase()) ||
      allAgents().find((agent) => String(agent.id).toLowerCase() === id.toLowerCase());
    return labelOf(match, id);
  }

  function applyEnabledState(root) {
    const section = root?.querySelector?.('[data-af-section]');
    if (section) section.classList.toggle('is-off', !draft.enabled);
  }

  function setStatus(text) {
    statusMessage = text || '';
    const root = getRoot();
    const el = root?.querySelector?.('[data-af-status]');
    if (el) el.textContent = statusMessage;
  }

  function restoreFocus(root, focus) {
    if (!focus?.selector) return;
    const host = focus.id ? findRow(root, focus.id) : root;
    if (!host) return;
    const el = host.querySelector(focus.selector);
    if (!el || typeof el.focus !== 'function') return;
    if (el.disabled) {
      const alternative = focus.fallback ? host.querySelector(focus.fallback) : null;
      if (!alternative || alternative.disabled) return;
      alternative.focus({ preventScroll: true });
      return;
    }
    el.focus({ preventScroll: true });
  }

  function paint(focus) {
    const root = getRoot();
    if (!root) return;
    root.innerHTML = sectionHtml(viewModel());
    applyEnabledState(root);
    restoreFocus(root, focus);
  }

  function clearDragMarkers(root) {
    if (!root) return;
    for (const el of root.querySelectorAll('.drag-over-before, .drag-over-after')) {
      el.classList.remove('drag-over-before', 'drag-over-after');
    }
    for (const el of root.querySelectorAll('.is-dragging')) el.classList.remove('is-dragging');
  }

  function dragSourceId(event) {
    if (dragId) return dragId;
    try {
      return event.dataTransfer?.getData('text/plain') || null;
    } catch {
      return null;
    }
  }

  function onClick(event) {
    const root = boundRoot;
    const button = event.target?.closest?.('button');
    if (!root || !button || button.disabled || !root.contains(button)) return;
    const row = button.closest('[data-af-row]');

    if (button.dataset.afMove) {
      if (!row) return;
      const id = row.dataset.failoverId;
      const index = draft.agentIds.indexOf(id);
      const delta = button.dataset.afMove === 'up' ? -1 : 1;
      const next = index + delta;
      if (index < 0 || next < 0 || next >= draft.agentIds.length) return;
      [draft.agentIds[index], draft.agentIds[next]] = [draft.agentIds[next], draft.agentIds[index]];
      setStatus(`已将 ${rowName(id)} 移到第 ${next + 1} 位`);
      const other = button.dataset.afMove === 'up' ? 'down' : 'up';
      paint({ id, selector: `[data-af-move="${button.dataset.afMove}"]`, fallback: `[data-af-move="${other}"]` });
      return;
    }

    if (button.hasAttribute('data-af-remove')) {
      if (!row) return;
      const id = row.dataset.failoverId;
      const name = rowName(id);
      draft.agentIds = draft.agentIds.filter((item) => item !== id);
      setStatus(`已删除 ${name}`);
      paint({ selector: '[data-af-section]' });
      return;
    }

    if (button.hasAttribute('data-af-clean')) {
      const exec = new Set(executableAgents().map((agent) => String(agent.id).toLowerCase()));
      const before = draft.agentIds.length;
      draft.agentIds = draft.agentIds.filter((id) => exec.has(id.toLowerCase()));
      setStatus(`已清理 ${before - draft.agentIds.length} 个不可用项`);
      paint({ selector: '[data-af-section]' });
      return;
    }

    if (button.hasAttribute('data-af-add')) {
      const select = root.querySelector('[data-af-add-select]');
      const id = String(select?.value || '').trim();
      if (!id) return;
      const match = executableAgents().find((agent) => String(agent.id) === id) ||
        executableAgents().find((agent) => String(agent.id).toLowerCase() === id.toLowerCase());
      if (!match) return;
      if (draft.agentIds.some((item) => item.toLowerCase() === String(match.id).toLowerCase())) return;
      draft.agentIds.push(String(match.id));
      setStatus(`已添加 ${labelOf(match, match.id)}`);
      paint({ selector: '[data-af-add-select]' });
    }
  }

  function readTriggerBoxes(root) {
    const selected = [];
    for (const key of TRIGGER_KEYS) {
      const box = root.querySelector(`[data-af-trigger="${key}"]`);
      if (box ? box.checked : draft.triggers.includes(key)) selected.push(key);
    }
    return selected;
  }

  function onChange(event) {
    const root = boundRoot;
    const input = event.target;
    if (!root || !input || input.type !== 'checkbox') return;

    if (input.dataset.afToggle) {
      const key = input.dataset.afToggle;
      if (!TOGGLE_KEYS.includes(key)) return;
      draft[key] = !!input.checked;
      if (key === 'enabled') applyEnabledState(root);
      return;
    }

    if (input.dataset.afTrigger) {
      const key = input.dataset.afTrigger;
      if (!TRIGGER_SET.has(key)) return;
      let selected = readTriggerBoxes(root);
      if (!selected.length) {
        input.checked = true;
        selected = [key];
        setStatus('至少保留一个触发条件');
      } else if (statusMessage === '至少保留一个触发条件') {
        setStatus('');
      }
      draft.triggers = TRIGGER_KEYS.filter((item) => selected.includes(item));
      for (const label of root.querySelectorAll('.af-trigger')) {
        const box = label.querySelector('input[data-af-trigger]');
        label.classList.toggle('is-checked', !!box?.checked);
      }
    }
  }

  function onDragStart(event) {
    const root = boundRoot;
    const row = event.target?.closest?.('[data-af-row]');
    if (!root || !row) return;
    if (event.target.closest?.('button, input, select, textarea, a')) {
      event.preventDefault();
      return;
    }
    const id = row.dataset.failoverId || null;
    if (!id) return;
    dragId = id;
    row.classList.add('is-dragging');
    if (event.dataTransfer) {
      event.dataTransfer.effectAllowed = 'move';
      try { event.dataTransfer.setData('text/plain', id); } catch { /* 某些环境禁止写入 dataTransfer */ }
    }
  }

  function onDragOver(event) {
    const root = boundRoot;
    if (!root) return;
    const id = dragSourceId(event);
    if (!id) return;
    const row = event.target?.closest?.('[data-af-row]');
    if (!row || !root.contains(row)) return;
    event.preventDefault();
    if (event.dataTransfer) event.dataTransfer.dropEffect = 'move';
    for (const el of root.querySelectorAll('.drag-over-before, .drag-over-after')) {
      if (el !== row) el.classList.remove('drag-over-before', 'drag-over-after');
    }
    if (row.dataset.failoverId === id) {
      row.classList.remove('drag-over-before', 'drag-over-after');
      return;
    }
    const rect = row.getBoundingClientRect();
    const after = Number(event.clientY) >= rect.top + rect.height / 2;
    row.classList.toggle('drag-over-after', after);
    row.classList.toggle('drag-over-before', !after);
  }

  function onDragLeave(event) {
    const root = boundRoot;
    if (!root) return;
    if (event.relatedTarget && root.contains(event.relatedTarget)) return;
    for (const el of root.querySelectorAll('.drag-over-before, .drag-over-after')) {
      el.classList.remove('drag-over-before', 'drag-over-after');
    }
  }

  function onDrop(event) {
    const root = boundRoot;
    if (!root) return;
    const id = dragSourceId(event);
    if (!id) return;
    const row = event.target?.closest?.('[data-af-row]');
    if (!row || !root.contains(row)) return;
    event.preventDefault();
    const targetId = row.dataset.failoverId;
    const rect = row.getBoundingClientRect();
    const after = row.classList.contains('drag-over-after') || Number(event.clientY) >= rect.top + rect.height / 2;
    clearDragMarkers(root);
    dragId = null;
    if (!targetId || targetId === id) return;
    if (!draft.agentIds.includes(id) || !draft.agentIds.includes(targetId)) return;
    const remaining = draft.agentIds.filter((item) => item !== id);
    const insertAt = remaining.indexOf(targetId) + (after ? 1 : 0);
    remaining.splice(insertAt, 0, id);
    draft.agentIds = remaining;
    setStatus(`已将 ${rowName(id)} 移到第 ${insertAt + 1} 位`);
    paint({ id, selector: '.af-grip' });
  }

  function onDragEnd() {
    dragId = null;
    if (boundRoot) clearDragMarkers(boundRoot);
  }

  function bind(root) {
    if (!root || boundRoot === root) return;
    boundRoot = root;
    root.addEventListener('click', onClick);
    root.addEventListener('change', onChange);
    root.addEventListener('dragstart', onDragStart);
    root.addEventListener('dragover', onDragOver);
    root.addEventListener('dragleave', onDragLeave);
    root.addEventListener('drop', onDrop);
    root.addEventListener('dragend', onDragEnd);
  }

  function render() {
    const raw = state && state.settings && typeof state.settings === 'object'
      ? state.settings.agentFailover
      : null;
    draft = normalizeFailoverSettings(raw);
    initialized = true;
    statusMessage = '';
    dragId = null;
    const root = getRoot();
    if (!root) return;
    bind(root);
    paint();
  }

  function readFromDom(root) {
    const toggle = (key) => {
      const el = root.querySelector(`[data-af-toggle="${key}"]`);
      return el ? !!el.checked : !!draft[key];
    };
    const list = root.querySelector('[data-af-list]');
    let agentIds = [...draft.agentIds];
    if (list) {
      agentIds = [];
      for (const row of list.querySelectorAll('[data-af-row]')) {
        const id = String(row.dataset.failoverId || '').trim();
        if (id) agentIds.push(id);
      }
    }
    return {
      enabled: toggle('enabled'),
      automatic: toggle('automatic'),
      agentIds,
      triggers: readTriggerBoxes(root),
      notify: toggle('notify'),
      preserveSession: toggle('preserveSession'),
    };
  }

  function read() {
    const root = getRoot();
    if (root && root.querySelector('[data-af-section]')) {
      draft = normalizeFailoverSettings(readFromDom(root));
      initialized = true;
    } else if (!initialized) {
      // 未渲染过面板（例如未打开设置弹窗就保存）时，沿用已保存的配置，避免用默认值覆盖。
      const raw = state && state.settings && typeof state.settings === 'object'
        ? state.settings.agentFailover
        : null;
      draft = normalizeFailoverSettings(raw);
    }
    return cloneSettings(draft);
  }

  return { render, read };
}
