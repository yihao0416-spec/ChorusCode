"""Measure the loaded web UI against an optional second checkout, using synthetic SSE events."""

import argparse
from pathlib import Path
from statistics import median
import sys

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tests/ui"))
import model_providers
import module_fixture


SCENARIO = r"""async () => {
    window.EventSource = class extends EventTarget { close() {} };
    window.api = async () => ({});
    const emit = (type, payload) => state.eventSource.dispatchEvent(
        new MessageEvent(type, { data: JSON.stringify(payload) }));
    const paragraph = '完成 **检查**，查看 `src/Config.cs` 以确认变动。\n- 测试结果正常，已处理当前模块。\n';
    const reply = id => ({
        id, senderType: 'agent', senderAgentId: 'codex', senderMemberId: 'm', senderName: 'Codex',
        conversationId: 'room', content: '## 工作记录 ' + id + '\n' + paragraph.repeat(30),
        createdAt: '2026-10-10T10:10:10Z', thinking: '', toolCallsJson: '[]', blocksJson: '[]', status: 'completed'
    });
    const room = {
        conversation: { id: 'room', kind: 'direct', title: '测试', workspacePath: 'C:/fixture' },
        members: [{ id: 'm', agentId: 'codex', agentName: 'Codex', agentHandle: 'codex' }],
        messages: Array.from({ length: 50 }, (_, i) => reply(i + 1)),
        tasks: [], checkpoints: [], pendingApprovals: [], running: true
    };
    const startOpen = performance.now();
    await selectConversation('room', false, structuredClone(room));
    const timeline = $('timeline');
    void timeline.offsetHeight;
    const open = performance.now() - startOpen;
    const card = id => timeline.querySelector('[data-msg-id="' + id + '"]');
    const settle = () => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    function timings(count, action) {
        return Array.from({ length: count }, (_, i) => {
            const start = performance.now();
            action(i);
            void timeline.offsetHeight;
            return performance.now() - start;
        });
    }
    await settle();
    if (timeline.scrollHeight - timeline.clientHeight - timeline.scrollTop > 2)
        throw new Error('Opening a conversation did not show its last reply');
    const switchRoom = [];
    for (let i = 0; i < 6; i++) {
        const next = structuredClone(room);
        const id = i === 5 ? 'room' : 'switch-' + i;
        next.conversation.id = id;
        next.messages.forEach(m => {
            m.conversationId = id;
            if (id !== 'room') m.id += (i + 1) * 50;
        });
        const start = performance.now();
        await selectConversation(id, false, next);
        void timeline.offsetHeight;
        switchRoom.push(performance.now() - start);
        await settle();
        if (!card(next.messages.at(-1).id) || timeline.scrollHeight - timeline.clientHeight - timeline.scrollTop > 2)
            throw new Error('Switching did not show the latest message in the selected room');
    }
    timeline.scrollTop = timeline.scrollHeight * .41;
    await settle();
    const initial = card(24);
    const sync = timings(5, () => emit('sync', room));
    const syncReused = initial === card(24);
    timeline.scrollTop = timeline.scrollHeight * .41;
    const anchor = card(24);
    const top = anchor.getBoundingClientRect().top;
    const append = timings(7, i => emit('message_completed', { ...reply(51 + i), content: 'done ' + i }));
    const drift = Math.abs(card(24).getBoundingClientRect().top - top);
    const retained = anchor === card(24);
    const count = state.detail.messages.length;
    emit('message_completed', reply(1));
    const stale = !!card(1);
    emit('message_started', { ...reply(58), content: '', status: 'streaming' });
    const burst = timings(6, () => {
        for (let i = 0; i < 500; i++) emit('text_delta', { messageId: 58, delta: '1234567890abcdef' });
    });
    await settle();
    const streamComplete = state.detail.messages.at(-1).content === '1234567890abcdef'.repeat(3000);
    // Measure the scheduled redraw and layout, separately from synchronous event dispatch.
    const renderFrame = delta => new Promise(resolve => {
        let start;
        requestAnimationFrame(() => { start = performance.now(); });
        emit('text_delta', { messageId: 58, delta });
        requestAnimationFrame(() => {
            void timeline.offsetHeight;
            resolve(performance.now() - start);
        });
    });
    await renderFrame('\n\n' + paragraph.repeat(300));
    const frame = [];
    for (let i = 0; i < 9; i++) frame.push(await renderFrame('\n后续进度 ' + i));
    if (!card(58).textContent.includes('后续进度 8')) throw new Error('Pending stream did not paint');
    const last = room.messages.at(-1);
    last.status = 'streaming';
    last.content = '';
    emit('sync', room);
    const history = card(24);
    const liveSync = timings(5, i => {
        last.content += 'snapshot ' + i;
        emit('sync', room);
    });
    const liveReused = history === card(24);
    const latestRendered = card(50).textContent.includes(last.content);
    state.conversations = [room, ...Array.from({ length: 999 }, (_, i) => ({
        conversation: { ...room.conversation, id: 'room-' + i, workspacePath: 'C:/project/' + (i % 99) },
        members: room.members, running: false
    }))];
    renderConversationLists();
    await settle();
    const status = timings(7, i => emit('room_status', { running: i % 2 !== 0 }));
    const tree = $('workspacesTree');
    if (tree.querySelectorAll('.conv-item').length !== 1000 || tree.querySelector('.conv-running-tag'))
        throw new Error('Sidebar did not settle on the completed room');
    const composer = $('composerInput');
    for (let i = 0; i < 80; i++) {
        switchComposer('draft-' + i);
        composer.value = 'draft ' + i + 'x'.repeat(12000);
        persistComposerSession();
    }
    switchComposer('room');
    const typing = timings(9, () => {
        for (let i = 0; i < 10; i++) {
            composer.value += 'a';
            composer.dispatchEvent(new Event('input', { bubbles: true }));
        }
    });
    switchComposer('draft-3');
    if (composer.value !== 'draft 3' + 'x'.repeat(12000)) throw new Error('Lost inactive draft');
    const tools = JSON.stringify(Array.from({ length: 40 }, (_, i) =>
        ({ id: 'tool' + i, name: 'Read', input: '{"file_path":"file.txt"}', status: 'completed' })));
    const traces = [];
    for (let i = 0; i < 3; i++) {
        const { conversation } = state.conversations[i + 1];
        const id = conversation.id;
        const messages = Array.from({ length: 50 }, (_, n) => ({
            ...reply(1000 + i * 50 + n), conversationId: id, thinking: 'Review the change.',
            toolCallsJson: tools, content: 'Finished ' + n
        }));
        const start = performance.now();
        await selectConversation(id, false, { ...room, running: false, messages, conversation });
        void timeline.offsetHeight;
        traces.push(performance.now() - start);
        if (tree.querySelector('.conv-item.active')?.dataset.convId !== id)
            throw new Error('Sidebar selection did not follow the room switch');
        await settle();
        const latest = card(messages.at(-1).id);
        if (latest.querySelectorAll('.trace-row').length !== 41 || !latest.innerText.includes('Finished 49'))
            throw new Error('Missing latest tool results or reply');
        timeline.scrollTop = 0;
        await settle();
        if (card(messages[0].id).querySelectorAll('.trace-row').length !== 41)
            throw new Error('Missing older tool results after scroll');
    }
    return { open, traces, switchRoom, sync, append, burst, frame, liveSync, status, typing, drift, retained, syncReused, count, stale,
        streamComplete, liveReused, latestRendered };
}"""


