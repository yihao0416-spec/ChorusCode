using System.Text.Json;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Runs OpenAI Codex CLI (codex exec --json / codex exec resume &lt;id&gt; --json)
/// with stdin prompting and JSONL event parsing.
/// </summary>
public sealed class CodexCliDriver : IAgentDriver
{
    public AgentDriverType DriverType => AgentDriverType.Codex;

    public IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request)
    {
        return CliProcessHelper.RunStreamAsync(request, BuildArgs(request), "Codex CLI", request.Prompt,
            new JsonLineParser(ParseObject));
    }

    public static List<string> BuildArgs(AgentRunRequest request)
    {
        var args = new List<string> { "exec" };
        if (!string.IsNullOrWhiteSpace(request.ProviderSessionId))
        {
            args.Add("resume");
            args.Add(request.ProviderSessionId.Trim());
            args.Add("--json");
            args.Add("--skip-git-repo-check");
        }
        else
        {
            args.Add("--json");
            args.Add("--skip-git-repo-check");
            CliProcessHelper.AddOption(args, "-C", request.WorkingDirectory);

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
                     (effectivePolicy == PermissionPolicies.Auto &&
                      (string.IsNullOrWhiteSpace(perm) || string.Equals(perm, "default", StringComparison.OrdinalIgnoreCase))))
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
            AddConfig(args, "model_provider=\"chorus_provider\"");
            AddConfig(args, $"model_providers.chorus_provider.name={JsonSerializer.Serialize(provName)}");
            AddConfig(args, $"model_providers.chorus_provider.base_url={JsonSerializer.Serialize(bp.BaseUrl)}");
            if (!string.IsNullOrWhiteSpace(bp.ApiKey))
                AddConfig(args, "model_providers.chorus_provider.env_key=\"CHORUS_PROVIDER_API_KEY\"");
            AddConfig(args, $"model_providers.chorus_provider.wire_api=\"{wireApi}\"");
        }

        CliProcessHelper.AddOption(args, "-m", request.Agent.DefaultModel);
        var effortPlan = ReasoningEffortResolver.ResolveForAgent(request.Agent, request.ReasoningEffort);
        if (!string.IsNullOrWhiteSpace(effortPlan.EffortFlag))
            AddConfig(args, $"model_reasoning_effort={effortPlan.EffortFlag}");

        args.Add("-"); // Read prompt from stdin
        return args;
    }

    private static void AddConfig(List<string> args, string value)
    {
        args.Add("-c");
        args.Add(value);
    }

    public static List<AgentStreamEvent> ParseLine(string line) => JsonLineParser.ParseLine(line, ParseObject);

    private static void ParseObject(JsonElement root, List<AgentStreamEvent> results)
    {
        switch (root.Str("type"))
        {
            case "thread.started":
            {
                results.AddSession(root.Str("thread_id"));
                break;
            }
            case "item.started":
            case "item.completed":
            {
                if (!root.TryProp("item", out var item) || item.ValueKind != JsonValueKind.Object)
                    break;
                ParseItem(root.Str("type") == "item.completed", item, results);
                break;
            }
            case "turn.completed":
            {
                int? inTok = null;
                int? outTok = null;
                if (root.TryProp("usage", out var usage))
                {
                    inTok = usage.Int("input_tokens");
                    outTok = usage.Int("output_tokens");
                }
                results.Add(new AgentStreamEvent(AgentEventKind.TurnCompleted,
                    InputTokens: inTok, OutputTokens: outTok));
                break;
            }
            case "turn.failed":
            case "error":
            {
                var message = root.TryProp("message", out var mp)
                    ? mp.ErrorText()
                    : root.TryProp("error", out var ep) ? ep.ErrorText() : null;
                results.Add(new AgentStreamEvent(AgentEventKind.Error, Text: message ?? "Codex 执行失败"));
                break;
            }
        }
    }

    private static void ParseItem(bool isCompleted, JsonElement item, List<AgentStreamEvent> results)
    {
        var itemType = item.Str("type");
        var itemId = item.Str("id") ?? "";

        switch (itemType)
        {
            case "agent_message" when isCompleted:
                results.AddText(AgentEventKind.TextDelta, item.Str("text"));
                break;
            case "reasoning":
                if (!isCompleted)
                    results.Add(new AgentStreamEvent(AgentEventKind.Phase, Text: "thinking"));
                else
                    results.AddText(AgentEventKind.ThinkingDelta, item.Str("text"), startsThinkingBlock: true);
                break;
            case "command_execution":
            {
                var cmd = item.Str("command") ?? "";
                if (!isCompleted)
                {
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolCall,
                        ToolCallId: itemId, ToolName: "bash", ToolInput: cmd));
                }
                else
                {
                    var output = item.Str("aggregated_output") ?? "";
                    var exitCode = item.Int("exit_code") ?? 0;
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolResult,
                        ToolCallId: itemId, ToolName: "bash", ToolInput: cmd, ToolOutput: output,
                        IsError: exitCode != 0, ExitCode: exitCode));
                }
                break;
            }
            case "web_search":
            {
                var query = item.Str("query");
                if (string.IsNullOrEmpty(query) && item.TryProp("action", out var action))
                    query = action.GetRawText();
                results.Add(new AgentStreamEvent(
                    isCompleted ? AgentEventKind.ToolResult : AgentEventKind.ToolCall,
                    ToolCallId: itemId, ToolName: "web_search", ToolInput: query));
                break;
            }
            case "file_change":
            {
                var changes = item.TryProp("changes", out var ch) ? ch.GetRawText() : "[]";
                if (!isCompleted)
                {
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolCall,
                        ToolCallId: itemId, ToolName: "file_change", ToolInput: changes));
                }
                else
                {
                    var status = item.Str("status") ?? "completed";
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolResult,
                        ToolCallId: itemId, ToolName: "file_change", ToolInput: changes,
                        ToolOutput: status, IsError: status == "failed"));
                }
                break;
            }
            case "mcp_tool_call":
            {
                var tool = item.Str("tool") ?? "mcp";
                if (!isCompleted)
                {
                    var arguments = item.TryProp("arguments", out var ap) ? ap.GetRawText() : "{}";
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolCall,
                        ToolCallId: itemId, ToolName: tool, ToolInput: arguments));
                }
                else
                {
                    var error = item.TryProp("error", out var ep) && ep.ValueKind != JsonValueKind.Null
                        ? ep.ErrorText() : null;
                    var result = item.TryProp("result", out var rp) ? rp.GetRawText() : "";
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolResult,
                        ToolCallId: itemId, ToolName: tool, ToolOutput: error ?? result, IsError: error is not null));
                }
                break;
            }
        }
    }
}
