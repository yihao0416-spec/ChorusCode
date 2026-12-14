export function initInbox({state, $, api, escapeHtml, showToast, loadConversations, renderConversationLists,
  selectConversation, jumpToSearchHit, openWorkbenchTool, basename}) {
  const activity = new Map();
  const pending = new Map();
  const flag = (id,name) => pending.get(`${id}/${name}`)?.value ?? activity.get(id)?.[name] ?? 0;
  function saveFlag(id, name, value) {
    const key = `${id}/${name}`;
    if (flag(id,name) === value) return;
    const previous = pending.get(key)?.write || Promise.resolve();
    const entry = {value};
    pending.set(key,entry);
    entry.write = previous.then(() => api(`/api/inbox/${key}?value=${value}`,{method:'PUT',keepalive:true}))
      .then(() => {
        const item = activity.get(id);
        if (item) item[name] = value;
      }).catch(() => showToast('阅读状态保存失败','error')).finally(() => {
        if (pending.get(key) === entry) pending.delete(key);
      });
  }
  const unread = id => state.activeId !== id && (activity.get(id)?.messageId || 0) > Number(flag(id,'read'));
  let timer;
  let seq = 0;
  let back = null;
  let stream;
  const room = id => state.conversations.find(item => item.conversation.id === id)?.conversation;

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
  function render(data) {
    const failures = data.activity.filter(x => x.failed);
    const reviews = data.activity.filter(x => x.review);
    const counts = [['待审批',data.approvals.length],['失败',failures.length],['待验收',reviews.length]];
    $('btnInbox').textContent = counts.filter(([,n]) => n).map(([label,n]) => `${label} ${n}`).join(' · ') || '待办 0';
    const row = (item,kind,actions) => {
      const id = item.conversationId || item.id;
      const c = room(id);
      const parent = room(activity.get(id)?.parentId);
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
  }
  async function refresh() {
    const ticket = ++seq;
    const data = await api('/api/inbox');
    if (ticket !== seq) return;
    if (data.activity.some(item => !room(item.id))) await loadConversations();
    if (ticket !== seq) return;
    activity.clear();
    for (const item of data.activity) activity.set(item.id,item);
    const running = new Set(data.running);
    for (const item of state.conversations) item.running = running.has(item.conversation.id);
    if (state.activeId && !document.hidden) view(state.activeId);
    render(data);
    renderConversationLists();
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
  $('btnInbox').onclick = async () => { await refresh(); $('modalInbox').hidden = false; };
  $('inboxList').onclick = async event => {
    const button = event.target.closest('button');
    if (!button) return;
    const {openRoom,parentRoom,approve,deny,acceptTask} = button.dataset;
    if (openRoom || parentRoom) {
      $('modalInbox').hidden = true;
      await selectConversation(openRoom || parentRoom);
      if (parentRoom) openWorkbenchTool('tasks');
      return;
    }
    button.disabled = true;
    try {
      if (acceptTask) await api(`/api/tasks/${acceptTask}/step?accept=true`,{method:'POST'});
      else await api(`/api/approvals/${approve || deny}/resolve`,{method:'POST',body:JSON.stringify({approved:!!approve})});
      showToast(acceptTask ? '已验收' : '审批已处理');
    } finally { button.disabled = false; await refresh(); }
  };
  return {start, remember, filter, view, beforeSearch, actions, toggle, badge};
}
