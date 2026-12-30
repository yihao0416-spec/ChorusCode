"""Verify timeline windowing, reconnects and late events with the real app module."""
from playwright.sync_api import sync_playwright
from model_providers import install_fixture


def verify_timeline(page):
    install_fixture(page)
    page.route('**/api/inbox/**', lambda route: route.fulfill(json={}))
    page.evaluate("""async () => {
      window.EventSource = class extends EventTarget { close() {} };
      window.api = async () => ({});
      window.emit = (type, payload) => state.eventSource.dispatchEvent(
        new MessageEvent(type, {data: JSON.stringify(payload)}));
      window.reply = id => ({id, senderType:'agent', senderAgentId:'codex', senderMemberId:'m',
        senderName:'Codex', conversationId:'room', content:'answer '+id, status:'completed'});
      const room = {conversation:{id:'room',kind:'direct',title:'测试',workspacePath:'C:/fixture'},
        members:[{id:'m',agentId:'codex',agentName:'Codex',agentHandle:'codex'}],
        messages:Array.from({length:50}, (_,i)=>reply(i+1)), tasks:[], checkpoints:[{id:'cp',messageId:1}],
        pendingApprovals:[], running:true};
      await selectConversation('room',false,structuredClone(room));
      const timeline = $('timeline');
      window.card = id => timeline.querySelector('[data-msg-id="'+id+'"]');
      window.anchor = card(25);
      timeline.scrollTop = timeline.scrollHeight * .42;
      window.y = anchor.getBoundingClientRect().top;
      emit('sync',room);
    }""")
    assert page.evaluate('anchor === card(25)')
    page.evaluate("""() => {
      emit('queue_updated', {items:[{id:'a', content:'before', recovered:true}, {id:'b', content:'after'}]});
    }""")
    assert page.locator('.queued-item-text').all_text_contents() == ['已暂停 · before', 'after']
    page.evaluate("emit('queue_updated',{items:[{id:'bad',unreadable:true,recovered:true,content:'无法读取'}]})")
    assert page.locator('.queued-item-actions button').count() == 1
    assert page.locator('[data-queue-delete="bad"]').count() == 1
    page.evaluate("emit('queue_updated',{items:[]})")
    # A reply to our PATCH can arrive after a later edit from another window.
    assert page.evaluate("""async () => {
      const originalApi = window.api;
      const member = state.detail.members[0];
      const first = [{...member, modelOverride:'first'}];
      const latest = [{...member, modelOverride:'latest'}];
      let finish;
      window.api = async (path, opts) => {
        if (opts?.method === 'PATCH') return new Promise(resolve => {finish = resolve});
        if (path === '/api/conversations/room') return {...state.detail, members:latest};
        return [];
      };
      const selector = $('directChatModelSelect');
      selector.add(new Option('first', 'first', true, true));
      const write = selector.onchange();
      emit('members_changed', {members:first});
      emit('members_changed', {members:latest});
      finish(first);
      await write;
      window.api = originalApi;
      return state.detail.members[0].modelOverride;
    }""") == 'latest'
    page.evaluate("""() => {
      state.conversations = [state.detail, {...state.detail, conversation: {...state.detail.conversation,
        id: 'sibling', title: 'other', workspacePath: 'C:/elsewhere'}, running:false}];
      renderConversationLists();
      window.sibling = document.querySelector('[data-conv-id="sibling"]');
      sibling.querySelector('.conv-item-main').focus();
      emit('room_status',{running:false});
    }""")
    assert page.evaluate("sibling.isConnected && sibling.contains(document.activeElement)")
    assert not page.locator("#workspacesTree .ws-running-dot").count()
    page.evaluate("emit('room_status',{running:true})")
    assert page.locator('#workspacesTree .ws-running-dot').count() == 1
    assert page.locator('#workspacesTree [data-conv-id="room"] .conv-running-tag').count() == 1
    page.evaluate("""() => {
      const body = anchor.querySelector('.msg-body');
      body.insertAdjacentHTML('beforeend', '<details open><summary>code</summary>long text</details>');
      window.pin = anchor.querySelector('[data-pin-context]');
      pin.focus({preventScroll:true});
      const sync = structuredClone(state.detail);
      sync.pins = [25];
      sync.checkpoints.push({id:'extra', messageId:25});
      emit('sync',sync);
    }""")
    assert page.evaluate("anchor === card(25) && anchor.querySelector('details').open")
    assert page.evaluate("document.activeElement === anchor.querySelector('[data-pin-context]')")
    assert page.evaluate("anchor.querySelector('[data-pin-context]').textContent==='取消固定' && !!anchor.querySelector('[data-restore-cp]')")
    page.evaluate("emit('message_completed',reply(51))")
    assert page.evaluate('anchor === card(25) && Math.abs(anchor.getBoundingClientRect().top - y) < 2')
    assert page.evaluate('!card(1) && !!card(51) && state.detail.hasOlder')
    assert page.evaluate('state.detail.checkpoints.map(c=>c.id)') == ['extra']
    page.evaluate("""() => {
      emit('message_completed',reply(1));
      emit('message_completed',reply(53));
      emit('message_completed',reply(52));
    }""")
    assert page.evaluate('state.detail.messages.map(m=>m.id)') == list(range(4, 54))
    assert page.locator('#timeline [data-msg-id]').evaluate_all('els=>els.map(e=>Number(e.dataset.msgId))') == list(range(4, 54))
    assert page.locator('#timeline [data-history=before]').count() == 1
    page.evaluate("""() => {
      const tl=$('timeline');
      tl.scrollTop=tl.scrollHeight;
      emit('message_completed',{...reply(54),status:'error'});
      emit('message_started',{...reply(55),status:'streaming',content:''});
      emit('text_delta',{messageId:55,delta:'partial'});
      emit('message_completed',reply(55));
      emit('text_delta',{messageId:55,delta:'late'});
    }""")
    assert page.evaluate("!card(54).querySelector('[data-retry-msg]') && state.detail.messages.at(-1).content==='answer 55'")
    assert page.evaluate("((tl)=>tl.scrollHeight-tl.clientHeight-tl.scrollTop<2)($('timeline'))")
    page.evaluate("""() => {
      window.anchor = card(25);
      const sync = structuredClone(state.detail);
      sync.messages.at(-1).content = 'new text';
      emit('sync',sync);
    }""")
    assert page.evaluate("card(55).textContent.includes('new text') && anchor === card(25)")
    page.evaluate("""async () => {
      emit('message_deleted', {messageId:55});
      emit('message_completed', reply(55));
      emit('message_started', {...reply(56),status:'streaming',content:''});
      const partial = structuredClone(state.detail);
      partial.messages.at(-1).content = 'snapshot ';
      emit('sync', partial);
      const stale = structuredClone(state.detail);
      let resolve;
      window.api = () => new Promise(done => { resolve = done; });
      const refresh = refreshActiveConversation();
      emit('text_delta', {messageId:56,delta:'newer than GET'});
      emit('sync', structuredClone(state.detail));
      resolve(stale);
      await refresh;
    }""")
    assert page.evaluate("anchor === card(25) && !card(55) && state.detail.messages.at(-1).content==='snapshot newer than GET'")
    page.wait_for_function("card(56).textContent.includes('snapshot newer than GET')", timeout=2500)
    page.evaluate("""async () => {
      state.detail.hasNewer = true;
      const stale = structuredClone(state.detail);
      let resolve;
      window.api = () => new Promise(done => { resolve = done; });
      const history = loadMessagePage('before', 55);
      emit('history_restored', {messageId:12});
      emit('sync', {...stale, messages:[reply(12),reply(57)], hasNewer:false, running:false});
      resolve(stale);
      await history;
    }""")
    assert page.evaluate("state.detail.messages.map(m=>m.id)") == [12, 57]
    assert page.evaluate("!card(56) && !!card(57) && !state.isRunning")
    page.evaluate("""async () => {
      window.api = async () => ({});
      const members = ['first','second'].map(id => ({
        id, agentId:'codex', agentName:'Codex', agentHandle:'codex', memberHandle:id, displayName:id
      }));
      const room = { ...state.detail, members, messages:[], running:true,
        conversation:{...state.detail.conversation, id:'group', kind:'group', groupMode:'mention'} };
      await selectConversation('group',false,room);
      emit('message_started', {...reply(60),conversationId:'group',senderMemberId:'second',status:'streaming'});
    }""")
    assert page.locator('#groupBannerRoster .avatar-shell.is-active').count() == 1
    assert page.locator('[data-roster-member-id="second"] .is-active').count() == 1
    page.evaluate("emit('members_changed', {members:state.detail.members.slice(1)})")
    assert '1 位角色' in page.inner_text('#groupBannerMeta')
    page.evaluate("""() => {
      const error = {...reply(60),conversationId:'group',status:'error'};
      emit('message_completed', {...error,senderMemberId:'second'});
      emit('message_completed', {...error,id:61,senderMemberId:'first'});
    }""")
    assert page.locator('#message-60 [data-retry-alternate]').count() == 1
    assert not page.locator('#message-61 [data-retry-alternate], #message-61 [data-agent-switch-open]').count()
    page.evaluate("""async () => {
      const next = {...state.detail, messages:[], running:false,
        conversation:{...state.detail.conversation, id:'other',workspacePath:'C:/other'}};
      state.conversations = [state.detail, next];
      renderConversationLists();
      window.nextRow = document.querySelector('[data-conv-id="other"]');
      nextRow.querySelector('.conv-item-main').focus();
      await selectConversation('other', true, next);
    }""")
    assert page.evaluate("nextRow.isConnected && nextRow.contains(document.activeElement)")
    assert page.locator('#workspacesTree .conv-item.active').get_attribute('data-conv-id') == 'other'
    assert page.locator('#workspacesTree .is-current-ws').get_attribute('data-ws-group') == 'C:/other'
    assert page.locator('[data-conv-id="group"] [data-inbox-flag="position"]').count() == 1
    page.evaluate("emit('conversation_changed', {conversation:{...state.detail.conversation, title:'新标题'}})")
    assert page.inner_text('#convTitle') == '新标题'


