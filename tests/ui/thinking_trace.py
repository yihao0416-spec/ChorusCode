"""Exercise real SSE handlers, lazy translation and scroll behavior with synthetic data."""
from playwright.sync_api import sync_playwright
from model_providers import install_fixture


def setup(page):
    install_fixture(page)
    page.evaluate("""async () => {
      window.EventSource = class extends EventTarget { close() {} };
      window.requests = [];
      window.api = async (url, options) => {
        if (!url.endsWith('/translate-thinking')) return {};
        const body = JSON.parse(options.body);
        requests.push({url, body, signal: options.signal});
        if (window.fail) throw Error('模拟失败');
        if (window.hold) await new Promise(resolve => options.signal.addEventListener('abort', resolve));
        return { translations: body.segments.map(s => '译文 ' + s.start) };
      };
      window.openRoom = async id => selectConversation(id, false, {
        conversation: { id, kind: 'direct', title: '测试', workspacePath: 'C:/fixture' },
        members: [{ id: 'm1', agentId: 'codex', agentName: 'Codex', agentHandle: 'codex' }],
        messages: [], tasks: [], checkpoints: [], pendingApprovals: [], running: true
      });
      await openRoom('fixture');
      window.emit = (kind, payload) => state.eventSource.dispatchEvent(new MessageEvent(kind, {data:JSON.stringify(payload)}));
      window.msg = { id: 31, senderType: 'agent', senderAgentId: 'codex', senderMemberId: 'm1',
        senderName: 'Codex', conversationId: 'fixture', content: '', thinking: '', toolCallsJson: '[]', status: 'streaming' };
      window.think = delta => { msg.thinking += delta; emit('thinking_delta', {messageId: msg.id, delta}); };
      window.tools = []
      window.translateModel = key => { const view = document.querySelector('.thinking-box .trace-model'); view.value = key; view.dispatchEvent(new Event('change', {bubbles:true})); };;
      window.tool = (name, input) => {
        const t = { id: 'call-' + tools.length, name, input, thinkingOffset: msg.thinking.length, status: 'running' };
        tools.push(t);
        emit('tool_call', {messageId: msg.id, tool:t});
        t.status = 'completed'; t.output = 'synthetic tool result';
        emit('tool_result', {messageId: msg.id, tool:t});
      };
      window.finish = () => {
        msg.status = 'completed'; msg.content = '已完成'; msg.toolCallsJson = JSON.stringify(tools);
        emit('message_completed', msg);
      };
      emit('message_started', msg);
      think('Check the current configuration.');
    }""")
    page.wait_for_selector('.thinking-box')


def verify(page):
    setup(page)
    assert page.evaluate('requests.length') == 0
    page.locator('.thinking-box > summary').click()
    page.evaluate("""() => {
      window.card = document.querySelector('[data-msg-id="31"]');
      tool('bash', JSON.stringify({command:'dotnet test', description:'Run tests'}));
      think('Read the output.');
      tool('file_change', '[{"path":"src/demo.cs"}]');
      tool('web_search', 'dotnet documentation');
      tool('bash', JSON.stringify({command:'rg -n "map" src/', description:'Search the source'}));
      tool('bash', JSON.stringify({command:'Get-Content src/app.js', description:'Read application code'}));
    }""")
    page.wait_for_timeout(100)
    assert page.evaluate('card.isConnected'), str(page.evaluate('({mutations,connected:card.isConnected,summary:card.querySelector(".thinking-box")?.open,content:state.detail.messages[0]?.thinking,status:state.detail.messages[0]?.status})'))
    page.wait_for_function('requests.length === 1')
    assert page.evaluate('requests[0].body.segments') == [{'start': 0, 'length': 32}, {'start': 32, 'length': 16}], str(page.evaluate('requests'))
    assert page.locator('.trace-kind').all_text_contents() == [
        '思考', '执行命令', '思考', '修改文件', '网页搜索', '检索代码', '读取文件'
    ]
    assert page.locator('.trace-preview').first.inner_text() == '译文 0'
    page.locator('.trace-row > summary').nth(1).click()
    page.wait_for_function("document.querySelectorAll('.trace-body').length > 0")
    assert 'dotnet test' in page.locator('.trace-row').nth(1).inner_text()
    page.locator('.trace-toggle').click()
    assert page.locator('.trace-preview').first.inner_text() == 'Check the current configuration.'
    page.evaluate("translateModel(JSON.stringify(['codex', 'gpt-5']))")
    page.wait_for_timeout(500)
    assert page.evaluate('requests.length') == 2, str(page.evaluate("({requests, selected:document.querySelector('.trace-model').value, options:[...document.querySelector('.trace-model').options].map(x=>x.value).slice(0,6), toggle:document.querySelector('.trace-toggle').textContent})"))
    assert page.evaluate('requests[1].body.agentId') == 'codex'
    assert page.evaluate('requests[1].body.model') == 'gpt-5'
    page.locator('.trace-toggle').click()
    page.evaluate("""() => {
      window.row = document.querySelector('.trace-row');
      for(let i=0; i<500; i++) {think('已完成检查'); tool('Read', JSON.stringify({path:'src/demo' + i + '.cs'}));}
    }""")
    page.wait_for_function("document.querySelectorAll('.trace-row').length === 1007")
    assert page.evaluate("row.isConnected && getComputedStyle(document.querySelector('.trace-list')).maxHeight === 'none'")
    page.evaluate("$('timeline').scrollTop = 150")
    page.wait_for_function("$('timeline').scrollTop === 150")
    page.evaluate("""() => { think('最后一段'); emit('text_delta', {messageId:31,delta:'回复'}); }""")
    page.wait_for_timeout(100)
    assert page.evaluate("$('timeline').scrollTop") == 150
    page.evaluate('finish()')
    listing = page.locator('.trace-list')
    assert listing.evaluate('el => el.scrollHeight > el.clientHeight && el.clientHeight < 500')
    assert page.evaluate("document.querySelectorAll('.trace-row').length") == 1008
    assert page.locator('.thinking-box').evaluate('el => el.open')
    assert page.locator('.trace-row').nth(1).evaluate('el => el.open')
    listing.evaluate('el => el.scrollTop=500')
    page.wait_for_function("document.querySelector('.trace-list').scrollTop > 400")
    page.evaluate("state.detail.messages=[msg]; state.detail.running=false; emit('sync', state.detail)")
    assert listing.evaluate('el => el.scrollTop') == 500
    page.locator('.thinking-box > summary').click()
    page.locator('.thinking-box > summary').click()
    page.wait_for_timeout(450)
    assert page.evaluate('requests.length') == 2


if __name__ == '__main__':
    with sync_playwright() as pw:
        browser = pw.chromium.launch(channel='msedge', headless=True)
        page = browser.new_page()
        page.set_default_timeout(5000)
        errors = []
        page.on('pageerror', lambda error: errors.append(str(error)))
        try:
            verify(page)
            assert not errors, errors
            print('PASS thinking timeline, incremental streaming, translation, scroll and reconnect')
        finally:
            browser.close()
