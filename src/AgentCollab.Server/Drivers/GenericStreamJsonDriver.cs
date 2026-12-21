using System.Diagnostics;
using System.Text.Json;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Generic driver for `-p --output-format stream-json` coding CLIs
/// (such as Grok Build CLI, Qoder CLI, Qoder CN, Gemini CLI, etc.), with plain-text fallback.
/// </summary>
public sealed class GenericStreamJsonDriver : IAgentDriver
{
    public AgentDriverType DriverType => AgentDriverType.StreamJson;

    public async IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request)
    {
        var exe = CliProcessHelper.ResolveWindowsLaunch(request.Agent.CommandPath, request.Agent.CommandArgs);
        var args = BuildArgs(request);
        var env = CliProcessHelper.BuildAgentEnvironment(request.Agent);
        var psi = CliProcessHelper.CreateStartInfo(exe, args, request.WorkingDirectory, redirectStdin: true, extraEnv: env);

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            yield return new AgentStreamEvent(AgentEventKind.Error, Text: $"无法启动 CLI 进程: {request.Agent.Name}");
            yield break;
        }

        using var reg = request.CancellationToken.Register(() => CliProcessHelper.TryKillTree(proc));

        if (IsAntigravity(request.Agent))
        {
            var agyPayload = JsonSerializer.Serialize(new
            {
                @event = "user",
                message = new { content = request.Prompt }
            });
            await proc.StandardInput.WriteLineAsync(agyPayload);
        }
        else
        {
            await proc.StandardInput.WriteAsync(request.Prompt);
        }
        await proc.StandardInput.FlushAsync();
        proc.StandardInput.Close();

        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
        var streamedText = false;
        var streamedThinking = false;
        var sawTerminal = false;
        var sawError = false;
        var emittedText = false;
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
                if (evt.Kind == AgentEventKind.TextDelta) emittedText = true;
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
                    ? $"{request.Agent.Name} 异常退出 (code={proc.ExitCode})"
                    : stderr;
                yield return new AgentStreamEvent(AgentEventKind.Error, Text: err);
            }
        }
        else if (!sawTerminal)
            yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
    }

    public static bool IsAntigravity(AgentConfig agent)
    {
        var cmdLower = Path.GetFileNameWithoutExtension(agent.CommandPath).ToLowerInvariant();
        return agent.Id.Equals("antigravity", StringComparison.OrdinalIgnoreCase) || cmdLower is "agy" or "antigravity";
    }

    public static List<string> BuildArgs(AgentRunRequest request)
    {
        var isAuto = PermissionPolicies.Normalize(request.PermissionPolicy) == PermissionPolicies.Auto;

        if (IsAntigravity(request.Agent))
        {
            var agyArgs = new List<string>
            {
                "--input-format", "stream-json",
                "--output-format", "stream-json"
            };
            if (!string.IsNullOrWhiteSpace(request.ProviderSessionId))
            {
                agyArgs.Add("--conversation");
                agyArgs.Add(request.ProviderSessionId.Trim());
            }
            if (request.IsTranslation)
                agyArgs.AddRange(["--mode", "plan", "--sandbox", "--disable-slash-commands"]);
            else if (isAuto || string.Equals(request.Agent.PermissionMode, "bypassPermissions", StringComparison.OrdinalIgnoreCase))
            {
                agyArgs.Add("--dangerously-skip-permissions");
            }
            var effortPlan = ReasoningEffortResolver.ResolveForAgent(request.Agent, request.ReasoningEffort);
            var effectiveModel = !string.IsNullOrWhiteSpace(effortPlan.SwappedModelId)
                ? effortPlan.SwappedModelId
                : request.Agent.DefaultModel?.Trim();
            if (!string.IsNullOrWhiteSpace(effectiveModel))
            {
                agyArgs.Add("--model");
                agyArgs.Add(effectiveModel);
            }
            if (!string.IsNullOrWhiteSpace(effortPlan.EffortFlag))
            {
                agyArgs.Add("--effort");
                agyArgs.Add(effortPlan.EffortFlag);
            }
            return agyArgs;
        }

        var cmdLower = Path.GetFileNameWithoutExtension(request.Agent.CommandPath).ToLowerInvariant();
        var idLower = request.Agent.Id.ToLowerInvariant();
        var isGrok = idLower == "grok" || cmdLower is "grok" or "agent";
        var isQoder = idLower.StartsWith("qoder", StringComparison.Ordinal) || cmdLower.StartsWith("qoder", StringComparison.Ordinal);

        var args = new List<string>
        {
            "-p",
            "--output-format", "stream-json"
        };

        if (isGrok)
        {
            args.Add("--include-partial-messages");
            if (!string.IsNullOrWhiteSpace(request.ProviderSessionId))
            {
                args.Add("-r");
                args.Add(request.ProviderSessionId.Trim());
            }
            if (isAuto || string.Equals(request.Agent.PermissionMode, "bypassPermissions", StringComparison.OrdinalIgnoreCase))
            {
                args.Add("--always-approve");
            }
        }
        else if (isQoder)
        {
            if (!string.IsNullOrWhiteSpace(request.ProviderSessionId))
            {
                args.Add("-r");
                args.Add(request.ProviderSessionId.Trim());
            }
            if (isAuto || string.Equals(request.Agent.PermissionMode, "bypassPermissions", StringComparison.OrdinalIgnoreCase))
            {
                args.Add("--dangerously-skip-permissions");
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(request.ProviderSessionId))
            {
                args.Add("--resume");
                args.Add(request.ProviderSessionId.Trim());
            }
            if (isAuto && cmdLower is "gemini" or "qwen")
            {
                args.Add("-y");
            }
        }

        if (!string.IsNullOrWhiteSpace(request.Agent.DefaultModel))
        {
            args.Add("-m");
            args.Add(request.Agent.DefaultModel.Trim());
        }

        return args;
    }

    public static List<AgentStreamEvent> ParseLine(string line, ref bool streamedText, ref bool streamedThinking, bool emittedText = false)
    {
        var trimmed = line.Trim();
        if (string.IsNullOrEmpty(trimmed)) return [];

        if (!trimmed.StartsWith('{'))
        {
            streamedText = true;
            return [new AgentStreamEvent(AgentEventKind.TextDelta, Text: line + "\n")];
        }

        // First delegate to ClaudeCliDriver's compatible JSONL parser for system/stream_event/assistant/user/result
        var claudeEvents = ClaudeCliDriver.ParseLine(trimmed, ref streamedText, ref streamedThinking, emittedText);
        if (claudeEvents.Count > 0)
            return claudeEvents;

        // Handle Gemini / generic stream-json shapes
        var results = new List<AgentStreamEvent>();
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return results;

            if (root.TryGetProperty("event", out var agyEventProp) && agyEventProp.ValueKind == JsonValueKind.String)
            {
                ParseAntigravityEvent(root, agyEventProp.GetString(), ref streamedText, results);
                if (results.Count > 0) return results;
            }

            if (root.TryGetProperty("session_id", out var sidProp) && sidProp.ValueKind == JsonValueKind.String)
            {
                var sid = sidProp.GetString();
                if (!string.IsNullOrEmpty(sid))
                    results.Add(new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: sid));
            }
            else if (root.TryGetProperty("sessionId", out var sid2) && sid2.ValueKind == JsonValueKind.String)
            {
                var sid = sid2.GetString();
                if (!string.IsNullOrEmpty(sid))
                    results.Add(new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: sid));
            }

            var type = root.TryGetProperty("type", out var tp) ? tp.GetString() : null;
            if (type == "message")
            {
                var role = root.TryGetProperty("role", out var rp) ? rp.GetString() : "assistant";
                if (role != "user" && root.TryGetProperty("content", out var cp) && cp.ValueKind == JsonValueKind.String)
                {
                    var txt = cp.GetString();
                    if (!string.IsNullOrEmpty(txt))
                    {
                        streamedText = true;
                        results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: txt));
                    }
                }
            }
            else if (root.TryGetProperty("delta", out var dProp) && dProp.ValueKind == JsonValueKind.String)
            {
                var txt = dProp.GetString();
                if (!string.IsNullOrEmpty(txt))
                {
                    streamedText = true;
                    results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: txt));
                }
            }
            else if (root.TryGetProperty("text", out var tProp) && tProp.ValueKind == JsonValueKind.String)
            {
                var txt = tProp.GetString();
                if (!string.IsNullOrEmpty(txt))
                {
                    streamedText = true;
                    results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: txt));
                }
            }
            else if (root.TryGetProperty("response", out var resProp) && resProp.ValueKind == JsonValueKind.String)
            {
                var txt = resProp.GetString();
                if (!streamedText && !string.IsNullOrEmpty(txt))
                    results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: txt));
                results.Add(new AgentStreamEvent(AgentEventKind.TurnCompleted));
            }
            else if (type == "error")
            {
                var msg = root.TryGetProperty("message", out var mp) ? mp.GetString() : trimmed;
                results.Add(new AgentStreamEvent(AgentEventKind.Error, Text: msg));
            }
        }
        catch
        {
            // Non-parseable JSON line: surface as plain text
            streamedText = true;
            results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: line + "\n"));
        }

        return results;
    }

    private static void ParseAntigravityEvent(
        JsonElement root,
        string? evtName,
        ref bool streamedText,
        List<AgentStreamEvent> results)
    {
        if (root.TryGetProperty("conversation_id", out var cidProp) && cidProp.ValueKind == JsonValueKind.String)
        {
            var cid = cidProp.GetString();
            if (!string.IsNullOrEmpty(cid))
                results.Add(new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: cid));
        }

        if (evtName == "init")
        {
            return;
        }

        if (evtName == "step_update" && root.TryGetProperty("step_update", out var step) && step.ValueKind == JsonValueKind.Object)
        {
            var stepType = step.TryGetProperty("step_type", out var stProp) ? stProp.GetString() : null;
            var state = step.TryGetProperty("state", out var stateProp) ? stateProp.GetString() : null;
            var stepIndex = step.TryGetProperty("step_index", out var idxProp) && idxProp.TryGetInt32(out var idx) ? idx : 0;

            if (stepType == "agent_response" && step.TryGetProperty("text_delta", out var tdProp) && tdProp.ValueKind == JsonValueKind.String)
            {
                var delta = tdProp.GetString();
                if (!string.IsNullOrEmpty(delta))
                {
                    streamedText = true;
                    results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: delta));
                }
            }
            else if (stepType is "thinking" or "reasoning" && step.TryGetProperty("text_delta", out var thought) &&
                     thought.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(thought.GetString()))
            {
                results.Add(new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: thought.GetString()));
            }
            else if (stepType == "tool")
            {
                var toolName = step.TryGetProperty("tool_name", out var tnProp) ? tnProp.GetString() : null;
                var hasInfo = step.TryGetProperty("tool_info", out var info) && info.ValueKind == JsonValueKind.Object;
                if (string.IsNullOrWhiteSpace(toolName) && hasInfo && info.TryGetProperty("name", out var infoName))
                    toolName = infoName.GetString();
                toolName ??= "tool";

                var callId = $"agy-step-{stepIndex}";
                if (string.Equals(state, "ACTIVE", StringComparison.OrdinalIgnoreCase))
                {
                    var input = hasInfo && info.TryGetProperty("parameters", out var paramProp)
                        ? paramProp.GetRawText()
                        : string.Empty;
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolCall, ToolName: toolName, ToolCallId: callId, ToolInput: input));
                }
                else if (string.Equals(state, "DONE", StringComparison.OrdinalIgnoreCase))
                {
                    var isErr = hasInfo && info.TryGetProperty("error", out var errObj) && errObj.ValueKind == JsonValueKind.Object;
                    string output = string.Empty;
                    if (isErr && info.TryGetProperty("error", out var errProp))
                    {
                        output = errProp.TryGetProperty("message", out var msgProp) ? (msgProp.GetString() ?? errProp.GetRawText()) : errProp.GetRawText();
                    }
                    else if (hasInfo && info.TryGetProperty("output", out var outProp))
                    {
                        output = outProp.ValueKind == JsonValueKind.String ? (outProp.GetString() ?? string.Empty) : outProp.GetRawText();
                    }
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolResult, ToolName: toolName, ToolCallId: callId, ToolOutput: output, IsError: isErr));
                }
            }
            return;
        }

        if (evtName == "result" && root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object)
        {
            if (res.TryGetProperty("conversation_id", out var rCid) && rCid.ValueKind == JsonValueKind.String)
            {
                var cid = rCid.GetString();
                if (!string.IsNullOrEmpty(cid))
                    results.Add(new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: cid));
            }

            int? inTokens = null, outTokens = null;
            if (res.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("input_tokens", out var inProp) && inProp.TryGetInt32(out var iv)) inTokens = iv;
                if (usage.TryGetProperty("output_tokens", out var outProp) && outProp.TryGetInt32(out var ov)) outTokens = ov;
            }

            var status = res.TryGetProperty("status", out var sProp) ? sProp.GetString() : "SUCCESS";
            if (!string.IsNullOrEmpty(status) && !string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
            {
                var errMsg = res.TryGetProperty("error", out var ep) ? ep.GetString() : null;
                results.Add(new AgentStreamEvent(AgentEventKind.Error, Text: errMsg ?? $"Antigravity CLI 结束状态: {status}"));
                return;
            }

            if (!streamedText && res.TryGetProperty("response", out var respProp) && respProp.ValueKind == JsonValueKind.String)
            {
                var resp = respProp.GetString();
                if (!string.IsNullOrEmpty(resp))
                {
                    streamedText = true;
                    results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: resp));
                }
            }

            results.Add(new AgentStreamEvent(AgentEventKind.TurnCompleted, InputTokens: inTokens, OutputTokens: outTokens));
        }
    }
}
