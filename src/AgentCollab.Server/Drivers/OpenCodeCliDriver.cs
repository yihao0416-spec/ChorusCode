using System.Text.Json;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Runs OpenCode CLI (opencode run --format json) with multi-turn --session continuity.
/// </summary>
public sealed class OpenCodeCliDriver : IAgentDriver
{
    public AgentDriverType DriverType => AgentDriverType.OpenCode;

    public IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request)
    {
        var args = BuildArgs(request, out var passViaStdin);
        var env = CliProcessHelper.BuildAgentEnvironment(request.Agent);
        if (request.IsTranslation)
            env["OPENCODE_PERMISSION"] = "{\"*\":\"deny\"}";

        return CliProcessHelper.RunStreamAsync(request, args, "OpenCode CLI", passViaStdin ? request.Prompt : null,
            new JsonLineParser(ParseObject, deduplicateTools: true), env);
    }

    public static List<string> BuildArgs(AgentRunRequest request, out bool passViaStdin)
    {
        var args = new List<string> { "run", "--format", "json", "--thinking" };
        CliProcessHelper.AddOption(args, "--session", request.ProviderSessionId);

        if (request.Agent.BorrowedProvider is { } bp && !string.IsNullOrWhiteSpace(bp.ModelId))
            CliProcessHelper.AddOption(args, "--model", $"chorus_provider/{bp.ModelId}");
        else
            CliProcessHelper.AddOption(args, "--model", request.Agent.DefaultModel);

        var effortPlan = ReasoningEffortResolver.ResolveForAgent(request.Agent, request.ReasoningEffort);
        CliProcessHelper.AddOption(args, "--variant", effortPlan.EffortFlag);

        var perm = request.Agent.PermissionMode?.Trim();
        var effectivePolicy = PermissionPolicies.Normalize(request.PermissionPolicy);
        if (string.Equals(perm, "bypassPermissions", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(perm, "auto", StringComparison.OrdinalIgnoreCase) ||
            (effectivePolicy == PermissionPolicies.Auto &&
             (string.IsNullOrWhiteSpace(perm) || string.Equals(perm, "default", StringComparison.OrdinalIgnoreCase))))
        {
            args.Add("--auto");
        }

        // OpenCode reads large or multiline messages from stdin cleanly.
        passViaStdin = request.Prompt.Length > 8000 || request.Prompt.Contains('\n');
        if (!passViaStdin)
            args.Add(request.Prompt);

        return args;
    }

    public static List<AgentStreamEvent> ParseLine(string line) => JsonLineParser.ParseLine(line, ParseObject);

    private static void ParseObject(JsonElement root, List<AgentStreamEvent> results)
    {
        results.AddSession(root.Str("sessionID"));
        root.TryProp("part", out var part);

        switch (root.Str("type"))
        {
            case "text":
                results.AddText(AgentEventKind.TextDelta, part.Str("text") ?? root.Str("text"));
                break;
            case "reasoning":
                results.AddText(AgentEventKind.ThinkingDelta,
                    part.Str("text") ?? root.Str("text"), startsThinkingBlock: true);
                break;
            case "tool_use":
            {
                if (part.ValueKind != JsonValueKind.Object ||
                    !part.TryProp("state", out var state) ||
                    state.ValueKind != JsonValueKind.Object)
                    break;

                var callId = part.Str("callID") ?? "";
                var tool = part.Str("tool") ?? "tool";
                var status = state.Str("status");
                var input = state.TryProp("input", out var ip) ? ip.GetRawText() : "{}";

                if (status is "pending" or "running")
                {
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolCall,
                        ToolCallId: callId, ToolName: tool, ToolInput: input));
                }
                else if (status is "completed" or "error")
                {
                    var output = state.TryProp("output", out var op)
                        ? op.ErrorText()
                        : state.TryProp("error", out var ep) ? ep.ErrorText() : null;
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolCall,
                        ToolCallId: callId, ToolName: tool, ToolInput: input));
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolResult,
                        ToolCallId: callId, ToolName: tool, ToolInput: input, ToolOutput: output ?? "", IsError: status == "error"));
                }
                break;
            }
            case "step_finish":
            {
                if (part.ValueKind != JsonValueKind.Object || part.Str("reason") != "stop")
                    break;
                int? inTok = null;
                int? outTok = null;
                if (part.TryProp("tokens", out var tokens))
                {
                    inTok = tokens.Int("input");
                    outTok = tokens.Int("output");
                }
                results.Add(new AgentStreamEvent(AgentEventKind.TurnCompleted,
                    CostUsd: part.Double("cost"), InputTokens: inTok, OutputTokens: outTok));
                break;
            }
            case "error":
            {
                var message = root.TryProp("error", out var err) ? err.ErrorText() : null;
                results.Add(new AgentStreamEvent(AgentEventKind.Error, Text: message ?? "OpenCode 执行错误"));
                break;
            }
        }
    }
}
