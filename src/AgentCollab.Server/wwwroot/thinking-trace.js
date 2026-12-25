const toolCache = new WeakMap();
const blockCache = new WeakMap();

export function messageTools(msg) {
  if (!msg) return [];
  if (!toolCache.has(msg)) {
    let items = [];
    try {
      items = JSON.parse(msg.toolCallsJson || '[]').map(t => ({
        id: t.id ?? t.Id,
        name: t.name ?? t.Name,
        input: t.input ?? t.Input,
        output: t.output ?? t.Output,
        status: t.status ?? t.Status,
        isError: t.isError ?? t.IsError,
        thinkingOffset: t.thinkingOffset ?? t.ThinkingOffset,
        exitCode: t.exitCode ?? t.ExitCode ?? null
      }));
    } catch {}
    toolCache.set(msg, { items, indexes: new Map(items.map((tool, i) => [tool.id, i])) });
  }
  return toolCache.get(msg).items;
}

function parseBlocksJson(raw) {
  if (!raw || typeof raw !== 'string') return [];
  try {
    const arr = JSON.parse(raw);
    if (!Array.isArray(arr)) return [];
    return arr
      .map(b => ({
        kind: String(b.kind ?? b.Kind ?? '').toLowerCase(),
        start: Number(b.start ?? b.Start ?? 0),
        length: Number(b.length ?? b.Length ?? 0),
        toolId: b.toolId ?? b.ToolId ?? null
      }))
      .filter(b => b.kind === 'thinking' || b.kind === 'tool' || b.kind === 'text');
  } catch {
    return [];
  }
}

function ensureLiveBlockState(msg) {
  if (!blockCache.has(msg)) {
    const blocks = parseBlocksJson(msg.blocksJson);
    const toolIds = new Set(blocks.filter(b => b.kind === 'tool' && b.toolId).map(b => b.toolId));
    blockCache.set(msg, { blocks, toolIds });
  }
  return blockCache.get(msg);
}

function appendSpan(blocks, kind, start, length) {
  if (length <= 0) return;
  const last = blocks[blocks.length - 1];
  if (last && last.kind === kind && last.start + last.length === start) {
    last.length += length;
  } else {
    blocks.push({ kind, start, length, toolId: null });
  }
}

function synthesizeLegacyBlocks(msg) {
  const blocks = [];
  const thinking = String(msg.thinking || '');
  const content = String(msg.content || '');
  const tools = messageTools(msg);
  let cursor = 0;
  for (const tool of tools) {
    const offset = Number.isInteger(tool.thinkingOffset)
      ? Math.min(thinking.length, Math.max(cursor, tool.thinkingOffset))
      : thinking.length;
    if (offset > cursor) appendSpan(blocks, 'thinking', cursor, offset - cursor);
    cursor = offset;
    blocks.push({ kind: 'tool', start: 0, length: 0, toolId: tool.id });
  }
  if (thinking.length > cursor) appendSpan(blocks, 'thinking', cursor, thinking.length - cursor);
  if (content.trim().length > 0) blocks.push({ kind: 'text', start: 0, length: content.length, toolId: null });
  return blocks;
}

function getBlocks(msg) {
  if (!msg) return [];
  if (msg.status === 'streaming' && blockCache.has(msg)) {
    return blockCache.get(msg).blocks;
  }
  const persisted = parseBlocksJson(msg.blocksJson);
  if (persisted.length > 0) return persisted;
  return synthesizeLegacyBlocks(msg);
}

const icons = {
  thought: '<ellipse cx="8" cy="8" rx="3.4" ry="6.8" transform="rotate(45 8 8)"/><ellipse cx="8" cy="8" rx="3.4" ry="6.8" transform="rotate(-45 8 8)"/><circle cx="8" cy="8" r=".8" fill="currentColor" stroke="none"/>',
  cmd: '<path d="M2.5 5l3.5 3-3.5 3M7.5 11.5h5.5"/>',
  read: '<path d="M4 2h6l3 3v9H4zM6.5 7.5h4.5M6.5 10.5h3.2"/>',
  edit: '<path d="M9 2.5H4a1.5 1.5 0 0 0-1.5 1.5v8A1.5 1.5 0 0 0 4 13.5h8a1.5 1.5 0 0 0 1.5-1.5V7"/><path d="M7.5 8.5 13 3l1.5 1.5L9 10l-2 .5z"/>',
  search: '<circle cx="7" cy="7" r="4.5"/><path d="m10.5 10.5 3.5 3.5"/>',
  web: '<circle cx="8" cy="8" r="6"/><ellipse cx="8" cy="8" rx="2.6" ry="6"/><path d="M2 8h12"/>',
  fetch: '<rect x="3" y="2" width="10" height="12" rx="1.5"/><path d="M5.5 6h5M5.5 8.75h5M5.5 11.5h3"/>',
  tool: '<path d="M5.5 5 2.5 8l3 3M10.5 5l3 3-3 3M9 3.5l-2 9"/>',
  chevronDown: '<path d="M4 6l4 4 4-4"/>',
  chevronUp: '<path d="M4 10l4-4 4 4"/>'
};