def verify_inbox_refresh(page):
    install_fixture(page)
    feed = dict(activity=[dict(id='first', messageId=1), dict(id='second', messageId=2)],
                approvals=[], running=[])
    page.route('**/api/inbox', lambda route: route.fulfill(json=feed))
    page.evaluate("""async () => {
      state.conversations = ['first', 'second'].map(id => ({
        conversation: { id, title:id, workspacePath:'C:/project', kind:'direct' },
        members:[], running:false
      }));
      renderConversationLists();
      await $('btnInbox').onclick();
      window.firstRow = document.querySelector('[data-conv-id="first"]');
      await $('btnInbox').onclick();
    }""")
    assert page.evaluate('firstRow.isConnected')
    feed['running'].append('second')
    page.evaluate("$('btnInbox').onclick()")
    assert page.evaluate("firstRow.isConnected && firstRow.innerText.includes('未读')")
    assert page.locator('[data-conv-id="second"] .conv-running-tag').count() == 1
    feed['activity'][0]['archived'] = 1
    page.evaluate("$('btnInbox').onclick()")
    assert page.locator('[data-conv-id="first"]').count() == 0


def verify_search(page):
    install_fixture(page)
    page.evaluate("""() => {
      bindModalFocus();
      window.searchRequests = [];
      window.api = (path, options) => {
        if (!path.startsWith('/api/search?')) return Promise.resolve({});
        return new Promise(resolve => searchRequests.push({path, resolve, signal: options?.signal}));
      };
      $('btnGlobalSearch').click();
      $('globalSearchInput').value = 'target';
      for (let i=0; i<4; i++) $('btnRunGlobalSearch').click();
    }""")
    assert page.evaluate('searchRequests.length') == 1
    page.evaluate("""() => {
      for (const role of ['a','ab','abc']) {
        $('searchRole').value = role;
        $('searchRole').dispatchEvent(new Event('input'));
      }
    }""")
    page.wait_for_function('searchRequests.length >= 2', timeout=2000)
    assert page.evaluate('searchRequests.length === 2 && searchRequests[0].signal.aborted')
    assert 'role=abc' in page.evaluate('searchRequests[1].path')
    page.evaluate("""() => {
      searchRequests[1].resolve([{conversationId:'c',messageId:3,snippet:'current'}]);
      searchRequests[0].resolve([]);
    }""")
    assert 'current' in page.inner_text('#globalSearchResults')
    page.evaluate("""() => {
      const role = $('searchRole');
      role.value = '实现';
      role.dispatchEvent(new InputEvent('input', {isComposing:true}));
      role.dispatchEvent(new CompositionEvent('compositionend'));
    }""")
    page.wait_for_function('searchRequests.length === 3', timeout=2000)
    assert page.evaluate("new URLSearchParams(searchRequests.at(-1).path.split('?')[1]).get('role')") == '实现'
    page.keyboard.press('Escape')
    assert page.evaluate('searchRequests.at(-1).signal.aborted')


