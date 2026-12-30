export function initReview({state, $, api, escapeHtml, showToast, showConfirmDialog}) {
  let revision = 0;
  let selected = 0;
  let branch = '';
  let line = null;
  let viewRoom = '';
  let viewMode = '';
  const noteChecks = new Map();
  const scope = $('reviewScope');
  const recipient = $('reviewRecipient');
  const notes = new Map();
  const read = new Set();
  const root = id => `/api/conversations/${id}/git`;
  let recoveryToken;
  const fileDiff = (id,path,mode) => api(`${root(id)}/diff?scope=${mode}&file=${encodeURIComponent(path)}`);

  function renderNotes() {
    const list = notes.get(state.activeId) || [];
    const members = state.detail?.members || [];
    recipient.hidden = !list.length || members.length < 2;
    if (!recipient.hidden) {
      const previous = recipient.dataset.room === state.activeId ? recipient.value : '';
      recipient.dataset.room = state.activeId;
      recipient.replaceChildren(new Option('按会话规则派发', ''));
      for (const member of members) {
        if (member.effectiveHandle) recipient.add(new Option(member.effectiveName, member.effectiveHandle));
      }
      if ([...recipient.options].some(option => option.value === previous)) recipient.value = previous;
    }
    $('reviewBatch').hidden = !list.length;
    $('reviewBatch').textContent = `${list.length} 条审查意见`;
    $('reviewNotes').innerHTML = list.map((item,i) => `<div>${escapeHtml(item.path)}:${item.row} ${item.stale ? '（行号已过期）' : ''} · ${escapeHtml(item.text)} <button type="button" class="msg-mini-btn" data-remove-note="${i}">移除</button></div>`).join('');
  }

  async function validateNotes(id) {
    const list = notes.get(id) || [];
    const ticket = (noteChecks.get(id) || 0) + 1;
    noteChecks.set(id, ticket);
    const noteKey = item => JSON.stringify([item.mode, item.path]);
    const versions = new Map();
    for (const item of list) {
      const key = noteKey(item);
      if (!versions.has(key)) versions.set(key, fileDiff(id, item.path, item.mode).catch(() => null));
    }
    const resolved = new Map();
    await Promise.all([...versions].map(async ([key, promise]) => resolved.set(key, await promise)));
    if (noteChecks.get(id) !== ticket) return;
    const currentList = notes.get(id) || [];
    for (const item of currentList) {
      if (list.includes(item)) {
        const current = resolved.get(noteKey(item));
        item.stale = !current?.files?.length || current.version !== item.version;
      }
    }
    if (state.activeId === id) renderNotes();
  }

  function showPatch(file, version, mode) {
    const id = state.activeId;
    const path = file.path;
    const readKey = JSON.stringify([id,mode,path,version]);
    const staging = {new:'未跟踪', staged:'已暂存', unstaged:'未暂存', mixed:'同时含暂存和未暂存改动'}[file.staging];
    const action = file.status === '??' ? '删除新文件' : '放弃本地修改';
    $('reviewFile').innerHTML = `<label><input type="checkbox" ${read.has(readKey) ? 'checked' : ''}> 已读</label><span>${escapeHtml(path)}${staging ? ' · ' + staging : ''}</span>` +
      (file.canRevert && mode === 'local' ? `<button class="btn btn-danger btn-xs" type="button">${action}</button>` : '');
    $('reviewFile').querySelector('input').onchange = event => {
      if (event.target.checked) read.add(readKey); else read.delete(readKey);
      const row = [...$('gitFilesList').querySelectorAll('[data-path]')].find(el => el.dataset.path === path);
      if (row) row.classList.toggle('review-read',event.target.checked);
    };
    const discard = $('reviewFile').querySelector('button');
    if (discard) discard.onclick = async () => {
      const ok = await showConfirmDialog({title:action, message:path, detail:`${staging || '本地改动'}。${file.status === '??' ? '文件将从磁盘删除。' : '暂存区和工作区都会恢复到 HEAD。'}操作前会保存可恢复副本。`,confirmText:action,danger:true});
      if (!ok || id !== state.activeId || viewRoom !== id) return;
      discard.disabled = true;
      try {
        await api(`${root(id)}/revert-file`, {method:'POST', body:JSON.stringify({filePath:path,version})});
        if (id === state.activeId && viewRoom === id) await load();
      } catch (error) { if (!error.reported) showToast(error.message, 'error'); }
      finally { discard.disabled = false; }
    };
    let before = 1, after = 1;
    $('gitDiffBox').innerHTML = file.diff.split('\n').map(text => {
      const hunk = /^@@ -(\d+)(?:,\d+)? \+(\d+)/.exec(text);
      if (hunk) { before = Number(hunk[1]); after = Number(hunk[2]); }
      const header = hunk || /^(?:\+\+\+ |--- |diff |index |…)/.test(text);
      if (header || !text) return `<div class="diff-hunk">${escapeHtml(text)}</div>`;
      const del = text.startsWith('-'), add = text.startsWith('+');
      const row = del ? `旧${before}` : String(after);
      if (!del) after++;
      if (!add) before++;
      return `<button type="button" data-row="${row}" class="review-row ${add ? 'diff-add' : del ? 'diff-del' : ''}" title="添加行评">${row}  ${escapeHtml(text)}</button>`;
    }).join('') || '没有可预览的文本差异';
    $('gitDiffBox').onclick = event => {
      const row = event.target.closest('[data-row]')?.dataset.row;
      if (!row || id !== state.activeId || viewRoom !== id) return;
      line = {id, path, version, row, mode};
      $('reviewLine').textContent = `${path}:${row}`;
      $('reviewForm').hidden = false;
      $('reviewText').focus();
    };
  }

  function clearPanel(statusText = '') {
    selected++;
    branch = '';
    line = null;
    recoveryToken = null;
    $('gitFilesList').replaceChildren();
    $('gitDiffBox').replaceChildren();
    $('reviewFile').replaceChildren();
    $('reviewForm').hidden = true;
    $('gitMergeBar').hidden = true;
    $('gitStatusBox').textContent = statusText;
    $('reviewUndo').hidden = true;
    $('reviewUndo').disabled = false;
    renderNotes();
  }

  function selectRoom() {
    const current = state.activeId || '';
    if (viewRoom === current) return;
    viewRoom = current;
    viewMode = scope.value;
    revision++;
    clearPanel();
  }

  async function load(offset = 0) {
    const id = state.activeId || '';
    const mode = scope.value;
    if (offset && (viewRoom !== id || viewMode !== mode)) offset = 0;
    const request = ++revision;
    const host = $('gitFilesList');
    if (!offset) {
      viewRoom = id;
      viewMode = mode;
      clearPanel(id ? '加载中…' : '请先选择会话');
    }
    if (!id) return;
    let data;
    try { data = await api(`${root(id)}/diff?scope=${mode}&offset=${offset}&listOnly=true`); }
    catch (error) {
      if (request === revision && viewRoom === id) {
        if (offset) { const more = host.querySelector('[data-more]'); if (more) more.disabled = false; }
        else $('gitStatusBox').textContent = error.message || '加载失败';
        if (!error.reported) showToast(error.message, 'error');
      }
      return;
    }
    if (request !== revision || state.activeId !== id || viewRoom !== id || viewMode !== mode) return;
    if (!offset) {
      recoveryToken = data.recoveryToken;
      $('reviewUndo').hidden = !recoveryToken;
    }
    branch = data.targetBranch;
    $('gitMergeBar').hidden = !data.canMergeToMain || !branch;
    if (branch) $('btnMergeWorktree').textContent = `合并到 ${branch} 并清理工作树`;
    $('gitBranchBadge').textContent = data.branch || '-';
    const files = data.files || [];
    const count = offset + files.length;
    $('gitStatusBox').textContent = data.error || (data.total ? `已加载 ${count} / ${data.total}` : '暂无改动');
    host.querySelector('[data-more]')?.remove();
    for (const file of files) {
      const row = document.createElement('button');
      row.className = 'git-file-row review-row';
      row.type = 'button';
      row.dataset.path = file.path;
      row.textContent = `${file.status} · ${file.path}`;
      row.onclick = async () => {
        const ticket = ++selected;
        let diff;
        try { diff = await fileDiff(id,file.path,mode); }
        catch (error) {
          if (ticket === selected && viewRoom === id && !error.reported) showToast(error.message, 'error');
          return;
        }
        if (ticket !== selected || id !== state.activeId || viewRoom !== id || scope.value !== mode || !row.isConnected) return;
        if (!diff.files?.length) return load();
        $('reviewForm').hidden = true;
        row.classList.toggle('review-read',read.has(JSON.stringify([id,mode,file.path,diff.version])));
        showPatch(diff.files[0],diff.version,mode);
      };
      host.append(row);
    }
    if (count < data.total) {
      const more = document.createElement('button');
      more.className = 'btn btn-ghost btn-xs';
      more.dataset.more = 'true';
      more.textContent = `加载剩余 ${data.total-count} 个文件`;
      more.onclick = () => { more.disabled = true; load(count); };
      host.append(more);
    }
    if (!offset && files.length) host.querySelector('[data-path]')?.click();
    await validateNotes(id);
  }
  scope.onchange = () => load();
  $('reviewForm').onsubmit = event => {
    event.preventDefault();
    const text = $('reviewText').value.trim();
    if (!text || line?.id !== state.activeId) return;
    const list = notes.get(line.id) || [];
    list.push({...line,text});
    notes.set(line.id,list);
    $('reviewText').value = '';
    $('reviewForm').hidden = true;
    renderNotes();
  };
  $('reviewNotes').onclick = e => {
    const index = e.target.closest('[data-remove-note]')?.dataset.removeNote;
    const list = notes.get(state.activeId);
    if (index !== undefined && list?.[Number(index)]) { list.splice(Number(index),1); renderNotes(); }
  };
  $('reviewUndo').onclick = async () => {
    const id = state.activeId;
    const token = recoveryToken;
    if (!id || id !== viewRoom || !token || $('reviewUndo').disabled) return;
    $('reviewUndo').disabled = true;
    try {
      await api(`${root(id)}/undo/${token}`, {method:'POST'});
      if (state.activeId === id && viewRoom === id) await load();
      if (state.activeId === id) showToast('已恢复工作区和暂存区');
    } catch (error) { if (!error.reported) showToast(error.message, 'error'); }
    finally { if (viewRoom === id) $('reviewUndo').disabled = false; }
  };
  $('reviewBatch').onclick = async () => {
    const id = state.activeId;
    if (!id || id !== viewRoom) return;
    await validateNotes(id);
    if (id !== state.activeId) return;
    const list = notes.get(id) || [];
    if (!list.length) return;
    const input = $('composerInput');
    const body = list.map(item => `- ${item.path}:${item.row}${item.stale ? '（行号已过期）' : ''} ${item.text}`).join('\n');
    const mention = !recipient.hidden && recipient.value ? `@${recipient.value} ` : '';
    input.value = [input.value,`${mention}${list.length} 条审查意见\n${body}`].filter(Boolean).join('\n');
    input.dispatchEvent(new Event('input',{bubbles:true}));
    notes.delete(id);
    renderNotes();
    input.focus();
  };
  function recipientFor(text) {
    const handle = /^@(\S+) \d+ 条审查意见$/m.exec(text)?.[1];
    if (handle) return state.detail?.members.find(member => member.effectiveHandle === handle)?.id;
  }
  return {selectRoom, load, targetBranch: () => viewRoom === (state.activeId || '') && viewMode === scope.value ? branch : '', recipientFor};
}
