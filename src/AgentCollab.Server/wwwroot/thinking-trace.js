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

function blockState(msg) {
  let live = blockCache.get(msg);
  if (!live) {
    const saved = parseBlocksJson(msg.blocksJson);
    const blocks = saved.length ? saved : synthesizeLegacyBlocks(msg);
    const toolIds = new Set(blocks.filter(b => b.kind === 'tool' && b.toolId).map(b => b.toolId));
    live = { blocks, toolIds };
    blockCache.set(msg, live);
  }
  return live;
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
  row.innerHTML = '<summary><span class="trace-leading" aria-hidden="true">' +
    `<svg class="trace-icon-idle" viewBox="0 0 16 16">${icons[kind] || icons.tool}</svg>` +
    `<svg class="trace-chevron-hover" viewBox="0 0 16 16">${icons.chevronDown}</svg>` +
    `<svg class="trace-chevron-open" viewBox="0 0 16 16">${icons.chevronUp}</svg>` +
    '</span><span class="trace-head-text">' +
    '<span class="trace-kind"></span><span class="trace-sep" aria-hidden="true"></span><span class="trace-preview"></span>' +
    '</span><span class="trace-status"></span></summary>';
  row.querySelector('.trace-kind').textContent = label;
  return row;
}

function preview(text) {
  return String(text || '').slice(0, 300).replace(/\s+/g, ' ').trim();
}

function normalizeThoughtLine(line) {
  return line.replaceAll('**', '').replace(/\s+/g, ' ').trim().slice(0, 300);
}

function firstNonEmptyLine(raw) {
  for (let start = 0; start < raw.length;) {
    const nl = raw.indexOf('\n', start);
    const stop = nl === -1 ? raw.length : nl;
    const clean = normalizeThoughtLine(raw.slice(start, stop));
    if (clean) return clean;
    if (nl === -1) return '';
    start = nl + 1;
  }
  return '';
}

function runningPreviewLine(raw, row) {
  const separator = /\r?\n(?:[\t ]*\r?\n)+/g;
  separator.lastIndex = row.paraOffset || 0;
  let match;
  while ((match = separator.exec(raw)) !== null) {
    const line = segmentFirstLine(raw, row.paraOffset || 0, match.index + match[0].indexOf('\n'));
    if (line) row.priorSummary = line;
    row.paraOffset = match.index + match[0].length;
  }
  return segmentFirstLine(raw, row.paraOffset || 0, raw.length) || row.priorSummary || '';
}

