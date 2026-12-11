"""Verify terminal output, ownership, and cancellation across conversation switches."""

import re
from pathlib import Path

from playwright.sync_api import Page, sync_playwright


ROOT = Path(__file__).resolve().parents[2]


def install_fixture(page: Page) -> None:
    html = (ROOT / "src/AgentCollab.Server/wwwroot/index.html").read_text(encoding="utf-8")
    html = re.sub(r'<script type="module" src="/app\.js"></script>', "", html)
    html = re.sub(r'<link rel="stylesheet" href="/styles\.css" />', "", html)

    def serve_fixture(route):
        if route.request.url == "http://chorus.fixture/":
            route.fulfill(content_type="text/html", body=html)
        else:
            route.abort()

    page.route("**/*", serve_fixture)
    page.goto("http://chorus.fixture/", wait_until="domcontentloaded", timeout=15000)
    source = (ROOT / "src/AgentCollab.Server/wwwroot/app.js").read_text(encoding="utf-8")
    source = re.sub(r"\r?\ninit\(\);\s*$", "\n", source, count=1)
    page.add_script_tag(content=source)
    page.evaluate(
        """() => {
          if (!crypto.randomUUID) {
            let id = 0;
            Object.defineProperty(crypto, 'randomUUID', { value: () =>
              `00000000-0000-4000-8000-${String(++id).padStart(12, '0')}` });
          }
          window.EventSource = class { addEventListener() {} close() {} };
          state.agents = [{ id: 'ready', name: 'Ready Agent', handle: 'ready',
            installed: true, enabled: true, color: '#111111', availableModels: [] }];
          state.settings.defaultWorkspace = 'C:/fixture';
          window.fixtureDetails = Object.fromEntries(['A', 'B'].map(id => [id, {
            conversation: { id, kind: 'direct', title: `Room ${id}`,
              workspacePath: `C:/fixture/${id}` },
            members: [{ id: `member-${id}`, agentId: 'ready', agentName: 'Ready Agent',
              agentHandle: 'ready', effectiveName: 'Ready Agent', effectiveHandle: 'ready' }],
            messages: [], tasks: [], checkpoints: [], pendingApprovals: [], running: false
          }]));
          window.fixtureExecs = [];
          window.fixtureKills = [];
          window.fixtureResolvers = new Map();
          api = (url, options = {}) => {
            if (url.endsWith('/viewed')) return Promise.resolve({});
            if (url === '/api/terminal/exec') {
              const request = JSON.parse(options.body);
              fixtureExecs.push({ ...request,
                activeRunIds: [...fixtureResolvers.keys()] });
              return new Promise(resolve => {
                let settled = false;
                const finish = (exitCode, output) => {
                  if (settled) return;
                  settled = true;
                  fixtureResolvers.delete(request.runId);
                  resolve({ runId: request.runId, exitCode, output,
                    workingDirectory: request.workingDirectory });
                };
                fixtureResolvers.set(request.runId, finish);
                setTimeout(() => finish(0, `output-${request.conversationId}`),
                  request.conversationId === 'A' ? 800 : 1500);
              });
            }
            const kill = url.match(new RegExp('^/api/terminal/(.+)/kill$'));
            if (kill) {
              fixtureKills.push(kill[1]);
              fixtureResolvers.get(kill[1])?.(-1, 'cancelled-B');
              return Promise.resolve({ killed: true });
            }
            return Promise.reject(new Error(`Unexpected fixture request: ${url}`));
          };
          bindEvents();
        }"""
    )


def select_room(page: Page, room: str) -> None:
    page.evaluate("id => selectConversation(id, false, fixtureDetails[id])", room)
    page.wait_for_function("id => state.activeId === id && state.detail", arg=room)


def start_command(page: Page, room: str) -> None:
    page.locator("#termCmdInput").fill(f"demo-{room}")
    page.locator("#btnTermRun").click()


def terminal_snapshot(page: Page) -> dict:
    return page.evaluate(
        """() => ({
          activeId: state.activeId,
          input: document.getElementById('termCmdInput').value,
          output: document.getElementById('termOutputBox').textContent,
          runDisabled: document.getElementById('btnTermRun').disabled,
          killHidden: document.getElementById('btnTermKill').hidden
        })"""
    )


