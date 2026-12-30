"""Isolated regression tests for workspace, review and inbox async state."""
from pathlib import Path
from playwright.sync_api import sync_playwright

WEB = Path(__file__).resolve().parents[2] / "src/AgentCollab.Server/wwwroot"

HTML = """<!doctype html><html><body>
<textarea id="heroInput"></textarea><textarea id="composerInput"></textarea>
<select id="projectAgent"></select><select id="projectModel"></select>
<select id="retryAgent"></select><select id="retryModel"></select>
<select id="handoffAgentSelect"></select><select id="handoffModel"></select>
<select id="roomPolicy"><option value="">follow</option><option value="safe">safe</option><option value="auto">auto</option></select>
<select id="projectPolicy"><option value=""></option><option value="safe">safe</option><option value="auto">auto</option></select>
<input type="checkbox" id="keepDrafts"><input type="checkbox" id="handoffWorktree">
<div id="projectPath"></div><div id="roomPolicyRow"></div><div id="projectCapabilities"></div>
<div id="retryCapabilities"></div><div id="handoffCapabilities"></div>
<button id="saveProject"></button><button id="confirmRetry"></button><button id="btnConfirmHandoff"></button>
<div id="modalProject" hidden></div><div id="modalRetry" hidden></div><div id="modalHandoff" hidden></div>
<textarea id="handoffDigest"></textarea><textarea id="handoffInstructions"></textarea>
<div id="handoffChoices"></div><button id="handoffOlder"></button><span id="handoffCount"></span><pre id="handoffExcerpt"></pre>
<select id="reviewScope"><option value="local" selected>local</option></select>
<select id="reviewRecipient"></select><button id="reviewBatch"></button><div id="reviewNotes"></div>
<div id="reviewFile"></div><div id="gitDiffBox"></div><form id="reviewForm" hidden>
<label id="reviewLine"></label><textarea id="reviewText"></textarea></form>
<div id="gitFilesList"></div><div id="gitMergeBar" hidden></div><div id="gitStatusBox"></div>
<button id="reviewUndo" hidden></button><div id="gitBranchBadge"></div><button id="btnMergeWorktree"></button>
<select id="inboxFilter"><option value="all" selected>all</option><option value="pinned">pinned</option></select>
<button id="returnReading" hidden></button><button id="btnInbox"></button>
<div id="modalInbox" hidden></div><div id="inboxList"></div><div id="timeline"></div><div id="workspacesTree"></div>
</body></html>"""


def open_page(browser):
    page = browser.new_page()
    page.set_default_timeout(5000)

    def route_handler(route):
        name = route.request.url.rsplit("/", 1)[-1]
        target = WEB / name
        if route.request.url == "http://chorus.test/":
            route.fulfill(content_type="text/html", body=HTML)
        elif route.request.url.startswith("http://chorus.test/") and target.parent == WEB and target.is_file():
            route.fulfill(content_type="text/javascript", body=target.read_text(encoding="utf-8"))
        else:
            route.abort()

    page.route("http://chorus.test/**", route_handler)
    page.goto("http://chorus.test/")
    return page


