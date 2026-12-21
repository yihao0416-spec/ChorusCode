using System.Text;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Orchestration;

internal sealed class MessageTrace(EventBus bus, string conversationId, CredentialRedactionScope redaction)
{
    private readonly StringBuilder _carry = new();
    private readonly StringBuilder _thinking = new();
    private readonly Dictionary<string, ToolCallEntry> _byId = [];
    public List<ToolCallEntry> Tools { get; } = [];
    public string Thinking => _thinking.ToString();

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
        if (!string.IsNullOrEmpty(evt.ToolInput)) tool.Input = evt.ToolInput;
        if (result)
        {
            tool.Output = evt.ToolOutput ?? "";
            tool.IsError = evt.IsError;
            tool.Status = evt.IsError ? "error" : "completed";
        }
        bus.Publish(conversationId, result ? "tool_result" : "tool_call", new ToolUpdate(messageId, tool with { }));
    }

    public void Flush(long messageId) => Emit(messageId, redaction.Flush(_carry));

    private void Emit(long messageId, string delta)
    {
        if (delta.Length == 0) return;
        _thinking.Append(delta);
        bus.Publish(conversationId, "thinking_delta", new MessageDelta(messageId, delta));
    }
}
