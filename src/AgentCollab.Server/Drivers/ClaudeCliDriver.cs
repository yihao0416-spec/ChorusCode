using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Runs Claude Code CLI (`claude -p --output-format stream-json --verbose --include-partial-messages`)
/// with stdin prompting and multi-turn `--resume` session continuity.
/// </summary>
public sealed class ClaudeCliDriver : IAgentDriver
{
    public AgentDriverType DriverType => AgentDriverType.Claude;

    public async IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request)
    {
        await foreach (var attempt in RunAttemptAsync(request, request.ProviderSessionId, request.Prompt))
        {
            if (attempt.ConversationMissing)
            {
                if (request.CancellationToken.IsCancellationRequested ||
                    string.IsNullOrWhiteSpace(request.ProviderSessionId) ||
                    string.IsNullOrWhiteSpace(request.FreshSessionPrompt))
                {
                    yield return new AgentStreamEvent(AgentEventKind.Error,
                        Text: "Claude 原生会话已失效；请重试以使用对话历史创建新会话。");
                    yield break;
                }

                await foreach (var recovered in RunAttemptAsync(request, null, request.FreshSessionPrompt))
                    yield return recovered.Event!;
                yield break;
            }
            yield return attempt.Event!;
        }
    }

    private sealed record ClaudeAttemptEvent(AgentStreamEvent? Event, bool ConversationMissing = false);

    private static async IAsyncEnumerable<ClaudeAttemptEvent> RunAttemptAsync(
        AgentRunRequest request, string? providerSessionId, string prompt)
    {
        var exe = CliProcessHelper.ResolveWindowsLaunch(request.Agent.CommandPath, request.Agent.CommandArgs);
        var attemptRequest = request with { ProviderSessionId = providerSessionId };
        var args = BuildArgs(attemptRequest);
        var env = CliProcessHelper.BuildAgentEnvironment(request.Agent);
        var psi = CliProcessHelper.CreateStartInfo(exe, args, request.WorkingDirectory, redirectStdin: true, extraEnv: env);

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            yield return new ClaudeAttemptEvent(new AgentStreamEvent(AgentEventKind.Error, Text: "无法启动 Claude CLI 进程。"));
            yield break;
        }

        using var reg = request.CancellationToken.Register(() => CliProcessHelper.TryKillTree(proc));

        // Send prompt via UTF-8 stdin to avoid shell length/escaping limits
        await proc.StandardInput.WriteAsync(prompt);
        await proc.StandardInput.FlushAsync();
        proc.StandardInput.Close();

        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        var streamedText = false;
        var streamedThinking = false;
        var sawTerminal = false;
        var sawError = false;
        var emittedText = false;
        var sawProtocolEvent = false;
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

            foreach (var evt in ParseLine(line, ref streamedText, ref streamedThinking, emittedText))
            {
                sawProtocolEvent = true;
                if (evt.Kind == AgentEventKind.TextDelta) emittedText = true;
                if (evt.Kind is AgentEventKind.TurnCompleted or AgentEventKind.Error)
                    sawTerminal = true;
                if (evt.Kind == AgentEventKind.Error)
                    sawError = true;
                yield return new ClaudeAttemptEvent(evt);
            }
        }

        if (cancelled)
        {
            yield return new ClaudeAttemptEvent(new AgentStreamEvent(AgentEventKind.Error, Text: "已取消执行。"));
            yield break;
        }

        await proc.WaitForExitAsync(CancellationToken.None);
        var stderr = (await stderrTask).Trim();

        if (proc.ExitCode != 0 && !sawProtocolEvent && !string.IsNullOrWhiteSpace(providerSessionId) &&
            stderr.Contains("No conversation found with session ID:", StringComparison.OrdinalIgnoreCase))
        {
            yield return new ClaudeAttemptEvent(null, ConversationMissing: true);
            yield break;
        }

        if (proc.ExitCode != 0)
        {
            if (!sawError)
            {
                var err = string.IsNullOrWhiteSpace(stderr)
                    ? $"Claude CLI 异常退出 (code={proc.ExitCode})"
                    : stderr;
                yield return new ClaudeAttemptEvent(new AgentStreamEvent(AgentEventKind.Error, Text: err));
            }
        }
        else if (!sawTerminal)
            yield return new ClaudeAttemptEvent(new AgentStreamEvent(AgentEventKind.TurnCompleted));
    }

    public static List<string> BuildArgs(AgentRunRequest request)
    {
        var args = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--include-partial-messages"
        };

        if (!string.IsNullOrWhiteSpace(request.ProviderSessionId))
        {
            args.Add("--resume");
            args.Add(request.ProviderSessionId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(request.Agent.DefaultModel))
        {
            args.Add("--model");
            args.Add(request.Agent.DefaultModel.Trim());
        }

        var effortPlan = ReasoningEffortResolver.ResolveForAgent(request.Agent, request.ReasoningEffort);
        if (!string.IsNullOrWhiteSpace(effortPlan.EffortFlag))
        {
            args.Add("--effort");
            args.Add(effortPlan.EffortFlag);
        }

        if (request.IsTranslation)
        {
            args.AddRange(["--tools", "", "--strict-mcp-config", "--disable-slash-commands", "--no-session-persistence"]);
            return args;
        }

        var perm = request.Agent.PermissionMode?.Trim();
        var effectivePolicy = PermissionPolicies.Normalize(request.PermissionPolicy);
        if (string.Equals(perm, "bypassPermissions", StringComparison.OrdinalIgnoreCase) ||
            (effectivePolicy == PermissionPolicies.Auto && (string.IsNullOrWhiteSpace(perm) || string.Equals(perm, "default", StringComparison.OrdinalIgnoreCase))))
        {
            args.Add("--dangerously-skip-permissions");
        }
        else if (!string.IsNullOrWhiteSpace(perm) && !string.Equals(perm, "default", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("--permission-mode");
            args.Add(perm);
        }

        return args;
    }

    public static List<AgentStreamEvent> ParseLine(string line, ref bool streamedText, ref bool streamedThinking, bool emittedText = false)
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

            var type = root.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;
            switch (type)
            {
                case "system":
                {
                    if (root.TryGetProperty("session_id", out var sid) && sid.ValueKind == JsonValueKind.String)
                    {
                        var val = sid.GetString();
                        if (!string.IsNullOrEmpty(val))
                            results.Add(new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: val));
                    }
                    break;
                }
                case "stream_event":
                {
                    if (!root.TryGetProperty("event", out var ev) || ev.ValueKind != JsonValueKind.Object) break;
                    var evType = ev.TryGetProperty("type", out var et) ? et.GetString() : null;
                    if (evType == "message_start")
                    {
                        streamedText = false;
                        streamedThinking = false;
                    }
                    if (evType == "content_block_start" && ev.TryGetProperty("content_block", out var start) &&
                        start.ValueKind == JsonValueKind.Object && start.TryGetProperty("type", out var kind) && kind.GetString() == "thinking")
                        streamedThinking = false;
                    if (evType == "content_block_delta" && ev.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                    {
                        var deltaType = delta.TryGetProperty("type", out var dt) ? dt.GetString() : null;
                        if (deltaType == "text_delta" && delta.TryGetProperty("text", out var txt))
                        {
                            var s = txt.GetString();
                            if (!string.IsNullOrEmpty(s))
                            {
                                streamedText = true;
                                results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: s));
                            }
                        }
                        else if (deltaType == "thinking_delta" && delta.TryGetProperty("thinking", out var thk))
                        {
                            var s = thk.GetString();
                            if (!string.IsNullOrEmpty(s))
                            {
                                results.Add(new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: s) { StartsThinkingBlock = !streamedThinking });
                                streamedThinking = true;
                            }
                        }
                    }
                    break;
                }
                case "assistant":
                {
                    if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) break;
                    if (!msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) break;
                    foreach (var block in content.EnumerateArray())
                    {
                        var bType = block.TryGetProperty("type", out var bt) ? bt.GetString() : null;
                        if (bType == "tool_use")
                        {
                            var id = block.TryGetProperty("id", out var idp) ? idp.GetString() ?? "" : "";
                            var name = block.TryGetProperty("name", out var np) ? np.GetString() ?? "tool" : "tool";
                            var input = block.TryGetProperty("input", out var inp) ? inp.GetRawText() : "{}";
                            results.Add(new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: id, ToolName: name, ToolInput: input));
                        }
                        else if (bType == "thinking" && !streamedThinking && block.TryGetProperty("thinking", out var th))
                        {
                            var s = th.GetString();
                            if (!string.IsNullOrEmpty(s))
                                results.Add(new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: s) { StartsThinkingBlock = true });
                        }
                        else if (bType == "text" && !streamedText && block.TryGetProperty("text", out var tx))
                        {
                            var s = tx.GetString();
                            if (!string.IsNullOrEmpty(s))
                                results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: s));
                        }
                    }
                    break;
                }
                case "user":
                {
                    if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) break;
                    if (!msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) break;
                    foreach (var block in content.EnumerateArray())
                    {
                        var bType = block.TryGetProperty("type", out var bt) ? bt.GetString() : null;
                        if (bType == "tool_result")
                        {
                            var id = block.TryGetProperty("tool_use_id", out var idp) ? idp.GetString() ?? "" : "";
                            var isErr = block.TryGetProperty("is_error", out var ep) && ep.ValueKind == JsonValueKind.True;
                            var output = ExtractToolResultText(block);
                            results.Add(new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: id, ToolOutput: output, IsError: isErr));
                        }
                    }
                    break;
                }
                case "result":
                {
                    if (root.TryGetProperty("session_id", out var sid) && sid.ValueKind == JsonValueKind.String)
                    {
                        var val = sid.GetString();
                        if (!string.IsNullOrEmpty(val))
                            results.Add(new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: val));
                    }

                    var isError = root.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True;
                    var resultText = root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.String
                        ? res.GetString()
                        : null;

                    double? cost = root.TryGetProperty("total_cost_usd", out var cp) && cp.ValueKind == JsonValueKind.Number
                        ? cp.GetDouble()
                        : null;

                    int? inTok = null;
                    int? outTok = null;
                    if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        if (usage.TryGetProperty("input_tokens", out var it) && it.ValueKind == JsonValueKind.Number)
                            inTok = it.GetInt32();
                        if (usage.TryGetProperty("output_tokens", out var ot) && ot.ValueKind == JsonValueKind.Number)
                            outTok = ot.GetInt32();
                    }

                    if (isError)
                    {
                        results.Add(new AgentStreamEvent(AgentEventKind.Error, Text: resultText ?? "Claude 执行出错", CostUsd: cost, InputTokens: inTok, OutputTokens: outTok));
                    }
                    else
                    {
                        if (!emittedText && !streamedText && !string.IsNullOrEmpty(resultText))
                            results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: resultText));
                        results.Add(new AgentStreamEvent(AgentEventKind.TurnCompleted, CostUsd: cost, InputTokens: inTok, OutputTokens: outTok));
                    }
                    break;
                }
            }
        }

        return results;
    }

    private static string ExtractToolResultText(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var c)) return string.Empty;
        if (c.ValueKind == JsonValueKind.String) return c.GetString() ?? string.Empty;
        if (c.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var item in c.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("text", out var tp))
                    parts.Add(tp.GetString() ?? string.Empty);
                else
                    parts.Add(item.GetRawText());
            }
            return string.Join("\n", parts);
        }
        return c.GetRawText();
    }
}
