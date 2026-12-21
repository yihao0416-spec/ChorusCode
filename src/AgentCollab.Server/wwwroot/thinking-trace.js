const toolCache = new WeakMap();

export function messageTools(msg) {
  if (!msg) return [];
  if (!toolCache.has(msg)) {
    let items = [];
    try {
      items = JSON.parse(msg.toolCallsJson || '[]').map(t => ({
        id: t.id ?? t.Id, name: t.name ?? t.Name, input: t.input ?? t.Input,
        output: t.output ?? t.Output, status: t.status ?? t.Status, isError: t.isError ?? t.IsError,
        thinkingOffset: t.thinkingOffset ?? t.ThinkingOffset
      }));
    } catch {}
    toolCache.set(msg, { items, indexes: new Map(items.map((tool, i) => [tool.id, i])) });
  }
  return toolCache.get(msg).items;
}

const icons = {
  thought: '<ellipse cx="12" cy="12" rx="5" ry="11" transform="rotate(45 12 12)"/><ellipse cx="12" cy="12" rx="5" ry="11" transform="rotate(-45 12 12)"/><circle cx="12" cy="12" r="1"/>',
  cmd: '<path d="m4 5 7 7-7 7m9 0h7"/>',
  read: '<path d="M6 3h9l4 4v14H6zM9 11h7m-7 4h5"/>',
  edit: '<path d="m4 16 12-12 4 4L8 20l-5 1zM14 6l4 4"/>',
  search: '<circle cx="10" cy="10" r="7"/><path d="m15 15 6 6"/>',
  web: '<circle cx="12" cy="12" r="9"/><ellipse cx="12" cy="12" rx="4" ry="9"/><path d="M3 12h18"/>',
  fetch: '<rect x="4" y="3" width="16" height="18" rx="2"/><path d="M8 9h8m-8 4h5"/>',
  tool: '<path d="m8 7-5 5 5 5m8-10 5 5-5 5M14 4l-4 16"/>'
};

function rowElement(kind, label) {
  const row = document.createElement('details');
  row.className = 'trace-row';
  row.dataset.kind = kind;
  row.innerHTML = `<summary><svg viewBox="0 0 24 24" aria-hidden="true">${icons[kind] || icons.tool}</svg>` +
    '<span class="trace-kind"></span><span aria-hidden="true">·</span><span class="trace-preview"></span>' +
    '<span class="trace-status"></span></summary>';
  row.querySelector('.trace-kind').textContent = label;
  return row;
}

