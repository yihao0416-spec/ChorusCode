export function agentCapabilities(agent) {
  if (!agent) return '';
  if (agent.driver === 'OpenAiCompatible') return '⚠ 模型提供方（无本地工具，请改选本地 CLI 并在其模型中借用）';
  if (agent.driver === 'Acp') return 'ACP 审批 · 文件与图片能力由客户端提供 · 会话可用时恢复';
  return 'CLI 权限与文件工具 · 图片以路径引用 · 会话恢复取决于 CLI';
}

export function initWorkspace({ state, $, api, escapeHtml, showToast, showConfirmDialog, syncCustomSelect,
  buildAgentModelOptionsHtml, loadConversations, selectConversation, renderHeroState, renderAttachmentStrips,
  normalizeSessionDraft, composerInput, composerDraft, updatePermissionPills }) {
  const projects = new Map();
  const pendingDrafts = new Map();
  const savedDrafts = new Map();
  let permissions = {};
  let relays = {};
  let retryId;
  let handoffId;
  let projectRoom;
  let projectPath;
  let handoffFiles = [];
  let activeProject = '';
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
    const prefs = await api('/api/preferences');
    for (const item of prefs.projects) projects.set(projectKey(item.workspacePath), item);
    permissions = prefs.rooms;
    relays = prefs.relays || {};
    for (const item of prefs.drafts) {
      try {
        const data = normalizeSessionDraft(JSON.parse(item.content));
        if (data) savedDrafts.set(draftKey(item.workspacePath, item.room), data);
      } catch { /* Ignore an incomplete draft from an earlier build. */ }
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
    if (!result.recorded) return;
    relays[id] = { ...result, lastSuccess: result.ok ? new Date().toISOString() : relays[id]?.lastSuccess };
    if (!state.activeId && !state.draftRoom) renderHeroState();
  }

  function saveDraft(workspacePath, room, draft, immediate = false) {
    if (!project(workspacePath)?.keepDrafts) return;
    const key = draftKey(workspacePath, room);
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
      if (composerDraft() === current && results.some(r => r.status === 'rejected' || !r.value))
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
      const nextPolicy = clean || 'auto';
      const saved = await api('/api/settings', {
        method: 'PUT',
        body: JSON.stringify({ ...state.settings, permissionPolicy: nextPolicy })
      });
      state.settings = saved;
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
    const prefs = { workspacePath: projectPath, agentId: $('projectAgent').value, model: $('projectModel').value,
      permission: $('projectPolicy').value, keepDrafts: $('keepDrafts').checked };
    if (!prefs.keepDrafts && project(projectPath)?.keepDrafts && !await showConfirmDialog({
      title: '关闭本机草稿', message: '此项目保存的草稿将从本机清除。', confirmText: '关闭并清除', danger: true
    })) return;
    $('saveProject').disabled = true;
    try {
      const saved = await api('/api/preferences/project', {method: 'PUT', body: JSON.stringify(prefs)});
      projects.set(projectKey(projectPath), saved);
      if (!saved.keepDrafts) {
        for (const key of savedDrafts.keys()) if (key.startsWith(projectKey(projectPath) + '|')) savedDrafts.delete(key);
      }
      if (projectRoom && (permissions[projectRoom] || '') !== permission) {
        await api(`/api/conversations/${projectRoom}/permission`, {method: 'PUT', body: JSON.stringify({permission})});
        permissions[projectRoom] = permission;
      }
      activeProject = '';
      if (!state.activeId && !state.draftRoom) renderHeroState();
      persist();
      $('modalProject').hidden = true;
      showToast('已保存，权限从下一次调用起生效');
    } catch (error) { if (!error.reported) showToast(error.message, 'error'); }
    finally { $('saveProject').disabled = false; updatePermissionPills(); }
  };

  function retry(message) {
    retryId = { room: state.activeId, message: message.id };
    fillAgents('retry', message.senderAgentId, message.modelUsed);
    $('modalRetry').hidden = false;
  }

  $('confirmRetry').onclick = async () => {
    const query = new URLSearchParams({agentId: $('retryAgent').value, model: $('retryModel').value});
    $('confirmRetry').disabled = true;
    try {
      await api(`/api/conversations/${retryId.room}/messages/${retryId.message}/retry?${query}`, { method: 'POST' });
      $('modalRetry').hidden = true;
      showToast('正在使用所选模型重试');
    } catch (error) { if (!error.reported) showToast(error.message, 'error'); }
    finally { $('confirmRetry').disabled = false; }
  };

  async function handoff() {
    const id = state.activeId;
    if (!id) return;
    const info = await api(`/api/conversations/${id}/context`);
    if (state.activeId !== id) return;
    handoffId = id;
    const first = info.messages.find(m => m.senderType === 'user');
    const pins = info.messages.filter(m => m.pinned);
    const complete = info.tasks.filter(t => t.status === 'completed');
    const outstanding = info.tasks.filter(t => t.status !== 'completed');
    const notes = list => list.map(t => `${t.title} · ${t.resultSummary || t.status}`).join('\n');
    $('handoffDigest').value = [
      `原始需求\n${first?.content || ''}`, `已确认的决定\n${pins.map(m => m.content).join('\n')}`,
      `工作区变更\n${info.changes || '暂无记录'}`, `执行与验证结果\n${notes(complete) || '待核对'}`,
      `待办\n${notes(outstanding)}`
    ].join('\n\n');
    $('handoffInstructions').value = '';
    handoffFiles = [];
    $('handoffChoices').innerHTML = info.messages.map((m, index) => {
      const checked = index >= info.messages.length - 6 && !m.pinned && m !== first;
      let files = [];
      try { files = JSON.parse(m.attachmentsJson); } catch { /* Legacy message. */ }
      if (!Array.isArray(files)) files = [];
      files = files.filter(Boolean).map(f => ({ id: f.id || f.Id, fileName: f.fileName || f.FileName })).filter(f => f.id);
      return `<label><input type="checkbox" data-handoff-message="${index}" ${checked ? 'checked' : ''}>` +
        `<span>${escapeHtml(m.senderName)} · ${escapeHtml(m.content.slice(0, 96))}</span></label>` +
        files.map(file => `<label class="handoff-file"><input type="checkbox" data-handoff-file="${handoffFiles.push(file) - 1}">${escapeHtml(file.fileName)}</label>`).join('');
    }).join('');
    const update = () => {
      const selection = [...$('handoffChoices').querySelectorAll('[data-handoff-message]:checked')].map(c => info.messages[Number(c.dataset.handoffMessage)]);
      const count = $('handoffChoices').querySelectorAll('[data-handoff-file]:checked').length;
      $('handoffCount').textContent = `附加原文 ${selection.length} 条 · 附件 ${count} 个`;
      $('handoffExcerpt').textContent = selection.map(m => `[${m.senderName}] ${m.content}`).join('\n\n');
      $('handoffExcerpt').hidden = !selection.length;
    };
    $('handoffChoices').onchange = update;
    update();
    syncModels('handoff');
    $('modalHandoff').hidden = false;
  }

  $('btnConfirmHandoff').onclick = async () => {
    const attachmentIds = [...$('handoffChoices').querySelectorAll('[data-handoff-file]:checked')]
      .map(c => handoffFiles[Number(c.dataset.handoffFile)].id);
    const summary = [$('handoffDigest').value, $('handoffExcerpt').textContent].filter(Boolean).join('\n\n');
    const req = {targetAgentId: $('handoffAgentSelect').value, instructions: $('handoffInstructions').value.trim(),
      model: $('handoffModel').value, useWorktree: $('handoffWorktree').checked, summary, attachmentIds};
    $('btnConfirmHandoff').disabled = true;
    try {
      const created = await api(`/api/conversations/${handoffId}/handoff`, {method:'POST', body:JSON.stringify(req)});
      $('modalHandoff').hidden = true;
      await loadConversations();
      await selectConversation(created.id);
    } catch (error) { if (!error.reported) showToast(error.message, 'error'); }
    finally { $('btnConfirmHandoff').disabled = false; }
  };

  return { load, scope, getPermissionState, setPermission, project, homeAgent, configure, retry, handoff, persist, restore, saveDraft, path, draftRoomKey, projectKey,
    relayStatus, relaySummary, updateRelay };
}