def verify_handoff(page):
    install_fixture(page)
    page.evaluate("""() => {
      state.activeId = 'room';
      renderAgentSelects();
      const entry = id => ({id, senderName:'User', content:'item-' + id, attachmentsJson:'[]'});
      window.fetch = async (url, options) => {
        if (url.endsWith('/handoff')) {
          window.sent = JSON.parse(options.body);
          return Response.json({error:'test stop'}, {status:409});
        }
        if (url.endsWith('limit=50&before=51')) return Response.json({
          clearId:12, hasOlder:false, messages:[{...entry(13), attachmentsJson: JSON.stringify([{id:'file-1', fileName:'old.txt'}])}]
        });
        if (url.endsWith('/context?limit=50')) return Response.json({
          clearId:12, first:entry(13), pins:['pinned'], tasks:[], hasOlder:true, messages:[entry(51),entry(52)]
        });
        throw Error(url);
      };
      $('btnHandoff').click();
    }""")
    page.wait_for_selector('#handoffCount', timeout=3000)
    assert 'item-13' in page.input_value('#handoffDigest') and 'pinned' in page.input_value('#handoffDigest')
    page.click('#handoffCount')
    page.uncheck('[data-handoff-message="51"]')
    page.click('#handoffOlder')
    page.check('[data-handoff-file="file-1"]')
    assert not page.is_visible('#handoffOlder')
    assert not page.is_checked('[data-handoff-message="13"]')
    assert page.inner_text('#handoffExcerpt') == '[User] item-52'
    page.click('#btnConfirmHandoff')
    page.wait_for_function('!!window.sent', timeout=3000)
    assert page.evaluate('sent.attachmentIds') == ['file-1']
    assert page.evaluate('sent.clearId') == 12
    assert 'item-52' in page.evaluate('sent.summary') and 'item-51' not in page.evaluate('sent.summary')