def test_workspace_drafts(page):
    page.evaluate(r"""async () => {
      const { initWorkspace } = await import('/workspace.js');
      window.puts = [];
      window.state = { activeId: null, draftRoom: { workspacePath: 'C:/ws', kind: 'direct', members: [{ agentId: 'a1' }] },
        detail: null, heroWorkspace: 'C:/ws', settings: { defaultWorkspace: 'C:/ws' }, agents: [] };
      const current = { text: '', files: [], attachments: [] };
      window.currentDraft = current;
      let release;
      const prefsGate = new Promise(r => { release = r; });
      const api = async (url, opts = {}) => {
        if (url === '/api/preferences') return prefsGate;
        if (url === '/api/preferences/draft') { puts.push(JSON.parse(opts.body)); return null; }
        if (url === '/api/preferences/project') return JSON.parse(opts.body);
        if (url.includes('/permission')) return {};
        return {};
      };
      const ws = initWorkspace({ state, $: id => document.getElementById(id), api, persistSettings: async () => {},
        escapeHtml: s => String(s ?? ''), showToast: () => {}, showConfirmDialog: async () => true,
        syncCustomSelect: () => {}, buildAgentModelOptionsHtml: () => ({ html: '' }), loadConversations: async () => {},
        selectConversation: async () => {}, renderHeroState: () => {}, renderAttachmentStrips: () => {},
        normalizeSessionDraft: d => d ? { text: d.text || '', files: d.files || [], attachments: d.attachments || [] } : null,
        composerInput: () => document.getElementById('composerInput'), composerDraft: () => current,
        updatePermissionPills: () => {} });
      window.ws = ws;
      const loading = ws.load();
      ws.saveDraft('C:/ws', 'draft:direct:a1', { text: 'typed early', files: [], attachments: [] });
      release({ projects: [{ workspacePath: 'C:/ws', keepDrafts: true, permission: '' }], rooms: {}, relays: {},
        drafts: [{ workspacePath: 'C:/ws', room: 'draft:direct:a1', content: '{"text":"stale"}' }] });
      await loading;
    }""")
    page.wait_for_timeout(300)
    puts = page.evaluate("window.puts")
    assert any(p["room"] == "draft:direct:a1" and "typed early" in p["content"] for p in puts), puts

    # A stale draft.composerRoom from switching agents must not restore another room's draft.
    page.evaluate(r"""(async () => {
      await ws.saveDraft('C:/ws', 'draft:direct:other', { text: 'other draft', files: [], attachments: [] }, true);
      const cur = window.currentDraft;
      cur.text = ''; cur.files = []; cur.attachments = [];
      document.getElementById('composerInput').value = '';
      ws.restore('draft:direct:other');
    })()""")
    assert page.input_value("#composerInput") == "typed early"

    # Disabling keepDrafts cancels a debounced write before its timer fires.
    page.evaluate(r"""(async () => {
      window.puts.length = 0;
      ws.saveDraft('C:/ws', 'draft:direct:a1', { text: 'should be cancelled', files: [], attachments: [] });
      ws.configure();
      document.getElementById('keepDrafts').checked = false;
      await document.getElementById('saveProject').onclick();
    })()""")
    page.wait_for_timeout(300)
    assert not any("should be cancelled" in p["content"] for p in page.evaluate("window.puts"))


def test_handoff_sessions(page):
    page.evaluate(r"""async () => {
      const { initWorkspace } = await import('/workspace.js');
      window.selected = [];
      window.reloaded = 0;
      window.posts = {};
      window.state = { activeId: 'A', draftRoom: null, detail: { conversation: { id: 'A', workspacePath: 'C:/ws' } },
        heroWorkspace: 'C:/ws', settings: { defaultWorkspace: 'C:/ws' },
        agents: [{ id: 'ag1', name: 'A1', installed: true, enabled: true }] };
      document.getElementById('handoffAgentSelect').innerHTML = '<option value="ag1">A1</option>';
      const api = (url, opts = {}) => {
        if (url.endsWith('/context?limit=50')) return Promise.resolve({ tasks: [], pins: [], changes: '', clearId: 0,
          first: { id: 1, content: 'first' }, hasOlder: false,
          messages: [{ id: 1, senderName: 'u', content: 'first', attachmentsJson: '[]' }] });
        if (opts.method === 'POST' && url.endsWith('/handoff'))
          return new Promise(resolve => { (window.posts[url] ||= []).push(resolve); });
        return Promise.resolve({});
      };
      window.ws = initWorkspace({ state, $: id => document.getElementById(id), api, persistSettings: async () => {},
        escapeHtml: s => String(s ?? ''), showToast: () => {}, showConfirmDialog: async () => true,
        syncCustomSelect: () => {}, buildAgentModelOptionsHtml: () => ({ html: '' }),
        loadConversations: async () => { window.reloaded++; }, selectConversation: async id => { window.selected.push(id); },
        renderHeroState: () => {}, renderAttachmentStrips: () => {}, normalizeSessionDraft: d => d,
        composerInput: () => document.getElementById('composerInput'),
        composerDraft: () => ({ text: '', files: [], attachments: [] }), updatePermissionPills: () => {} });
      await ws.handoff();
      document.getElementById('btnConfirmHandoff').click();
      window.posts['/api/conversations/A/handoff'][0]({ id: 'childA' });
    }""")
    page.wait_for_function("window.selected.includes('childA')")

    # Escape + room switch during POST must refresh the list without stealing navigation.
    page.evaluate(r"""(async () => {
      state.activeId = 'B';
      await ws.handoff();
      document.getElementById('btnConfirmHandoff').click();
      document.getElementById('modalHandoff').hidden = true;
      state.activeId = 'C';
      window.posts['/api/conversations/B/handoff'][0]({ id: 'childB' });
      await new Promise(r => setTimeout(r, 30));
    })()""")
    assert "childB" not in page.evaluate("window.selected")
    assert page.evaluate("window.reloaded") >= 2

    # Old submit finishing must not close a newer session's modal.
    page.evaluate(r"""(async () => {
      state.activeId = 'B';
      await ws.handoff();
      document.getElementById('btnConfirmHandoff').click();
      document.getElementById('modalHandoff').hidden = true;
      await ws.handoff();
      window.posts['/api/conversations/B/handoff'][1]({ id: 'childB-old' });
      await new Promise(r => setTimeout(r, 30));
    })()""")
    assert page.evaluate("document.getElementById('modalHandoff').hidden") is False
    assert "childB-old" not in page.evaluate("window.selected")


