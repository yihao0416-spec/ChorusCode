using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Orchestration;

/// <summary>
/// Ordered tools and interleaved text/thinking/tool blocks shared by MessageTrace (turn thread)
/// and EventBus (guarded by room gate). Instances are not internally synchronized.
/// </summary>
internal sealed class TraceBuffer
{
    private readonly List<SpanEntry> _spans = [];
    private readonly Dictionary<string, int> _toolIndex = new(StringComparer.Ordinal);
    public StringBuilder Text { get; } = new();

    public StringBuilder Thinking { get; } = new();
    public List<ToolCallEntry> Tools { get; } = [];

    public ToolCallEntry? FindTool(string? id) =>
        id is not null && _toolIndex.TryGetValue(id, out var index) ? Tools[index] : null;

    public void AddOrUpdateTool(ToolCallEntry tool)
    {
        if (_toolIndex.TryGetValue(tool.Id, out var index))
        {
            Tools[index] = tool;
            return;
        }
        _toolIndex[tool.Id] = Tools.Count;
        Tools.Add(tool);
        _spans.Add(new SpanEntry("tool", 0, 0, tool.Id));
    }

    public void AppendThinking(string delta)
    {
        if (delta.Length == 0) return;
        var start = Thinking.Length;
        Thinking.Append(delta);
        AppendSpan("thinking", start, delta.Length);
    }

    public void AppendTextDelta(string delta, int sepLen)
    {
        if (delta.Length == 0) return;
        sepLen = Math.Clamp(sepLen, 0, delta.Length);
        var start = Text.Length + sepLen;
        Text.Append(delta);
        AppendSpan("text", start, delta.Length - sepLen);
    }

    public void RecordText(int start, int length) => AppendSpan("text", start, length);

    public List<MessageBlock> GetBlocks()
    {
        var result = new List<MessageBlock>(_spans.Count);
        foreach (var span in _spans)
            result.Add(new MessageBlock(span.Kind, span.Start, span.Length, span.ToolId));
        return result;
    }

    public string SerializeBlocks(string finalContent, JsonSerializerOptions options)
    {
        var result = new List<MessageBlock>(_spans.Count + 1);
        var coveredEnd = 0;
        foreach (var span in _spans)
        {
            var length = span.Length;
            if (span.Kind == "text")
            {
                if (span.Start >= finalContent.Length) continue;
                length = Math.Min(length, finalContent.Length - span.Start);
                if (length <= 0) continue;
                coveredEnd = Math.Max(coveredEnd, span.Start + length);
            }
            result.Add(new MessageBlock(span.Kind, span.Start, length, span.ToolId));
        }
        if (finalContent.Length > coveredEnd)
        {
            var start = coveredEnd;
            while (start < finalContent.Length && finalContent[start] is '\r' or '\n') start++;
            if (start < finalContent.Length && !finalContent.AsSpan(start).IsWhiteSpace())
                AppendSpan(result, start, finalContent.Length - start);
        }
        return result.Count == 0 ? "[]" : JsonSerializer.Serialize(result, options);
    }

    public void ApplyTo(ChatMessage message, JsonSerializerOptions options)
    {
        message.Content = Text.ToString();
        message.Thinking = Thinking.ToString();
        message.ToolCallsJson = Tools.Count == 0 ? "[]" : JsonSerializer.Serialize(Tools, options);
        message.BlocksJson = SerializeBlocks(message.Content, options);
    }

    private void AppendSpan(string kind, int start, int length)
    {
        if (length <= 0 || start < 0) return;
        if (_spans.Count > 0 && _spans[^1].Kind == kind && _spans[^1].Start + _spans[^1].Length == start)
        {
            var last = _spans[^1];
            last.Length += length;
            _spans[^1] = last;
        }
        else _spans.Add(new SpanEntry(kind, start, length, null));
    }

    private static void AppendSpan(List<MessageBlock> blocks, int start, int length)
    {
        if (blocks.Count > 0 && blocks[^1].Kind == "text" && blocks[^1].Start + blocks[^1].Length == start)
            blocks[^1] = blocks[^1] with { Length = blocks[^1].Length + length };
        else blocks.Add(new MessageBlock("text", start, length));
    }

    private record struct SpanEntry(string Kind, int Start, int Length, string? ToolId);
}

