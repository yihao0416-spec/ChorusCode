using System.Text.Json;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;

namespace AgentCollab.Tests;

public class DriverParsingTests
{
    [Fact]
    public void Claude_ParseLine_HandlesStreamAndResultWithoutDuplicateText()
    {
        var streamedText = false;
        var streamedThinking = false;

        var init = ClaudeCliDriver.ParseLine("""{"type":"system","subtype":"init","session_id":"sess-claude-1"}""", ref streamedText, ref streamedThinking);
        Assert.Single(init);
        Assert.Equal(AgentEventKind.SessionStarted, init[0].Kind);
        Assert.Equal("sess-claude-1", init[0].SessionId);

        var thk = ClaudeCliDriver.ParseLine("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"step 1"}}}""", ref streamedText, ref streamedThinking);
        Assert.Single(thk);
        Assert.Equal(AgentEventKind.ThinkingDelta, thk[0].Kind);
        Assert.Equal("step 1", thk[0].Text);

        var txt = ClaudeCliDriver.ParseLine("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"Hello"}}}""", ref streamedText, ref streamedThinking);
        Assert.Single(txt);
        Assert.Equal(AgentEventKind.TextDelta, txt[0].Kind);
        Assert.Equal("Hello", txt[0].Text);

        // Fallback assistant/result text must not duplicate streamed chunks
        var res = ClaudeCliDriver.ParseLine("""{"type":"result","subtype":"success","is_error":false,"result":"Hello","session_id":"sess-claude-1","total_cost_usd":0.01}""", ref streamedText, ref streamedThinking);
        Assert.DoesNotContain(res, e => e.Kind == AgentEventKind.TextDelta);
        Assert.Contains(res, e => e.Kind == AgentEventKind.TurnCompleted);
    }

    [Fact]
    public void Claude_ParseLine_ExtractsToolUseAndToolResult()
    {
        var st = false;
        var sth = false;

        var call = ClaudeCliDriver.ParseLine("""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tu_1","name":"Bash","input":{"command":"ls"}}]}}""", ref st, ref sth);
        Assert.Single(call);
        Assert.Equal(AgentEventKind.ToolCall, call[0].Kind);
        Assert.Equal("Bash", call[0].ToolName);

        var res = ClaudeCliDriver.ParseLine("""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"tu_1","content":"file.txt","is_error":false}]}}""", ref st, ref sth);
        Assert.Single(res);
        Assert.Equal(AgentEventKind.ToolResult, res[0].Kind);
        Assert.Equal("file.txt", res[0].ToolOutput);
        Assert.False(res[0].IsError);
    }

    [Fact]
    public void Codex_ParseLine_ExtractsThreadMessagesAndCommands()
    {
        var started = CodexCliDriver.ParseLine("""{"type":"thread.started","thread_id":"th-codex-99"}""");
        Assert.Single(started);
        Assert.Equal("th-codex-99", started[0].SessionId);

        var cmdStart = CodexCliDriver.ParseLine("""{"type":"item.started","item":{"id":"cmd1","type":"command_execution","command":"dotnet --version"}}""");
        Assert.Single(cmdStart);
        Assert.Equal(AgentEventKind.ToolCall, cmdStart[0].Kind);
        Assert.Equal("dotnet --version", cmdStart[0].ToolInput);

        var cmdDoneOk = CodexCliDriver.ParseLine("""{"type":"item.completed","item":{"id":"cmd1","type":"command_execution","command":"dotnet --version","aggregated_output":"9.0","exit_code":0}}""");
        Assert.Single(cmdDoneOk);
        Assert.Equal(AgentEventKind.ToolResult, cmdDoneOk[0].Kind);
        Assert.Equal(0, cmdDoneOk[0].ExitCode);
        Assert.False(cmdDoneOk[0].IsError);

        var cmdDoneFail = CodexCliDriver.ParseLine("""{"type":"item.completed","item":{"id":"cmd2","type":"command_execution","command":"exit 1","aggregated_output":"err","exit_code":1}}""");
        Assert.Single(cmdDoneFail);
        Assert.Equal(AgentEventKind.ToolResult, cmdDoneFail[0].Kind);
        Assert.Equal(1, cmdDoneFail[0].ExitCode);
        Assert.True(cmdDoneFail[0].IsError);

        var msg = CodexCliDriver.ParseLine("""{"type":"item.completed","item":{"id":"msg1","type":"agent_message","text":"Codex OK"}}""");
        Assert.Single(msg);
        Assert.Equal(AgentEventKind.TextDelta, msg[0].Kind);
        Assert.Equal("Codex OK", msg[0].Text);

        var done = CodexCliDriver.ParseLine("""{"type":"turn.completed"}""");
        Assert.Single(done);
        Assert.Equal(AgentEventKind.TurnCompleted, done[0].Kind);
    }

