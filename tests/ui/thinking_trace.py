"""Exercise real SSE handlers, DSH-style trace rows, lazy translation and scroll behavior."""
from playwright.sync_api import sync_playwright
from model_providers import install_fixture


def setup(page, *, initial_thought=True):
    install_fixture(page)
    page.evaluate("""async () => {
      window.EventSource = class extends EventTarget { close() {} };
      window.requests = [];
      window.api = async (url, options) => {
        if (url.startsWith('/api/stats?')) return window.fixtureUsage || {
          totalTurns: 1, totalDurationMs: 1500, totalInputTokens: 800, totalOutputTokens: 200,
          totalCostUsd: 0.002, byAgent: [{ agentName: 'Codex', turns: 1, totalInputTokens: 800, totalOutputTokens: 200 }]
        };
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
      window.tools = [];
      window.tool = (name, input, opts = {}) => {
        const t = { id: 'call-' + tools.length, name, input, thinkingOffset: msg.thinking.length, status: 'running' };
        tools.push(t);
        emit('tool_call', {messageId: msg.id, tool: {...t}});
        if (opts.pending) return t;
        t.status = opts.status || (opts.isError ? 'error' : 'completed');
        t.isError = !!opts.isError;
        t.output = opts.output ?? 'synthetic tool result';
        if (opts.exitCode !== undefined) t.exitCode = opts.exitCode;
        emit('tool_result', {messageId: msg.id, tool: {...t}});
        return t;
      };
      window.finish = () => {
        msg.status = 'completed'; msg.content = '已完成'; msg.toolCallsJson = JSON.stringify(tools);
        emit('message_completed', msg);
      };
      emit('message_started', msg);
      window.hadNoPrematureThought = !document.querySelector('.thinking-box');
    }""")
    if initial_thought:
        page.evaluate("think('**Check** the current configuration.')")
        page.wait_for_selector('.thinking-box[open] .trace-row[data-kind="thought"]')


def verify_first_stream_events(page):
    setup(page, initial_thought=False)
    page.evaluate("think('  '); emit('agent_phase', {messageId:31,phase:'reasoning_retry'})")
    page.wait_for_function("document.querySelector('.msg-status')?.textContent.includes('重试')")
    assert page.locator('.thinking-box').count() == 0
    page.evaluate("tool('Read', 'example.txt')")
    assert page.locator('.thinking-box').evaluate('el => el.open')
    assert page.locator('.trace-title').inner_text() == '执行轨迹'
    page.wait_for_selector('.trace-row[data-kind="read"]')
    page.evaluate("think('开始检查'); emit('text_delta', {messageId:31,delta:'正文'})")
    page.wait_for_selector('.trace-row[data-kind="thought"]')
    assert page.locator('.trace-title').inner_text() == '思考过程'
    assert page.locator('.msg-body').inner_text() == '正文'
    assert page.evaluate('requests.length') == 0

    setup(page, initial_thought=False)
    page.evaluate("think('检查配置'); emit('text_delta', {messageId:31,delta:'回复'})")
    assert page.locator('.thinking-box').evaluate('el => el.open')
    assert page.locator('.trace-title').inner_text() == '思考过程'
    assert page.evaluate('requests.length') == 0


def verify_group_sticky_header(page):
    setup(page)
    page.evaluate("""async () => {
      const {createDispatchHubController} = await import('/visuals.js');
      window.hub = createDispatchHubController();
      hub.sync({isGroup:true, isRunning:true, detail:state.detail});
      think('长文本演示。'.repeat(3000));
    }""")
    page.wait_for_selector('#floatingDispatchDock')
    header = page.locator('.thinking-box > summary')
    assert page.locator('.thinking-box').evaluate('el => el.open')
    # Expand the thought row so the message is tall enough to scroll under the dock.
    page.locator('.trace-row[data-kind="thought"] > summary').click()
    page.wait_for_selector('.trace-thought-text')
    page.evaluate("$('timeline').scrollTop = 900")
    for mode in ['full', 'mini', 'hidden']:
        if mode == 'mini':
            page.locator('#btnToggleDispatchMini').click()
        elif mode == 'hidden':
            page.evaluate('hub.hide()')
        assert header.evaluate("""el => {
          const rect = el.getBoundingClientRect();
          const dock = $('floatingDispatchDock').getBoundingClientRect();
          const top = $('timeline').getBoundingClientRect().top;
          return rect.top >= Math.max(dock.bottom, top) - 1 &&
            rect.top < Math.max(dock.bottom, top) + 32 &&
            el.contains(document.elementFromPoint(rect.left + 12, rect.top + 15));
        }"""), mode
    page.locator('#btnScrollBottom').click()
    page.wait_for_function("$('timeline').scrollHeight - $('timeline').scrollTop - $('timeline').clientHeight < 2")
    header.click()
    assert not page.locator('.thinking-box').evaluate('el => el.open')