function rowElement(kind, label) {
  const row = document.createElement('details');
  row.className = 'trace-row';
  row.dataset.kind = kind;
  row.dataset.hasPreview = 'false';
  row.innerHTML =
    '<summary>' +
      '<span class="trace-leading" aria-hidden="true">' +
        `<svg class="trace-icon-idle" viewBox="0 0 16 16">${icons[kind] || icons.tool}</svg>` +
        `<svg class="trace-chevron-hover" viewBox="0 0 16 16">${icons.chevronDown}</svg>` +
        `<svg class="trace-chevron-open" viewBox="0 0 16 16">${icons.chevronUp}</svg>` +
      '</span>' +
      '<span class="trace-head-text">' +
        '<span class="trace-kind"></span>' +
        '<span class="trace-sep" aria-hidden="true"></span>' +
        '<span class="trace-preview"></span>' +
      '</span>' +
      '<span class="trace-status"></span>' +
    '</summary>';
  row.querySelector('.trace-kind').textContent = label;
  return row;
}

function preview(text) {
  return String(text || '').slice(0, 300).replace(/\s+/g, ' ').trim();
}

function normalizeThoughtLine(line) {
  return line.replaceAll('**', '').replace(/\s+/g, ' ').trim().slice(0, 300);
}

function firstNonEmptyLine(text) {
  for (const raw of String(text || '').split(/\r?\n/)) {
    const clean = normalizeThoughtLine(raw);
    if (clean) return clean;
  }
  return '';
}

function latestCompletedParagraphFirstLine(text) {
  const src = String(text || '');
  let summary = '';
  let paragraphStart = 0;
  const separator = /\r?\n(?:[\t ]*\r?\n)+/g;
  while (true) {
    const nextParagraph = separator.exec(src);
    const paragraphEnd = nextParagraph === null
      ? src.length
      : nextParagraph.index + nextParagraph[0].indexOf('\n');
    const newline = src.indexOf('\n', paragraphStart);
    if (newline !== -1 && newline <= paragraphEnd) {
      const candidate = normalizeThoughtLine(src.slice(paragraphStart, newline));
      if (candidate) summary = candidate;
    }
    if (nextParagraph === null) return summary;
    paragraphStart = nextParagraph.index + nextParagraph[0].length;
  }
}

function reasoningFragments(rawText, baseOffset, isRunning, allowTail = false, maxChars = 3600) {
  const result = [];
  const src = String(rawText || '');
  const separator = /\r?\n(?:[\t ]*\r?\n)+/g;
  let start = 0;
  while (true) {
    const match = separator.exec(src);
    const sepIndex = match ? match.index : src.length;
    const sepText = match ? match[0] : '';
    let localOffset = start;
    let remaining = src.slice(start, sepIndex);
    while (remaining.length > maxChars) {
      let cut = maxChars;
      if (/[\uD800-\uDBFF]/.test(remaining.charAt(cut - 1))) cut -= 1;
      const wsMatch = remaining.slice(0, cut).search(/\s+\S*$/);
      if (wsMatch > 0) cut = wsMatch;
      const piece = remaining.slice(0, cut);
      remaining = remaining.slice(cut);
      const suffix = remaining.match(/^\s+/)?.[0] ?? '';
      remaining = remaining.slice(suffix.length);
      result.push({ start: baseOffset + localOffset, length: piece.length, text: piece, suffix, complete: true });
      localOffset += piece.length + suffix.length;
    }
    result.push({
      start: baseOffset + localOffset,
      length: remaining.length,
      text: remaining,
      suffix: sepText,
      complete: match !== null || !isRunning || allowTail
    });
    if (match === null) return result;
    start = match.index + match[0].length;
  }
}

function extractExitCode(tool) {
  if (Number.isInteger(tool?.exitCode) && tool.exitCode !== 0) return tool.exitCode;
  const output = String(tool?.output || '');
  if (!output) return null;
  const bracket = output.match(/(?:\r?\n|^)\[exit code:\s*(-?\d+)\]\s*$/);
  if (bracket) {
    const code = Number(bracket[1]);
    return code !== 0 ? code : null;
  }
  const trimmed = output.trim();
  if (trimmed.startsWith('{')) {
    try {
      const parsed = JSON.parse(trimmed);
      const raw = parsed?.exit_code ?? parsed?.exitCode ??
        parsed?.metadata?.exit_code ?? parsed?.metadata?.exitCode ??
        parsed?.result?.exit_code ?? parsed?.result?.exitCode;
      if (Number.isInteger(raw) && raw !== 0) return raw;
    } catch {}
  }
  if (tool?.isError || tool?.status === 'error') {
    const m = output.match(/(?:exit\s*code|exit\s*status|exited\s+with\s+code)[:\s]+(-?\d+)/i);
    if (m) {
      const code = Number(m[1]);
      return code !== 0 ? code : null;
    }
  }
  return null;
}