def test_review_races(page):
    page.evaluate(r"""async () => {
      const { initReview } = await import('/review.js');
      window.state = { activeId: 'A', detail: { members: [] } };
      window.failFiles = new Set();
      window.f1Gate = null;
      window.undoCalls = [];
      const api = (url, opts = {}) => {
        if (url.includes('/undo/')) { window.undoCalls.push(url); return Promise.resolve({}); }
        if (url.includes('listOnly=true')) {
          const offset = Number(new URL(url, location.href).searchParams.get('offset')) || 0;
          const files = offset === 0 ? [{ path: 'f0.js', status: 'M' }, { path: 'f1.js', status: 'M' }] : [{ path: 'f2.js', status: 'M' }];
          return Promise.resolve({ files, total: 3, canMergeToMain: true, targetBranch: 'main', branch: 'wt', recoveryToken: 'tok-A' });
        }
        if (url.includes('/diff?')) {
          const file = new URL(url, location.href).searchParams.get('file');
          if (window.failFiles.has(file)) return Promise.reject(new Error('file vanished'));
          const respond = () => ({ version: 'v1', files: [{ path: file, status: 'M', staging: 'unstaged',
            canRevert: false, diff: '@@ -1 +1 @@\n-a\n+b' }] });
          if (file === 'f1.js' && window.holdF1 && !window.f1Gate)
            return new Promise(r => { window.f1Gate = () => r(respond()); });
          return Promise.resolve(respond());
        }
        return Promise.resolve({});
      };
      window.rv = initReview({ state: window.state, $: id => document.getElementById(id), api,
        escapeHtml: s => String(s ?? ''), showToast: () => {}, showConfirmDialog: async () => false });
      await rv.load();
    }""")
    page.wait_for_selector('#gitDiffBox [data-row]')
    assert page.evaluate("rv.targetBranch()") == "main"

    # "Load more" keeps the user's current file selection instead of auto-clicking page 2's first row.
    page.evaluate(r"""(async () => {
      window.holdF1 = true;
      [...document.querySelectorAll('#gitFilesList [data-path]')].find(el => el.dataset.path === 'f1.js').click();
      document.querySelector('[data-more]').click();
      await new Promise(r => setTimeout(r, 20));
      window.f1Gate();
      await new Promise(r => setTimeout(r, 20));
    })()""")
    assert "f1.js" in page.inner_text("#reviewFile")

    # Note validation tolerates a failing file diff and still delivers notes to the composer.
    page.evaluate(r"""(async () => {
      [...document.querySelectorAll('#gitFilesList [data-path]')].find(el => el.dataset.path === 'f0.js').click();
      await new Promise(r => setTimeout(r, 20));
      document.querySelector('#gitDiffBox [data-row]').click();
      document.getElementById('reviewText').value = 'f0 comment';
      document.getElementById('reviewForm').dispatchEvent(new Event('submit', { cancelable: true }));
      window.failFiles.add('f0.js');
      document.getElementById('reviewBatch').click();
      await new Promise(r => setTimeout(r, 30));
    })()""")
    assert "f0 comment" in page.input_value("#composerInput")

    # Switching to another room or Home without loadGitDiff clears stale controls and never undoes a null room.
    page.evaluate(r"""(async () => {
      window.state.activeId = 'B';
      rv.selectRoom();
      window.state.activeId = null;
      rv.selectRoom();
      document.getElementById('reviewUndo').click();
      await new Promise(r => setTimeout(r, 20));
    })()""")
    assert page.evaluate("window.undoCalls") == []
    assert page.evaluate("rv.targetBranch()") == ""
    assert page.evaluate("document.getElementById('gitFilesList').childElementCount") == 0