def verify(page):
    setup(page)
    assert page.evaluate('hadNoPrematureThought')
    assert page.locator('.thinking-box').count() == 1
    assert page.locator('.thinking-box').evaluate('el => el.open')
    assert page.locator('.thinking-box .trace-model').count() == 0
    # Collapsed thought row strips ** markers in single-line preview and triggers ZERO translation requests.
    assert page.locator('.trace-row[data-kind="thought"] .trace-preview').first.inner_text() == 'Check the current configuration.'
    assert page.evaluate('requests.length') == 0

    page.evaluate("""() => {
      window.card = document.querySelector('[data-msg-id="31"]');
      tool('bash', JSON.stringify({command:'dotnet test', description:'Run tests'}), {isError: true, exitCode: 1, output: 'failed test\\n[exit code: 1]'});
      think('Read the output.');
      tool('file_change', '[{"path":"src/demo.cs"}]');
      tool('web_search', 'dotnet documentation');
      tool('bash', JSON.stringify({command:'rg -n "map" src/', description:'Search the source'}));
      tool('bash', JSON.stringify({command:'Get-Content src/app.js', description:'Read application code'}));
    }""")
    page.wait_for_timeout(120)
    assert page.evaluate('card.isConnected')
    # Still ZERO translation requests while all thought rows remain collapsed.
    assert page.evaluate('requests.length') == 0
    assert page.locator('.trace-list > .trace-row[data-kind]').evaluate_all("els => els.map(el => el.dataset.kind)") == [
        'thought', 'cmd', 'thought', 'edit', 'web', 'search', 'read'
    ]

    cmd_row = page.locator('.trace-row[data-kind="cmd"]').first
    assert cmd_row.locator('.trace-kind').inner_text() == '运行命令'
    assert '退出码 1' in cmd_row.locator('.trace-status').inner_text()
    # Exit code badge sits snugly right beside summary text (within 24px), not far right edge.
    gap = cmd_row.evaluate("""el => {
      const head = el.querySelector('.trace-head-text').getBoundingClientRect();
      const pill = el.querySelector('.trace-status').getBoundingClientRect();
      return pill.left - head.right;
    }""")
    assert 0 <= gap <= 24, f'Unexpected gap between summary and exit badge: {gap}'

    # Expand ONLY the first thought row: triggers lazy translation for THAT row only.
    first_thought = page.locator('.trace-row[data-kind="thought"]').first
    first_thought.locator('> summary').click()
    page.wait_for_function('requests.length === 1')
    assert page.evaluate('requests[0].body.segments') == [{'start': 0, 'length': 36}], str(page.evaluate('requests'))
    assert first_thought.locator('.trace-thought-text').inner_text() == '译文 0'

    # Expand the failed command row: shows IO card with command input and error output.
    cmd_row.locator('> summary').click()
    page.wait_for_function("document.querySelectorAll('.trace-io-card').length === 1")
    assert 'dotnet test' in cmd_row.locator('.trace-io-card').inner_text()

    # Toggle original / translated inside the thought row and verify cache reuse across collapse/reopen.
    first_thought.locator('.trace-toggle').click()
    assert first_thought.locator('.trace-thought-text').inner_text() == '**Check** the current configuration.'
    assert first_thought.locator('.trace-toggle').inner_text() == '翻译为中文'
    first_thought.locator('.trace-toggle').click()
    page.wait_for_timeout(450)
    assert page.evaluate('requests.length') == 1
    assert first_thought.locator('.trace-thought-text').inner_text() == '译文 0'
    first_thought.locator('> summary').click()
    first_thought.locator('> summary').click()
    page.wait_for_timeout(200)
    assert page.evaluate('requests.length') == 1
    assert first_thought.locator('.trace-thought-text').inner_text() == '译文 0'

    # Filter select lives inside outer summary and clicking it must NOT collapse .thinking-box.
    page.locator('.trace-filter').click()
    assert page.locator('.thinking-box').evaluate('el => el.open')

    # Stress test 1000+ rows.
    first_thought.locator('.trace-toggle').click()
    page.evaluate("""() => {
      window.row = document.querySelector('.trace-row');
      for (let i = 0; i < 500; i++) {
        think('已完成检查');
        tool('Read', JSON.stringify({path: 'src/demo' + i + '.cs'}));
      }
    }""")
    page.wait_for_function("document.querySelectorAll('.trace-list > .trace-row[data-kind]').length === 1007")
    assert page.evaluate("row.isConnected && getComputedStyle(document.querySelector('.trace-list')).maxHeight === 'none'")
    assert page.locator('.thinking-box > summary').evaluate('el => getComputedStyle(el).position === "sticky"')
    page.evaluate("$('timeline').scrollTop = 150")
    page.wait_for_function("$('timeline').scrollTop === 150")
    page.evaluate("think('最后一段'); emit('text_delta', {messageId:31,delta:'回复'});")
    page.wait_for_timeout(100)
    assert page.evaluate("$('timeline').scrollTop") == 150
    page.evaluate('finish()')
    listing = page.locator('.trace-list')
    assert listing.evaluate("el => getComputedStyle(el).overflowY === 'visible' && el.scrollHeight === el.clientHeight")
    assert page.locator('#timeline').evaluate('el => el.scrollHeight > el.clientHeight')
    assert page.evaluate("document.querySelectorAll('.trace-list > .trace-row[data-kind]').length") == 1008
    assert page.locator('.thinking-box').evaluate('el => el.open')
    assert cmd_row.evaluate('el => el.open')
    page.locator('#timeline').evaluate('el => el.scrollTop = el.scrollHeight')
    assert page.locator('#timeline').evaluate('el => el.scrollTop > 400')
    page.evaluate("state.detail.messages=[msg]; state.detail.running=false; emit('sync', state.detail)")
    assert page.locator('#timeline').evaluate('el => el.scrollTop > 400')
    assert cmd_row.evaluate('el => el.open')

    # Manual outer collapse stays collapsed across subsequent streaming/sync events.
    page.locator('.thinking-box > summary').click()
    assert not page.locator('.thinking-box').evaluate('el => el.open')
    page.evaluate("state.detail.messages=[msg]; state.detail.running=false; emit('sync', state.detail)")
    assert not page.locator('.thinking-box').evaluate('el => el.open')
    page.locator('.thinking-box > summary').click()
    assert page.locator('.thinking-box').evaluate('el => el.open')
    page.wait_for_timeout(200)
    assert page.evaluate('requests.length') == 1


