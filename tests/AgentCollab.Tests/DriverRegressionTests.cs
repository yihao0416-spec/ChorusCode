using System.Diagnostics;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;

namespace AgentCollab.Tests;

public class DriverRegressionTests
{
    [Fact]
    public void CodexAuth_NotLoggedIn_IsNotReportedAsLoggedIn()
    {
        var (status, _) = ProviderDiscoveryService.ParseCodexAuthStatus(0, "Not logged in");

        Assert.Equal("logged_out", status);
    }

    [Fact]
    public async Task Acp_FirstConcurrentTurnsWithSameKey_ShareOneSession()
    {
        if (!OperatingSystem.IsWindows()) return;

        var fixture = Path.Combine(Path.GetTempPath(), $"chorus-acp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fixture);
        var scriptPath = Path.Combine(fixture, "agent.ps1");
        var commandPath = Path.Combine(fixture, "agent.cmd");
        await File.WriteAllTextAsync(scriptPath, """
            $started = Join-Path $args[0] ("started-" + $PID + ".txt")
            Set-Content -LiteralPath $started -Value $PID
            while (($line = [Console]::In.ReadLine()) -ne $null) {
                $request = $line | ConvertFrom-Json
                if ($null -eq $request.id) { continue }
                if ($request.method -eq 'initialize') {
                    Start-Sleep -Milliseconds 400
                    $result = @{ protocolVersion = 1 }
                } elseif ($request.method -eq 'session/new') {
                    $sessionPath = Join-Path $args[0] ("session-" + $PID + ".txt")
                    Set-Content -LiteralPath $sessionPath -Value $PID
                    $result = @{ sessionId = "acp-$PID" }
                } elseif ($request.method -eq 'session/prompt') {
                    $text = $request.params.prompt[0].text
                    $promptPath = Join-Path $args[0] ("prompt-" + $PID + "-" + $request.id + ".txt")
                    Set-Content -LiteralPath $promptPath -Value $text
                    $update = @{ sessionId = $request.params.sessionId; update = @{ sessionUpdate = 'agent_message_chunk'; content = @{ type = 'text'; text = $text } } }
                    [Console]::Out.WriteLine((@{ jsonrpc = '2.0'; method = 'session/update'; params = $update } | ConvertTo-Json -Compress -Depth 8))
                    $result = @{ stopReason = 'end_turn' }
                } else { continue }
                [Console]::Out.WriteLine((@{ jsonrpc = '2.0'; id = $request.id; result = $result } | ConvertTo-Json -Compress -Depth 8))
            }
            """);
        await File.WriteAllTextAsync(commandPath,
            $"@echo off\r\npowershell.exe -NoLogo -NoProfile -File \"{scriptPath}\" \"{fixture}\"\r\n");

        using var driver = new AcpAgentDriver();
        var agent = new AgentConfig
        {
            Id = "acp-fixture",
            Name = "ACP fixture",
            Driver = AgentDriverType.Acp,
            CommandPath = commandPath
        };
        AgentRunRequest Request(string prompt) => new(
            "same-conversation", agent, prompt, fixture, null, CancellationToken.None,
            MemberId: "same-member", FreshSessionPrompt: prompt);

        try
        {
            var firstTask = driver.RunTurnAsync(Request("first prompt")).ToListAsync().AsTask();
            var secondTask = driver.RunTurnAsync(Request("second prompt")).ToListAsync().AsTask();
            var results = await Task.WhenAll(firstTask, secondTask).WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Single(Directory.GetFiles(fixture, "started-*.txt"));
            Assert.Single(Directory.GetFiles(fixture, "session-*.txt"));
            Assert.Equal(2, Directory.GetFiles(fixture, "prompt-*.txt").Length);
            Assert.Equal("first prompt", string.Concat(results[0].Where(e => e.Kind == AgentEventKind.TextDelta).Select(e => e.Text)));
            Assert.Equal("second prompt", string.Concat(results[1].Where(e => e.Kind == AgentEventKind.TextDelta).Select(e => e.Text)));
        }
        finally
        {
            driver.Dispose();
            try { Directory.Delete(fixture, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Claude_MissingConversation_RetriesFreshWithHistory()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = CreateFixtureDirectory("claude-recovery");
        var commandPath = WritePowerShellFixture(fixture, """
            $prompt = [Console]::In.ReadToEnd()
            $attemptPath = Join-Path $PSScriptRoot 'attempt.txt'
            $attempt = if (Test-Path -LiteralPath $attemptPath) { [int](Get-Content -LiteralPath $attemptPath) + 1 } else { 1 }
            Set-Content -LiteralPath $attemptPath -Value $attempt
            Set-Content -LiteralPath (Join-Path $PSScriptRoot "args-$attempt.txt") -Value ($args -join ' ')
            Set-Content -LiteralPath (Join-Path $PSScriptRoot "prompt-$attempt.txt") -Value $prompt
            if ($attempt -eq 1) {
                [Console]::Error.WriteLine('No conversation found with session ID: missing-session')
                exit 1
            }
            [Console]::Out.WriteLine('{"type":"system","subtype":"init","session_id":"fresh-session"}')
            [Console]::Out.WriteLine('{"type":"result","subtype":"success","is_error":false,"result":"recovered","session_id":"fresh-session"}')
            """, passArgs: true);
        var agent = CreateFixtureAgent(AgentDriverType.Claude, commandPath);
        var request = new AgentRunRequest(
            "conversation-claude", agent, "current prompt", fixture, "missing-session",
            CancellationToken.None, FreshSessionPrompt: "history\ncurrent prompt");

        try
        {
            var events = await new ClaudeCliDriver().RunTurnAsync(request).ToListAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Error);
            Assert.Equal(2, int.Parse(await File.ReadAllTextAsync(Path.Combine(fixture, "attempt.txt"))));
            Assert.DoesNotContain("--resume", await File.ReadAllTextAsync(Path.Combine(fixture, "args-2.txt")));
            Assert.Equal("history\ncurrent prompt", (await File.ReadAllTextAsync(Path.Combine(fixture, "prompt-2.txt"))).TrimEnd());
            Assert.Contains(events, e => e.Kind == AgentEventKind.SessionStarted && e.SessionId == "fresh-session");
            Assert.Equal("recovered", string.Concat(events.Where(e => e.Kind == AgentEventKind.TextDelta).Select(e => e.Text)));
        }
        finally { TryDeleteDirectory(fixture); }
    }

    [Theory]
    [InlineData("ordinary provider failure", "saved-session", "ordinary provider failure")]
    [InlineData("No conversation found with session ID: missing-session", null, "No conversation found with session ID:")]
    public async Task Claude_UnrecoverableResumeOrFreshMissing_RemainsError(string stderr, string? sessionId, string expectedError)
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = CreateFixtureDirectory("claude-error");
        var commandPath = WritePowerShellFixture(fixture, $"""
            $input | Out-Null
            Add-Content -LiteralPath (Join-Path $PSScriptRoot 'attempts.txt') -Value 'attempt'
            [Console]::Error.WriteLine('{stderr}')
            exit 1
            """);
        var agent = CreateFixtureAgent(AgentDriverType.Claude, commandPath);
        var request = new AgentRunRequest(
            "conv-claude-error", agent, "current prompt", fixture, sessionId,
            CancellationToken.None, FreshSessionPrompt: "history\ncurrent prompt");

        try
        {
            var events = await new ClaudeCliDriver().RunTurnAsync(request).ToListAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Single(await File.ReadAllLinesAsync(Path.Combine(fixture, "attempts.txt")));
            var error = Assert.Single(events);
            Assert.Equal(AgentEventKind.Error, error.Kind);
            Assert.Contains(expectedError, error.Text);
            Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.SessionStarted);
        }
        finally { TryDeleteDirectory(fixture); }
    }

    [Fact]
    public async Task OpenCode_RunTurn_DoesNotRepeatToolCallAcrossStateUpdates()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = CreateFixtureDirectory("opencode-tools");
        var commandPath = WritePowerShellFixture(fixture, """
            $input | Out-Null
            [Console]::Out.WriteLine('{"type":"tool_use","sessionID":"oc_1","part":{"callID":"call-1","tool":"read","state":{"status":"pending","input":{}}}}')
            [Console]::Out.WriteLine('{"type":"tool_use","sessionID":"oc_1","part":{"callID":"call-1","tool":"read","state":{"status":"completed","input":{"path":"a.txt"},"output":"contents"}}}')
            [Console]::Out.WriteLine('{"type":"tool_use","sessionID":"oc_1","part":{"callID":"call-2","tool":"read","state":{"status":"completed","input":{},"output":"ok"}}}')
            [Console]::Out.WriteLine('{"type":"step_finish","part":{"reason":"stop"}}')
            """);
        var agent = CreateFixtureAgent(AgentDriverType.OpenCode, commandPath);
        var request = new AgentRunRequest(
            "conversation-opencode", agent, "hello", fixture, null, CancellationToken.None);

        try
        {
            var events = await new OpenCodeCliDriver().RunTurnAsync(request).ToListAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(2, events.Count(e => e.Kind == AgentEventKind.ToolCall));
            Assert.Equal(1, events.Count(e => e.Kind == AgentEventKind.ToolCall && e.ToolCallId == "call-1"));
            Assert.Equal(2, events.Count(e => e.Kind == AgentEventKind.ToolResult));
            var completed = Assert.Single(events, e => e.Kind == AgentEventKind.ToolResult && e.ToolCallId == "call-1");
            Assert.Contains("a.txt", completed.ToolInput);
        }
        finally { TryDeleteDirectory(fixture); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuickProbe_TimeoutOrCallerCancellation_KillsProcessTree(bool cancel)
    {
        if (!OperatingSystem.IsWindows()) return;

        var fixture = Path.Combine(Path.GetTempPath(), $"chorus-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fixture);
        var pidPath = Path.Combine(fixture, "pid.txt");
        var scriptPath = Path.Combine(fixture, "probe.ps1");
        await File.WriteAllTextAsync(scriptPath,
            $"Set-Content -LiteralPath '{pidPath}' -Value $PID; Start-Sleep -Seconds 60");

        Process? child = null;
        using var cts = new CancellationTokenSource();
        try
        {
            var probeTask = CliProcessHelper.RunQuickProbeAsync(
                "powershell.exe",
                ["-NoLogo", "-NoProfile", "-File", scriptPath],
                timeoutMs: 5000, ct: cts.Token);
            for (var i = 0; i < 100 && !File.Exists(pidPath); i++)
                await Task.Delay(50);
            Assert.True(File.Exists(pidPath), "Probe process did not write pid.txt before timeout.");

            if (cancel)
            {
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probeTask.WaitAsync(TimeSpan.FromSeconds(3)));
            }
            else
            {
                var result = await probeTask.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(-1, result.ExitCode);
            }
            var pid = int.Parse(await File.ReadAllTextAsync(pidPath));
            try
            {
                child = Process.GetProcessById(pid);
                Assert.True(child.HasExited, "Probe process is still alive after timeout.");
            }
            catch (ArgumentException)
            {
                // The process has already exited and Windows released its process handle.
            }
        }
        finally
        {
            if (child is not null)
            {
                CliProcessHelper.TryKillTree(child);
                child.Dispose();
            }
            try { Directory.Delete(fixture, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(AgentDriverType.Claude)]
    [InlineData(AgentDriverType.Codex)]
    [InlineData(AgentDriverType.OpenCode)]
    [InlineData(AgentDriverType.StreamJson)]
    public async Task RunTurn_CompletedEventFollowedByNonzeroExit_ReportsError(AgentDriverType driverType)
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = CreateFixtureDirectory("exit-code");
        var output = driverType switch
        {
            AgentDriverType.Claude or AgentDriverType.StreamJson =>
                "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"done\"}",
            AgentDriverType.Codex => "{\"type\":\"turn.completed\"}",
            AgentDriverType.OpenCode => "{\"type\":\"step_finish\",\"part\":{\"reason\":\"stop\"}}",
            _ => throw new ArgumentOutOfRangeException(nameof(driverType))
        };
        var commandPath = WritePowerShellFixture(fixture,
            $"$input | Out-Null; [Console]::Error.WriteLine('fixture exit failure'); [Console]::Out.WriteLine('{output}'); exit 9");
        var agent = CreateFixtureAgent(driverType, commandPath);
        var request = new AgentRunRequest(
            $"conversation-{driverType}", agent, "hello", fixture, null, CancellationToken.None);

        try
        {
            var events = await CreateDriver(driverType).RunTurnAsync(request).ToListAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Contains(events, e => e.Kind == AgentEventKind.TurnCompleted);
            Assert.Contains(events, e => e.Kind == AgentEventKind.Error && e.Text == "fixture exit failure");
        }
        finally { TryDeleteDirectory(fixture); }
    }

    [Fact]
    public void Claude_WithoutStreamEvents_KeepsReplyAfterToolResult()
    {
        bool text = false, thinking = false;
        List<AgentStreamEvent> Parse(string line) => ClaudeCliDriver.ParseLine(line, ref text, ref thinking);
        Parse("""{"type":"assistant","message":{"content":[{"type":"thinking","thinking":"part1"},{"type":"text","text":"before"},{"type":"tool_use","id":"read"}]}}""");
        Parse("""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"read","content":"ok"}]}}""");
        var reply = Parse("""{"type":"assistant","message":{"content":[{"type":"thinking","thinking":"part2"},{"type":"text","text":"after"}]}}""");
        Assert.Equal(["part2", "after"], reply.Select(e => e.Text));
    }

    [Fact]
    public void ParseLine_UnexpectedJsonShapes_DoNotThrowOrDuplicate()
    {
        var text = false;
        var thinking = false;
        Assert.Empty(ClaudeCliDriver.ParseLine("""{"type":42}""", ref text, ref thinking));
        Assert.Empty(OpenCodeCliDriver.ParseLine("""{"type":"text","part":{"text":123}}"""));
        Assert.Empty(CodexCliDriver.ParseLine("""{"type":"item.completed","item":{"type":"agent_message","text":{}}}"""));

        var codexError = Assert.Single(CodexCliDriver.ParseLine("""{"type":"error","error":"rate limited"}"""));
        Assert.Contains("rate limited", codexError.Text);
        var toolEvents = OpenCodeCliDriver.ParseLine(
            """{"type":"tool_use","part":{"callID":"c1","tool":"mcp","state":{"status":"completed","input":{},"output":{"ok":true}}}}""");
        Assert.Contains("ok", Assert.Single(toolEvents, e => e.Kind == AgentEventKind.ToolResult).ToolOutput);

        var assistant = ClaudeCliDriver.ParseLine(
            """{"type":"assistant","message":{"content":[{"type":"text","text":"Hello"}]}}""", ref text, ref thinking);
        var afterAssistant = ClaudeCliDriver.ParseLine(
            """{"type":"result","is_error":false,"result":"Hello"}""", ref text, ref thinking);
        Assert.Equal("Hello", Assert.Single(assistant, e => e.Kind == AgentEventKind.TextDelta).Text);
        Assert.DoesNotContain(afterAssistant, e => e.Kind == AgentEventKind.TextDelta);

        text = false;
        var genericResult = GenericStreamJsonDriver.ParseLine(
            """{"type":"result","response":"Generic OK"}""", ref text, ref thinking);
        Assert.Equal("Generic OK", Assert.Single(genericResult, e => e.Kind == AgentEventKind.TextDelta).Text);
        Assert.Contains(genericResult, e => e.Kind == AgentEventKind.TurnCompleted);

        var agyResult = GenericStreamJsonDriver.ParseLine(
            """{"event":"result","conversation_id":"c1","result":{"conversation_id":"c1","status":"SUCCESS","response":"done"}}""",
            ref text, ref thinking);
        Assert.Single(agyResult, e => e.Kind == AgentEventKind.SessionStarted);
    }

    [Theory]
    [InlineData(AgentDriverType.Claude)]
    [InlineData(AgentDriverType.Codex)]
    [InlineData(AgentDriverType.OpenCode)]
    [InlineData(AgentDriverType.StreamJson)]
    public async Task RunTurn_ImmediateExitWithLargePrompt_ReportsStderrInsteadOfThrowing(AgentDriverType driverType)
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = CreateFixtureDirectory("early-exit");
        var commandPath = WritePowerShellFixture(fixture,
            "[Console]::Error.WriteLine('mock-auth-failure-xyz'); exit 7");
        var agent = CreateFixtureAgent(driverType, commandPath);
        var request = new AgentRunRequest(
            "conv-early-exit", agent, new string('p', 512 * 1024), fixture, null, CancellationToken.None);
        try
        {
            var events = await CreateDriver(driverType).RunTurnAsync(request).ToListAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Contains(events, e => e.Kind == AgentEventKind.Error &&
                e.Text != null && e.Text.Contains("mock-auth-failure-xyz", StringComparison.Ordinal));
        }
        finally { TryDeleteDirectory(fixture); }
    }

    public static TheoryData<AgentDriverType, string> LifecycleCases()
    {
        var data = new TheoryData<AgentDriverType, string>();
        foreach (var driver in new[] { AgentDriverType.Claude, AgentDriverType.Codex, AgentDriverType.OpenCode, AgentDriverType.StreamJson })
        foreach (var mode in new[] { "cancel-read", "cancel-eof", "early-dispose" })
            data.Add(driver, mode);
        return data;
    }

    [Theory]
    [MemberData(nameof(LifecycleCases))]
    public async Task RunTurn_CancellationOrEarlyDispose_StopsChildAndHonorsCancellation(AgentDriverType driverType, string mode)
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = CreateFixtureDirectory("lifecycle");
        var lines = new List<string> { "Set-Content -LiteralPath (Join-Path $PSScriptRoot 'pid.txt') -Value $PID" };
        if (mode != "cancel-read")
            lines.Add($"[Console]::Out.WriteLine('{FirstEventLine(driverType)}'); [Console]::Out.Flush()");
        if (mode == "cancel-eof") lines.Add("[Console]::OpenStandardOutput().Close()");
        lines.Add("Start-Sleep -Seconds 60");
        var commandPath = WritePowerShellFixture(fixture, string.Join("\n", lines));
        var agent = CreateFixtureAgent(driverType, commandPath);
        using var cts = new CancellationTokenSource();
        var request = new AgentRunRequest("conv-lifecycle", agent, "hello", fixture, null, cts.Token);
        var driver = CreateDriver(driverType);
        int? pid = null;

        try
        {
            if (mode == "early-dispose")
            {
                await using (var enumerator = driver.RunTurnAsync(request).GetAsyncEnumerator())
                    Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
                pid = await ReadPidAsync(fixture);
            }
            else if (mode == "cancel-read")
            {
                var runTask = driver.RunTurnAsync(request).ToListAsync().AsTask();
                pid = await ReadPidAsync(fixture);
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await runTask.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            else
            {
                await using var enumerator = driver.RunTurnAsync(request).GetAsyncEnumerator();
                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
                pid = await ReadPidAsync(fixture);
                var pendingMove = enumerator.MoveNextAsync().AsTask();
                await Task.Delay(200);
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await pendingMove.WaitAsync(TimeSpan.FromSeconds(10)));
            }

            Assert.True(await HasExitedAsync(pid.Value, TimeSpan.FromSeconds(3)), "Child process is still alive after driver exit.");
        }
        finally
        {
            KillPidBestEffort(pid);
            TryDeleteDirectory(fixture);
        }
    }

    [Theory]
    [InlineData(AgentDriverType.Claude)]
    [InlineData(AgentDriverType.Codex)]
    [InlineData(AgentDriverType.OpenCode)]
    [InlineData(AgentDriverType.StreamJson)]
    public async Task RunTurn_RepeatedSessionId_EmitsSessionStartedOnce(AgentDriverType driverType)
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = CreateFixtureDirectory("session-dedup");
        var (lines, expectedText) = driverType switch
        {
            AgentDriverType.Claude => (new[]
            {
                """{"type":"system","subtype":"init","session_id":"s-fixed"}""",
                """{"type":"system","subtype":"status","session_id":"s-fixed"}""",
                """{"type":"result","is_error":false,"result":"ok","session_id":"s-fixed"}"""
            }, "ok"),
            AgentDriverType.Codex => (new[]
            {
                """{"type":"thread.started","thread_id":"s-fixed"}""",
                """{"type":"thread.started","thread_id":"s-fixed"}""",
                """{"type":"turn.completed"}"""
            }, ""),
            AgentDriverType.OpenCode => (new[]
            {
                """{"type":"text","sessionID":"s-fixed","part":{"text":"ok"}}""",
                """{"type":"text","sessionID":"s-fixed","part":{"text":"!"}}""",
                """{"type":"step_finish","sessionID":"s-fixed","part":{"reason":"stop"}}"""
            }, "ok!"),
            AgentDriverType.StreamJson => (new[]
            {
                """{"type":"message","role":"assistant","session_id":"s-fixed","content":"ok"}""",
                """{"type":"message","role":"assistant","session_id":"s-fixed","content":"!"}""",
                """{"type":"result","response":"ok!","session_id":"s-fixed"}"""
            }, "ok!"),
            _ => throw new ArgumentOutOfRangeException(nameof(driverType))
        };
        var script = string.Join("\n", lines.Select(l => $"[Console]::Out.WriteLine('{l}')"));
        var commandPath = WritePowerShellFixture(fixture, "$input | Out-Null\n" + script + "\nexit 0");
        var agent = CreateFixtureAgent(driverType, commandPath);
        var request = new AgentRunRequest(
            "conv-session-dedup", agent, "hello", fixture, null, CancellationToken.None);
        try
        {
            var events = await CreateDriver(driverType).RunTurnAsync(request).ToListAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Single(events, e => e.Kind == AgentEventKind.SessionStarted);
            Assert.Single(events, e => e.Kind == AgentEventKind.TurnCompleted);
            Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Error);
            Assert.Equal(expectedText, string.Concat(events.Where(e => e.Kind == AgentEventKind.TextDelta).Select(e => e.Text)));
        }
        finally { TryDeleteDirectory(fixture); }
    }