def test_inbox_races(page):
    page.evaluate(r"""async () => {
      const { initInbox } = await import('/inbox.js');
      window.state = { activeId: null, isRunning: false,
        conversations: [{ conversation: { id: 'r1', title: 'One', workspacePath: 'C:/ws' }, running: false, members: [] }] };
      window.toasts = [];
      window.putCalls = [];
      window.putBehavior = [];
      window.inboxResponses = [];
      const api = (url, opts = {}) => {
        if (url.startsWith('/api/inbox/') && opts.method === 'PUT') {
          window.putCalls.push(url);
          const next = window.putBehavior.shift();
          return next ? next() : Promise.resolve({ ok: true });
        }
        if (url === '/api/inbox') {
          const next = window.inboxResponses.shift();
          return next ? next() : Promise.resolve({ activity: [{ id: 'r1', messageId: 5, pinned: 0, archived: 0, read: 0, position: 0, failed: false }],
            running: [], approvals: [] });
        }
        return Promise.resolve({});
      };
      window.EventSource = class { constructor() {} close() {} };
      window.inbox = initInbox({ state: window.state, $: id => document.getElementById(id), api,
        escapeHtml: s => String(s ?? ''), showToast: m => window.toasts.push(m), loadConversations: async () => {},
        renderConversationLists: () => {}, updateSidebarActivity: () => {},
        selectConversation: async () => {}, jumpToSearchHit: () => {}, openWorkbenchTool: () => {}, basename: s => s });
      document.getElementById('modalInbox').hidden = false;
      await document.getElementById('btnInbox').onclick();
    }""")
    # Failed optimistic flag save rolls back to stored state.
    page.evaluate(r"""(async () => {
      window.putBehavior.push(() => Promise.reject(new Error('offline')));
      inbox.toggle('r1', 'pinned');
      await new Promise(r => setTimeout(r, 30));
    })()""")
    assert page.evaluate("toasts.filter(t => t === '阅读状态保存失败').length") == 1
    assert "取消置顶" not in page.evaluate("inbox.actions('r1')")

    # Superseded failed write stays quiet when the newer toggle succeeds.
    page.evaluate(r"""(async () => {
      window.toasts.length = 0;
      let rejectFirst;
      window.putBehavior.push(() => new Promise((_, rej) => { rejectFirst = rej; }));
      window.putBehavior.push(() => Promise.resolve({ ok: true }));
      inbox.toggle('r1', 'pinned');
      inbox.toggle('r1', 'pinned');
      await new Promise(r => setTimeout(r, 10));
      rejectFirst(new Error('first failed'));
      await new Promise(r => setTimeout(r, 30));
    })()""")
    assert page.evaluate("toasts") == []
    assert "取消置顶" not in page.evaluate("inbox.actions('r1')")

    # Stale GET snapshot resolving after a completed PUT must not undo the newer flag.
    page.evaluate(r"""(async () => {
      let releaseGet;
      window.inboxResponses.push(() => new Promise(r => { releaseGet = r; }));
      const opening = document.getElementById('btnInbox').onclick();
      inbox.toggle('r1', 'pinned');
      await new Promise(r => setTimeout(r, 20));
      releaseGet({ activity: [{ id: 'r1', messageId: 5, pinned: 0, archived: 0, read: 0, position: 0 }], running: [], approvals: [] });
      await opening;
    })()""")
    assert "取消置顶" in page.evaluate("inbox.actions('r1')")

    # Background refresh skips hidden inbox DOM; clicking Inbox opens immediately.
    page.evaluate(r"""(async () => {
      document.getElementById('modalInbox').hidden = true;
      document.getElementById('inboxList').innerHTML = '<span id="sentinel">keep</span>';
      inbox.start();
      window.dispatchEvent(new Event('focus'));
      await new Promise(r => setTimeout(r, 220));
    })()""")
    assert page.evaluate("!!document.getElementById('sentinel')") is True
    page.evaluate(r"""window.inboxResponses.push(() => new Promise(r => { window.slowInboxRelease = r; }))""")
    page.evaluate("document.getElementById('btnInbox').click()")
    assert page.evaluate("document.getElementById('modalInbox').hidden") is False
    page.evaluate("""slowInboxRelease({ activity: [{ id: 'r1', messageId: 5, pinned: 1, archived: 0, read: 0, position: 0 }], running: [], approvals: [] })""")