internal sealed partial class MessageTrace(EventBus bus, string conversationId, CredentialRedactionScope redaction)
{
    private readonly TraceBuffer _trace = new();
    private readonly StringBuilder _carry = new();
    private readonly StringBuilder _textCarry = new();
    private bool _pendingThinkingBreak;
    private bool _separateText;

    public string Content => _trace.Text.ToString();
    public long? FirstTokenMs { get; private set; }
    public int InputTokens { get; private set; }
    public int OutputTokens { get; private set; }
    public double CostUsd { get; private set; }
    public bool CostKnown { get; private set; }
    public bool Estimated { get; private set; } = true;

    public List<ToolCallEntry> Tools => _trace.Tools;
    public List<MessageBlock> Blocks => _trace.GetBlocks();
    public string Thinking => _trace.Thinking.ToString();

    [GeneratedRegex(@"(?:\r?\n|^)\[exit code:\s*(-?\d+)\]\s*$")]
    private static partial Regex BracketExitCodeRegex();

    [GeneratedRegex(@"(?:exit\s*code|exit\s*status|exited\s+with\s+code)[:\s]+(-?\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex TextExitCodeRegex();

    // The parent and delegated rooms share exactly the same stream and usage rules.
    // The caller owns session binding, persistence and the final status.
    public async Task<string?> CollectAsync(long id, IAgentDriver driver, AgentRunRequest request,
        Stopwatch clock, Action<string>? saveSession, Func<bool>? switching = null)
    {
        string? error = null;
        try
        {
            await foreach (var raw in driver.RunWithReasoningRetryAsync(request, switching))
            {
                var evt = CredentialRedactor.Redact(raw, redaction);
                switch (evt.Kind)
                {
                    case AgentEventKind.SessionStarted when !string.IsNullOrEmpty(evt.SessionId):
                        saveSession?.Invoke(evt.SessionId);
                        break;
                    case AgentEventKind.Phase when !string.IsNullOrEmpty(evt.Text):
                        bus.Publish(conversationId, "agent_phase", new { messageId = id, phase = evt.Text });
                        break;
                    case AgentEventKind.TextDelta when !string.IsNullOrEmpty(evt.Text):
                        FirstTokenMs ??= clock.ElapsedMilliseconds;
                        EmitText(id, redaction.RedactDelta(evt.Text, _textCarry), request.Agent.Driver == AgentDriverType.Codex);
                        break;
                    case AgentEventKind.ThinkingDelta or AgentEventKind.ToolCall or AgentEventKind.ToolResult:
                        _separateText |= evt.Kind != AgentEventKind.ThinkingDelta || !string.IsNullOrEmpty(evt.Text);
                        Append(id, evt);
                        break;
                    case AgentEventKind.TurnCompleted or AgentEventKind.Error:
                        if (evt.Kind == AgentEventKind.Error) error = evt.Text ?? "执行出错";
                        CostKnown |= evt.CostUsd.HasValue;
                        CostUsd = evt.CostUsd ?? CostUsd;
                        InputTokens = evt.InputTokens ?? InputTokens;
                        OutputTokens = evt.OutputTokens ?? OutputTokens;
                        if (evt.InputTokens.HasValue || evt.OutputTokens.HasValue)
                            Estimated = evt.UsageEstimated || !evt.InputTokens.HasValue || !evt.OutputTokens.HasValue;
                        break;
                }
            }
        }
        finally
        {
            clock.Stop();
            EmitText(id, redaction.Flush(_textCarry), false);
            Flush(id);
            if (Estimated && InputTokens == 0) InputTokens = Math.Max(1, request.Prompt.Length / 3);
            if (Estimated && OutputTokens == 0 && _trace.Text.Length > 0) OutputTokens = Math.Max(1, _trace.Text.Length / 3);
        }
        return error;
    }

    private void EmitText(long id, string delta, bool newBlock)
    {
        if (delta.Length == 0) return;
        var text = _trace.Text;
        var separate = (newBlock || _separateText) && text.Length > 0 && text[^1] != '\n' && delta[0] != '\n';
        _separateText = false;
        var update = new MessageDelta(id, separate ? "\n\n" + delta : delta, separate ? 2 : 0);
        _trace.AppendTextDelta(update.Delta, update.SepLen);
        bus.Publish(conversationId, "text_delta", update);
    }

    public void Append(long messageId, AgentStreamEvent evt)
    {
        switch (evt.Kind)
        {
            case AgentEventKind.ThinkingDelta:
                EmitThinking(messageId, redaction.RedactDelta(evt.Text ?? "", _carry), evt.StartsThinkingBlock);
                break;
            case AgentEventKind.ToolCall:
            case AgentEventKind.ToolResult:
                AppendTool(messageId, evt);
                break;
        }
    }

    public void RecordText(int start, int length) => _trace.RecordText(start, length);

    public string SerializeBlocks(string finalContent, JsonSerializerOptions opts) =>
        _trace.SerializeBlocks(finalContent, opts);

    public void Flush(long messageId) => EmitThinking(messageId, redaction.Flush(_carry));

    internal static int? TryParseExitCode(string? output, bool isError)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;

        var bracketMatch = BracketExitCodeRegex().Match(output);
        if (bracketMatch.Success && int.TryParse(bracketMatch.Groups[1].Value, out var bracketCode))
            return bracketCode;

        var trimmed = output.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var jsonCode = TryReadExitCode(doc.RootElement);
                if (jsonCode is not null) return jsonCode;
            }
            catch (JsonException) { }
        }