    [Fact]
    public async Task Claude_MissingConversationReportedOnStdout_RetriesWithoutLeakingError()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = CreateFixtureDirectory("claude-stdout-missing");
        var commandPath = WritePowerShellFixture(fixture, """
            $prompt = [Console]::In.ReadToEnd()
            $attemptPath = Join-Path $PSScriptRoot 'attempt.txt'
            $attempt = if (Test-Path -LiteralPath $attemptPath) { [int](Get-Content -LiteralPath $attemptPath) + 1 } else { 1 }
            Set-Content -LiteralPath $attemptPath -Value $attempt
            Set-Content -LiteralPath (Join-Path $PSScriptRoot ("prompt-" + $attempt + ".txt")) -Value $prompt
            if ($attempt -eq 1) {
                [Console]::Out.WriteLine('{"type":"result","subtype":"error_during_execution","is_error":true,"result":"No conversation found with session ID: missing-session","session_id":"missing-session"}')
                [Console]::Error.WriteLine('No conversation found with session ID: missing-session')
                exit 1
            }
            [Console]::Out.WriteLine('{"type":"result","is_error":false,"result":"recovered","session_id":"fresh-2"}')
            exit 0
            """);
        var agent = CreateFixtureAgent(AgentDriverType.Claude, commandPath);
        var request = new AgentRunRequest(
            "conv-claude-stdout-missing", agent, "current", fixture, "missing-session",
            CancellationToken.None, FreshSessionPrompt: "history\ncurrent");
        try
        {
            var events = await new ClaudeCliDriver().RunTurnAsync(request).ToListAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(2, int.Parse(await File.ReadAllTextAsync(Path.Combine(fixture, "attempt.txt"))));
            Assert.Equal("history\ncurrent", (await File.ReadAllTextAsync(Path.Combine(fixture, "prompt-2.txt"))).TrimEnd());
            Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Error);
            Assert.Equal("recovered", string.Concat(events.Where(e => e.Kind == AgentEventKind.TextDelta).Select(e => e.Text)));
        }
        finally { TryDeleteDirectory(fixture); }
    }

    private static string CreateFixtureDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"chorus-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string WritePowerShellFixture(string fixture, string script, bool passArgs = false)
    {
        var scriptPath = Path.Combine(fixture, "turn.ps1");
        var commandPath = Path.Combine(fixture, "turn.cmd");
        File.WriteAllText(scriptPath, script);
        var suffix = passArgs ? " %*" : "";
        File.WriteAllText(commandPath,
            $"@echo off\r\npowershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"{suffix}\r\nexit /b %ERRORLEVEL%\r\n");
        return commandPath;
    }

    private static AgentConfig CreateFixtureAgent(AgentDriverType driverType, string commandPath) => new()
    {
        Id = $"fixture-{driverType}-{Guid.NewGuid():N}".ToLowerInvariant(),
        Name = $"Fixture {driverType}",
        Driver = driverType,
        CommandPath = commandPath,
        CommandArgs = []
    };

    private static string FirstEventLine(AgentDriverType driverType) => driverType switch
    {
        AgentDriverType.Claude => """{"type":"system","subtype":"init","session_id":"s1"}""",
        AgentDriverType.Codex => """{"type":"thread.started","thread_id":"s1"}""",
        // One event only: a text part with a session ID would yield twice before the pending read.
        AgentDriverType.OpenCode => """{"type":"step_start","sessionID":"s1"}""",
        AgentDriverType.StreamJson => """{"type":"message","role":"assistant","content":"hi"}""",
        _ => throw new ArgumentOutOfRangeException(nameof(driverType))
    };

    private static async Task<int> ReadPidAsync(string fixture)
    {
        var path = Path.Combine(fixture, "pid.txt");
        for (var i = 0; i < 100; i++)
        {
            if (File.Exists(path) && int.TryParse(await File.ReadAllTextAsync(path), out var pid)) return pid;
            await Task.Delay(50);
        }
        throw new TimeoutException("Child process did not write pid.txt.");
    }

    private static async Task<bool> HasExitedAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited) return true;
            }
            catch (ArgumentException) { return true; }
            await Task.Delay(50);
        }
        return false;
    }

    private static void KillPidBestEffort(int? pid)
    {
        if (pid is null) return;
        try
        {
            using var proc = Process.GetProcessById(pid.Value);
            CliProcessHelper.TryKillTree(proc);
            proc.WaitForExit(3000);
        }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { }
    }

    private static IAgentDriver CreateDriver(AgentDriverType driverType) => driverType switch
    {
        AgentDriverType.Claude => new ClaudeCliDriver(),
        AgentDriverType.Codex => new CodexCliDriver(),
        AgentDriverType.OpenCode => new OpenCodeCliDriver(),
        AgentDriverType.StreamJson => new GenericStreamJsonDriver(),
        _ => throw new ArgumentOutOfRangeException(nameof(driverType))
    };
}