def verify_streamed_markdown(page):
    install_fixture(page)
    page.evaluate(r"""async () => {
      window.EventSource = class extends EventTarget { close() {} };
      window.api = async () => ({});
      const emit = (type, payload) => state.eventSource.dispatchEvent(
        new MessageEvent(type, {data: JSON.stringify(payload)}));
      const msg = {id: 20, conversationId: 'room', senderType:'agent', senderAgentId:'codex',
        senderMemberId:'m', senderName:'Codex', status:'streaming', content:''};
      const room = {conversation:{id:'room',kind:'direct',title:'test',workspacePath:'C:/fixture'},
        members:[{id:'m',agentId:'codex',agentName:'Codex',agentHandle:'codex'}],
        messages:[msg], tasks:[], checkpoints:[], pendingApprovals:[], running:true};
      await selectConversation('room',false,room);
      window.stream = async delta => {
        emit('text_delta', {messageId:20, delta});
        await new Promise(resolve => requestAnimationFrame(resolve));
      };
      const body = () => document.querySelector('#message-20 .msg-body');
      for (const delta of ['## 标题\n\n', '- 列表\r\n', '- 第二项\n\n', '```js\n', 'let x = 1;\n',
                           '```\n\n', '查看 `src/file.cs`\n', '> 引用\n', '**加粗\n', '文本**\n']) {
        await stream(delta);
        const complete = document.createElement('div');
        complete.innerHTML = renderMessageCard(state.detail.messages[0]);
        if (body().innerHTML !== complete.querySelector('.msg-body').innerHTML)
          throw new Error('Stream diverged at ' + delta);
      }
      window.codeBlock = body().querySelector('.code-block-wrap');
      codeBlock.querySelector('.btn-collapse-code').click();
      await stream('后续内容');
      window.snapshot = (content, status = 'streaming') => {
        const next = structuredClone(state.detail);
        next.messages[0].content += content;
        next.messages[0].status = status;
        emit('sync', next);
      };
    }""")
    assert page.evaluate("codeBlock.isConnected && codeBlock.classList.contains('is-collapsed')")
    assert page.inner_text('#message-20 blockquote') == '引用'
    page.evaluate(r"stream('\n\u0000CODE42\u0000\n正常结尾')")
    assert '正常结尾' in page.inner_text('#message-20')
    page.evaluate("snapshot('重连后继续')")
    assert '重连后继续' in page.inner_text('#message-20')
    page.evaluate("""async () => {
      const saved = window.api;
      window.api = async () => { throw new Error('room removed'); };
      await selectConversation('missing').catch(() => {});
      window.api = saved;
      await stream('切换失败后继续');
    }""")
    assert '切换失败后继续' in page.inner_text('#message-20')
    assert page.evaluate("codeBlock.isConnected && codeBlock.classList.contains('is-collapsed')")
    page.evaluate("snapshot('最后一段', 'completed')")
    assert '最后一段' in page.inner_text('#message-20')
    assert page.evaluate("codeBlock.isConnected && codeBlock.classList.contains('is-collapsed')")
    page.evaluate(r"""() => {
      const reply = state.detail.messages[0];
      state.detail.messages = Array.from({length: 50}, (_, i) =>
        ({...reply, id:i+1, content: ('**检查 ' + i + '** 参考 `src/Config.cs`\n').repeat(50)}));
      renderTimeline('bottom');
    }""")
    assert page.locator('#message-50 strong').count() == 50
    assert '检查 4' in page.text_content('#message-5')
    assert page.locator('#message-5 strong').count() == 0
    page.locator('#message-5').scroll_into_view_if_needed()
    page.wait_for_function("document.querySelectorAll('#message-5 strong').length === 50", timeout=2500)
    assert page.locator('#message-5 strong').first.inner_text() == '检查 4'
    page.evaluate("() => { $('timeline').scrollTop = $('timeline').scrollHeight; }")
    page.wait_for_function("""() => {
      const tl = document.getElementById('timeline');
      return tl.scrollHeight - tl.clientHeight - tl.scrollTop < 2;
    }""", timeout=2500)


if __name__ == '__main__':
    with sync_playwright() as pw:
        browser = pw.chromium.launch(channel='msedge', headless=True)
        try:
            verify_timeline(browser.new_page())
            verify_inbox_refresh(browser.new_page())
            verify_streamed_markdown(browser.new_page())
            verify_search(browser.new_page())
            verify_handoff(browser.new_page())
            print('PASS timeline window, reconnect, scroll anchoring, out-of-order events and paged handoff')
        finally:
            browser.close()
