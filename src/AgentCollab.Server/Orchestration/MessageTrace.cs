using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Orchestration;

internal sealed partial class MessageTrace(EventBus bus, string conversationId, CredentialRedactionScope redaction)
{
    private readonly StringBuilder _carry = new();
    private readonly StringBuilder _thinking = new();
    private readonly Dictionary<string, ToolCallEntry> _byId = [];
    public List<ToolCallEntry> Tools { get; } = [];
    public string Thinking => _thinking.ToString();

    [GeneratedRegex(@"(?:\r?\n|^)\[exit code:\s*(-?\d+)\]\s*$")]
    private static partial Regex BracketExitCodeRegex();

    [GeneratedRegex(@"(?:exit\s*code|exit\s*status|exited\s+with\s+code)[:\s]+(-?\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex TextExitCodeRegex();

    public void Append(long messageId, AgentStreamEvent evt)
    {
        if (evt.Kind == AgentEventKind.ThinkingDelta)
        {
            var delta = redaction.RedactDelta(evt.Text ?? "", _carry);
            if (evt.StartsThinkingBlock && _thinking.Length > 0) delta = "\n\n" + delta;
            Emit(messageId, delta);
            return;
        }

        var result = evt.Kind == AgentEventKind.ToolResult;
        var id = evt.ToolCallId;
        var tool = string.IsNullOrEmpty(id) ? null : _byId.GetValueOrDefault(id);
        if (result && string.IsNullOrEmpty(id)) tool = Tools.LastOrDefault(t => t.Status == "running");
        if (tool is null)
        {
            tool = new ToolCallEntry
            {
                Id = string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N")[..8] : id,
                Name = evt.ToolName ?? "tool",
                Input = evt.ToolInput ?? "{}",
                ThinkingOffset = _thinking.Length
            };
            Tools.Add(tool);
            _byId.Add(tool.Id, tool);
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
        if (element.TryGetProperty("exit_code", out var ec1) && ec1.ValueKind == JsonValueKind.Number && ec1.TryGetInt32(out var v1))
            return v1;
        if (element.TryGetProperty("exitCode", out var ec2) && ec2.ValueKind == JsonValueKind.Number && ec2.TryGetInt32(out var v2))
            return v2;
        if (element.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            var nested = TryReadExitCode(meta);
            if (nested is not null) return nested;
        }
        if (element.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object)
        {
            var nested = TryReadExitCode(res);
            if (nested is not null) return nested;
        }
        return null;
    }

    public void Flush(long messageId) => Emit(messageId, redaction.Flush(_carry));

    private void Emit(long messageId, string delta)
    {
        if (delta.Length == 0) return;
        _thinking.Append(delta);
        bus.Publish(conversationId, "thinking_delta", new MessageDelta(messageId, delta));
    }
}