    [Fact]
    public void Claude_TranslationDisablesToolsAndSessionPersistence()
    {
        var request = new AgentRunRequest("translation", new AgentConfig { Id = "claude", Driver = AgentDriverType.Claude },
            "translate", Path.GetTempPath(), null, CancellationToken.None, PermissionPolicies.Safe, IsTranslation: true);
        var args = ClaudeCliDriver.BuildArgs(request);

        Assert.Contains("--tools", args);
        Assert.Contains("--strict-mcp-config", args);
        Assert.Contains("--no-session-persistence", args);
        Assert.DoesNotContain("--dangerously-skip-permissions", args);
    }

    [Fact]
    public void Codex_TranslationRunsEphemerallyWithoutMcpOrWorkspaceWrites()
    {
        var request = new AgentRunRequest("translation", new AgentConfig { Id = "codex", Driver = AgentDriverType.Codex },
            "translate", Path.GetTempPath(), null, CancellationToken.None, PermissionPolicies.Safe, IsTranslation: true);
        var args = CodexCliDriver.BuildArgs(request);

        Assert.Contains("--ephemeral", args);
        Assert.Contains("--ignore-user-config", args);
        Assert.Contains("--ignore-rules", args);
        Assert.Contains("mcp_servers={}", args);
        Assert.Contains("read-only", args);
        Assert.DoesNotContain("--dangerously-bypass-approvals-and-sandbox", args);
    }

    [Fact]
    public void Agy_TranslationUsesPlanAndSandboxModes()
    {
        var agent = new AgentConfig { Id = "antigravity", Driver = AgentDriverType.StreamJson, CommandPath = "agy" };
        var request = new AgentRunRequest("translation", agent, "translate", Path.GetTempPath(), null,
            CancellationToken.None, PermissionPolicies.Safe, IsTranslation: true);
        var args = GenericStreamJsonDriver.BuildArgs(request);

        Assert.Contains("--mode", args);
        Assert.Contains("plan", args);
        Assert.Contains("--sandbox", args);
        Assert.Contains("--disable-slash-commands", args);
        Assert.DoesNotContain("--dangerously-skip-permissions", args);
    }

    [Fact]
    public void Codex_ParseLine_ReportsWebSearchAndKeepsThinkingBlocksSeparate()
    {
        var reasoning = CodexCliDriver.ParseLine("""{"type":"item.completed","item":{"type":"reasoning","id":"r1","text":"first"}}""");
        var webSearch = CodexCliDriver.ParseLine("""{"type":"item.started","item":{"type":"web_search","id":"web1","query":"ChorusCode UI"}}""");
        Assert.True(Assert.Single(reasoning).StartsThinkingBlock);
        Assert.Equal(AgentEventKind.ToolCall, Assert.Single(webSearch).Kind);
        Assert.Equal("web_search", webSearch[0].ToolName);
        Assert.Equal("ChorusCode UI", webSearch[0].ToolInput);
    }

    [Fact]
    public void OpenCode_ParseLine_ExtractsSessionTextAndToolUse()
    {
        var textEvts = OpenCodeCliDriver.ParseLine("""{"type":"text","sessionID":"oc_123","part":{"text":"OpenCode hello"}}""");
        Assert.Contains(textEvts, e => e.Kind == AgentEventKind.SessionStarted && e.SessionId == "oc_123");
        Assert.Contains(textEvts, e => e.Kind == AgentEventKind.TextDelta && e.Text == "OpenCode hello");

        var toolEvts = OpenCodeCliDriver.ParseLine("""{"type":"tool_use","sessionID":"oc_123","part":{"callID":"c1","tool":"read","state":{"status":"completed","input":{"path":"a.txt"},"output":"ok"}}}""");
        Assert.Contains(toolEvts, e => e.Kind == AgentEventKind.ToolCall && e.ToolName == "read");
        Assert.Contains(toolEvts, e => e.Kind == AgentEventKind.ToolResult && e.ToolOutput == "ok");
    }