def measure(browser, root, *, baseline):
    model_providers.ROOT = root
    module_fixture.WEB = root / "src/AgentCollab.Server/wwwroot"
    page = browser.new_page()
    errors = []
    page.on("pageerror", lambda error: errors.append(str(error)))
    try:
        model_providers.install_fixture(page)
        result = page.evaluate(SCENARIO)
        assert not errors, errors
        assert result["count"] == 50 and result["streamComplete"] and result["latestRendered"], result
        print("baseline" if baseline else "current", root)
        print(f"open: {result['open']:.2f} ms")
        for key in ("switchRoom", "traces", "sync", "append", "burst", "frame", "liveSync", "status", "typing"):
            print(f"{key}: {median(result[key]):.2f} ms median")
        print(f"anchor drift: {result['drift']:.2f} px")
        if not baseline:
            assert result["syncReused"] and result["liveReused"] and result["retained"] and not result["stale"], result
            assert result["drift"] < 2, result
    finally:
        page.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path, help="Path to a second ChorusCode checkout")
    args = parser.parse_args()
    with sync_playwright() as pw:
        with pw.chromium.launch(channel="msedge", headless=True) as browser:
            if args.baseline:
                measure(browser, args.baseline.resolve(), baseline=True)
            measure(browser, ROOT, baseline=False)