function segmentFirstLine(src, start, paragraphEnd) {
  const newline = src.indexOf('\n', start);
  if (newline === -1 || newline > paragraphEnd) return '';
  return normalizeThoughtLine(src.slice(start, newline));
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
  classifyToolCall, renderToolRefs, paintMarkdown, escapeHtml }) {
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
    const hasThinking = typeof msg.thinking === 'string' && /\S/.test(msg.thinking);
    return hasThinking || tools.length > 0;
  }

  // Hydrate legacy snapshots before changing their text or tools so offsets stay in sync.
  function appendDelta(msg, kind, delta, sepLen = 0) {
    if (!delta) return;
    const { blocks } = blockState(msg);
    const field = kind === 'thinking' ? 'thinking' : 'content';
    const start = msg[field]?.length || 0;
    msg[field] = (msg[field] || '') + delta;
    appendSpan(blocks, kind, start + sepLen, delta.length - sepLen);
  }

  function toolUpdate(msg, tool) {
    const live = blockState(msg);
    const items = messageTools(msg);
    const { indexes } = toolCache.get(msg);
    const index = indexes.get(tool.id) ?? items.length;
    items[index] = tool;
    indexes.set(tool.id, index);
    const view = views.get(msg.id);
    if (!live.toolIds.has(tool.id)) {
      live.toolIds.add(tool.id);
      live.blocks.push({ kind: 'tool', start: 0, length: 0, toolId: tool.id });
    } else if (view && !view.toolRows.has(tool.id)) {
      // A late tool payload can fill an earlier block that the snapshot could not render.
      view.blocks = null;
    } else {
      view?.dirtyToolIds.add(tool.id);
    }
  }

  const labelCache = new WeakMap();

  function traceLabel(msg, tools) {
    const hasThinking = typeof msg.thinking === 'string' && /\S/.test(msg.thinking);
    const cached = labelCache.get(msg);
    if (cached && cached.status === msg.status && cached.hasThinking === hasThinking) return cached.label;
    let label = hasThinking ? '思考过程' : '执行轨迹';
    if (msg.status !== 'streaming' && tools.length) {
      const verbs = new Set(tools.map(t => classifyToolCall(t).verb));
      label += ' · ' + [...verbs].slice(0, 4).join('、');
      if (verbs.size > 4) label += '等';
      if (tools.some(t => t.isError || t.status === 'error')) label += ' · 有失败';
    }
    labelCache.set(msg, { status: msg.status, hasThinking, label });
    return label;
  }

  function summary(msg, activity) {
    if (!hasTrace(msg)) return '';
    const tools = messageTools(msg);
    const label = traceLabel(msg, tools);
    const collapsed = views.get(msg.id)?.collapsed ?? closedByUser.has(msg.id);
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
    const info = row.tool === tool && row.info ? row.info : classifyToolCall(tool);
    row.tool = tool;
    row.info = info;
    const el = row.element;
    if (el.dataset.kind !== info.cat) {
      el.dataset.kind = info.cat;
      if (row.iconEl) row.iconEl.innerHTML = icons[info.cat] || icons.tool;
    }
    if (row.kindEl.textContent !== info.verb) row.kindEl.textContent = info.verb;

    const rawInput = tool.input && String(tool.input).trim() !== '{}' ? String(tool.input) : '';
    const previewText = preview(info.target || rawInput || '');
    if (row.previewEl.textContent !== previewText) row.previewEl.textContent = previewText;
    const hasPreview = previewText ? 'true' : 'false';
    if (el.dataset.hasPreview !== hasPreview) el.dataset.hasPreview = hasPreview;

    const isRunning = tool.status === 'running' && view.msg.status === 'streaming';
    const running = isRunning ? 'true' : 'false';
    if (el.dataset.running !== running) el.dataset.running = running;
    const isError = !!tool.isError || tool.status === 'error';
    el.classList.toggle('is-error', isError);

    let statusClass = 'trace-status';
    let statusKey = '';
    let statusHtml = '';
    if (isError) {
      const code = extractExitCode(tool);
      statusClass = 'trace-status is-pill is-error';
      statusKey = `error:${code ?? ''}`;
      statusHtml = '<span class="trace-badge-dot" aria-hidden="true"></span>' +
        escapeHtml(code !== null ? `退出码 ${code}` : '失败');
    } else if (tool.status === 'running' && view.msg.status !== 'streaming') {
      statusClass = 'trace-status is-pill is-stopped';
      statusKey = 'stopped';
      statusHtml = '<span class="trace-badge-dot" aria-hidden="true"></span>已中止';
    }
    if (row.statusKey !== statusKey) {
      row.statusEl.className = statusClass;
      if (statusHtml) row.statusEl.innerHTML = statusHtml;
      else row.statusEl.textContent = '';
      row.statusKey = statusKey;
    }
    if (el.open) renderToolBody(row);
  }

  function isThoughtRunning(view, row) {
    return view.msg.status === 'streaming' && view.lastItem === row;
  }

  function updateThoughtPreview(view, row) {
    const raw = (view.msg.thinking || '').slice(row.start, row.end);
    const isRunning = isThoughtRunning(view, row);
    const running = isRunning ? 'true' : 'false';
    if (row.element.dataset.running !== running) row.element.dataset.running = running;
    const line = isRunning
      ? (runningPreviewLine(raw, row) || firstNonEmptyLine(raw))
      : firstNonEmptyLine(raw);
    if (row.preview.textContent !== line) row.preview.textContent = line;
    const hasPreview = line ? 'true' : 'false';
    if (row.element.dataset.hasPreview !== hasPreview) row.element.dataset.hasPreview = hasPreview;
  }

  function showThoughtText(view, row) {
    if (!row.textEl) return;
    const raw = (view.msg.thinking || '').slice(row.start, row.end);
    let next = raw;
    if (row.translate && !row.failed) {
      const cache = row.translations.get(defaultModel());
      if (cache && cache.size > 0) {
        const fragments = reasoningFragments(raw, row.start, isThoughtRunning(view, row), true);
        next = fragments.map(f => (cache.get(f.text) ?? f.text) + f.suffix).join('');
      }
    }
    if (row.textEl.textContent !== next) row.textEl.textContent = next;
  }

  function syncThoughtControls(view, row) {
    if (!row.langBar) return;
    const raw = (view.msg.thinking || '').slice(row.start, row.end);
    const cache = row.translations.get(defaultModel());
    const hasTranslatable = cache?.size || row.failed || (row.translatable ??= needsTranslation(raw));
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
      body.innerHTML = '<div class="trace-row-lang">' +
        '<button type="button" class="trace-toggle"></button><span role="status"></span>' +
        '<button type="button" class="trace-retry" hidden>重试</button>' +
        '</div><div class="trace-thought-text"></div>';
      row.langBar = body.querySelector('.trace-row-lang');
      row.toggleBtn = body.querySelector('.trace-toggle');
      row.statusEl = body.querySelector('[role="status"]');
      row.retryBtn = body.querySelector('.trace-retry');
      row.textEl = body.querySelector('.trace-thought-text');
      const applyChoice = () => {
        if (view.activeRow === row) cancel(view);
        syncThoughtControls(view, row);
        showThoughtText(view, row);
        schedule(view);
      };
      row.toggleBtn.onclick = () => {
        if (row.failed) return;
        row.translate = !row.translate;
        applyChoice();
      };
      row.retryBtn.onclick = () => {
        row.translate = true;
        row.failed = false;
        row.failReason = '';
        applyChoice();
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

  function createThoughtItem(view, start, end) {
    const element = rowElement('thought', '思考');
    const row = {
      kind: 'thinking',
      start,
      end,
      element,
      preview: element.querySelector('.trace-preview'),
      translations: new Map(),
      translate: state.settings.autoTranslateThinking !== false,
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
        view.openThoughts.add(row);
        ensureThoughtBody(view, row);
        schedule(view);
      } else {
        view.openThoughts.delete(row);
        clearThoughtBody(view, row);
      }
    });
    return row;
  }

  function createToolItem(view, tool) {
    const info = classifyToolCall(tool);
    const element = rowElement(info.cat, info.verb);
    const row = {
      kind: 'tool',
      toolId: tool.id,
      tool,
      info,
      element,
      kindEl: element.querySelector('.trace-kind'),
      previewEl: element.querySelector('.trace-preview'),
      statusEl: element.querySelector('.trace-status'),
      iconEl: element.querySelector('.trace-icon-idle'),
      statusKey: undefined
    };
    element.addEventListener('toggle', () => {
      if (element.open) renderToolBody(row);
      else element.querySelector('.trace-body')?.remove();
    });
    updateToolRow(view, row, tool);
    return row;
  }

  function createTextItem(start, end, sliceText) {
    const element = document.createElement('div');
    element.className = 'msg-body msg-text-block';
    element.dataset.kind = 'text';
    paintMarkdown(element, sliceText);
    return { kind: 'text', start, end, element, renderedText: sliceText };
  }

  function computeDisplayEntries(msg, blocks, fromBlock, tools) {
    const thinking = String(msg.thinking || '');
    const content = String(msg.content || '');
    const { items: toolItems, indexes: toolIndexes } = tools;
    const entries = [];
    for (let blockIndex = fromBlock; blockIndex < blocks.length; blockIndex++) {
      const b = blocks[blockIndex];
      if (b.kind === 'thinking') {
        const end = Math.min(thinking.length, b.start + b.length);
        if (b.start >= end) continue;
        let s = b.start;
        while (s < end && /\s/.test(thinking[s])) s++;
        let e = end;
        while (e > s && /\s/.test(thinking[e - 1])) e--;
        if (e > s) entries.push({ kind: 'thinking', key: `thinking:${s}`, blockIndex, start: s, end: e });
      } else if (b.kind === 'tool') {
        const index = b.toolId ? toolIndexes.get(b.toolId) : undefined;
        const tool = index === undefined ? null : toolItems[index];
        if (tool) entries.push({ kind: 'tool', key: `tool:${tool.id}`, blockIndex, toolId: tool.id, tool });
      } else if (b.kind === 'text') {
        const end = Math.min(content.length, b.start + b.length);
        if (b.start >= end) continue;
        const slice = content.slice(b.start, end).trim();
        if (slice) entries.push({ kind: 'text', key: `text:${b.start}`, blockIndex, start: b.start, end, slice });
      }
    }
    return entries;
  }

  function updateDisplayItem(view, item, e, sync) {
    item.blockIndex = e.blockIndex;
    if (e.kind === 'thinking') {
      const changed = sync.full && sync.previousThinking.slice(item.start, item.end) !==
        (view.msg.thinking || '').slice(e.start, item.end);
      if (changed || sync.full) {
        item.paraOffset = 0;
        item.priorSummary = '';
      }
      if (changed) {
        if (view.activeRow === item) cancel(view);
        item.translations.clear();
        item.failed = false;
        item.failReason = '';
      }
      if (changed || item.end !== e.end) {
        item.end = e.end;
        item.translatable = undefined;
        sync.thoughtChanged = true;
        sync.previewRows.add(item);
        sync.bodyRows.add(item);
      } else if (sync.full && item.textEl) {
        sync.bodyRows.add(item);
      }
    } else if (e.kind === 'tool') {
      const prev = item.tool;
      const next = e.tool;
      if ((prev !== next && (
          prev.status !== next.status || prev.output !== next.output || prev.input !== next.input ||
          prev.name !== next.name || prev.isError !== next.isError || prev.exitCode !== next.exitCode)) ||
          (sync.streamingChanged && (prev.status === 'running' || next.status === 'running'))) {
        updateToolRow(view, item, next);
      }
    } else if (item.end !== e.end || (sync.full && item.renderedText !== e.slice)) {
      item.end = e.end;
      item.renderedText = e.slice;
      paintMarkdown(item.element, e.slice);
    }
  }

  function syncDisplayItems(view, entries, fromIndex, sync) {
    let i = 0;
    while (i < entries.length && view.items[fromIndex + i]?.key === entries[i].key) {
      updateDisplayItem(view, view.items[fromIndex + i], entries[i], sync);
      i++;
    }
    const offset = fromIndex + i;
    if (offset === view.items.length && i === entries.length) return;

    // Appends touch only the suffix. A reordered snapshot can reuse rows and in-flight translations.
    const reused = offset < view.items.length;
    const buckets = new Map();
    if (reused) {
      for (const item of view.items.splice(offset)) {
        const bucket = buckets.get(item.key);
        if (bucket) bucket.push(item);
        else buckets.set(item.key, [item]);
      }
    }
    for (; i < entries.length; i++) {
      const entry = entries[i];
      const existing = reused ? buckets.get(entry.key)?.shift() : undefined;
      const item = existing || (entry.kind === 'thinking'
        ? createThoughtItem(view, entry.start, entry.end)
        : entry.kind === 'tool'
          ? createToolItem(view, entry.tool)
          : createTextItem(entry.start, entry.end, entry.slice));
      item.key = entry.key;
      item.blockIndex = entry.blockIndex;
      if (!existing) {
        if (item.kind === 'thinking') {
          sync.previewRows.add(item);
          sync.thoughtChanged = true;
        } else if (item.kind === 'tool') {
          const rows = view.toolRows.get(item.toolId) || new Set();
          rows.add(item);
          view.toolRows.set(item.toolId, rows);
        }
      } else {
        updateDisplayItem(view, item, entry, sync);
      }
      view.items.push(item);
    }
    for (const bucket of buckets.values()) {
      for (const item of bucket) {
        if (view.activeRow === item) cancel(view);
        view.openThoughts.delete(item);
        if (item.kind === 'tool') {
          const rows = view.toolRows.get(item.toolId);
          rows.delete(item);
          if (!rows.size) view.toolRows.delete(item.toolId);
        }
        sync.discarded.add(item);
      }
    }
    // Place only new or out-of-order nodes instead of detaching and reinserting the whole suffix.
    let cursor = view.list.childNodes[offset] || null;
    for (let k = offset; k < view.items.length; k++) {
      const el = view.items[k].element;
      if (el === cursor) cursor = cursor.nextSibling;
      else view.list.insertBefore(el, cursor);
    }
    while (cursor) {
      const next = cursor.nextSibling;
      cursor.remove();
      cursor = next;
    }
  }

  function update(view, msg) {
    const prevMsg = view.msg;
    const prevStreaming = view.streaming;
    const isStreaming = msg.status === 'streaming';
    const prevLast = view.lastItem;
    view.msg = msg;
    view.streaming = isStreaming;

    messageTools(msg);
    const toolsState = toolCache.get(msg);
    if (view.dirtyToolIds.size) {
      for (const id of view.dirtyToolIds) {
        const rows = view.toolRows.get(id);
        const index = toolsState.indexes.get(id);
        if (!rows || index === undefined) continue;
        const tool = toolsState.items[index];
        if (tool) for (const row of rows) updateToolRow(view, row, tool);
      }
    }

    const { blocks } = blockState(msg);
    const tailOnly = msg === prevMsg && view.blocks === blocks && view.scannedBlocks <= blocks.length;
    let firstBlock = 0;
    let fromItem = 0;
    if (tailOnly) {
      firstBlock = view.scannedBlocks > 0 ? view.scannedBlocks - 1 : 0;
      fromItem = view.items.length && view.items[view.items.length - 1].blockIndex === firstBlock
        ? view.items.length - 1
        : view.items.length;
    }
    const entries = computeDisplayEntries(msg, blocks, firstBlock, toolsState);
    const sync = {
      full: !tailOnly,
      previousThinking: prevMsg.thinking || '',
      streamingChanged: prevStreaming !== isStreaming,
      discarded: new Set(),
      previewRows: new Set(),
      bodyRows: new Set(),
      thoughtChanged: false
    };
    syncDisplayItems(view, entries, fromItem, sync);

    view.blocks = blocks;
    view.scannedBlocks = blocks.length;
    view.dirtyToolIds.clear();
    view.lastItem = view.items[view.items.length - 1] || null;
    if (prevLast !== view.lastItem || prevStreaming !== isStreaming) {
      if (prevLast?.kind === 'thinking' && !sync.discarded.has(prevLast)) sync.previewRows.add(prevLast);
      if (view.lastItem?.kind === 'thinking') sync.previewRows.add(view.lastItem);
    }
    for (const row of sync.bodyRows) {
      if (!sync.discarded.has(row) && row.textEl) {
        showThoughtText(view, row);
        syncThoughtControls(view, row);
      }
    }
    for (const row of sync.previewRows) {
      if (!sync.discarded.has(row)) updateThoughtPreview(view, row);
    }
    if (sync.thoughtChanged) view.lastDelta = performance.now();
    const filterHidden = view.collapsed || toolsState.items.length < 2;
    if (view.filter.hidden !== filterHidden) view.filter.hidden = filterHidden;
    if (sync.thoughtChanged || sync.full || prevStreaming !== isStreaming || sync.bodyRows.size || view.timer) {
      schedule(view);
    }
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
    for (const row of view.openThoughts) {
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
    if (view.collapsed || view.request || view.timer || view.openThoughts.size === 0) return;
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
      let cache = row.translations.get(key);
      if (!cache) {
        cache = new Map();
        row.translations.set(key, cache);
      }
      cache.set(frag.text, translated);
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
      openThoughts: new Set(),
      toolRows: new Map(),
      dirtyToolIds: new Set(),
      blocks: null,
      scannedBlocks: 0,
      streaming: msg.status === 'streaming',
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

  function settingsChanged() {
    const auto = state.settings.autoTranslateThinking !== false;
    for (const view of views.values()) {
      cancel(view);
      for (const row of view.items) {
        if (row.kind !== 'thinking') continue;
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
    bind, hasTrace, summary, restore,
    appendDelta, toolUpdate,
    discard, clear, readSettings, populateModels, settingsChanged
  };
}