    [Fact]
    public void Acp_ParseSessionUpdate_HandlesChunksAndToolCalls()
    {
        using var doc1 = JsonDocument.Parse("""{"update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Kimi chunk"}}}""");
        var msg = AcpAgentDriver.ParseSessionUpdate(doc1.RootElement);
        Assert.Single(msg);
        Assert.Equal(AgentEventKind.TextDelta, msg[0].Kind);
        Assert.Equal("Kimi chunk", msg[0].Text);

        using var doc2 = JsonDocument.Parse("""{"update":{"sessionUpdate":"tool_call","toolCallId":"tc1","title":"ReadFile","rawInput":{"path":"README.md"}}}""");
        var tc = AcpAgentDriver.ParseSessionUpdate(doc2.RootElement);
        Assert.Single(tc);
        Assert.Equal(AgentEventKind.ToolCall, tc[0].Kind);
        Assert.Equal("ReadFile", tc[0].ToolName);

        using var doc3 = JsonDocument.Parse("""{"update":{"sessionUpdate":"tool_call_update","toolCallId":"tc1","status":"in_progress","title":"Bash","rawInput":{"command":"dotnet test"}}}""");
        var tcUpdate = AcpAgentDriver.ParseSessionUpdate(doc3.RootElement);
        Assert.Single(tcUpdate);
        Assert.Equal(AgentEventKind.ToolCall, tcUpdate[0].Kind);
        Assert.Equal("Bash", tcUpdate[0].ToolName);
        Assert.Contains("dotnet test", tcUpdate[0].ToolInput);

        using var doc4 = JsonDocument.Parse("""{"update":{"sessionUpdate":"tool_call_update","toolCallId":"tc1","status":"failed","content":{"type":"text","text":"failed\n[exit code: 1]"}}}""");
        var tcFailBracket = AcpAgentDriver.ParseSessionUpdate(doc4.RootElement);
        Assert.Single(tcFailBracket);
        Assert.Equal(AgentEventKind.ToolResult, tcFailBracket[0].Kind);
        Assert.Null(tcFailBracket[0].ToolName);
        Assert.True(tcFailBracket[0].IsError);
        Assert.Equal(1, tcFailBracket[0].ExitCode);

        using var doc5 = JsonDocument.Parse("""{"update":{"sessionUpdate":"tool_call_update","toolCallId":"tc2","status":"failed","rawOutput":{"exitCode":3,"output":"oops"}}}""");
        var tcFailJson = AcpAgentDriver.ParseSessionUpdate(doc5.RootElement);
        Assert.Single(tcFailJson);
        Assert.Equal(AgentEventKind.ToolResult, tcFailJson[0].Kind);
        Assert.True(tcFailJson[0].IsError);
        Assert.Equal(3, tcFailJson[0].ExitCode);
    }

    [Fact]
    public void Delegation_ParseDirectives_ExtractsMultipleBlocks()
    {
        var reply = """
            好的，我先拆分任务：
            <<<DELEGATE agent="codex" title="实现API" worktree="true">>>
            请实现用户登录接口并补齐单元测试
            <<<END_DELEGATE>>>

            另外前端交给 Kimi：
            <<<DELEGATE agent='kimi' title="前端页面" worktree="false">>>
            请实现登录弹窗
            <<<END_DELEGATE>>>
            """;

        var list = DelegationService.ParseDirectives(reply);
        Assert.Equal(2, list.Count);
        Assert.Equal("codex", list[0].AgentHandle);
        Assert.Equal("实现API", list[0].Title);
        Assert.True(list[0].UseWorktree);
        Assert.Contains("用户登录接口", list[0].Prompt);

        Assert.Equal("kimi", list[1].AgentHandle);
        Assert.False(list[1].UseWorktree);
    }
}
