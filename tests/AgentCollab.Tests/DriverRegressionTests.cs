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

        var fixture = Path.Combine(Path.GetTempPath(), $"chorus-claude-recovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fixture);
        var scriptPath = Path.Combine(fixture, "claude.ps1");
        var commandPath = Path.Combine(fixture, "claude.cmd");
        await File.WriteAllTextAsync(scriptPath, """
            $prompt = [Console]::In.ReadToEnd()
            $attemptPath = Join-Path $args[0] 'attempt.txt'
            $attempt = if (Test-Path -LiteralPath $attemptPath) { [int](Get-Content -LiteralPath $attemptPath) + 1 } else { 1 }
            Set-Content -LiteralPath $attemptPath -Value $attempt
            Set-Content -LiteralPath (Join-Path $args[0] ("args-$attempt.txt")) -Value ($args[1..($args.Length - 1)] -join ' ')
            Set-Content -LiteralPath (Join-Path $args[0] ("prompt-$attempt.txt")) -Value $prompt
            if ($attempt -eq 1) {
                [Console]::Error.WriteLine('No conversation found with session ID: missing-session')
                exit 1
            }
            [Console]::Out.WriteLine('{"type":"system","subtype":"init","session_id":"fresh-session"}')
            [Console]::Out.WriteLine('{"type":"result","subtype":"success","is_error":false,"result":"recovered","session_id":"fresh-session"}')
            """);
        await File.WriteAllTextAsync(commandPath,
            $"@echo off\r\npowershell.exe -NoLogo -NoProfile -File \"{scriptPath}\" \"{fixture}\" %*\r\nset EXIT_CODE=%ERRORLEVEL%\r\nexit /b %EXIT_CODE%\r\n");

        var agent = new AgentConfig
        {
            Id = "claude-fixture",
            Name = "Claude fixture",
            Driver = AgentDriverType.Claude,
            CommandPath = commandPath
        };
        var request = new AgentRunRequest(
            "conversation-claude", agent, "current prompt", fixture, "missing-session",
            CancellationToken.None, FreshSessionPrompt: "history\ncurrent prompt");

        try
        {
            var events = await new ClaudeCliDriver().RunTurnAsync(request).ToListAsync().AsTask()
                .WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(events.All(e => e.Kind != AgentEventKind.Error),
                string.Join(" | ", events.Where(e => e.Kind == AgentEventKind.Error).Select(e => e.Text)));
            Assert.Equal(2, int.Parse(await File.ReadAllTextAsync(Path.Combine(fixture, "attempt.txt"))));
            Assert.DoesNotContain("--resume", await File.ReadAllTextAsync(Path.Combine(fixture, "args-2.txt")));
            Assert.Equal("history\ncurrent prompt", (await File.ReadAllTextAsync(Path.Combine(fixture, "prompt-2.txt"))).TrimEnd());
            Assert.Contains(events, e => e.Kind == AgentEventKind.SessionStarted && e.SessionId == "fresh-session");
            Assert.Equal("recovered", string.Concat(events.Where(e => e.Kind == AgentEventKind.TextDelta).Select(e => e.Text)));
            Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Error);
        }
        finally
        {
            try { Directory.Delete(fixture, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Claude_OrdinaryResumeFailure_DoesNotRetry()
    {
        if (!OperatingSystem.IsWindows()) return;

        var fixture = Path.Combine(Path.GetTempPath(), $"chorus-claude-error-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fixture);
        var scriptPath = Path.Combine(fixture, "claude.ps1");
        var commandPath = Path.Combine(fixture, "claude.cmd");
        var attemptsPath = Path.Combine(fixture, "attempts.txt");
        await File.WriteAllTextAsync(scriptPath,
            $"$input | Out-Null; Add-Content -LiteralPath '{attemptsPath}' -Value 'attempt'; " +
            "[Console]::Error.WriteLine('ordinary provider failure'); exit 1");
        await File.WriteAllTextAsync(commandPath,
            $"@echo off\r\npowershell.exe -NoLogo -NoProfile -File \"{scriptPath}\" %*\r\nset EXIT_CODE=%ERRORLEVEL%\r\nexit /b %EXIT_CODE%\r\n");

        var agent = new AgentConfig
        {
            Id = "claude-fixture",
            Name = "Claude fixture",
            Driver = AgentDriverType.Claude,
            CommandPath = commandPath
        };
        var request = new AgentRunRequest(
            "conversation-claude-error", agent, "current prompt", fixture, "saved-session",
            CancellationToken.None, FreshSessionPrompt: "history\ncurrent prompt");

        try
        {
            var events = await new ClaudeCliDriver().RunTurnAsync(request).ToListAsync();
            Assert.Single(await File.ReadAllLinesAsync(attemptsPath));
            var error = Assert.Single(events, e => e.Kind == AgentEventKind.Error);
            Assert.Equal("ordinary provider failure", error.Text);
            Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.SessionStarted);
        }
        finally
        {
            try { Directory.Delete(fixture, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Claude_FreshSessionMissingError_RemainsAnError()
    {
        if (!OperatingSystem.IsWindows()) return;

        var fixture = Path.Combine(Path.GetTempPath(), $"chorus-claude-fresh-error-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fixture);
        var scriptPath = Path.Combine(fixture, "claude.ps1");
        var commandPath = Path.Combine(fixture, "claude.cmd");
        await File.WriteAllTextAsync(scriptPath,
            "$input | Out-Null; [Console]::Error.WriteLine('No conversation found with session ID: missing-session'); exit 1");
        await File.WriteAllTextAsync(commandPath,
            $"@echo off\r\npowershell.exe -NoLogo -NoProfile -File \"{scriptPath}\" %*\r\nset EXIT_CODE=%ERRORLEVEL%\r\nexit /b %EXIT_CODE%\r\n");

        var agent = new AgentConfig
        {
            Id = "claude-fixture",
            Name = "Claude fixture",
            Driver = AgentDriverType.Claude,
            CommandPath = commandPath
        };
        var request = new AgentRunRequest(
            "conversation-claude-fresh-error", agent, "current prompt", fixture, null,
            CancellationToken.None, FreshSessionPrompt: "history\ncurrent prompt");

        try
        {
            var events = await new ClaudeCliDriver().RunTurnAsync(request).ToListAsync();
            var error = Assert.Single(events);
            Assert.Equal(AgentEventKind.Error, error.Kind);
            Assert.Contains("No conversation found with session ID:", error.Text);
        }
        finally
        {
            try { Directory.Delete(fixture, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task OpenCode_RunTurn_DoesNotRepeatToolCallAcrossStateUpdates()
    {
        if (!OperatingSystem.IsWindows()) return;

        var fixture = Path.Combine(Path.GetTempPath(), $"chorus-opencode-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fixture);
        var scriptPath = Path.Combine(fixture, "turn.ps1");
        var commandPath = Path.Combine(fixture, "turn.cmd");
        await File.WriteAllTextAsync(scriptPath, """
            $input | Out-Null
            [Console]::Out.WriteLine('{"type":"tool_use","sessionID":"oc_1","part":{"callID":"call-1","tool":"read","state":{"status":"running","input":{"path":"a.txt"}}}}')
            [Console]::Out.WriteLine('{"type":"tool_use","sessionID":"oc_1","part":{"callID":"call-1","tool":"read","state":{"status":"completed","input":{"path":"a.txt"},"output":"contents"}}}')
            [Console]::Out.WriteLine('{"type":"tool_use","sessionID":"oc_1","part":{"callID":"call-2","tool":"read","state":{"status":"completed","input":{},"output":"ok"}}}')
            [Console]::Out.WriteLine('{"type":"step_finish","part":{"reason":"stop"}}')
            """);
        await File.WriteAllTextAsync(commandPath,
            $"@echo off\r\npowershell.exe -NoLogo -NoProfile -File \"{scriptPath}\"\r\n");

        var agent = new AgentConfig
        {
            Id = "opencode-fixture",
            Name = "OpenCode fixture",
            Driver = AgentDriverType.OpenCode,
            CommandPath = commandPath
        };
        var request = new AgentRunRequest(
            "conversation-opencode", agent, "hello", fixture, null, CancellationToken.None);

        try
        {
            var events = await new OpenCodeCliDriver().RunTurnAsync(request).ToListAsync();
            Assert.Equal(2, events.Count(e => e.Kind == AgentEventKind.ToolCall));
            Assert.Equal(1, events.Count(e => e.Kind == AgentEventKind.ToolCall && e.ToolCallId == "call-1"));
            Assert.Equal(1, events.Count(e => e.Kind == AgentEventKind.ToolCall && e.ToolCallId == "call-2"));
            Assert.Equal(2, events.Count(e => e.Kind == AgentEventKind.ToolResult));
        }
        finally
        {
            try { Directory.Delete(fixture, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task QuickProbe_Timeout_KillsProcessTree()
    {
        if (!OperatingSystem.IsWindows()) return;

        var fixture = Path.Combine(Path.GetTempPath(), $"chorus-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fixture);
        var pidPath = Path.Combine(fixture, "pid.txt");
        var scriptPath = Path.Combine(fixture, "probe.ps1");
        await File.WriteAllTextAsync(scriptPath,
            $"Set-Content -LiteralPath '{pidPath}' -Value $PID; Start-Sleep -Seconds 60");

        Process? child = null;
        try
        {
            var probeTask = CliProcessHelper.RunQuickProbeAsync(
                "powershell.exe",
                ["-NoLogo", "-NoProfile", "-File", scriptPath],
                timeoutMs: 5000);
            for (var i = 0; i < 100 && !File.Exists(pidPath); i++)
                await Task.Delay(50);
            Assert.True(File.Exists(pidPath), "探测进程未能在超时前写入启动标记。");

            var result = await probeTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(-1, result.ExitCode);
            var pid = int.Parse(await File.ReadAllTextAsync(pidPath));
            try
            {
                child = Process.GetProcessById(pid);
                Assert.True(child.HasExited, "超时返回后探测进程仍然存活。");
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

        var fixture = Path.Combine(Path.GetTempPath(), $"chorus-exit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fixture);
        var scriptPath = Path.Combine(fixture, "turn.ps1");
        var commandPath = Path.Combine(fixture, "turn.cmd");
        var output = driverType switch
        {
            AgentDriverType.Claude or AgentDriverType.StreamJson =>
                "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"done\"}",
            AgentDriverType.Codex => "{\"type\":\"turn.completed\"}",
            AgentDriverType.OpenCode => "{\"type\":\"step_finish\",\"part\":{\"reason\":\"stop\"}}",
            _ => throw new ArgumentOutOfRangeException(nameof(driverType))
        };
        await File.WriteAllTextAsync(scriptPath,
            "$input | Out-Null; [Console]::Error.WriteLine('fixture exit failure'); " +
            $"[Console]::Out.WriteLine('{output}'); exit 9");
        await File.WriteAllTextAsync(commandPath,
            $"@echo off\r\npowershell.exe -NoLogo -NoProfile -File \"{scriptPath}\"\r\nexit /b 9\r\n");

        var agent = new AgentConfig
        {
            Id = $"fixture-{driverType}",
            Name = "Exit fixture",
            Driver = driverType,
            CommandPath = commandPath,
            CommandArgs = []
        };
        var driver = CreateDriver(driverType);
        var request = new AgentRunRequest(
            $"conversation-{driverType}", agent, "hello", fixture, null, CancellationToken.None);

        try
        {
            var events = await driver.RunTurnAsync(request).ToListAsync();
            Assert.Contains(events, e => e.Kind == AgentEventKind.TurnCompleted);
            Assert.Contains(events, e => e.Kind == AgentEventKind.Error && e.Text == "fixture exit failure");
        }
        finally
        {
            try { Directory.Delete(fixture, recursive: true); } catch { }
        }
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
