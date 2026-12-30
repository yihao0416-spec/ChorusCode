using System.Text.Json;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Generic driver for -p --output-format stream-json coding CLIs
/// (such as Grok Build CLI, Qoder CLI, Qoder CN, Gemini CLI, Antigravity, etc.), with plain-text fallback.
/// </summary>
public sealed class GenericStreamJsonDriver : IAgentDriver
{
    public AgentDriverType DriverType => AgentDriverType.StreamJson;

    public IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request)
    {
        var standardInput = IsAntigravity(request.Agent)
            ? JsonSerializer.Serialize(new
            {
                @event = "user",
                message = new { content = request.Prompt }
            }) + Environment.NewLine
            : request.Prompt;

        return CliProcessHelper.RunStreamAsync(request, BuildArgs(request), request.Agent.Name, standardInput,
            new GenericParser());
    }

    public static bool IsAntigravity(AgentConfig agent)
    {
        var fileName = Path.GetFileNameWithoutExtension(agent.CommandPath);
        return string.Equals(agent.Id, "antigravity", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fileName, "agy", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fileName, "antigravity", StringComparison.OrdinalIgnoreCase);
    }

    public static List<string> BuildArgs(AgentRunRequest request)
    {
        var isAuto = PermissionPolicies.Normalize(request.PermissionPolicy) == PermissionPolicies.Auto;
        var permBypass = string.Equals(request.Agent.PermissionMode, "bypassPermissions", StringComparison.OrdinalIgnoreCase);

        if (IsAntigravity(request.Agent))
        {
            var agyArgs = new List<string> { "--input-format", "stream-json", "--output-format", "stream-json" };
            CliProcessHelper.AddOption(agyArgs, "--conversation", request.ProviderSessionId);
            if (request.IsTranslation)
            {
                agyArgs.AddRange(["--mode", "plan", "--sandbox", "--disable-slash-commands"]);
            }
            else if (isAuto || permBypass)
            {
                agyArgs.Add("--dangerously-skip-permissions");
            }

            var effortPlan = ReasoningEffortResolver.ResolveForAgent(request.Agent, request.ReasoningEffort);
            var effectiveModel = !string.IsNullOrWhiteSpace(effortPlan.SwappedModelId)
                ? effortPlan.SwappedModelId
                : request.Agent.DefaultModel;
            CliProcessHelper.AddOption(agyArgs, "--model", effectiveModel);
            CliProcessHelper.AddOption(agyArgs, "--effort", effortPlan.EffortFlag);
            return agyArgs;
        }

        var cmdLower = Path.GetFileNameWithoutExtension(request.Agent.CommandPath).ToLowerInvariant();
        var idLower = request.Agent.Id.ToLowerInvariant();
        var isGrok = idLower == "grok" || cmdLower is "grok" or "agent";
        var isQoder = idLower.StartsWith("qoder", StringComparison.Ordinal) ||
                      cmdLower.StartsWith("qoder", StringComparison.Ordinal);

        var args = new List<string> { "-p", "--output-format", "stream-json" };
        if (isGrok)
        {
            args.Add("--include-partial-messages");
            CliProcessHelper.AddOption(args, "-r", request.ProviderSessionId);
            if (isAuto || permBypass)
                args.Add("--always-approve");
        }
        else if (isQoder)
        {
            CliProcessHelper.AddOption(args, "-r", request.ProviderSessionId);
            if (isAuto || permBypass)
                args.Add("--dangerously-skip-permissions");
        }
        else
        {
            CliProcessHelper.AddOption(args, "--resume", request.ProviderSessionId);
            if (isAuto && cmdLower is "gemini" or "qwen")
                args.Add("-y");
        }

        CliProcessHelper.AddOption(args, "-m", request.Agent.DefaultModel);
        return args;
    }

    public static List<AgentStreamEvent> ParseLine(
        string line, ref bool streamedText, ref bool streamedThinking, bool emittedText = false)
    {
        var results = new List<AgentStreamEvent>();
        ParseGenericLine(line, results, ref streamedText, ref streamedThinking, emittedText);
        return results;
    }

    private static void ParseGenericLine(
        string line,
        List<AgentStreamEvent> results,
        ref bool streamedText,
        ref bool streamedThinking,
        bool emittedText)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0) return;

        if (!trimmed.StartsWith('{') || !CliJson.TryParseObject(trimmed, out var doc))
        {
            streamedText = true;
            results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: line + "\n"));
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.Str("event") is { } agyEvent)
            {
                ParseAntigravityEvent(root, agyEvent, results, ref streamedText);
                return;
            }

            var type = root.Str("type");
            // Claude uses result.result while generic CLIs may use result.response; do not let Claude's
            // TurnCompleted-only result handling swallow an unstreamed response payload.
            var genericResponseResult = type == "result" &&
                root.TryProp("response", out _) &&
                !root.TryProp("result", out _) &&
                !root.Bool("is_error");

            if (!genericResponseResult &&
                ClaudeCliDriver.ParseClaudeObject(root, results, ref streamedText, ref streamedThinking, emittedText))
                return;

            results.AddSession(root.Str("session_id") ?? root.Str("sessionId"));

            if (type == "message")
            {
                var role = root.Str("role") ?? "assistant";
                if (role != "user")
                {
                    var text = root.Str("content");
                    if (!string.IsNullOrEmpty(text))
                    {
                        streamedText = true;
                        results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: text));
                    }
                }
            }
            else if (root.Str("delta") is { Length: > 0 } delta)
            {
                streamedText = true;
                results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: delta));
            }
            else if (root.Str("text") is { Length: > 0 } text)
            {
                streamedText = true;
                results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: text));
            }
            else if (root.Str("response") is { } response)
            {
                if (!streamedText && !emittedText && !string.IsNullOrEmpty(response))
                {
                    streamedText = true;
                    results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: response));
                }
                results.Add(new AgentStreamEvent(AgentEventKind.TurnCompleted));
            }
            else if (type == "error")
            {
                results.Add(new AgentStreamEvent(AgentEventKind.Error, Text: root.TextOf("message") ?? trimmed));
            }
        }
    }

    private static void ParseAntigravityEvent(
        JsonElement root,
        string evtName,
        List<AgentStreamEvent> results,
        ref bool streamedText)
    {
        root.TryProp("result", out var res);
        var resultSession = res.ValueKind == JsonValueKind.Object ? res.Str("conversation_id") : null;
        results.AddSession(root.Str("conversation_id") ?? resultSession);

        if (evtName == "init") return;

        if (evtName == "step_update" &&
            root.TryProp("step_update", out var step) &&
            step.ValueKind == JsonValueKind.Object)
        {
            var stepType = step.Str("step_type");
            var state = step.Str("state");
            var stepIndex = step.Int("step_index") ?? 0;

            if (stepType == "agent_response")
            {
                var delta = step.Str("text_delta");
                if (!string.IsNullOrEmpty(delta))
                {
                    streamedText = true;
                    results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: delta));
                }
            }
            else if (stepType is "thinking" or "reasoning")
            {
                results.AddText(AgentEventKind.ThinkingDelta, step.Str("text_delta"));
            }
            else if (stepType == "tool")
            {
                var hasInfo = step.TryProp("tool_info", out var info) && info.ValueKind == JsonValueKind.Object;
                var toolName = step.Str("tool_name");
                if (string.IsNullOrWhiteSpace(toolName) && hasInfo)
                    toolName = info.Str("name");
                toolName ??= "tool";

                var callId = $"agy-step-{stepIndex}";
                if (string.Equals(state, "ACTIVE", StringComparison.OrdinalIgnoreCase))
                {
                    var input = hasInfo && info.TryProp("parameters", out var paramProp)
                        ? paramProp.GetRawText()
                        : string.Empty;
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolCall,
                        ToolName: toolName, ToolCallId: callId, ToolInput: input));
                }
                else if (string.Equals(state, "DONE", StringComparison.OrdinalIgnoreCase))
                {
                    var isErr = hasInfo && info.TryProp("error", out var errObj) &&
                                errObj.ValueKind == JsonValueKind.Object;
                    var toolOutput = string.Empty;
                    if (isErr && info.TryProp("error", out var errProp))
                    {
                        toolOutput = errProp.TextOf("message") ?? errProp.GetRawText();
                    }
                    else if (hasInfo && info.TryProp("output", out var outProp))
                    {
                        toolOutput = outProp.Text() ?? string.Empty;
                    }
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolResult,
                        ToolName: toolName, ToolCallId: callId, ToolOutput: toolOutput, IsError: isErr));
                }
            }
            return;
        }

        if (evtName != "result" || res.ValueKind != JsonValueKind.Object) return;

        res.TryProp("usage", out var usage);
        var status = res.Str("status") ?? "SUCCESS";
        if (!string.IsNullOrEmpty(status) && !string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
        {
            var errMsg = res.TryProp("error", out var ep) ? ep.ErrorText() : null;
            results.Add(new AgentStreamEvent(AgentEventKind.Error,
                Text: errMsg ?? $"Antigravity CLI 结束状态: {status}"));
            return;
        }

        if (!streamedText && res.Str("response") is { Length: > 0 } resp)
        {
            streamedText = true;
            results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: resp));
        }
        results.Add(new AgentStreamEvent(AgentEventKind.TurnCompleted, InputTokens: usage.Int("input_tokens"), OutputTokens: usage.Int("output_tokens")));
    }

    private sealed class GenericParser : CliStreamParser
    {
        private bool _streamedText, _streamedThinking;
        protected override void Parse(string line, List<AgentStreamEvent> output) =>
            ParseGenericLine(line, output, ref _streamedText, ref _streamedThinking, EmittedText);
    }
}
