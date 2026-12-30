export function agentCapabilities(agent) {
  if (!agent) return '';
  if (agent.driver === 'OpenAiCompatible') return '⚠ 模型提供方（无本地工具，请改选本地 CLI 并在其模型中借用）';
  if (agent.driver === 'Acp') return 'ACP 审批 · 文件与图片能力由客户端提供 · 会话可用时恢复';
  return 'CLI 权限与文件工具 · 图片以路径引用 · 会话恢复取决于 CLI';
}

export function initWorkspace({ state, $, api, persistSettings, escapeHtml, showToast, showConfirmDialog, syncCustomSelect,
  buildAgentModelOptionsHtml, loadConversations, selectConversation, renderHeroState, renderAttachmentStrips,
  normalizeSessionDraft, composerInput, composerDraft, updatePermissionPills }) {
  const projects = new Map();
  const pendingDrafts = new Map();
  const savedDrafts = new Map();
  let permissions = {};
  let relays = {};
  let retryId;
  let handoffVersion = 0;
  let projectRoom;
  let projectPath;
  let activeProject = '';
  let saveProjectVersion = 0;
  let loaded = false;
  const beforeLoad = new Map();
  const dirtyDrafts = new Set();
  const projectKey = path => (path || '').replace(/[\\/]+$/, '').toLowerCase();
  const path = () => state.draftRoom?.workspacePath || state.detail?.conversation.workspacePath || state.heroWorkspace || state.settings.defaultWorkspace;
  const project = workspace => projects.get(projectKey(workspace || path()));
  const draftKey = (workspace, room) => `${projectKey(workspace)}|${room}`;
  function draftRoomKey() {
    if (state.activeId) return state.activeId;
    const draft = state.draftRoom;
    if (!draft) return 'home';
    if (draft.teamId) return `draft:team:${draft.teamId}`;
    if (draft.kind === 'direct') return `draft:direct:${draft.members[0]?.agentId || ''}`;
    return 'draft';
  }

  async function load() {
    try {
      const prefs = await api('/api/preferences');
      for (const item of prefs.projects) projects.set(projectKey(item.workspacePath), item);
      permissions = prefs.rooms;
      relays = prefs.relays || {};
      for (const item of prefs.drafts) {
        const key = draftKey(item.workspacePath, item.room);
        if (dirtyDrafts.has(key)) continue;
        try {
          const data = normalizeSessionDraft(JSON.parse(item.content));
          if (data) savedDrafts.set(key, data);
        } catch { /* Ignore an incomplete draft from an earlier build. */ }
      }
    } finally {
      loaded = true;
      const entries = [...beforeLoad.values()];
      beforeLoad.clear();
      Promise.allSettled(entries.map(item => Promise.resolve().then(() =>
        saveDraft(item.workspacePath, item.room, item.draft, item.immediate))))
        .then(() => { for (const item of entries) for (const resolve of item.waiters) resolve(); });
    }
  }

  function relayStatus(id) {
    const check = relays[id];
    if (!check) return '未测试';
    const success = check.lastSuccess ? ` · 最近成功 ${new Date(check.lastSuccess).toLocaleString()}` : '';
    return `${check.model} · ${check.ok ? '测试通过' : '测试失败'} · ${check.latencyMs} ms${success}`;
  }

  function relaySummary(agents) {
    const pending = agents.filter(a => !relays[a.id]).length;
    const failed = agents.filter(a => relays[a.id]?.ok === false).length;
    const last = agents.map(a => relays[a.id]?.lastSuccess).filter(Boolean).sort().at(-1);
    return (pending ? ` · 未测试 ${pending}` : '') + (failed ? ` · 测试失败 ${failed}` : '') +
      (last ? ` · 最近成功 ${new Date(last).toLocaleString()}` : '');
  }

  function updateRelay(id, result) {
    if (result === null) delete relays[id];
    else if (result?.recorded) {
      relays[id] = { ...result, lastSuccess: result.ok ? new Date().toISOString() : relays[id]?.lastSuccess };
    } else return;
    if (!state.activeId && !state.draftRoom) renderHeroState();
  }

  function saveDraft(workspacePath, room, draft, immediate = false) {
    const key = draftKey(workspacePath, room);
    if (!loaded) {
      dirtyDrafts.add(key);
      const prev = beforeLoad.get(key);
      const waiters = prev?.waiters || [];
      let promise;
      if (immediate) { promise = new Promise(resolve => waiters.push(resolve)); }
      beforeLoad.set(key, { workspacePath, room, draft, immediate: !!prev?.immediate || immediate, waiters });
      return promise;
    }
    if (!project(workspacePath)?.keepDrafts) { dirtyDrafts.delete(key); return; }
    dirtyDrafts.add(key);
    beforeLoad.delete(key);
    const data = normalizeSessionDraft(draft);
    const content = data && (data.text || data.files.length || data.attachments.length) ? JSON.stringify(data) : '';
    if (content) savedDrafts.set(key, data);
    else savedDrafts.delete(key);
    const pending = pendingDrafts.get(key) || { write: Promise.resolve() };
    clearTimeout(pending.timer);
    pending.flush = () => {
      clearTimeout(pending.timer);
      const options = { method: 'PUT', body: JSON.stringify({ workspacePath, room, content }), keepalive: content.length < 16000 };
      pending.write = pending.write.then(() => api('/api/preferences/draft', options)).catch(error => {
        if (!error.reported) showToast('草稿保存失败，请检查本机服务。', 'error');
      }).finally(() => {
        if (!pending.flush && pendingDrafts.get(key) === pending) {
          dirtyDrafts.delete(key);
          pendingDrafts.delete(key);
        }
      });
      pending.flush = null;
      return pending.write;
    };
    pendingDrafts.set(key, pending);
    if (immediate) return pending.flush();
    pending.timer = setTimeout(pending.flush, 220);
  }

  function persist() {
    const draft = composerDraft();
    if (draft.sending) return;
    saveDraft(path(), draftRoomKey(), { ...draft, text: composerInput().value });
  }

  function restore(room) {
    room = draftRoomKey();
    if (room === state.detail?.conversation.id && state.detail.roomPermission !== undefined)
      permissions[room] = state.detail.roomPermission || '';
    const workspacePath = path();
    const key = draftKey(workspacePath, room);
    const draft = savedDrafts.get(key);
    if (!draft || !project(workspacePath)?.keepDrafts) return;
    const current = composerDraft();
    if (current.text || current.files.length || current.attachments.length || composerInput().value) return;
    Object.assign(current, normalizeSessionDraft(draft));
    composerInput().value = current.text;
    state.pendingFiles = current.files;
    state.pendingAttachments = current.attachments;
    renderAttachmentStrips();
    showToast('已恢复本机草稿');
    const root = state.detail?.conversation.worktreePath || workspacePath;
    const checks = current.files.map(file => api(`/api/workspace/inspect?workspacePath=${encodeURIComponent(root)}&path=${encodeURIComponent(file)}`)
      .then(value => value.exists));
    for (const att of current.attachments) {
      if (att.url.startsWith('/api/attachments/')) checks.push(fetch(att.url).then(resp => { resp.body?.cancel(); return resp.ok; }));
    }
    Promise.allSettled(checks).then(results => {
      if (composerDraft() === current && draftRoomKey() === room && projectKey(path()) === projectKey(workspacePath) &&
          results.some(r => r.status === 'rejected' || !r.value))
        showToast('草稿中有附件已失效，请重新选择。', 'error');
    });
  }

  window.addEventListener('pagehide', () => { for (const p of pendingDrafts.values()) p.flush?.(); });
  for (const input of [$('heroInput'), $('composerInput')]) input.addEventListener('input', persist);

  function scope() {
    const room = permissions[state.activeId];
    const policy = project()?.permission;
    return { name: room ? '会话' : policy ? '项目' : '全局', policy: room || policy || state.settings.permissionPolicy };
  }

  function getPermissionState() {
    const roomId = state.activeId || '';
    const wsPath = path();
    const curProj = project(wsPath);
    return {
      roomId,
      workspacePath: wsPath,
      roomPermission: roomId ? (permissions[roomId] || '') : '',
      projectPermission: curProj?.permission || '',
      globalPermission: state.settings.permissionPolicy || 'auto',
      effectiveScope: scope()
    };
  }

  async function setPermission(targetScope, policy) {
    const clean = policy === 'safe' || policy === 'auto' ? policy : '';
    if (targetScope === 'room' && state.activeId) {
      const roomId = state.activeId;
      await api(`/api/conversations/${roomId}/permission`, { method: 'PUT', body: JSON.stringify({ permission: clean }) });
      permissions[roomId] = clean;
    } else if (targetScope === 'project') {
      const wsPath = path();
      const curProj = project(wsPath);
      const saved = await api('/api/preferences/project', {
        method: 'PUT',
        body: JSON.stringify({
          workspacePath: wsPath,
          agentId: curProj?.agentId || '',
          model: curProj?.model || '',
          permission: clean,
          keepDrafts: !!curProj?.keepDrafts
        })
      });
      projects.set(projectKey(wsPath), saved);
    } else {
      await persistSettings({ permissionPolicy: clean || 'auto' });
    }
    updatePermissionPills();
    showToast('权限策略已更新，下一次调用起生效');
  }

  function homeAgent() {
    const key = projectKey(state.heroWorkspace);
    if (key === activeProject) return '';
    activeProject = key;
    return project()?.agentId || '';
  }

  function syncModels(prefix, selected = '') {
    const field = $(prefix + 'Model');
    const agent = state.agents.find(a => a.id === $(prefix + 'Agent' + (prefix === 'handoff' ? 'Select' : '')).value);
    field.innerHTML = buildAgentModelOptionsHtml(agent, selected, false, '默认模型').html;
    field.disabled = !agent;
    syncCustomSelect(field);
    const capabilities = $(prefix + 'Capabilities');
    if (capabilities) capabilities.textContent = agentCapabilities(agent);
  }

  function fillAgents(prefix, selected, model) {
    const field = $(prefix + 'Agent');
    const available = state.agents.filter(a => a.driver !== 'OpenAiCompatible' && ((a.installed && a.enabled) || a.id === selected));
    field.replaceChildren(...available.map(a => new Option(a.name, a.id)));
    if (prefix === 'project') field.prepend(new Option('跟随首页选择', ''));
    if ([...field.options].some(option => option.value === selected)) field.value = selected;
    syncCustomSelect(field);
    syncModels(prefix, model);
  }

  $('projectAgent').onchange = () => syncModels('project');
  $('retryAgent').onchange = () => syncModels('retry');
  $('handoffAgentSelect').onchange = () => syncModels('handoff');

  function configure() {
    saveProjectVersion++;
    $('saveProject').disabled = false;
    projectRoom = state.activeId;
    projectPath = path();
    const prefs = project();
    $('projectPath').textContent = projectPath;
    $('roomPolicyRow').hidden = !projectRoom;
    $('roomPolicy').value = permissions[projectRoom] || '';
    $('projectPolicy').value = prefs?.permission || '';
    $('projectPolicy').options[0].textContent = '跟随全局 · ' + (state.settings.permissionPolicy === 'safe' ? '安全审批' : '完全访问');
    syncCustomSelect($('roomPolicy'));
    syncCustomSelect($('projectPolicy'));
    $('keepDrafts').checked = !!prefs?.keepDrafts;
    fillAgents('project', prefs?.agentId || '', prefs?.model);
    $('modalProject').hidden = false;
  }

  $('saveProject').onclick = async () => {
    const permission = $('roomPolicy').value;
    const wsPath = projectPath;
    const room = projectRoom;
    const prefs = { workspacePath: wsPath, agentId: $('projectAgent').value, model: $('projectModel').value,
      permission: $('projectPolicy').value, keepDrafts: $('keepDrafts').checked };
    if (!prefs.keepDrafts && project(wsPath)?.keepDrafts && !await showConfirmDialog({
      title: '关闭本机草稿', message: '此项目保存的草稿将从本机清除。', confirmText: '关闭并清除', danger: true
    })) return;
    const ticket = ++saveProjectVersion;
    $('saveProject').disabled = true;
    try {
      const saved = await api('/api/preferences/project', {method: 'PUT', body: JSON.stringify(prefs)});
      projects.set(projectKey(wsPath), saved);
      if (!saved.keepDrafts) {
        const prefix = projectKey(wsPath) + '|';
        for (const key of savedDrafts.keys()) if (key.startsWith(prefix)) savedDrafts.delete(key);
        for (const [key, pending] of pendingDrafts) {
          if (!key.startsWith(prefix)) continue;
          clearTimeout(pending.timer);
          pending.flush = null;
          dirtyDrafts.delete(key);
        }
      }
      if (room && (permissions[room] || '') !== permission) {
        await api(`/api/conversations/${room}/permission`, {method: 'PUT', body: JSON.stringify({permission})});
        permissions[room] = permission;
      }
      activeProject = '';
      if (!state.activeId && !state.draftRoom) renderHeroState();
      persist();
      if (ticket === saveProjectVersion) {
        $('modalProject').hidden = true;
        showToast('已保存，权限从下一次调用起生效');
      }
    } catch (error) { if (!error.reported) showToast(error.message, 'error'); }
    finally {
      if (ticket === saveProjectVersion) $('saveProject').disabled = false;
      updatePermissionPills();
    }
  };

  function retry(message) {
    retryId = { room: state.activeId, message: message.id };
    $('confirmRetry').disabled = false;
    fillAgents('retry', message.senderAgentId, message.modelUsed);
    $('modalRetry').hidden = false;
  }

  $('confirmRetry').onclick = async () => {
    if (!retryId || $('confirmRetry').disabled) return;
    const target = retryId;
    const query = new URLSearchParams({agentId: $('retryAgent').value, model: $('retryModel').value});
    $('confirmRetry').disabled = true;
    try {
      await api(`/api/conversations/${target.room}/messages/${target.message}/retry?${query}`, { method: 'POST' });
      if (retryId === target) {
        $('modalRetry').hidden = true;
        showToast('正在使用所选模型重试');
      }
    } catch (error) { if (!error.reported) showToast(error.message, 'error'); }
    finally { if (retryId === target) $('confirmRetry').disabled = false; }
  };

  async function handoff() {
    const id = state.activeId;
    if (!id) return;
    const version = ++handoffVersion;
    const url = `/api/conversations/${id}/context?limit=50`;
    let info;
    try { info = await api(url); }
    catch (error) {
      if (version === handoffVersion && !error.reported) showToast(error.message, 'error');
      return;
    }
    if (state.activeId !== id || version !== handoffVersion) return;
    const complete = info.tasks.filter(t => t.status === 'completed');
    const outstanding = info.tasks.filter(t => t.status !== 'completed');
    const notes = list => list.map(t => `${t.title} · ${t.resultSummary || t.status}`).join('\n');
    $('handoffDigest').value = [
      `原始需求\n${info.first?.content || ''}`, `已确认的决定\n${info.pins.join('\n')}`,
      `工作区变更\n${info.changes || '暂无记录'}`, `执行与验证结果\n${notes(complete) || '待核对'}`,
      `待办\n${notes(outstanding)}`
    ].join('\n\n');
    $('handoffInstructions').value = '';
    const choices = $('handoffChoices');
    const older = $('handoffOlder');
    const messages = new Map();
    const render = (items, initial) => items.map((m, index) => {
      messages.set(m.id, m);
      const checked = initial && index >= items.length - 6 && !m.pinned && m.id !== info.first?.id;
      let files = [];
      try { files = JSON.parse(m.attachmentsJson); } catch { /* Legacy message. */ }
      if (!Array.isArray(files)) files = [];
      files = files.filter(Boolean).map(f => ({ id: f.id || f.Id, fileName: f.fileName || f.FileName })).filter(f => f.id);
      return `<label><input type="checkbox" data-handoff-message="${m.id}" ${checked ? 'checked' : ''}>` +
        `<span>${escapeHtml(m.senderName)} · ${escapeHtml(m.content.slice(0, 96))}</span></label>` +
        files.map(file => `<label class="handoff-file"><input type="checkbox" data-handoff-file="${escapeHtml(file.id)}">${escapeHtml(file.fileName)}</label>`).join('');
    }).join('');
    choices.innerHTML = render(info.messages, true);
    choices.scrollTop = 0;
    older.hidden = !info.hasOlder;
    older.disabled = false;
    let before = info.messages[0]?.id;
    older.onclick = async () => {
      older.disabled = true;
      try {
        const page = await api(`${url}&before=${before}`);
        if (version !== handoffVersion || $('modalHandoff').hidden) return;
        if (page.clearId !== info.clearId) {
          $('modalHandoff').hidden = true;
          return showToast('源会话已清空，请重新打开接力窗口。');
        }
        choices.insertAdjacentHTML('afterbegin', render(page.messages, false));
        choices.scrollTop = 0;
        before = page.messages[0]?.id;
        older.hidden = !page.hasOlder;
      } catch (error) { if (!error.reported) showToast(error.message, 'error'); }
      finally { if (version === handoffVersion) older.disabled = false; }
    };
    const update = () => {
      const selection = [...choices.querySelectorAll('[data-handoff-message]:checked')].map(c => messages.get(Number(c.dataset.handoffMessage)));
      const count = choices.querySelectorAll('[data-handoff-file]:checked').length;
      $('handoffCount').textContent = `附加原文 ${selection.length} 条 · 附件 ${count} 个`;
      $('handoffExcerpt').textContent = selection.map(m => `[${m.senderName}] ${m.content}`).join('\n\n');
      $('handoffExcerpt').hidden = !selection.length;
    };
    choices.onchange = update;
    $('btnConfirmHandoff').disabled = false;
    $('btnConfirmHandoff').onclick = () => submitHandoff(id, info.clearId, version);
    update();
    syncModels('handoff');
    $('modalHandoff').hidden = false;
  }

  async function submitHandoff(handoffId, clearId, version) {
    if (version !== handoffVersion || $('btnConfirmHandoff').disabled) return;
    const attachmentIds = [...$('handoffChoices').querySelectorAll('[data-handoff-file]:checked')]
      .map(c => c.dataset.handoffFile);
    const summary = [$('handoffDigest').value, $('handoffExcerpt').textContent].filter(Boolean).join('\n\n');
    const req = {targetAgentId: $('handoffAgentSelect').value, instructions: $('handoffInstructions').value.trim(),
      model: $('handoffModel').value, useWorktree: $('handoffWorktree').checked, summary, attachmentIds, clearId};
    const inSession = () => version === handoffVersion && state.activeId === handoffId;
    $('btnConfirmHandoff').disabled = true;
    try {
      const created = await api(`/api/conversations/${handoffId}/handoff`, {method:'POST', body:JSON.stringify(req)});
      if (inSession() && !$('modalHandoff').hidden) {
        $('modalHandoff').hidden = true;
        await loadConversations();
        if (inSession()) await selectConversation(created.id);
      } else await loadConversations();
    } catch (error) { if (!error.reported) showToast(error.message, 'error'); }
    finally { if (version === handoffVersion) $('btnConfirmHandoff').disabled = false; }
  }

  return { load, scope, getPermissionState, setPermission, project, homeAgent, configure, retry, handoff, persist, restore, saveDraft, path, draftRoomKey, projectKey,
    relayStatus, relaySummary, updateRelay };
}
