using System.Diagnostics;
using System.Text.Json;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Runs OpenAI Codex CLI (`codex exec --json` / `codex exec resume &lt;id&gt; --json`)
/// with stdin prompting and JSONL event parsing.
/// </summary>
public sealed class CodexCliDriver : IAgentDriver
{
    public AgentDriverType DriverType => AgentDriverType.Codex;

    public async IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request)
    {
        var exe = CliProcessHelper.ResolveWindowsLaunch(request.Agent.CommandPath, request.Agent.CommandArgs);
        var args = BuildArgs(request);
        var env = CliProcessHelper.BuildAgentEnvironment(request.Agent);
        var psi = CliProcessHelper.CreateStartInfo(exe, args, request.WorkingDirectory, redirectStdin: true, extraEnv: env);

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            yield return new AgentStreamEvent(AgentEventKind.Error, Text: "无法启动 Codex CLI 进程。");
            yield break;
        }

        using var reg = request.CancellationToken.Register(() => CliProcessHelper.TryKillTree(proc));

        await proc.StandardInput.WriteAsync(request.Prompt);
        await proc.StandardInput.FlushAsync();
        proc.StandardInput.Close();

        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        var sawTerminal = false;
        var sawError = false;
        var cancelled = false;

        while (true)
        {
            string? line;
            try
            {
                line = await proc.StandardOutput.ReadLineAsync(request.CancellationToken);
            }
            catch (OperationCanceledException)
            {
                CliProcessHelper.TryKillTree(proc);
                cancelled = true;
                break;
            }

            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            foreach (var evt in ParseLine(line))
            {
                if (evt.Kind is AgentEventKind.TurnCompleted or AgentEventKind.Error)
                    sawTerminal = true;
                if (evt.Kind == AgentEventKind.Error)
                    sawError = true;
                yield return evt;
            }
        }

        if (cancelled)
        {
            yield return new AgentStreamEvent(AgentEventKind.Error, Text: "已取消执行。");
            yield break;
        }

        await proc.WaitForExitAsync(CancellationToken.None);
        var stderr = (await stderrTask).Trim();

        if (proc.ExitCode != 0)
        {
            if (!sawError)
            {
                var err = string.IsNullOrWhiteSpace(stderr)
                    ? $"Codex CLI 异常退出 (code={proc.ExitCode})"
                    : stderr;
                yield return new AgentStreamEvent(AgentEventKind.Error, Text: err);
            }
        }
        else if (!sawTerminal)
            yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
    }

    public static List<string> BuildArgs(AgentRunRequest request)
    {
        var args = new List<string> { "exec" };
        var isResume = !string.IsNullOrWhiteSpace(request.ProviderSessionId);

        if (isResume)
        {
            args.Add("resume");
            args.Add(request.ProviderSessionId!.Trim());
            args.Add("--json");
            args.Add("--skip-git-repo-check");
        }
        else
        {
            args.Add("--json");
            args.Add("--skip-git-repo-check");
            if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
            {
                args.Add("-C");
                args.Add(request.WorkingDirectory);
            }

            var perm = request.Agent.PermissionMode?.Trim();
            var effectivePolicy = PermissionPolicies.Normalize(request.PermissionPolicy);
            if (request.IsTranslation)
            {
                args.AddRange(["--ephemeral", "--ignore-user-config", "-s", "read-only", "--ignore-rules",
                    "-c", "mcp_servers={}", "-c", "features.shell_tool=false",
                    "-c", "features.unified_exec=false", "-c", "features.apps=false", "-c", "web_search=\"disabled\""]);
            }
            else if (string.Equals(perm, "bypassPermissions", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(perm, "danger-full-access", StringComparison.OrdinalIgnoreCase) ||
                (effectivePolicy == PermissionPolicies.Auto && (string.IsNullOrWhiteSpace(perm) || string.Equals(perm, "default", StringComparison.OrdinalIgnoreCase))))
            {
                args.Add("--dangerously-bypass-approvals-and-sandbox");
            }
            else if (perm is "read-only" or "workspace-write")
            {
                args.Add("-s");
                args.Add(perm);
            }
            else
            {
                args.Add("-s");
                args.Add("workspace-write");
            }
        }

        if (request.Agent.BorrowedProvider is { } bp)
        {
            var wireApi = bp.Protocol == ModelProviderProtocols.OpenAiCompletions ? "chat" : "responses";
            var provName = string.IsNullOrWhiteSpace(bp.ProviderName) ? "Chorus Provider" : bp.ProviderName;
            args.Add("-c");
            args.Add("model_provider=\"chorus_provider\"");
            args.Add("-c");
            args.Add($"model_providers.chorus_provider.name={JsonSerializer.Serialize(provName)}");
            args.Add("-c");
            args.Add($"model_providers.chorus_provider.base_url={JsonSerializer.Serialize(bp.BaseUrl)}");
            if (!string.IsNullOrWhiteSpace(bp.ApiKey))
            {
                args.Add("-c");
                args.Add("model_providers.chorus_provider.env_key=\"CHORUS_PROVIDER_API_KEY\"");
            }
            args.Add("-c");
            args.Add($"model_providers.chorus_provider.wire_api=\"{wireApi}\"");
        }

        if (!string.IsNullOrWhiteSpace(request.Agent.DefaultModel))
        {
            args.Add("-m");
            args.Add(request.Agent.DefaultModel.Trim());
        }

        var effortPlan = ReasoningEffortResolver.ResolveForAgent(request.Agent, request.ReasoningEffort);
        if (!string.IsNullOrWhiteSpace(effortPlan.EffortFlag))
        {
            args.Add("-c");
            args.Add($"model_reasoning_effort={effortPlan.EffortFlag}");
        }

        // Read prompt from stdin
        args.Add("-");
        return args;
    }

    public static List<AgentStreamEvent> ParseLine(string line)
    {
        var results = new List<AgentStreamEvent>();
        JsonDocument? doc = null;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch
        {
            return results;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return results;

            var type = root.TryGetProperty("type", out var tp) ? tp.GetString() : null;
            switch (type)
            {
                case "thread.started":
                {
                    if (root.TryGetProperty("thread_id", out var tid) && tid.ValueKind == JsonValueKind.String)
                    {
                        var val = tid.GetString();
                        if (!string.IsNullOrEmpty(val))
                            results.Add(new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: val));
                    }
                    break;
                }
                case "item.started":
                case "item.completed":
                {
                    if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object) break;
                    var itemType = item.TryGetProperty("type", out var itp) ? itp.GetString() : null;
                    var itemId = item.TryGetProperty("id", out var idp) ? idp.GetString() ?? "" : "";
                    var isCompleted = type == "item.completed";

                    if (itemType == "agent_message" && isCompleted)
                    {
                        var text = item.TryGetProperty("text", out var tx) ? tx.GetString() : null;
                        if (!string.IsNullOrEmpty(text))
                            results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: text));
                    }
                    else if (itemType == "reasoning")
                    {
                        if (!isCompleted)
                        {
                            results.Add(new AgentStreamEvent(AgentEventKind.Phase, Text: "thinking"));
                        }
                        else
                        {
                            var text = item.TryGetProperty("text", out var tx) ? tx.GetString() : null;
                            if (!string.IsNullOrEmpty(text))
                                results.Add(new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: text) { StartsThinkingBlock = true });
                        }
                    }
                    else if (itemType == "command_execution")
                    {
                        var cmd = item.TryGetProperty("command", out var cp) ? cp.GetString() ?? "" : "";
                        if (!isCompleted)
                        {
                            results.Add(new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: itemId, ToolName: "bash", ToolInput: cmd));
                        }
                        else
                        {
                            var output = item.TryGetProperty("aggregated_output", out var op) ? op.GetString() ?? "" : "";
                            var exitCode = item.TryGetProperty("exit_code", out var ec) && ec.ValueKind == JsonValueKind.Number ? ec.GetInt32() : 0;
                            results.Add(new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: itemId, ToolName: "bash", ToolInput: cmd, ToolOutput: output, IsError: exitCode != 0, ExitCode: exitCode));
                        }
                    }
                    else if (itemType == "web_search")
                    {
                        var query = item.TryGetProperty("query", out var q) ? q.GetString() : null;
                        if (string.IsNullOrEmpty(query) && item.TryGetProperty("action", out var action))
                            query = action.GetRawText();
                        results.Add(new AgentStreamEvent(isCompleted ? AgentEventKind.ToolResult : AgentEventKind.ToolCall,
                            ToolCallId: itemId, ToolName: "web_search", ToolInput: query));
                    }
                    else if (itemType == "file_change")
                    {
                        var changes = item.TryGetProperty("changes", out var ch) ? ch.GetRawText() : "[]";
                        if (!isCompleted)
                        {
                            results.Add(new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: itemId, ToolName: "file_change", ToolInput: changes));
                        }
                        else
                        {
                            var status = item.TryGetProperty("status", out var st) ? st.GetString() ?? "completed" : "completed";
                            results.Add(new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: itemId, ToolName: "file_change", ToolInput: changes, ToolOutput: status, IsError: status == "failed"));
                        }
                    }
                    else if (itemType == "mcp_tool_call")
                    {
                        var tool = item.TryGetProperty("tool", out var tlp) ? tlp.GetString() ?? "mcp" : "mcp";
                        if (!isCompleted)
                        {
                            var args = item.TryGetProperty("arguments", out var ap) ? ap.GetRawText() : "{}";
                            results.Add(new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: itemId, ToolName: tool, ToolInput: args));
                        }
                        else
                        {
                            var err = item.TryGetProperty("error", out var ep) && ep.ValueKind != JsonValueKind.Null ? ep.GetRawText() : null;
                            var res = item.TryGetProperty("result", out var rp) ? rp.GetRawText() : "";
                            results.Add(new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: itemId, ToolName: tool, ToolOutput: err ?? res, IsError: err is not null));
                        }
                    }
                    break;
                }
                case "turn.completed":
                {
                    int? inTok = null;
                    int? outTok = null;
                    if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        if (usage.TryGetProperty("input_tokens", out var it) && it.ValueKind == JsonValueKind.Number)
                            inTok = it.GetInt32();
                        if (usage.TryGetProperty("output_tokens", out var ot) && ot.ValueKind == JsonValueKind.Number)
                            outTok = ot.GetInt32();
                    }
                    results.Add(new AgentStreamEvent(AgentEventKind.TurnCompleted, InputTokens: inTok, OutputTokens: outTok));
                    break;
                }
                case "turn.failed":
                case "error":
                {
                    var msg = root.TryGetProperty("message", out var mp) ? mp.GetString()
                        : root.TryGetProperty("error", out var ep) && ep.TryGetProperty("message", out var emp) ? emp.GetString()
                        : "Codex 执行失败";
                    results.Add(new AgentStreamEvent(AgentEventKind.Error, Text: msg));
                    break;
                }
            }
        }

        return results;
    }
}
