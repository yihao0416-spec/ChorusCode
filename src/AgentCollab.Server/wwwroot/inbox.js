export function initInbox({state, $, api, escapeHtml, showToast, loadConversations, renderConversationLists, updateSidebarActivity,
  selectConversation, jumpToSearchHit, openWorkbenchTool, basename}) {
  const activity = new Map();
  const pending = new Map();
  const flagWrites = new Map();
  const flags = ['pinned','archived','position','read'];
  const roomIndex = () => new Map(state.conversations.map(row => [row.conversation.id, row]));
  let writeSeq = 0;
  let latestData = null;
  let lastActiveId = state.activeId;
  const flag = (id,name) => pending.get(`${id}/${name}`)?.value ?? activity.get(id)?.[name] ?? 0;
  function saveFlag(id, name, value) {
    const key = `${id}/${name}`;
    if (flag(id,name) === value) return;
    const previous = pending.get(key)?.write || Promise.resolve();
    const entry = {value};
    pending.set(key,entry);
    entry.write = previous.then(() => api(`/api/inbox/${key}?value=${value}`,{method:'PUT',keepalive:true,silent:true}))
      .then(() => {
        flagWrites.set(key, ++writeSeq);
        const item = activity.get(id) ?? {id};
        item[name] = name === 'read' ? Math.max(Number(item[name]) || 0, value) : value;
        activity.set(id, item);
        if (pending.get(key) === entry) pending.delete(key);
      }).catch(() => {
        if (pending.get(key) !== entry) return;
        pending.delete(key);
        showToast('阅读状态保存失败','error');
        renderConversationLists();
      });
  }
  const unread = id => state.activeId !== id && (activity.get(id)?.messageId || 0) > Number(flag(id,'read'));
  let timer;
  let seq = 0;
  let back = null;
  let stream;

  function toggle(id,name) {
    if (name === 'position') return jumpToSearchHit(id, Number(flag(id,name)));
    saveFlag(id,name,flag(id,name) ? 0 : 1);
    renderConversationLists();
  }
  function remember() {
    const id = state.activeId;
    if (!id) return;
    const timeline = $('timeline');
    const top = timeline.getBoundingClientRect().top;
    const anchor = [...timeline.querySelectorAll('[data-msg-id]')].find(el => el.getBoundingClientRect().bottom > top);
    if (anchor) saveFlag(id,'position',Number(anchor.dataset.msgId));
  }
  function beforeSearch() {
    remember();
    const id = state.activeId;
    back = id && flag(id,'position') ? {id, message: Number(flag(id,'position'))} : null;
    $('returnReading').hidden = !back;
  }
  function view(id) {
    if (!id || document.hidden) return;
    const messageId = activity.get(id)?.messageId;
    if (messageId && messageId > flag(id,'read')) saveFlag(id,'read',messageId);
  }
  function actions(id) {
    const button = (name,label,symbol) => `<button type="button" class="room-flag" title="${label}" aria-label="${label}" data-inbox-flag="${name}">${symbol}</button>`;
    return `<div class="room-flags">` + button('pinned',flag(id,'pinned') ? '取消置顶' : '置顶',flag(id,'pinned') ? '★' : '☆') +
      button('archived',flag(id,'archived') ? '取消归档' : '归档',flag(id,'archived') ? '↑' : '↓') +
      (flag(id,'position') ? button('position','回到上次阅读位置','↶') : '') + '</div>';
  }
  function badge(id) {
    const label = [flag(id,'pinned') ? '★' : '', activity.get(id)?.failed ? '失败' : '', unread(id) ? '未读' : ''].filter(Boolean).join(' ');
    return label ? `<span class="inbox-badge">${label}</span>` : '';
  }
  function filter(items) {
    const mode = $('inboxFilter').value;
    return items.filter(item => {
      const id = item.conversation.id;
      if (mode === 'archived') return flag(id,'archived');
      if (flag(id,'archived')) return false;
      if (mode === 'unread') return unread(id);
      if (mode === 'running') return item.running;
      if (mode === 'failed') return activity.get(id)?.failed;
      if (mode === 'pinned') return flag(id,'pinned');
      return true;
    }).sort((a,b) => Number(flag(b.conversation.id,'pinned')) - Number(flag(a.conversation.id,'pinned')));
  }
  const resolving = new Set();
  function actionKey({approve, deny, acceptTask}) {
    if (approve || deny) return 'approval/' + (approve || deny);
    if (acceptTask) return 'task/' + acceptTask;
  }
  function updateActionButtons() {
    for (const root of [$('inboxList'), $('approvalsBanner'), $('taskList')]) {
      if (!root) continue;
      for (const button of root.querySelectorAll('[data-approve],[data-deny],[data-accept-task]')) {
        button.disabled = resolving.has(actionKey(button.dataset));
      }
    }
  }
  function render(data, rooms) {
    const failures = data.activity.filter(x => x.failed);
    const reviews = data.activity.filter(x => x.review);
    const counts = [['待审批',data.approvals.length],['失败',failures.length],['待验收',reviews.length]];
    $('btnInbox').textContent = counts.filter(([,n]) => n).map(([label,n]) => `${label} ${n}`).join(' · ') || '待办 0';
    if ($('modalInbox').hidden) return;
    const row = (item,kind,actions) => {
      const id = item.conversationId || item.id;
      const c = rooms.get(id)?.conversation;
      const parent = rooms.get(activity.get(id)?.parentId)?.conversation;
      const age = Math.max(0, Math.floor((Date.now() - Date.parse(item.completedAt || item.createdAt)) / 60000));
      const meta = [basename(c?.workspacePath || ''),parent?.title,item.agentName || item.sender,
        Number.isFinite(age) ? `等待 ${age} 分钟` : ''].filter(Boolean).join(' · ');
      return `<div class="inbox-row"><div class="rc-desc">${kind} · ${escapeHtml(meta)}</div>` +
        `<strong>${escapeHtml(item.actionTitle || item.title || c?.title || id)}</strong>` +
        (item.detail ? `<pre class="git-status">${escapeHtml(item.detail)}</pre>` : '') +
        `<div class="review-tools"><button class="btn btn-ghost btn-xs" data-open-room="${escapeHtml(id)}">打开会话</button>` +
        (parent ? `<button class="btn btn-ghost btn-xs" data-parent-room="${escapeHtml(parent.id)}">父任务</button>` : '') + actions + '</div></div>';
    };
    $('inboxList').innerHTML = data.approvals.map(a => row(a,'待审批',
      `<button class="btn btn-primary btn-xs" data-approve="${escapeHtml(a.id)}">允许</button><button class="btn btn-danger btn-xs" data-deny="${escapeHtml(a.id)}">拒绝</button>`)).join('') +
      failures.map(x => row(x,'失败','')).join('') + reviews.map(x => row(x,'待验收',
        `<button class="btn btn-primary btn-xs" data-accept-task="${escapeHtml(x.taskId)}">验收通过</button>`)).join('') || '暂无待办';
    if (resolving.size) updateActionButtons();
  }
  async function refresh() {
    const ticket = ++seq;
    const writeMark = writeSeq;
    const data = await api('/api/inbox');
    if (ticket !== seq) return;
    let rooms = roomIndex();
    const needsLoad = rooms.size !== data.activity.length || data.activity.some(item => !rooms.has(item.id));
    let rebuild = needsLoad;
    if (needsLoad) {
      await loadConversations();
      if (ticket !== seq) return;
      rooms = roomIndex();
    }
    const changed = [];
    const running = new Set(data.running || []);
    const seen = new Set();
    const previousActive = lastActiveId;
    lastActiveId = state.activeId;
    for (const item of data.activity) {
      const { id } = item;
      seen.add(id);
      const old = activity.get(id);
      const wasUnread = unread(id);
      const merged = { ...item };
      for (const name of flags) {
        if (old && (flagWrites.get(`${id}/${name}`) || 0) > writeMark) merged[name] = old[name];
      }
      activity.set(id, merged);
      const row = rooms.get(id);
      if (!row) continue;
      const active = id === state.activeId ? state.isRunning : running.has(id);
      if (flags.some(key => key !== 'read' && !!old?.[key] !== !!merged[key])) rebuild = true;
      if (row.running !== active || !!old?.failed !== !!merged.failed || wasUnread !== unread(id) ||
          (id === previousActive && id !== state.activeId)) changed.push(id);
      row.running = active;
    }
    for (const id of activity.keys()) {
      if (seen.has(id) || rooms.has(id)) continue;
      activity.delete(id);
      for (const name of flags) flagWrites.delete(`${id}/${name}`);
    }
    latestData = data;
    view(state.activeId);
    render(data, rooms);
    if (rebuild || changed.length > 20 || (changed.length && $('inboxFilter').value !== 'all') ||
        (changed.length && !$('workspacesTree')?.childElementCount))
      renderConversationLists();
    else for (const id of changed) updateSidebarActivity(id);
  }
  function schedule() {
    clearTimeout(timer);
    timer = setTimeout(() => refresh().catch(() => {}),100);
  }
  function start() {
    stream = new EventSource('/api/inbox/events');
    stream.onmessage = schedule;
    window.addEventListener('focus',schedule);
    document.addEventListener('visibilitychange', () => { if (!document.hidden) schedule(); });
    window.addEventListener('pagehide',remember);
    schedule();
  }
  $('inboxFilter').onchange = renderConversationLists;
  $('returnReading').onclick = () => {
    if (back) jumpToSearchHit(back.id,back.message);
    $('returnReading').hidden = true;
    back = null;
  };
  $('btnInbox').onclick = async () => {
    $('modalInbox').hidden = false;
    if (latestData) render(latestData, roomIndex());
    else if (!$('inboxList').childElementCount) $('inboxList').textContent = '加载中…';
    try { await refresh(); }
    catch (error) { if (!error.reported) showToast(error.message, 'error'); }
  };
  async function handleAction(event) {
    const button = event.target.closest('button');
    if (!button || button.disabled) return;
    const {openRoom,parentRoom,approve,deny,acceptTask} = button.dataset;
    try {
      if (openRoom || parentRoom) {
        $('modalInbox').hidden = true;
        await selectConversation(openRoom || parentRoom);
        if (parentRoom) openWorkbenchTool('tasks');
        return;
      }
      const key = actionKey(button.dataset);
      if (!key || resolving.has(key)) return;
      resolving.add(key);
      updateActionButtons();
      try {
        if (acceptTask) await api(`/api/tasks/${acceptTask}/step?accept=true`,{method:'POST'});
        else await api(`/api/approvals/${approve || deny}/resolve`,{method:'POST',body:JSON.stringify({approved:!!approve})});
        showToast(acceptTask ? '已验收' : '审批已处理');
        // A successful POST is authoritative even when the follow-up read fails.
        if (acceptTask) {
          const task = latestData?.activity.find(item => item.taskId === acceptTask);
          if (task) task.review = false;
        } else if (latestData) {
          latestData.approvals = latestData.approvals.filter(item => item.id !== (approve || deny));
        }
      } catch (error) {
        if (!error.reported) showToast(error.message, 'error');
      }
      try { await refresh(); }
      finally {
        resolving.delete(key);
        updateActionButtons();
      }
    } catch (error) { if (!error.reported) showToast(error.message, 'error'); }
  }
  $('inboxList').onclick = handleAction;
  return {start, remember, filter, view, beforeSearch, actions, toggle, badge, handleAction};
}
