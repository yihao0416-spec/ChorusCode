using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Orchestration;

public sealed record MessageDelta(long MessageId, string Delta, int SepLen = 0);
public sealed record ToolUpdate(long MessageId, ToolCallEntry Tool);

public sealed class EventBus
{
    public const string Inbox = "__inbox__";
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<Channel<SseEvent>>> _subscribers = [];
    private readonly Dictionary<long, PartialMessage> _streaming = [];

    internal string? GetStreamingThinking(long messageId)
    {
        lock (_gate) return _streaming.GetValueOrDefault(messageId)?.Thinking.ToString();
    }

    public IDisposable Subscribe(string id, out ChannelReader<SseEvent> reader, Func<ConversationDetailDto?>? snapshot = null)
    {
        var channel = Channel.CreateBounded<SseEvent>(512);
        lock (_gate)
        {
            if (snapshot?.Invoke() is { } detail)
            {
                foreach (var msg in detail.Messages.Where(m => m.Status == MessageStatuses.Streaming))
                {
                    if (!_streaming.TryGetValue(msg.Id, out var partial)) continue;
                    msg.Content = partial.Text.ToString();
                    msg.Thinking = partial.Thinking.ToString();
                    msg.ToolCallsJson = JsonSerializer.Serialize(partial.Tools.Values, JsonSerializerOptions.Web);
                    msg.BlocksJson = JsonSerializer.Serialize(partial.Blocks, JsonSerializerOptions.Web);
                }
                channel.Writer.TryWrite(new("sync", detail));
            }
            if (!_subscribers.TryGetValue(id, out var room)) _subscribers[id] = room = [];
            room.Add(channel);
        }
        reader = channel.Reader;
        return new Subscription(this, id, channel);
    }

    public void Publish(string id, string type, object payload)
    {
        lock (_gate)
        {
            switch (payload)
            {
                case ChatMessage message when type == "message_started":
                    _streaming[message.Id] = new();
                    break;
                case ChatMessage message when type == "message_completed":
                    _streaming.Remove(message.Id);
                    break;
                case MessageDelta delta when _streaming.TryGetValue(delta.MessageId, out var partial):
                    if (type == "text_delta")
                    {
                        var start = partial.Text.Length + delta.SepLen;
                        var len = Math.Max(0, delta.Delta.Length - delta.SepLen);
                        partial.Text.Append(delta.Delta);
                        AppendSpanBlock(partial.Blocks, "text", start, len);
                    }
                    else
                    {
                        var start = partial.Thinking.Length;
                        partial.Thinking.Append(delta.Delta);
                        AppendSpanBlock(partial.Blocks, "thinking", start, delta.Delta.Length);
                    }
                    break;
                case ToolUpdate update when _streaming.TryGetValue(update.MessageId, out var partial):
                    partial.Tools[update.Tool.Id] = update.Tool;
                    if (partial.SeenToolIds.Add(update.Tool.Id))
                        partial.Blocks.Add(new MessageBlock("tool", ToolId: update.Tool.Id));
                    break;
            }
            if (type is "room_status" or "approval_requested" or "approval_resolved" or "task_updated" or "message_completed" or "message_deleted" or "run_progress"
                && _subscribers.TryGetValue(Inbox, out var global))
            {
                foreach (var channel in global) channel.Writer.TryWrite(new("changes", new { id }));
            }
            if (!_subscribers.TryGetValue(id, out var subscribers)) return;
            var evt = new SseEvent(type, payload);
            foreach (var channel in subscribers)
                if (!channel.Writer.TryWrite(evt)) channel.Writer.TryComplete();
        }
    }

    private void Unsubscribe(string id, Channel<SseEvent> channel)
    {
        lock (_gate)
        {
            if (_subscribers.TryGetValue(id, out var room))
            {
                room.Remove(channel);
                if (room.Count == 0) _subscribers.Remove(id);
            }
            channel.Writer.TryComplete();
        }
    }

    private static void AppendSpanBlock(List<MessageBlock> blocks, string kind, int start, int length)
    {
        if (length <= 0) return;
        if (blocks.Count > 0 && blocks[^1].Kind == kind && blocks[^1].Start + blocks[^1].Length == start)
            blocks[^1] = blocks[^1] with { Length = blocks[^1].Length + length };
        else
            blocks.Add(new MessageBlock(kind, start, length));
    }

    private sealed class PartialMessage
    {
        public StringBuilder Text { get; } = new();
        public StringBuilder Thinking { get; } = new();
        public Dictionary<string, ToolCallEntry> Tools { get; } = [];
        public List<MessageBlock> Blocks { get; } = [];
        public HashSet<string> SeenToolIds { get; } = [];
    }

    private sealed class Subscription(EventBus owner, string id, Channel<SseEvent> channel) : IDisposable
    {
        public void Dispose() => owner.Unsubscribe(id, channel);
    }
}