def test_inbox_concurrency(page):
    # A completed modal action must stay disabled while its follow-up refresh is still running.
    page.evaluate(r"""async () => {
      const { initInbox } = await import('/inbox.js');
      window.state = { activeId: null, isRunning: false,
        conversations: [{ conversation: { id: 'r1', title: 'One', workspacePath: 'C:/ws' }, running: false, members: [] }] };
      window.resolvePosts = 0;
      window.pendingGets = [];
      const snapshot = approvals => ({ activity: [{ id: 'r1', messageId: 5, pinned: 0, archived: 0, read: 5, position: 0, failed: false }],
        running: [], approvals });
      const api = (url, opts = {}) => {
        if (opts.method === 'POST') {
          window.resolvePosts++;
          return new Promise(resolve => { window.completeApproval = resolve; });
        }
        if (window.resolvePosts) return new Promise(r => window.pendingGets.push(r));
        return Promise.resolve(snapshot([{ id: 'ap1', conversationId: 'r1', actionTitle: 'Allow' }]));
      };
      initInbox({ state, $: id => document.getElementById(id), api,
        escapeHtml: s => String(s ?? ''), showToast: () => {}, loadConversations: async () => {},
        renderConversationLists: () => {}, updateSidebarActivity: () => {},
        selectConversation: async () => {}, jumpToSearchHit: () => {}, openWorkbenchTool: () => {}, basename: s => s });
      modalInbox.hidden = false;
      await btnInbox.onclick();
      const list = document.getElementById('inboxList');
      const button = list.querySelector('[data-approve="ap1"]');
      const firstClick = list.onclick({ target: button });
      await Promise.resolve();
      window.buttonDisabledDuringRefresh = button.disabled && list.querySelector('[data-deny]').disabled;
      button.click();
      list.querySelector('[data-deny]').click();
      const reopen = btnInbox.onclick();
      list.querySelector('[data-approve]').click();
      completeApproval({ ok: true });
      await Promise.resolve();
      list.querySelector('[data-deny]')?.click();
      window.postsBeforeRelease = window.resolvePosts;
      for (const release of window.pendingGets.splice(0)) release(snapshot([]));
      await Promise.all([firstClick, reopen]);
    }""")
    assert page.evaluate("window.buttonDisabledDuringRefresh") is True
    assert page.evaluate("window.postsBeforeRelease") == 1
    assert page.locator('#inboxList [data-approve]').count() == 0

    # Leaving a room that gained unread messages while hidden must update its existing sidebar badge.
    page.goto("http://chorus.test/")
    page.evaluate(r"""async () => {
      const { initInbox } = await import('/inbox.js');
      window.fakeHidden = true;
      Object.defineProperty(document, 'hidden', { configurable: true, get: () => window.fakeHidden });
      window.state = { activeId: 'r1', isRunning: false,
        conversations: [{ conversation: { id: 'r1', title: 'One', workspacePath: 'C:/ws' }, running: false, members: [] },
          { conversation: { id: 'r2', title: 'Two', workspacePath: 'C:/ws' }, running: false, members: [] }] };
      const tree = document.getElementById('workspacesTree');
      tree.innerHTML = '<div data-conv-id="r1"><span class="conv-item-title-row"></span></div>' +
        '<div data-conv-id="r2"><span class="conv-item-title-row"></span></div>';
      const api = async url => url === '/api/inbox'
        ? { activity: [{ id: 'r1', messageId: 10, pinned: 0, archived: 0, read: 0, position: 0, failed: false },
            { id: 'r2', messageId: 1, pinned: 0, archived: 0, read: 1, position: 0, failed: false }], running: [], approvals: [] }
        : { ok: true };
      let inbox;
      const paintBadge = id => {
        const el = tree.querySelector(`[data-conv-id="${id}"] .conv-item-title-row`);
        el.innerHTML = inbox.badge(id);
      };
      inbox = initInbox({ state, $: id => document.getElementById(id), api,
        escapeHtml: s => String(s ?? ''), showToast: () => {}, loadConversations: async () => {},
        renderConversationLists: () => state.conversations.forEach(row => paintBadge(row.conversation.id)),
        updateSidebarActivity: id => paintBadge(id),
        selectConversation: async () => {}, jumpToSearchHit: () => {}, openWorkbenchTool: () => {}, basename: s => s });
      modalInbox.hidden = true;
      await btnInbox.onclick();
      modalInbox.hidden = true;
      window.fakeHidden = false;
      // Match app.js selection updates: new active row is repainted, old row only loses .active.
      state.activeId = 'r2';
      paintBadge('r2');
      await btnInbox.onclick();
      modalInbox.hidden = true;
    }""")
    assert "未读" in page.evaluate("document.querySelector('[data-conv-id=\"r1\"] .conv-item-title-row').textContent")


def main():
    tests = [test_workspace_drafts, test_handoff_sessions, test_review_races, test_inbox_races, test_inbox_concurrency]
    with sync_playwright() as pw:
        browser = pw.chromium.launch(channel="msedge", headless=True)
        try:
            for test in tests:
                page = open_page(browser)
                try:
                    test(page)
                    print(f"PASS {test.__name__}", flush=True)
                finally:
                    page.close()
        finally:
            browser.close()


if __name__ == "__main__":
    main()
