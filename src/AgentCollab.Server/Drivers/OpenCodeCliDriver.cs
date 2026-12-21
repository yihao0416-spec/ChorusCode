using System.Diagnostics;
using System.Text.Json;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Runs OpenCode CLI (`opencode run --format json`) with multi-turn `--session` continuity.
/// </summary>
public sealed class OpenCodeCliDriver : IAgentDriver
{
    public AgentDriverType DriverType => AgentDriverType.OpenCode;

    public async IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request)
    {
        var exe = CliProcessHelper.ResolveWindowsLaunch(request.Agent.CommandPath, request.Agent.CommandArgs);
        var args = BuildArgs(request, out var passViaStdin);
        var env = CliProcessHelper.BuildAgentEnvironment(request.Agent);
        if (request.IsTranslation) env["OPENCODE_PERMISSION"] = "{\"*\":\"deny\"}";
        var psi = CliProcessHelper.CreateStartInfo(exe, args, request.WorkingDirectory, redirectStdin: true, extraEnv: env);

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            yield return new AgentStreamEvent(AgentEventKind.Error, Text: "无法启动 OpenCode CLI 进程。");
            yield break;
        }

        using var reg = request.CancellationToken.Register(() => CliProcessHelper.TryKillTree(proc));

        if (passViaStdin)
        {
            await proc.StandardInput.WriteAsync(request.Prompt);
            await proc.StandardInput.FlushAsync();
        }
        proc.StandardInput.Close();

        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        var sawTerminal = false;
        var sawError = false;
        var cancelled = false;
        var emittedToolCallIds = new HashSet<string>(StringComparer.Ordinal);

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
                if (evt.Kind == AgentEventKind.ToolCall &&
                    !string.IsNullOrEmpty(evt.ToolCallId) &&
                    !emittedToolCallIds.Add(evt.ToolCallId))
                    continue;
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
                    ? $"OpenCode CLI 异常退出 (code={proc.ExitCode})"
                    : stderr;
                yield return new AgentStreamEvent(AgentEventKind.Error, Text: err);
            }
        }
        else if (!sawTerminal)
            yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
    }

    public static List<string> BuildArgs(AgentRunRequest request, out bool passViaStdin)
    {
        var args = new List<string> { "run", "--format", "json", "--thinking" };

        if (!string.IsNullOrWhiteSpace(request.ProviderSessionId))
        {
            args.Add("--session");
            args.Add(request.ProviderSessionId.Trim());
        }

        if (request.Agent.BorrowedProvider is { } bp && !string.IsNullOrWhiteSpace(bp.ModelId))
        {
            args.Add("--model");
            args.Add($"chorus_provider/{bp.ModelId.Trim()}");
        }
        else if (!string.IsNullOrWhiteSpace(request.Agent.DefaultModel))
        {
            args.Add("--model");
            args.Add(request.Agent.DefaultModel.Trim());
        }

        var effortPlan = ReasoningEffortResolver.ResolveForAgent(request.Agent, request.ReasoningEffort);
        if (!string.IsNullOrWhiteSpace(effortPlan.EffortFlag))
        {
            args.Add("--variant");
            args.Add(effortPlan.EffortFlag);
        }

        var effectivePolicy = PermissionPolicies.Normalize(request.PermissionPolicy);
        if (string.Equals(request.Agent.PermissionMode, "bypassPermissions", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(request.Agent.PermissionMode, "auto", StringComparison.OrdinalIgnoreCase) ||
            (effectivePolicy == PermissionPolicies.Auto && (string.IsNullOrWhiteSpace(request.Agent.PermissionMode) || string.Equals(request.Agent.PermissionMode, "default", StringComparison.OrdinalIgnoreCase))))
        {
            args.Add("--auto");
        }

        // OpenCode reads stdin cleanly when message is large/multiline, or accepts short message via ArgumentList
        if (request.Prompt.Length > 8000 || request.Prompt.Contains('\n'))
        {
            passViaStdin = true;
        }
        else
        {
            passViaStdin = false;
            args.Add(request.Prompt);
        }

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

            if (root.TryGetProperty("sessionID", out var sid) && sid.ValueKind == JsonValueKind.String)
            {
                var val = sid.GetString();
                if (!string.IsNullOrEmpty(val))
                    results.Add(new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: val));
            }

            var type = root.TryGetProperty("type", out var tp) ? tp.GetString() : null;
            root.TryGetProperty("part", out var part);

            switch (type)
            {
                case "text":
                {
                    var text = part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var pt)
                        ? pt.GetString()
                        : root.TryGetProperty("text", out var rt) ? rt.GetString() : null;
                    if (!string.IsNullOrEmpty(text))
                        results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: text));
                    break;
                }
                case "reasoning":
                {
                    var text = part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var pt)
                        ? pt.GetString()
                        : root.TryGetProperty("text", out var rt) ? rt.GetString() : null;
                    if (!string.IsNullOrEmpty(text))
                        results.Add(new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: text) { StartsThinkingBlock = true });
                    break;
                }
                case "tool_use":
                {
                    if (part.ValueKind != JsonValueKind.Object) break;
                    var callId = part.TryGetProperty("callID", out var cp) ? cp.GetString() ?? "" : "";
                    var tool = part.TryGetProperty("tool", out var tlp) ? tlp.GetString() ?? "tool" : "tool";
                    if (part.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.Object)
                    {
                        var status = st.TryGetProperty("status", out var sp) ? sp.GetString() : "";
                        var input = st.TryGetProperty("input", out var ip) ? ip.GetRawText() : "{}";
                        if (status is "pending" or "running")
                        {
                            results.Add(new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: callId, ToolName: tool, ToolInput: input));
                        }
                        else if (status is "completed" or "error")
                        {
                            var output = st.TryGetProperty("output", out var op) ? op.GetString()
                                : st.TryGetProperty("error", out var ep) ? ep.GetString() : "";
                            results.Add(new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: callId, ToolName: tool, ToolInput: input));
                            results.Add(new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: callId, ToolName: tool, ToolOutput: output ?? "", IsError: status == "error"));
                        }
                    }
                    break;
                }
                case "step_finish":
                {
                    var reason = part.ValueKind == JsonValueKind.Object && part.TryGetProperty("reason", out var rp)
                        ? rp.GetString()
                        : null;
                    if (reason == "stop")
                    {
                        int? inTok = null;
                        int? outTok = null;
                        double? cost = part.TryGetProperty("cost", out var cp) && cp.ValueKind == JsonValueKind.Number ? cp.GetDouble() : null;
                        if (part.TryGetProperty("tokens", out var tk) && tk.ValueKind == JsonValueKind.Object)
                        {
                            if (tk.TryGetProperty("input", out var it) && it.ValueKind == JsonValueKind.Number) inTok = it.GetInt32();
                            if (tk.TryGetProperty("output", out var ot) && ot.ValueKind == JsonValueKind.Number) outTok = ot.GetInt32();
                        }
                        results.Add(new AgentStreamEvent(AgentEventKind.TurnCompleted, CostUsd: cost, InputTokens: inTok, OutputTokens: outTok));
                    }
                    break;
                }
                case "error":
                {
                    var err = root.TryGetProperty("error", out var ep)
                        ? (ep.ValueKind == JsonValueKind.String ? ep.GetString() : ep.TryGetProperty("message", out var mp) ? mp.GetString() : ep.GetRawText())
                        : "OpenCode 执行错误";
                    results.Add(new AgentStreamEvent(AgentEventKind.Error, Text: err));
                    break;
                }
            }
        }

        return results;
    }
}
