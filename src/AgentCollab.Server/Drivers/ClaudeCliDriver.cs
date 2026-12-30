using System.Text.Json;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Runs Claude Code CLI (claude -p --output-format stream-json --verbose --include-partial-messages)
/// with stdin prompting and multi-turn --resume session continuity.
/// </summary>
public sealed class ClaudeCliDriver : IAgentDriver
{
    public AgentDriverType DriverType => AgentDriverType.Claude;

    public async IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request)
    {
        var parser = new ClaudeParser();
        await foreach (var evt in RunAttemptAsync(request, request.ProviderSessionId, request.Prompt, parser))
            yield return evt;

        if (!parser.ConversationMissing)
            yield break;

        if (request.CancellationToken.IsCancellationRequested ||
            string.IsNullOrWhiteSpace(request.FreshSessionPrompt))
        {
            yield return new AgentStreamEvent(AgentEventKind.Error,
                Text: "Claude 原生会话已失效；请重试以使用对话历史创建新会话。");
            yield break;
        }

        await foreach (var evt in RunAttemptAsync(request, null, request.FreshSessionPrompt, new ClaudeParser()))
            yield return evt;
    }

    private static async IAsyncEnumerable<AgentStreamEvent> RunAttemptAsync(
        AgentRunRequest request,
        string? providerSessionId,
        string prompt,
        ClaudeParser parser)
    {
        var attemptRequest = request with { ProviderSessionId = providerSessionId };
        var isResume = !string.IsNullOrWhiteSpace(providerSessionId);
        List<AgentStreamEvent>? deferredErrors = null;

        await foreach (var evt in CliProcessHelper.RunStreamAsync(attemptRequest, BuildArgs(attemptRequest), "Claude CLI", prompt, parser))
        {
            if (isResume && evt.Kind == AgentEventKind.Error)
                (deferredErrors ??= []).Add(evt);
            else
                yield return evt;
        }

        // Only replay a rejected session before any user-visible text or tool side effects were emitted.
        // Holding Error events until process exit lets us recover without leaking the first attempt's error.
        if (isResume && !parser.SawTextOrTool &&
            (ContainsMissingSession(parser.Stderr) || deferredErrors?.Any(e => ContainsMissingSession(e.Text)) == true))
        {
            parser.ConversationMissing = true;
            yield break;
        }

        if (deferredErrors is not null)
        {
            foreach (var evt in deferredErrors)
                yield return evt;
        }
    }

    private static bool ContainsMissingSession(string? text) =>
        text?.Contains("No conversation found with session ID:", StringComparison.OrdinalIgnoreCase) == true;

    public static List<string> BuildArgs(AgentRunRequest request)
    {
        var args = new List<string>
        {
            "-p", "--output-format", "stream-json", "--verbose", "--include-partial-messages"
        };
        CliProcessHelper.AddOption(args, "--resume", request.ProviderSessionId);
        CliProcessHelper.AddOption(args, "--model", request.Agent.DefaultModel);

        var effortPlan = ReasoningEffortResolver.ResolveForAgent(request.Agent, request.ReasoningEffort);
        CliProcessHelper.AddOption(args, "--effort", effortPlan.EffortFlag);

        if (request.IsTranslation)
        {
            args.AddRange(["--tools", "", "--strict-mcp-config", "--disable-slash-commands", "--no-session-persistence"]);
            return args;
        }

        var perm = request.Agent.PermissionMode?.Trim();
        var effectivePolicy = PermissionPolicies.Normalize(request.PermissionPolicy);
        if (string.Equals(perm, "bypassPermissions", StringComparison.OrdinalIgnoreCase) ||
            (effectivePolicy == PermissionPolicies.Auto &&
             (string.IsNullOrWhiteSpace(perm) || string.Equals(perm, "default", StringComparison.OrdinalIgnoreCase))))
        {
            args.Add("--dangerously-skip-permissions");
        }
        else if (!string.IsNullOrWhiteSpace(perm) && !string.Equals(perm, "default", StringComparison.OrdinalIgnoreCase))
        {
            CliProcessHelper.AddOption(args, "--permission-mode", perm);
        }

        return args;
    }

    public static List<AgentStreamEvent> ParseLine(
        string line, ref bool streamedText, ref bool streamedThinking, bool emittedText = false)
    {
        var results = new List<AgentStreamEvent>();
        if (CliJson.TryParseObject(line, out var doc))
        {
            using (doc)
                ParseClaudeObject(doc.RootElement, results, ref streamedText, ref streamedThinking, emittedText);
        }
        return results;
    }

    /// <summary>
    /// Parses a Claude-compatible JSON object. Returns true when the root type belongs to the Claude
    /// protocol (even if this particular event produces no output events).
    /// </summary>
    internal static bool ParseClaudeObject(
        JsonElement root,
        List<AgentStreamEvent> results,
        ref bool streamedText,
        ref bool streamedThinking,
        bool emittedText)
    {
        var type = root.Str("type");
        switch (type)
        {
            case "system":
            {
                results.AddSession(root.Str("session_id"));
                return true;
            }
            case "stream_event":
            {
                if (!root.TryProp("event", out var ev) || ev.ValueKind != JsonValueKind.Object) return true;
                var evType = ev.Str("type");
                if (evType == "message_start")
                {
                    streamedText = false;
                    streamedThinking = false;
                }
                else if (evType == "content_block_start" &&
                         ev.TryProp("content_block", out var start) &&
                         start.Str("type") == "thinking")
                {
                    streamedThinking = false;
                }
                else if (evType == "content_block_delta" &&
                         ev.TryProp("delta", out var delta) &&
                         delta.ValueKind == JsonValueKind.Object)
                {
                    var deltaType = delta.Str("type");
                    if (deltaType == "text_delta")
                    {
                        var text = delta.Str("text");
                        if (!string.IsNullOrEmpty(text))
                        {
                            streamedText = true;
                            results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: text));
                        }
                    }
                    else if (deltaType == "thinking_delta")
                    {
                        var thinking = delta.Str("thinking");
                        if (!string.IsNullOrEmpty(thinking))
                        {
                            results.Add(new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: thinking)
                            {
                                StartsThinkingBlock = !streamedThinking
                            });
                            streamedThinking = true;
                        }
                    }
                }
                return true;
            }
            case "assistant":
            {
                if (!root.TryProp("message", out var msg) ||
                    !msg.TryProp("content", out var content) ||
                    content.ValueKind != JsonValueKind.Array)
                    return true;

                var emitText = !streamedText;
                var emitThinking = !streamedThinking;
                foreach (var block in content.EnumerateArray())
                {
                    var blockType = block.Str("type");
                    if (blockType == "tool_use")
                    {
                        var id = block.Str("id") ?? "";
                        var name = block.Str("name") ?? "tool";
                        var input = block.TryProp("input", out var inp) ? inp.GetRawText() : "{}";
                        results.Add(new AgentStreamEvent(AgentEventKind.ToolCall,
                            ToolCallId: id, ToolName: name, ToolInput: input));
                    }
                    else if (blockType == "thinking" && emitThinking)
                    {
                        var thinking = block.Str("thinking");
                        if (!string.IsNullOrEmpty(thinking))
                        {
                            results.Add(new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: thinking)
                            {
                                StartsThinkingBlock = true
                            });
                            streamedThinking = true;
                        }
                    }
                    else if (blockType == "text" && emitText)
                    {
                        var text = block.Str("text");
                        if (!string.IsNullOrEmpty(text))
                        {
                            results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: text));
                            streamedText = true;
                        }
                    }
                }
                return true;
            }
            case "user":
            {
                if (!root.TryProp("message", out var msg) ||
                    !msg.TryProp("content", out var content) ||
                    content.ValueKind != JsonValueKind.Array)
                    return true;

                foreach (var block in content.EnumerateArray())
                {
                    if (block.Str("type") != "tool_result") continue;
                    // Some providers omit message_start between the tool result and the next reply.
                    streamedText = streamedThinking = false;
                    var id = block.Str("tool_use_id") ?? "";
                    results.Add(new AgentStreamEvent(AgentEventKind.ToolResult,
                        ToolCallId: id, ToolOutput: ExtractToolResultText(block), IsError: block.Bool("is_error")));
                }
                return true;
            }
            case "result":
            {
                results.AddSession(root.Str("session_id"));
                var resultText = root.Str("result");
                root.TryProp("usage", out var usage);
                var inTok = usage.Int("input_tokens");
                var outTok = usage.Int("output_tokens");
                var cost = root.Double("total_cost_usd");

                if (root.Bool("is_error"))
                {
                    results.Add(new AgentStreamEvent(AgentEventKind.Error,
                        Text: resultText ?? "Claude 执行出错", CostUsd: cost, InputTokens: inTok, OutputTokens: outTok));
                }
                else
                {
                    if (!emittedText && !streamedText && !string.IsNullOrEmpty(resultText))
                        results.Add(new AgentStreamEvent(AgentEventKind.TextDelta, Text: resultText));
                    results.Add(new AgentStreamEvent(AgentEventKind.TurnCompleted,
                        CostUsd: cost, InputTokens: inTok, OutputTokens: outTok));
                }
                return true;
            }
            default:
                return false;
        }
    }

    private static string ExtractToolResultText(JsonElement block)
    {
        if (!block.TryProp("content", out var content)) return string.Empty;
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? string.Empty;
        if (content.ValueKind != JsonValueKind.Array) return content.GetRawText();

        var parts = new List<string>();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && item.TryProp("text", out _))
                parts.Add(item.TextOf("text") ?? string.Empty);
            else
                parts.Add(item.GetRawText());
        }
        return string.Join("\n", parts);
    }

    private sealed class ClaudeParser : CliStreamParser
    {
        private bool _streamedText, _streamedThinking;
        public bool ConversationMissing { get; set; }

        protected override void Parse(string line, List<AgentStreamEvent> output)
        {
            if (CliJson.TryParseObject(line, out var doc))
            {
                using (doc)
                    ParseClaudeObject(doc.RootElement, output, ref _streamedText, ref _streamedThinking, EmittedText);
            }
        }
    }
}