def verify_composer_metrics(page):
    setup(page)
    status = page.locator('#runningIndicator')
    composer = page.locator('.composer-docked')
    metrics = page.locator('#conversationMetrics')
    assert status.is_visible()
    assert status.inner_text() == 'Codex 思考中…'
    assert status.bounding_box()['y'] < composer.bounding_box()['y']
    page.evaluate("""() => {
      msg.content = 'Streaming answer';
      emit('text_delta', {messageId:msg.id, delta:'Streaming answer'});
    }""")
    assert status.inner_text() == 'Codex 正在回复…'
    assert metrics.is_visible()
    assert metrics.locator('#conversationRunSummary').inner_text().startswith('本轮 1 个回复')
    page.locator('#conversationUsageDetails > summary').click()
    assert page.locator('#conversationUsageDetails').evaluate('el => el.open')
    page.wait_for_function("document.querySelector('#conversationUsageTotal').textContent === '1,000 tok'")
    assert page.locator('#conversationUsageInput').inner_text() == '800'
    assert page.locator('#conversationUsageOutput').inner_text() == '200'
    assert page.locator('#conversationUsageRate').inner_text() == '133 tok/s'
    assert page.locator('#conversationUsageCost').inner_text() == '$0.0020'
    page.keyboard.press('Escape')
    assert not page.locator('#conversationUsageDetails').evaluate('el => el.open')
    page.locator('#conversationUsageDetails > summary').click()
    page.locator('.msg-head').click()
    assert not page.locator('#conversationUsageDetails').evaluate('el => el.open')
    page.evaluate("""() => {
      tool('Read', 'example.txt');
      finish();
      emit('message_started', {...msg, id:32, status:'streaming', content:'', thinking:'', toolCallsJson:'[]'});
    }""")
    assert '本轮 2 个回复 · 1 次工具' in metrics.locator('#conversationRunSummary').inner_text()


def verify_long_thought_uses_one_block_and_chunked_translation(page):
    setup(page)
    thought_row = page.locator('.trace-row[data-kind="thought"]').first
    thought_row.locator('> summary').click()
    page.evaluate("""() => {
      window.longThought = 'Long reasoning sentence. '.repeat(600);
      think(longThought);
    }""")
    page.wait_for_function("requests.length === 3 && document.querySelector('.trace-row-lang [role=status]')?.textContent === ''", timeout=5000)
    assert page.locator('.trace-row[data-kind="thought"]').count() == 1
    assert [request['body']['segments'][0]['length'] for request in page.evaluate('requests')] == [6000, 6000, 3035]
    assert thought_row.locator('.trace-thought-text').inner_text().startswith('译文 0译文 6000译文 12000')
    page.evaluate("think('More thoughts follow here.')")
    page.wait_for_function('requests.length === 4')
    assert page.evaluate('requests[3].body.segments') == [{'start': 15035, 'length': 27}]
    assert thought_row.locator('.trace-thought-text').inner_text() == '译文 0译文 6000译文 12000译文 15035'


if __name__ == '__main__':
    with sync_playwright() as pw:
        browser = pw.chromium.launch(channel='msedge', headless=True)
        page = browser.new_page()
        page.set_default_timeout(5000)
        errors = []
        page.on('pageerror', lambda error: errors.append(str(error)))
        try:
            verify_first_stream_events(page)
            verify_group_sticky_header(page)
            verify(page)
            verify_composer_metrics(page)
            verify_long_thought_uses_one_block_and_chunked_translation(page)
            assert not errors, errors
            print('PASS thinking timeline, DSH rows, exit code pill, lazy translation, scroll, composer status and usage')
        finally:
            browser.close()
