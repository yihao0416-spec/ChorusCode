const toolCache = new WeakMap();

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
  const prose = text.replace(/```[\s\S]*?```|`[^`]*`|https?:\/\/\S+/g, ' ');
  if (/[\u3040-\u30ff\uac00-\ud7af\u0400-\u052f\u0600-\u06ff]/u.test(prose)) return true;
  if (/\p{Script=Han}/u.test(prose)) return /(?:[a-z]{2,}\s+){2}[a-z]{2,}/i.test(prose);
  return /\p{L}/u.test(prose);
}

export function createThinkingTrace({ state, api, findMsg, getExecutableAgents, buildAgentModelOptionsHtml,
  classifyToolCall, renderToolRefs, escapeHtml }) {
  const views = new Map();
  const closedByUser = new Set();
  const modelKey = (agentId, model) => JSON.stringify([agentId || '', model || '']);
  const defaultModel = () => modelKey(state.settings.thinkingTranslationAgentId, state.settings.thinkingTranslationModel);

  function populateModels(select, selected = defaultModel()) {
    select.replaceChildren(new Option('当前消息模型', modelKey('', '')));
    const [agentId, model] = JSON.parse(selected);
    for (const agent of getExecutableAgents()) {
      const group = document.createElement('optgroup');
      group.label = agent.name;
      const source = document.createElement('select');
      source.innerHTML = buildAgentModelOptionsHtml(agent, agentId === agent.id ? model : '', false, '默认模型').html;
      for (const option of source.options) {
        const provider = option.parentElement.label?.replace(/^提供方 · /, '');
        const prefix = option.value.startsWith('relay::') && provider ? `${provider} / ` : '';
        group.append(new Option(`${agent.name} · ${prefix}${option.text}`, modelKey(agent.id, option.value)));
      }
      select.append(group);
    }
    select.value = selected;
    if (select.selectedIndex < 0) select.add(new Option('原翻译模型不可用', selected, false, true));
  }

  function readSettings() {
    const [agentId, model] = JSON.parse(document.getElementById('settingTranslationModel').value);
    return {
      autoTranslateThinking: document.getElementById('settingTranslateThinking').checked,
      thinkingTranslationAgentId: agentId,
      thinkingTranslationModel: model
    };
  }

  function toolUpdate(msg, tool) {
    const items = messageTools(msg);
    const { indexes } = toolCache.get(msg);
    const index = indexes.get(tool.id) ?? items.length;
    items[index] = tool;
    indexes.set(tool.id, index);
    views.get(msg.id)?.dirty.add(index);
  }

  function summary(msg, activity) {
    const tools = messageTools(msg);
    const hasThinking = typeof msg.thinking === 'string' && msg.thinking.trim().length > 0;
    if (!hasThinking && !tools.length) return '';
    let label = hasThinking ? '思考过程' : '执行轨迹';
    if (msg.status !== 'streaming' && tools.length) {
      const verbs = new Set(tools.map(t => classifyToolCall(t).verb));
      label += ' · ' + [...verbs].slice(0, 4).join('、');
      if (verbs.size > 4) label += '等';
      if (tools.some(t => t.isError || t.status === 'error')) label += ' · 有失败';
    }
    const existingView = views.get(msg.id);
    const shouldOpen = existingView ? existingView.box.open : !closedByUser.has(msg.id);
    const openAttr = shouldOpen ? ' open' : '';
    return `<details class="thinking-box" data-streaming="${msg.status === 'streaming'}"${openAttr}>` +
      '<summary>' +
        `<span class="trace-box-chevron" aria-hidden="true"><svg viewBox="0 0 16 16">${icons.chevronDown}</svg></span>` +
        `<span class="trace-title">${escapeHtml(label)}</span>${activity}` +
      '</summary></details>';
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

  function showTool(view, index, tool, fragment) {
    const info = classifyToolCall(tool);
    let row = view.tools[index];
    if (!row) {
      const el = rowElement(info.cat, info.verb);
      row = { element: el, kind: info.cat };
      view.tools.push(row);
      el.addEventListener('toggle', () => {
        if (el.open) renderToolBody(row);
        else el.querySelector('.trace-body')?.remove();
      });
      fragment.append(el);
    }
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

  function updateThoughtPreview(view, row) {
    const raw = (view.msg.thinking || '').slice(row.start, row.end);
    const isRunning = view.msg.status === 'streaming' && row === view.tail && view.lastStepIsThought;
    row.element.dataset.running = isRunning ? 'true' : 'false';
    const line = isRunning
      ? (latestCompletedParagraphFirstLine(raw) || firstNonEmptyLine(raw))
      : firstNonEmptyLine(raw);
    row.preview.textContent = line;
    row.element.dataset.hasPreview = line ? 'true' : 'false';
  }

  function showThoughtText(view, row) {
    if (!row.textEl) return;
    const prefix = row.translate ? row.translations.get(defaultModel()) : null;
    row.textEl.textContent = (prefix?.text || '') + (view.msg.thinking || '').slice(prefix?.end ?? row.start, row.end);
  }

  function syncThoughtControls(view, row) {
    if (!row.langBar) return;
    const raw = (view.msg.thinking || '').slice(row.start, row.end);
    const hasTranslatable = row.translations.size > 0 || row.failed || (row.translatable ?? needsTranslation(raw));
    row.langBar.hidden = !hasTranslatable;
    row.toggleBtn.textContent = row.translate ? '查看原文' : '翻译为中文';
    row.retryBtn.hidden = !row.failed;
    if (view.activeRow === row && view.request) {
      row.statusEl.textContent = '翻译中…';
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
        row.translate = !row.translate;
        row.failed = false;
        row.failReason = '';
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

  function appendThought(view, start, end, fragment) {
    if (start >= end) return;
    const text = view.msg.thinking || '';
    let row = view.tail;
    if (!row) {
      const element = rowElement('thought', '思考');
      row = {
        start,
        end: start,
        element,
        preview: element.querySelector('.trace-preview'),
        translations: new Map(),
        translate: state.settings.autoTranslateThinking !== false,
        failed: false,
        failReason: '',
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
      view.tail = row;
      view.thoughts.push(row);
      fragment.append(element);
    }
    row.end = end;
    row.translatable = undefined;
    view.lastStepIsThought = true;
    updateThoughtPreview(view, row);
    if (row.textEl) {
      if (row.textEl.lastChild) row.textEl.lastChild.appendData(text.slice(start, end));
      else row.textEl.textContent = text.slice(start, end);
      syncThoughtControls(view, row);
    }
  }

  function advance(view, end, fragment) {
    if (end <= view.cursor) return;
    const text = view.msg.thinking || '';
    let start = view.cursor;
    if (!view.tail) while (start < end && /\s/.test(text[start])) start++;
    const stop = start + text.slice(start, end).trimEnd().length;
    appendThought(view, start, stop, fragment);
    view.cursor = stop;
    view.lastDelta = performance.now();
  }

  function refreshAllThoughtPreviews(view) {
    for (const row of view.thoughts) updateThoughtPreview(view, row);
  }

  function update(view, msg) {
    const tools = messageTools(msg);
    const length = msg.thinking?.length || 0;
    const wasStreaming = view.msg.status === 'streaming';
    if (view.msg !== msg) {
      const reset = !(msg.thinking || '').startsWith((view.msg.thinking || '').slice(0, view.cursor)) ||
        view.tools.some(({ tool }, i) => tools[i]?.id !== tool.id || tools[i]?.thinkingOffset !== tool.thinkingOffset);
      if (reset) {
        cancel(view);
        view.list.replaceChildren();
        view.cursor = 0;
        view.thoughts = [];
        view.tools = [];
        view.tail = null;
        view.lastStepIsThought = false;
      } else {
        for (let i = 0; i < view.tools.length; i++) {
          const prev = view.tools[i].tool;
          const next = tools[i];
          if (prev.status === 'running' || prev.output !== next.output || prev.input !== next.input ||
              prev.name !== next.name || prev.status !== next.status || prev.isError !== next.isError ||
              prev.exitCode !== next.exitCode) {
            view.dirty.add(i);
          }
        }
      }
      view.msg = msg;
    }
    if (!view.box.open) return;

    const fragment = document.createDocumentFragment();
    for (const index of view.dirty) {
      if (index < view.tools.length) showTool(view, index, tools[index], fragment);
    }
    view.dirty.clear();

    const prevTail = view.tail;
    while (view.tools.length < tools.length) {
      const index = view.tools.length;
      const tool = tools[index];
      // Old tool JSON has no offsets. Keep its historical order after the thinking text.
      const offset = Number.isInteger(tool.thinkingOffset) ? Math.min(length, Math.max(view.cursor, tool.thinkingOffset)) : length;
      advance(view, offset, fragment);
      view.cursor = offset;
      view.tail = null;
      view.lastStepIsThought = false;
      showTool(view, index, tool, fragment);
    }
    advance(view, length, fragment);
    if (fragment.childElementCount) view.list.append(fragment);

    if (prevTail !== view.tail || (wasStreaming && msg.status !== 'streaming')) {
      refreshAllThoughtPreviews(view);
    }
    view.filter.hidden = tools.length < 2;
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

  function schedule(view) {
    if (!view.box.open || view.request || view.timer || !view.thoughts.length) return;
    const hasPending = view.thoughts.some(row => row.element.open && row.translate && !row.failed &&
      (row.translations.get(defaultModel())?.end ?? row.start) < row.end);
    if (!hasPending) return;
    view.timer = setTimeout(() => translate(view), view.msg.status === 'streaming' ? 350 : 60);
  }

  async function translate(view) {
    view.timer = null;
    if (!view.box.isConnected || !view.box.open || view.conversationId !== state.activeId) return;
    const key = defaultModel();
    const jobs = [];
    let budget = 6000;
    let waitingTail = false;
    for (const row of view.thoughts) {
      if (!row.element.open || !row.translate || row.failed) continue;
      // Requests run sequentially. Keep the translated prefix as new text streams in.
      const start = row.translations.get(key)?.end ?? row.start;
      if (start === row.end) continue;
      if (row === view.tail && view.lastStepIsThought && view.msg.status === 'streaming' && performance.now() - view.lastDelta < 1000) {
        waitingTail = true;
        break;
      }
      row.translatable ??= needsTranslation((view.msg.thinking || '').slice(start, row.end));
      if (!row.translatable) {
        syncThoughtControls(view, row);
        continue;
      }
      let length = Math.min(row.end - start, budget);
      const codeUnit = (view.msg.thinking || '').charCodeAt(start + length);
      if (start + length < row.end && codeUnit >= 0xDC00 && codeUnit <= 0xDFFF) length--;
      if (!length) break;
      jobs.push({ row, start, length });
      budget -= length;
      if (start + length < row.end || !budget || jobs.length >= 12) break;
    }
    if (!jobs.length) {
      if (waitingTail) {
        view.timer = setTimeout(() => translate(view), 350);
      }
      return;
    }
    const [agentId, model] = JSON.parse(key);
    const segments = jobs.map(job => ({ start: job.start, length: job.length }));
    const controller = new AbortController();
    view.request = controller;
    view.activeRow = jobs[0].row;
    syncThoughtControls(view, view.activeRow);
    try {
      const url = '/api/conversations/' + encodeURIComponent(view.conversationId) + '/messages/' + view.msg.id + '/translate-thinking';
      const result = await api(url, {
        method: 'POST', signal: controller.signal, silent: true,
        body: JSON.stringify(agentId ? { agentId, model, segments } : { segments })
      });
      if (controller.signal.aborted) return;
      if (result?.translations?.length !== jobs.length || !result.translations.every(s => typeof s === 'string' && s.trim()))
        throw new Error('译文不完整');
      jobs.forEach((job, index) => {
        const prefix = job.row.translations.get(key)?.text || '';
        job.row.translations.set(key, { end: job.start + job.length, text: prefix + result.translations[index] });
        showThoughtText(view, job.row);
        syncThoughtControls(view, job.row);
      });
    } catch (error) {
      if (controller.signal.aborted) return;
      for (const job of jobs) {
        job.row.failed = true;
        job.row.failReason = error.message;
        syncThoughtControls(view, job.row);
      }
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
      tools: [],
      thoughts: [],
      dirty: new Set(),
      cursor: 0,
      tail: null,
      lastStepIsThought: false,
      lastDelta: 0,
      timer: null,
      request: null,
      activeRow: null,
      list,
      filter: null
    };
    view.filter = createFilterSelect(view);
    box.firstElementChild?.append(view.filter);
    box.append(list);
    views.set(msg.id, view);
    return view;
  }

  function bind(timeline) {
    timeline.addEventListener('toggle', event => {
      const box = event.target;
      if (!box.matches('.thinking-box')) return;
      const msgEl = box.closest('[data-msg-id]');
      const msg = msgEl ? findMsg(Number(msgEl.dataset.msgId)) : null;
      if (!msg) return;
      const view = views.get(msg.id);
      if (box.open) {
        closedByUser.delete(msg.id);
        update(view || createView(box, msg), msg);
      } else {
        closedByUser.add(msg.id);
        if (view) cancel(view);
      }
    }, true);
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
    if (!view) {
      if (box.open) update(createView(box, msg), msg);
      return;
    }
    if (view.conversationId !== state.activeId) {
      discard(msg.id);
      if (box.open) update(createView(box, msg), msg);
      return;
    }
    if (box !== view.box) {
      const keepOpen = view.box.open;
      if (keepOpen) closedByUser.delete(msg.id);
      else closedByUser.add(msg.id);
      view.box.dataset.streaming = box.dataset.streaming;
      const newSummary = box.firstElementChild;
      if (newSummary) {
        newSummary.append(view.filter);
        view.box.firstElementChild.replaceWith(newSummary);
      }
      view.box.open = keepOpen;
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

  return { bind, summary, restore, restoreTimeline, toolUpdate, discard, clear, readSettings, populateModels, settingsChanged };
}