def verify_background_output_stays_with_owner(page: Page) -> None:
    install_fixture(page)
    select_room(page, "A")
    start_command(page, "A")

    select_room(page, "B")
    page.wait_for_function("fixtureResolvers.size === 0")
    in_b = terminal_snapshot(page)
    assert in_b["activeId"] == "B"
    assert "output-A" not in in_b["output"], in_b
    assert in_b["runDisabled"] is False, in_b
    assert in_b["killHidden"] is True, in_b

    select_room(page, "A")
    assert "output-A" in terminal_snapshot(page)["output"]


def verify_cross_session_terminal(page: Page) -> None:
    install_fixture(page)
    select_room(page, "A")
    start_command(page, "A")

    select_room(page, "B")
    start_command(page, "B")
    page.wait_for_function("fixtureExecs.length === 2")
    executions = page.evaluate("fixtureExecs")
    assert [item["conversationId"] for item in executions] == ["A", "B"]
    assert executions[1]["activeRunIds"] == [executions[0]["runId"]], executions

    in_b_after_a = terminal_snapshot(page)
    assert in_b_after_a["activeId"] == "B"
    assert "demo-B" in in_b_after_a["output"]
    assert "output-A" not in in_b_after_a["output"]
    assert in_b_after_a["runDisabled"] is True
    assert in_b_after_a["killHidden"] is False

    page.locator("#btnTermKill").click()
    page.wait_for_function("fixtureKills.length === 1")
    assert page.evaluate("fixtureKills") == [executions[1]["runId"]]
    assert page.evaluate("id => fixtureResolvers.has(id)", executions[0]["runId"]) is True
    page.wait_for_function("document.getElementById('btnTermKill').hidden")
    assert "cancelled-B" in terminal_snapshot(page)["output"]

    page.wait_for_function("id => !fixtureResolvers.has(id)", arg=executions[0]["runId"])
    assert "output-A" not in terminal_snapshot(page)["output"]
    select_room(page, "A")
    in_a = terminal_snapshot(page)
    assert "demo-A" in in_a["output"]
    assert "output-A" in in_a["output"], in_a
    assert "cancelled-B" not in in_a["output"], in_a
    assert in_a["runDisabled"] is False, in_a
    assert in_a["killHidden"] is True, in_a
    assert page.evaluate("fixtureKills") == [executions[1]["runId"]]


def verify_terminal_input_draft_stays_with_owner(page: Page) -> None:
    install_fixture(page)
    select_room(page, "A")
    page.locator("#termCmdInput").fill("unrun-A")
    select_room(page, "B")
    assert terminal_snapshot(page)["input"] == "", terminal_snapshot(page)

    page.locator("#termCmdInput").fill("typing-B")
    page.locator("#termCmdInput").press("Enter")
    page.wait_for_function("fixtureExecs.some(x => x.conversationId === 'B')")
    page.locator("#termCmdInput").fill("typing-B-after-run")
    page.wait_for_function("fixtureResolvers.size === 0")
    assert terminal_snapshot(page)["input"] == "typing-B-after-run"

    select_room(page, "A")
    assert terminal_snapshot(page)["input"] == "unrun-A"
    select_room(page, "B")
    assert terminal_snapshot(page)["input"] == "typing-B-after-run"


def main() -> None:
    tests = [verify_background_output_stays_with_owner, verify_cross_session_terminal,
             verify_terminal_input_draft_stays_with_owner]
    failures = []
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(channel="msedge")
        for test in tests:
            page = browser.new_page()
            page.set_default_timeout(5000)
            try:
                test(page)
                print(f"PASS {test.__name__}")
            except Exception as error:
                failures.append(test.__name__)
                print(f"FAIL {test.__name__}: {error}")
            finally:
                page.close()
        browser.close()
    if failures:
        raise AssertionError("Failed: " + ", ".join(failures))


if __name__ == "__main__":
    main()