function needsTranslation(text) {
  const prose = String(text || '').replace(/```[\s\S]*?```|`[^`]*`|https?:\/\/\S+/g, ' ');
  if (/[\u3040-\u30ff\uac00-\ud7af\u0400-\u052f\u0600-\u06ff]/u.test(prose)) return true;
  if (/\p{Script=Han}/u.test(prose)) return /(?:[a-z]{2,}\s+){2}[a-z]{2,}/i.test(prose);
  return /\p{L}/u.test(prose);
}

export function createThinkingTrace({ state, api, findMsg, getExecutableAgents, buildAgentModelOptionsHtml,
  classifyToolCall, renderToolRefs, renderMarkdown, escapeHtml }) {
  const views = new Map();
  const closedByUser = new Set();
  const modelKey = (provider, agentId, model) => JSON.stringify([provider || 'bing', agentId || '', model || '']);

  function resolvedProvider() {
    const explicit = String(state.settings.thinkingTranslationProvider || '').trim().toLowerCase();
    if (explicit === 'bing' || explicit === 'google' || explicit === 'agent') return explicit;
    return state.settings.thinkingTranslationAgentId ? 'agent' : 'bing';
  }

  const defaultModel = () => {
    const provider = resolvedProvider();
    return provider === 'agent'
      ? modelKey('agent', state.settings.thinkingTranslationAgentId, state.settings.thinkingTranslationModel)
      : modelKey(provider, '', '');
  };

  function populateModels(select, selected = defaultModel()) {
    select.replaceChildren();
    const freeGroup = document.createElement('optgroup');
    freeGroup.label = '免费翻译（免额度 · 推荐）';
    freeGroup.append(
      new Option('Bing 免费翻译（推荐）', modelKey('bing', '', '')),
      new Option('Google 免费翻译', modelKey('google', '', ''))
    );
    select.append(freeGroup);

    const modelGroup = document.createElement('optgroup');
    modelGroup.label = '模型翻译（消耗额度）';
    modelGroup.append(new Option('当前消息模型', modelKey('agent', '', '')));
    const [selProvider, selAgentId, selModel] = JSON.parse(selected);
    for (const agent of getExecutableAgents()) {
      const source = document.createElement('select');
      source.innerHTML = buildAgentModelOptionsHtml(agent, selProvider === 'agent' && selAgentId === agent.id ? selModel : '', false, '默认模型').html;
      for (const option of source.options) {
        const provider = option.parentElement.label?.replace(/^提供方 · /, '');
        const prefix = option.value.startsWith('relay::') && provider ? `${provider} / ` : '';
        modelGroup.append(new Option(`${agent.name} · ${prefix}${option.text}`, modelKey('agent', agent.id, option.value)));
      }
    }
    select.append(modelGroup);
    select.value = selected;
    if (select.selectedIndex < 0) select.add(new Option('原翻译引擎不可用', selected, false, true));
  }

  function readSettings() {
    const [provider, agentId, model] = JSON.parse(document.getElementById('settingTranslationModel').value);
    return {
      autoTranslateThinking: document.getElementById('settingTranslateThinking').checked,
      thinkingTranslationProvider: provider || 'bing',
      thinkingTranslationAgentId: provider === 'agent' ? (agentId || '') : '',
      thinkingTranslationModel: provider === 'agent' ? (model || '') : ''
    };
  }

  function hasTrace(msg) {
    if (!msg) return false;
    const tools = messageTools(msg);
    const hasThinking = typeof msg.thinking === 'string' && msg.thinking.trim().length > 0;
    return hasThinking || tools.length > 0;
  }

  function textDelta(msg, delta, sepLen = 0) {
    if (!msg || !delta) return;
    const live = ensureLiveBlockState(msg);
    const start = (msg.content?.length || 0) - delta.length + sepLen;
    const length = Math.max(0, delta.length - sepLen);
    appendSpan(live.blocks, 'text', start, length);
  }

  function thinkingDelta(msg, delta) {
    if (!msg || !delta) return;
    const live = ensureLiveBlockState(msg);
    const start = (msg.thinking?.length || 0) - delta.length;
    appendSpan(live.blocks, 'thinking', start, delta.length);
  }

  function toolUpdate(msg, tool) {
    const items = messageTools(msg);
    const { indexes } = toolCache.get(msg);
    const index = indexes.get(tool.id) ?? items.length;
    items[index] = tool;
    indexes.set(tool.id, index);
    if (msg.status === 'streaming') {
      const live = ensureLiveBlockState(msg);
      if (!live.toolIds.has(tool.id)) {
        live.toolIds.add(tool.id);
        live.blocks.push({ kind: 'tool', start: 0, length: 0, toolId: tool.id });
      }
    }
    views.get(msg.id)?.dirtyToolIds.add(tool.id);
  }

  function isCollapsed(msg) {
    const existing = views.get(msg.id);
    if (existing) return existing.collapsed;
    return closedByUser.has(msg.id);
  }

  function summary(msg, activity) {
    if (!hasTrace(msg)) return '';
    const tools = messageTools(msg);
    const hasThinking = typeof msg.thinking === 'string' && msg.thinking.trim().length > 0;
    let label = hasThinking ? '思考过程' : '执行轨迹';
    if (msg.status !== 'streaming' && tools.length) {
      const verbs = new Set(tools.map(t => classifyToolCall(t).verb));
      label += ' · ' + [...verbs].slice(0, 4).join('、');
      if (verbs.size > 4) label += '等';
      if (tools.some(t => t.isError || t.status === 'error')) label += ' · 有失败';
    }
    const collapsed = isCollapsed(msg);
    return `<div class="thinking-box" data-streaming="${msg.status === 'streaming'}" data-collapsed="${collapsed}">` +
      '<div class="thinking-box-header">' +
        `<button type="button" class="thinking-box-toggle" aria-expanded="${!collapsed}">` +
          `<span class="trace-box-chevron" aria-hidden="true"><svg viewBox="0 0 16 16">${icons.chevronDown}</svg></span>` +
          `<span class="trace-title">${escapeHtml(label)}</span>${activity}` +
        '</button>' +
      '</div></div>';
  }

  function renderToolBody(row) {
    const tool = row.tool;
    const isError = !!tool.isError || tool.status === 'error';
    const body = document.createElement('div');
    body.className = 'trace-body trace-tool-body';
    const refsHtml = renderToolRefs(tool.input);
    if (refsHtml) body.innerHTML = refsHtml;
    const hasInput = tool.input !== undefined && tool.input !== null && String(tool.input).trim() !== '' && String(tool.input).trim() !== '{}';
    const hasOutput = tool.output !== undefined && tool.output !== null && String(tool.output).length > 0;
    if (hasInput || hasOutput) {
      const card = document.createElement('div');
      card.className = 'trace-io-card';
      for (const [label, value, markError] of [['输入', hasInput ? String(tool.input) : '', false], ['输出', hasOutput ? String(tool.output) : '', isError]]) {
        if (!value) continue;
        const section = document.createElement('div');
        section.className = 'trace-io-section';
        const lbl = document.createElement('span');
        lbl.className = 'trace-io-label';
        lbl.textContent = label;
        const pre = document.createElement('pre');
        pre.className = 'trace-io-pre';
        if (markError) pre.dataset.error = 'true';
        pre.textContent = value;
        section.append(lbl, pre);
        card.append(section);
      }
      body.append(card);
    }
    row.element.querySelector('.trace-body')?.remove();
    if (body.childElementCount) row.element.append(body);
  }

  function updateToolRow(view, row, tool) {
    const info = classifyToolCall(tool);
    row.tool = tool;
    const el = row.element;
    if (el.dataset.kind !== info.cat) {
      el.dataset.kind = info.cat;
      const idleIcon = el.querySelector('.trace-icon-idle');
      if (idleIcon) idleIcon.innerHTML = icons[info.cat] || icons.tool;
    }
    const kindEl = el.querySelector('.trace-kind');
    if (kindEl.textContent !== info.verb) kindEl.textContent = info.verb;

    const rawInput = tool.input && String(tool.input).trim() !== '{}' ? String(tool.input) : '';
    const previewText = preview(info.target || rawInput || '');
    el.querySelector('.trace-preview').textContent = previewText;
    el.dataset.hasPreview = previewText ? 'true' : 'false';

    const isRunning = tool.status === 'running' && view.msg.status === 'streaming';
    el.dataset.running = isRunning ? 'true' : 'false';
    const isError = !!tool.isError || tool.status === 'error';
    el.classList.toggle('is-error', isError);

    const statusEl = el.querySelector('.trace-status');
    if (isError) {
      const code = extractExitCode(tool);
      statusEl.className = 'trace-status is-pill is-error';
      statusEl.innerHTML = '<span class="trace-badge-dot" aria-hidden="true"></span>' +
        escapeHtml(code !== null ? `退出码 ${code}` : '失败');
    } else if (tool.status === 'running' && view.msg.status !== 'streaming') {
      statusEl.className = 'trace-status is-pill is-stopped';
      statusEl.innerHTML = '<span class="trace-badge-dot" aria-hidden="true"></span>已中止';
    } else {
      statusEl.className = 'trace-status';
      statusEl.textContent = '';
    }
    if (el.open) renderToolBody(row);
  }

  function isThoughtRunning(view, row) {
    return view.msg.status === 'streaming' && view.lastItem === row;
  }

  function updateThoughtPreview(view, row) {
    const raw = (view.msg.thinking || '').slice(row.start, row.end);
    const isRunning = isThoughtRunning(view, row);
    row.element.dataset.running = isRunning ? 'true' : 'false';
    const line = isRunning
      ? (latestCompletedParagraphFirstLine(raw) || firstNonEmptyLine(raw))
      : firstNonEmptyLine(raw);
    row.preview.textContent = line;
    row.element.dataset.hasPreview = line ? 'true' : 'false';
  }

  function getRowCache(row, key) {
    let cache = row.translations.get(key);
    if (!cache) {
      cache = new Map();
      row.translations.set(key, cache);
    }
    return cache;
  }

  function showThoughtText(view, row) {
    if (!row.textEl) return;
    const raw = (view.msg.thinking || '').slice(row.start, row.end);
    const showOriginal = !row.translate || row.failed;
    if (showOriginal) {
      row.textEl.textContent = raw;
      return;
    }
    const cache = row.translations.get(defaultModel());
    if (!cache || cache.size === 0) {
      row.textEl.textContent = raw;
      return;
    }
    const fragments = reasoningFragments(raw, row.start, isThoughtRunning(view, row), true);
    row.textEl.textContent = fragments.map(f => (cache.get(f.text) ?? f.text) + f.suffix).join('');
  }

  function syncThoughtControls(view, row) {
    if (!row.langBar) return;
    const raw = (view.msg.thinking || '').slice(row.start, row.end);
    const cache = row.translations.get(defaultModel());
    const hasTranslatable = (cache && cache.size > 0) || row.failed || (row.translatable ?? needsTranslation(raw));
    row.langBar.hidden = !hasTranslatable;
    const showOriginal = !row.translate || row.failed;
    row.toggleBtn.textContent = showOriginal ? '翻译为中文' : '查看原文';
    row.toggleBtn.disabled = row.failed;
    row.retryBtn.hidden = !row.failed;
    if (view.activeRow === row && view.request) {
      row.statusEl.textContent = '翻译中…';
      row.statusEl.title = '';
    } else if (row.failed) {
      row.statusEl.textContent = '翻译失败';
      row.statusEl.title = row.failReason || '';
    } else {
      row.statusEl.textContent = '';
      row.statusEl.title = '';
    }
  }

  function ensureThoughtBody(view, row) {
    let body = row.element.querySelector('.trace-thought-body');
    if (!body) {
      body = document.createElement('div');
      body.className = 'trace-body trace-thought-body';
      body.innerHTML =
        '<div class="trace-row-lang">' +
          '<button type="button" class="trace-toggle"></button>' +
          '<span role="status"></span>' +
          '<button type="button" class="trace-retry" hidden>重试</button>' +
        '</div>' +
        '<div class="trace-thought-text"></div>';
      row.langBar = body.querySelector('.trace-row-lang');
      row.toggleBtn = body.querySelector('.trace-toggle');
      row.statusEl = body.querySelector('[role="status"]');
      row.retryBtn = body.querySelector('.trace-retry');
      row.textEl = body.querySelector('.trace-thought-text');
      row.toggleBtn.onclick = () => {
        if (row.failed) return;
        row.translate = !row.translate;
        if (view.activeRow === row) cancel(view);
        syncThoughtControls(view, row);
        showThoughtText(view, row);
        schedule(view);
      };
      row.retryBtn.onclick = () => {
        row.translate = true;
        row.failed = false;
        row.failReason = '';
        if (view.activeRow === row) cancel(view);
        syncThoughtControls(view, row);
        showThoughtText(view, row);
        schedule(view);
      };
      row.element.append(body);
    }
    syncThoughtControls(view, row);
    showThoughtText(view, row);
  }

  function clearThoughtBody(view, row) {
    row.element.querySelector('.trace-thought-body')?.remove();
    row.langBar = null;
    row.toggleBtn = null;
    row.statusEl = null;
    row.retryBtn = null;
    row.textEl = null;
    if (view.activeRow === row) cancel(view);
  }

  function createThoughtItem(view, start, end, savedState = null) {
    const element = rowElement('thought', '思考');
    const row = {
      kind: 'thinking',
      start,
      end,
      element,
      preview: element.querySelector('.trace-preview'),
      translations: savedState?.translations || new Map(),
      translate: savedState?.translate ?? (state.settings.autoTranslateThinking !== false),
      failed: false,
      failReason: '',
      translatable: undefined,
      langBar: null,
      toggleBtn: null,
      statusEl: null,
      retryBtn: null,
      textEl: null
    };
    element.addEventListener('toggle', () => {
      if (element.open) {
        ensureThoughtBody(view, row);
        schedule(view);
      } else {
        clearThoughtBody(view, row);
      }
    });
    if (savedState?.open) {
      element.open = true;
      ensureThoughtBody(view, row);
    }
    return row;
  }

  function createToolItem(view, tool, savedOpen = false) {
    const info = classifyToolCall(tool);
    const element = rowElement(info.cat, info.verb);
    const row = { kind: 'tool', toolId: tool.id, tool, element };
    element.addEventListener('toggle', () => {
      if (element.open) renderToolBody(row);
      else element.querySelector('.trace-body')?.remove();
    });
    updateToolRow(view, row, tool);
    if (savedOpen) {
      element.open = true;
      renderToolBody(row);
    }
    return row;
  }

  function createTextItem(start, end, sliceText) {
    const element = document.createElement('div');
    element.className = 'msg-body msg-text-block';
    element.dataset.kind = 'text';
    element.innerHTML = renderMarkdown(sliceText);
    return { kind: 'text', start, end, element, renderedText: sliceText };
  }

  function computeDisplayEntries(msg) {
    const blocks = getBlocks(msg);
    const thinking = String(msg.thinking || '');
    const content = String(msg.content || '');
    const toolsById = new Map(messageTools(msg).map(t => [t.id, t]));
    const entries = [];
    for (const b of blocks) {
      if (b.kind === 'thinking') {
        const end = Math.min(thinking.length, b.start + b.length);
        if (b.start >= end) continue;
        let s = b.start;
        while (s < end && /\s/.test(thinking[s])) s++;
        const e = s + thinking.slice(s, end).trimEnd().length;
        if (e > s) entries.push({ kind: 'thinking', start: s, end: e });
      } else if (b.kind === 'tool') {
        const tool = b.toolId ? toolsById.get(b.toolId) : null;
        if (tool) entries.push({ kind: 'tool', toolId: tool.id, tool });
      } else if (b.kind === 'text') {
        const end = Math.min(content.length, b.start + b.length);
        if (b.start >= end) continue;
        const slice = content.slice(b.start, end).trim();
        if (slice) entries.push({ kind: 'text', start: b.start, end, slice });
      }
    }
    return entries;
  }

  function update(view, msg) {
    const prevStreaming = view.msg.status === 'streaming';
    const prevThinking = String(view.msg.thinking || '');
    const nextThinking = String(msg.thinking || '');
    const prevLast = view.lastItem;
    view.msg = msg;

    const entries = computeDisplayEntries(msg);
    const prefixCompatible = entries.length >= view.items.length && view.items.every((item, i) => {
      const e = entries[i];
      if (!e || item.kind !== e.kind) return false;
      if (item.kind === 'thinking') {
        return item.start === e.start &&
          nextThinking.slice(item.start, item.end) === prevThinking.slice(item.start, item.end);
      }
      if (item.kind === 'tool') return item.toolId === e.toolId;
      return item.start === e.start;
    });

    let thoughtChanged = false;
    if (!prefixCompatible) {
      cancel(view);
      const savedThoughts = new Map();
      const savedTools = new Map();
      for (const item of view.items) {
        if (item.kind === 'thinking') {
          savedThoughts.set(item.start, {
            open: item.element.open,
            translations: item.translations,
            translate: item.translate
          });
        } else if (item.kind === 'tool') {
          savedTools.set(item.toolId, item.element.open);
        }
      }
      view.list.replaceChildren();
      view.items = [];
      view.thoughts = [];
      const fragment = document.createDocumentFragment();
      for (const e of entries) {
        let item;
        if (e.kind === 'thinking') {
          item = createThoughtItem(view, e.start, e.end, savedThoughts.get(e.start));
          view.thoughts.push(item);
        } else if (e.kind === 'tool') {
          item = createToolItem(view, e.tool, savedTools.get(e.toolId));
        } else {
          item = createTextItem(e.start, e.end, e.slice);
        }
        view.items.push(item);
        fragment.append(item.element);
      }
      if (fragment.childElementCount) view.list.append(fragment);
      thoughtChanged = true;
    } else {
      for (let i = 0; i < view.items.length; i++) {
        const item = view.items[i];
        const e = entries[i];
        if (item.kind === 'thinking') {
          if (item.end !== e.end) {
            item.end = e.end;
            item.translatable = undefined;
            thoughtChanged = true;
            if (item.textEl) {
              showThoughtText(view, item);
              syncThoughtControls(view, item);
            }
          }
        } else if (item.kind === 'tool') {
          const prev = item.tool;
          const next = e.tool;
          if (view.dirtyToolIds.has(item.toolId) ||
              prev.status === 'running' || prev.output !== next.output || prev.input !== next.input ||
              prev.name !== next.name || prev.status !== next.status || prev.isError !== next.isError ||
              prev.exitCode !== next.exitCode) {
            updateToolRow(view, item, next);
          }
        } else if (item.kind === 'text') {
          if (item.end !== e.end || item.renderedText !== e.slice) {
            item.end = e.end;
            item.renderedText = e.slice;
            item.element.innerHTML = renderMarkdown(e.slice);
          }
        }
      }
      const fragment = document.createDocumentFragment();
      for (let i = view.items.length; i < entries.length; i++) {
        const e = entries[i];
        let item;
        if (e.kind === 'thinking') {
          item = createThoughtItem(view, e.start, e.end);
          view.thoughts.push(item);
          thoughtChanged = true;
        } else if (e.kind === 'tool') {
          item = createToolItem(view, e.tool);
        } else {
          item = createTextItem(e.start, e.end, e.slice);
        }
        view.items.push(item);
        fragment.append(item.element);
      }
      if (fragment.childElementCount) view.list.append(fragment);
    }

    view.dirtyToolIds.clear();
    if (thoughtChanged) view.lastDelta = performance.now();
    view.lastItem = view.items[view.items.length - 1] || null;
    if (thoughtChanged || prevLast !== view.lastItem || (prevStreaming && msg.status !== 'streaming')) {
      for (const row of view.thoughts) updateThoughtPreview(view, row);
    }
    const toolCount = messageTools(msg).length;
    view.filter.hidden = view.collapsed || toolCount < 2;
    schedule(view);
  }

  function cancel(view) {
    clearTimeout(view.timer);
    view.timer = null;
    if (view.request) {
      view.request.abort();
      view.request = null;
    }
    const prevRow = view.activeRow;
    view.activeRow = null;
    if (prevRow) syncThoughtControls(view, prevRow);
  }

  function nextTranslationJob(view, allowTail) {
    const key = defaultModel();
    let waitingTail = false;
    for (const row of view.thoughts) {
      if (!row.element.open || !row.translate || row.failed) continue;
      const raw = (view.msg.thinking || '').slice(row.start, row.end);
      const cache = row.translations.get(key);
      const running = isThoughtRunning(view, row);
      const fragments = reasoningFragments(raw, row.start, running, allowTail);
      for (const frag of fragments) {
        if (!frag.text.trim()) continue;
        if (cache?.has(frag.text)) continue;
        if (!frag.complete) {
          waitingTail = true;
          continue;
        }
        if (!needsTranslation(frag.text)) continue;
        return { job: { row, frag, key }, waitingTail: false };
      }
    }
    return { job: null, waitingTail };
  }

  function schedule(view) {
    if (view.collapsed || view.request || view.timer || !view.thoughts.length) return;
    const { job, waitingTail } = nextTranslationJob(view, false);
    if (job) {
      view.timer = setTimeout(() => translate(view), view.msg.status === 'streaming' ? 180 : 40);
    } else if (waitingTail) {
      const waitMs = Math.max(200, 1200 - (performance.now() - view.lastDelta));
      view.timer = setTimeout(() => translate(view, true), waitMs);
    }
  }

  async function translate(view, allowTail = false) {
    view.timer = null;
    if (!view.box.isConnected || view.collapsed || view.conversationId !== state.activeId) return;
    const { job, waitingTail } = nextTranslationJob(view, allowTail || view.msg.status !== 'streaming');
    if (!job) {
      if (waitingTail) {
        const waitMs = Math.max(250, 1200 - (performance.now() - view.lastDelta));
        view.timer = setTimeout(() => translate(view, true), waitMs);
      }
      return;
    }

    const { row, frag, key } = job;
    const [provider, agentId, model] = JSON.parse(key);
    const body = { provider, segments: [{ start: frag.start, length: frag.length }] };
    if (provider === 'agent' && agentId) {
      body.agentId = agentId;
      if (model) body.model = model;
    }

    const controller = new AbortController();
    view.request = controller;
    view.activeRow = row;
    syncThoughtControls(view, row);
    try {
      const url = '/api/conversations/' + encodeURIComponent(view.conversationId) + '/messages/' + view.msg.id + '/translate-thinking';
      const result = await api(url, { method: 'POST', signal: controller.signal, silent: true, body: JSON.stringify(body) });
      if (controller.signal.aborted) return;
      const translated = result?.translations?.[0];
      if (typeof translated !== 'string' || !translated.trim()) throw new Error('译文为空');
      getRowCache(row, key).set(frag.text, translated);
      showThoughtText(view, row);
      syncThoughtControls(view, row);
    } catch (error) {
      if (controller.signal.aborted) return;
      row.failed = true;
      row.failReason = error?.message || '翻译失败';
      showThoughtText(view, row);
      syncThoughtControls(view, row);
    } finally {
      if (view.request === controller) {
        const prev = view.activeRow;
        view.request = null;
        view.activeRow = null;
        if (prev) syncThoughtControls(view, prev);
        schedule(view);
      }
    }
  }

  function createFilterSelect(view) {
    const select = document.createElement('select');
    select.className = 'trace-filter';
    select.setAttribute('aria-label', '筛选过程');
    select.hidden = true;
    select.innerHTML =
      '<option value="all">全部步骤</option>' +
      '<option value="thought">思考</option>' +
      '<option value="edit">修改文件</option>' +
      '<option value="read">读取文件</option>' +
      '<option value="search">检索代码</option>' +
      '<option value="web">网页搜索</option>' +
      '<option value="fetch">网页获取</option>' +
      '<option value="cmd">命令</option>' +
      '<option value="error">失败</option>';
    const stop = event => event.stopPropagation();
    select.addEventListener('click', stop);
    select.addEventListener('mousedown', stop);
    select.onchange = () => { view.list.dataset.filter = select.value; };
    return select;
  }

  function createView(box, msg) {
    const list = document.createElement('div');
    list.className = 'trace-list';
    list.tabIndex = 0;
    list.setAttribute('aria-label', '执行步骤');
    const view = {
      box,
      msg,
      conversationId: state.activeId,
      collapsed: box.dataset.collapsed === 'true',
      items: [],
      thoughts: [],
      dirtyToolIds: new Set(),
      lastItem: null,
      lastDelta: 0,
      timer: null,
      request: null,
      activeRow: null,
      list,
      filter: null
    };
    view.filter = createFilterSelect(view);
    box.querySelector('.thinking-box-header')?.append(view.filter);
    box.append(list);
    views.set(msg.id, view);
    return view;
  }

  function setCollapsed(view, collapsed) {
    view.collapsed = collapsed;
    if (collapsed) closedByUser.add(view.msg.id);
    else closedByUser.delete(view.msg.id);
    view.box.dataset.collapsed = String(collapsed);
    view.box.querySelector('.thinking-box-toggle')?.setAttribute('aria-expanded', String(!collapsed));
    view.filter.hidden = collapsed || messageTools(view.msg).length < 2;
    if (collapsed) cancel(view);
    else schedule(view);
  }

  function bind(timeline) {
    timeline.addEventListener('click', event => {
      const btn = event.target.closest('.thinking-box-toggle');
      if (!btn) return;
      const msgEl = btn.closest('[data-msg-id]');
      const msg = msgEl ? findMsg(Number(msgEl.dataset.msgId)) : null;
      if (!msg) return;
      const box = btn.closest('.thinking-box');
      if (!box) return;
      const view = views.get(msg.id) || createView(box, msg);
      setCollapsed(view, !view.collapsed);
    });
  }

  function discard(id) {
    const view = views.get(id);
    if (view) cancel(view);
    views.delete(id);
    closedByUser.delete(id);
  }

  function clear() {
    for (const id of [...views.keys()]) discard(id);
    closedByUser.clear();
  }

  function restore(msg, card) {
    const box = card?.querySelector('.thinking-box');
    if (!box) {
      discard(msg.id);
      return;
    }
    let view = views.get(msg.id);
    if (!view || view.conversationId !== state.activeId) {
      if (view) { cancel(view); views.delete(msg.id); }
      view = createView(box, msg);
      update(view, msg);
      return;
    }
    if (box !== view.box) {
      view.box.dataset.streaming = box.dataset.streaming;
      const newHeader = box.querySelector('.thinking-box-header');
      const oldHeader = view.box.querySelector('.thinking-box-header');
      if (newHeader && oldHeader) {
        newHeader.append(view.filter);
        oldHeader.replaceWith(newHeader);
      }
      view.box.dataset.collapsed = String(view.collapsed);
      view.box.querySelector('.thinking-box-toggle')?.setAttribute('aria-expanded', String(!view.collapsed));
      box.replaceWith(view.box);
    }
    update(view, msg);
  }

  function restoreTimeline(timeline) {
    for (const id of [...views.keys()]) {
      const msg = findMsg(id);
      if (!msg || !timeline.querySelector(`[data-msg-id="${id}"]`)) {
        const view = views.get(id);
        if (view) cancel(view);
        views.delete(id);
      }
    }
    for (const card of timeline.querySelectorAll('[data-msg-id]')) {
      if (!card.querySelector('.thinking-box')) continue;
      const msg = findMsg(Number(card.dataset.msgId));
      if (msg) restore(msg, card);
    }
  }

  function settingsChanged() {
    const auto = state.settings.autoTranslateThinking !== false;
    for (const view of views.values()) {
      cancel(view);
      for (const row of view.thoughts) {
        row.translate = auto;
        row.failed = false;
        row.failReason = '';
        if (row.textEl) {
          syncThoughtControls(view, row);
          showThoughtText(view, row);
        }
      }
      schedule(view);
    }
  }

  return {
    bind, hasTrace, summary, restore, restoreTimeline,
    textDelta, thinkingDelta, toolUpdate,
    discard, clear, readSettings, populateModels, settingsChanged
  };
}