        if (isError)
        {
            var textMatch = TextExitCodeRegex().Match(output);
            if (textMatch.Success && int.TryParse(textMatch.Groups[1].Value, out var textCode))
                return textCode;
        }

        return null;
    }

    internal static int? TryReadExitCode(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        return element.Int("exit_code") ?? element.Int("exitCode")
            ?? (element.TryProp("metadata", out var meta) ? TryReadExitCode(meta) : null)
            ?? (element.TryProp("result", out var result) ? TryReadExitCode(result) : null);
    }

    private void EmitThinking(long messageId, string delta, bool startsBlock = false)
    {
        if (startsBlock) _pendingThinkingBreak = true;
        if (delta.Length == 0) return;
        if (_pendingThinkingBreak && _trace.Thinking.Length > 0) delta = "\n\n" + delta;
        _pendingThinkingBreak = false;
        _trace.AppendThinking(delta);
        bus.Publish(conversationId, "thinking_delta", new MessageDelta(messageId, delta));
    }

    private void AppendTool(long messageId, AgentStreamEvent evt)
    {
        var result = evt.Kind == AgentEventKind.ToolResult;
        var id = evt.ToolCallId;
        var tool = string.IsNullOrEmpty(id) ? null : _trace.FindTool(id);
        if (result && string.IsNullOrEmpty(id)) tool = FindLastRunningTool();
        if (tool is null)
        {
            tool = new ToolCallEntry
            {
                Id = string.IsNullOrEmpty(id) ? NewToolId() : id,
                Name = evt.ToolName ?? "tool",
                Input = evt.ToolInput ?? "{}",
                ThinkingOffset = _trace.Thinking.Length
            };
            _trace.AddOrUpdateTool(tool);
        }
        else if (!string.IsNullOrWhiteSpace(evt.ToolName) &&
                 !string.Equals(evt.ToolName, "tool", StringComparison.OrdinalIgnoreCase) &&
                 (string.IsNullOrWhiteSpace(tool.Name) ||
                  string.Equals(tool.Name, "tool", StringComparison.OrdinalIgnoreCase) ||
                  evt.Kind == AgentEventKind.ToolCall))
        {
            tool.Name = evt.ToolName;
        }

        if (!string.IsNullOrEmpty(evt.ToolInput) && evt.ToolInput != "{}") tool.Input = evt.ToolInput;
        if (result)
        {
            tool.Output = evt.ToolOutput ?? "";
            var exitCode = evt.ExitCode ?? TryParseExitCode(tool.Output, evt.IsError);
            tool.ExitCode = exitCode;
            var failed = evt.IsError || (exitCode is int code && code != 0);
            tool.IsError = failed;
            tool.Status = failed ? "error" : "completed";
        }
        bus.Publish(conversationId, result ? "tool_result" : "tool_call", new ToolUpdate(messageId, tool with { }));
    }

    private ToolCallEntry? FindLastRunningTool()
    {
        for (var i = _trace.Tools.Count - 1; i >= 0; i--)
            if (_trace.Tools[i].Status == "running") return _trace.Tools[i];
        return null;
    }

    private string NewToolId()
    {
        string candidate;
        do candidate = Guid.NewGuid().ToString("N")[..8];
        while (_trace.FindTool(candidate) is not null);
        return candidate;
    }
}