function preview(text) {
  return text.slice(0, 300).replace(/\s+/g, ' ').trim();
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

  function configure(view) {
    cancel(view);
    view.failed = false;
    view.translate = state.settings.autoTranslateThinking !== false;
    populateModels(view.model);
    refreshLanguage(view);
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
    if (!tools.length && !msg.thinking && msg.status !== 'streaming') return '';
    let label = msg.thinking || !tools.length ? '思考过程' : '执行轨迹';
    if (msg.status !== 'streaming' && tools.length) {
      const verbs = new Set(tools.map(t => classifyToolCall(t).verb));
      label += ' · ' + [...verbs].slice(0, 4).join('、');
      if (verbs.size > 4) label += '等';
      if (tools.some(t => t.isError || t.status === 'error')) label += ' · 有失败';
    }
    return `<details class="thinking-box" data-streaming="${msg.status === 'streaming'}">` +
      `<summary><span class="trace-title">${escapeHtml(label)}</span>${activity}</summary></details>`;
  }

  function renderToolBody(row) {
    const tool = row.tool;
    const body = document.createElement('div');
    body.className = 'trace-body';
    body.innerHTML = renderToolRefs(tool.input);
    for (const [label, value] of [['输入', tool.input], ['输出', tool.output]]) {
      if (!value) continue;
      const code = document.createElement('pre');
      code.textContent = value;
      body.append(label, code);
    }
    row.element.querySelector('.trace-body')?.remove();
    row.element.append(body);
  }

  function showTool(view, index, tool, fragment) {
    const info = classifyToolCall(tool);
    let row = view.tools[index];
    if (!row) {
      row = { element: rowElement(info.cat, info.verb) };
      view.tools.push(row);
      row.element.addEventListener('toggle', () => {
        if (row.element.open) renderToolBody(row);
        else row.element.querySelector('.trace-body')?.remove();
      });
      fragment.append(row.element);
    }
    row.tool = tool;
    const el = row.element;
    el.classList.toggle('is-error', !!tool.isError || tool.status === 'error');
    el.querySelector('.trace-status').textContent = el.classList.contains('is-error') ? '失败'
      : tool.status === 'running' ? (view.msg.status === 'streaming' ? '运行中' : '已中止') : '';
    el.querySelector('.trace-preview').textContent = preview(String(info.target || tool.input || tool.output || ''));
    if (el.open) renderToolBody(row);
  }

  function showThought(view, row) {
    const text = view.translate && row.translations.get(view.model.value) || view.msg.thinking.slice(row.start, row.end);
    row.preview.textContent = preview(text);
    if (row.element.open) {
      let body = row.element.querySelector('.trace-body');
      if (!body) {
        body = document.createElement('div');
        body.className = 'trace-body';
        row.element.append(body);
      }
      body.textContent = text;
    } else {
      row.element.querySelector('.trace-body')?.remove();
    }
  }

  function appendThought(view, start, end, fragment) {
    const text = view.msg.thinking;
    while (start < end) {
      let row = view.tail;
      if (!row) {
        const element = rowElement('thought', '思考');
        row = { start, end: start, element, preview: element.querySelector('.trace-preview'), translations: new Map() };
        view.tail = row;
        view.thoughts.push(row);
        element.addEventListener('toggle', () => showThought(view, row));
        fragment.append(element);
      }
      // Limit very long unbroken paragraphs to half a translation batch. Do not split a UTF-16 pair.
      let next = Math.min(row.start + 3000, end);
      if (next < end && /[\uDC00-\uDFFF]/.test(text[next])) next--;
      const translated = row.translations.size > 0;
      row.translations.clear();
      row.translatable = undefined;
      if (translated || row.end - row.start < 300) {
        row.end = next;
        showThought(view, row);
      } else {
        const body = row.element.open && row.element.querySelector('.trace-body');
        if (body) body.firstChild.appendData(text.slice(start, next));
        row.end = next;
      }
      if (next < end || next - row.start >= 3000) view.tail = null;
      start = next;
    }
  }

  function advance(view, end, fragment) {
    if (end <= view.cursor) return;
    const text = view.msg.thinking;
    let start = view.cursor;
    // A blank line may straddle two streaming deltas. Revisit just the trailing whitespace.
    const delta = text.slice(start, end);
    for (const match of delta.matchAll(/\r?\n[ \t]*\r?\n/g)) {
      const stop = view.cursor + match.index;
      if (stop > start) appendThought(view, start, stop, fragment);
      view.tail = null;
      start = stop + match[0].length;
    }
    if (!view.tail) while (start < end && /\s/.test(text[start])) start++;
    const stop = start + text.slice(start, end).trimEnd().length;
    appendThought(view, start, stop, fragment);
    view.cursor = stop;
    view.lastDelta = performance.now();
  }

  function update(view, msg) {
    const tools = messageTools(msg);
    const length = msg.thinking?.length || 0;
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
      } else {
        for (let i = 0; i < view.tools.length; i++) {
          const prev = view.tools[i].tool;
          if (prev.status === 'running' || prev.output !== tools[i].output || prev.input !== tools[i].input ||
              prev.status !== tools[i].status || prev.isError !== tools[i].isError) view.dirty.add(i);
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
    while (view.tools.length < tools.length) {
      const index = view.tools.length;
      const tool = tools[index];
      // Old tool JSON has no offsets. Keep its historical order after the thinking text.
      const offset = Number.isInteger(tool.thinkingOffset) ? Math.min(length, Math.max(view.cursor, tool.thinkingOffset)) : length;
      advance(view, offset, fragment);
      view.cursor = offset;
      view.tail = null;
      showTool(view, index, tool, fragment);
    }
    advance(view, length, fragment);
    if (fragment.childElementCount) view.list.append(fragment);
    view.filter.hidden = tools.length < 2;
    view.language.hidden = !view.thoughts.length;
    schedule(view);
  }

  function cancel(view) {
    clearTimeout(view.timer);
    view.timer = null;
    view.request?.abort();
    view.request = null;
    view.status.textContent = '';
  }

  function refreshLanguage(view) {
    view.toggle.textContent = view.translate ? '看原文' : '翻译为中文';
    view.retry.hidden = !view.failed;
    for (const row of view.thoughts) showThought(view, row);
    schedule(view);
  }

  function schedule(view) {
    if (!view.translate || !view.box.open || view.failed || view.request || view.timer || !view.thoughts.length) return;
    view.timer = setTimeout(() => translate(view), view.msg.status === 'streaming' ? 350 : 60);
  }

  async function translate(view) {
    view.timer = null;
    if (!view.box.isConnected || !view.box.open || !view.translate || view.conversationId !== state.activeId) return;
    const key = view.model.value;
    const rows = [];
    let budget = 6000;
    for (const row of view.thoughts) {
      if (row.translations.has(key)) continue;
      if (row === view.tail && view.msg.status === 'streaming' && performance.now() - view.lastDelta < 1000) {
        if (!rows.length) schedule(view);
        break;
      }
      row.translatable ??= needsTranslation(view.msg.thinking.slice(row.start, row.end));
      if (!row.translatable) continue;
      if (row.end - row.start > budget || rows.length === 12) break;
      budget -= row.end - row.start;
      rows.push(row);
    }
    if (!rows.length) return;
    const [agentId, model] = JSON.parse(key);
    const segments = rows.map(r => ({ start: r.start, length: r.end - r.start }));
    const controller = new AbortController();
    view.request = controller;
    view.status.textContent = '翻译中…';
    try {
      const result = await api(`/api/conversations/${encodeURIComponent(view.conversationId)}/messages/${view.msg.id}/translate-thinking`, {
        method: 'POST', signal: controller.signal, silent: true,
        body: JSON.stringify(agentId ? { agentId, model, segments } : { segments })
      });
      if (controller.signal.aborted) return;
      if (result?.translations?.length !== rows.length || !result.translations.every(s => typeof s === 'string' && s.trim()))
        throw new Error('译文不完整');
      rows.forEach((row, i) => {
        if (row.end - row.start !== segments[i].length) return;
        row.translations.set(key, result.translations[i]);
        showThought(view, row);
      });
      view.status.textContent = '';
    } catch (error) {
      if (controller.signal.aborted) return;
      view.failed = true;
      view.status.textContent = '翻译失败';
      view.status.title = error.message;
      view.retry.hidden = false;
    } finally {
      if (view.request === controller) {
        view.request = null;
        schedule(view);
      }
    }
  }

  function createView(box, msg) {
    box.insertAdjacentHTML('beforeend', `<div class="trace-toolbar">
      <div class="trace-language">
        <select class="trace-model" aria-label="本条消息的翻译模型" title="本条消息的翻译模型"></select>
        <button type="button" class="trace-toggle"></button>
        <span role="status"></span><button type="button" class="trace-retry" hidden>重试</button>
      </div>
      <select class="trace-filter" aria-label="筛选过程">
        <option value="all">全部步骤</option><option value="thought">思考</option><option value="edit">修改文件</option>
        <option value="read">读取文件</option><option value="search">检索代码</option><option value="web">网页搜索</option>
        <option value="fetch">网页获取</option><option value="cmd">命令</option><option value="error">失败</option>
      </select></div><div class="trace-list" tabindex="0" aria-label="执行步骤"></div>`);
    const view = {
      box, msg, conversationId: state.activeId, tools: [], thoughts: [], dirty: new Set(), cursor: 0,
      list: box.querySelector('.trace-list'), filter: box.querySelector('.trace-filter'),
      language: box.querySelector('.trace-language'), model: box.querySelector('.trace-model'),
      status: box.querySelector('[role="status"]'), toggle: box.querySelector('.trace-toggle'), retry: box.querySelector('.trace-retry')
    };
    view.filter.onchange = () => { view.list.dataset.filter = view.filter.value; };
    view.model.onchange = view.retry.onclick = view.toggle.onclick = event => {
      cancel(view);
      view.failed = false;
      view.translate = event.target === view.toggle ? !view.translate : true;
      refreshLanguage(view);
    };
    configure(view);
    views.set(msg.id, view);
    return view;
  }

  function bind(timeline) {
    timeline.addEventListener('toggle', event => {
      const box = event.target;
      if (!box.matches('.thinking-box')) return;
      const msg = findMsg(Number(box.closest('[data-msg-id]').dataset.msgId));
      if (!msg) return;
      const view = views.get(msg.id);
      if (box.open) update(view || createView(box, msg), msg);
      else if (view) cancel(view);
    }, true);
  }

  function discard(id) {
    const view = views.get(id);
    if (view) cancel(view);
    views.delete(id);
  }

  function clear() {
    for (const id of views.keys()) discard(id);
  }

  function capture(id) {
    const view = views.get(id);
    return view ? view.list.scrollTop : null;
  }

  function captureTimeline() {
    return new Map([...views].map(([id, view]) => [id, view.list.scrollTop]));
  }

  function restore(msg, card, follow = false, savedScrollTop = null) {
    const view = views.get(msg.id);
    if (!view) return;
    const box = card?.querySelector('.thinking-box');
    if (!box || view.conversationId !== state.activeId) return discard(msg.id);
    const finishing = view.msg.status === 'streaming' && msg.status !== 'streaming';
    const scrollTop = savedScrollTop ?? view.list.scrollTop;
    if (box !== view.box) {
      view.box.dataset.streaming = box.dataset.streaming;
      view.box.firstElementChild.replaceWith(box.firstElementChild);
      box.replaceWith(view.box);
    }
    update(view, msg);
    if (view.box.open) view.list.scrollTop = finishing && follow ? view.list.scrollHeight : scrollTop;
  }

  function restoreTimeline(timeline, savedScrolls = null) {
    for (const id of views.keys()) {
      const msg = findMsg(id);
      if (msg) restore(msg, timeline.querySelector(`[data-msg-id="${id}"]`), false, savedScrolls?.get(id));
      else discard(id);
    }
  }

  function settingsChanged() {
    for (const view of views.values()) configure(view);
  }

  return { bind, summary, restore, restoreTimeline, capture, captureTimeline, toolUpdate, discard, clear, readSettings, populateModels, settingsChanged };
}
