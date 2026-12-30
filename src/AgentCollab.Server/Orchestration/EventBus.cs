using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Orchestration;

public sealed record MessageDelta(long MessageId, string Delta, int SepLen = 0);
public sealed record ToolUpdate(long MessageId, ToolCallEntry Tool);

// Desktop delivery is optional. A failed notification must not abort a turn or an approval.
internal static class Notifications
{
    internal static Func<string, string, string?, Task>? BestEffort(Func<string, string, string?, Task>? send) =>
        send == null ? null : async (title, message, room) =>
        {
            try { await send(title, message, room); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Desktop notification failed: {0}", ex.GetType().Name); }
        };
}

public sealed class EventBus
{
    public const string Inbox = "__inbox__";
    private const int RoomBufferCapacity = 512;
    private const int InboxBufferCapacity = 64;
    private static readonly JsonSerializerOptions SnapshotJsonOptions = JsonSerializerOptions.Web;

    // A room is retired under its gate. Publishers and subscribers retry if they raced with retirement.
    private readonly ConcurrentDictionary<string, Room> _rooms = new();

    internal string? GetStreamingThinking(string conversationId, long messageId)
    {
        if (!_rooms.TryGetValue(conversationId, out var room)) return null;
        lock (room.Gate) return room.Streaming.TryGetValue(messageId, out var partial) ? partial.Thinking.ToString() : null;
    }

    public IDisposable Subscribe(string id, out ChannelReader<SseEvent> reader, Func<ConversationDetailDto?>? snapshot = null)
    {
        var channel = CreateChannel(id == Inbox);
        while (true)
        {
            var room = _rooms.GetOrAdd(id, static _ => new Room());
            lock (room.Gate)
            {
                if (room.Retired) continue;
                ConversationDetailDto? detail;
                try { detail = snapshot?.Invoke(); }
                catch
                {
                    TryRetireRoom(id, room);
                    throw;
                }
                if (detail is not null)
                {
                    foreach (var msg in detail.Messages)
                    {
                        if (msg.Status == MessageStatuses.Streaming) ApplyStreaming(room, msg);
                        else room.Streaming.Remove(msg.Id);
                    }
                    channel.Writer.TryWrite(new SseEvent("sync", detail));
                }
                room.Subscribers.Add(channel);
                break;
            }
        }
        reader = channel.Reader;
        return new Subscription(this, id, channel);
    }

    /// <summary>Fills streaming messages via the Subscribe patch path without mutating bus state.</summary>
    internal void RestoreStreaming(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        foreach (var message in messages)
        {
            if (message is not { Status: MessageStatuses.Streaming }) continue;
            if (!_rooms.TryGetValue(message.ConversationId, out var room)) continue;
            lock (room.Gate) ApplyStreaming(room, message);
        }
    }

    public void Publish(string id, string type, object payload)
    {
        Dispatch(id, type, payload);
        if (id != Inbox && IsInboxEvent(type) && _rooms.ContainsKey(Inbox))
            Dispatch(Inbox, "changes", new { id });
    }

    private void Dispatch(string id, string type, object payload)
    {
        // Only a new stream can require storage in a room with no subscribers.
        while (true)
        {
            var room = type == "message_started"
                ? _rooms.GetOrAdd(id, static _ => new Room())
                : _rooms.GetValueOrDefault(id);
            if (room is null) return;
            lock (room.Gate)
            {
                if (room.Retired) continue;
                TrackStreaming(room, type, payload);
                if (room.Subscribers.Count > 0) WriteToSubscribers(room, new SseEvent(type, payload));
                TryRetireRoom(id, room);
                return;
            }
        }
    }

    private void Unsubscribe(string id, Channel<SseEvent> channel)
    {
        if (_rooms.TryGetValue(id, out var room))
        {
            lock (room.Gate)
            {
                if (!room.Retired)
                {
                    room.Subscribers.Remove(channel);
                    TryRetireRoom(id, room);
                }
            }
        }
        channel.Writer.TryComplete();
    }

    // Helpers below are called with room.Gate held.
    private void TryRetireRoom(string id, Room room)
    {
        if (room.Subscribers.Count != 0 || room.Streaming.Count != 0) return;
        room.Retired = true;
        _rooms.TryRemove(id, out _);
    }

    private static void TrackStreaming(Room room, string type, object payload)
    {
        switch (type)
        {
            case "message_started" when payload is ChatMessage started:
                if (!room.Streaming.ContainsKey(started.Id)) room.Streaming.Add(started.Id, new TraceBuffer());
                break;
            case "message_completed" or "message_deleted" when MessageIdOf(payload) is { } endedId:
                room.Streaming.Remove(endedId);
                break;
            case "text_delta" when payload is MessageDelta text && room.Streaming.TryGetValue(text.MessageId, out var textState):
                textState.AppendTextDelta(text.Delta, text.SepLen);
                break;
            case "thinking_delta" when payload is MessageDelta thought && room.Streaming.TryGetValue(thought.MessageId, out var thoughtState):
                thoughtState.AppendThinking(thought.Delta);
                break;
            case "tool_call" or "tool_result" when payload is ToolUpdate update && room.Streaming.TryGetValue(update.MessageId, out var toolState):
                toolState.AddOrUpdateTool(update.Tool);
                break;
        }
    }

    private static void ApplyStreaming(Room room, ChatMessage message)
    {
        if (room.Streaming.TryGetValue(message.Id, out var partial))
            partial.ApplyTo(message, SnapshotJsonOptions);
    }

    private static void WriteToSubscribers(Room room, SseEvent evt)
    {
        var subscribers = room.Subscribers;
        for (var i = subscribers.Count - 1; i >= 0; i--)
        {
            var writer = subscribers[i].Writer;
            if (writer.TryWrite(evt)) continue;
            // Full room channels complete so SSE reconnects for sync; unlink immediately so later
            // publishes skip them. Inbox channels use DropWrite and only fail once unsubscribed.
            subscribers.RemoveAt(i);
            writer.TryComplete();
        }
    }

    private static long? MessageIdOf(object? payload) => payload switch
    {
        ChatMessage message => message.Id,
        MessageDelta delta => delta.MessageId,
        long id => id,
        int id => id,
        _ => null
    };

    private static Channel<SseEvent> CreateChannel(bool isInbox) =>
        Channel.CreateBounded<SseEvent>(new BoundedChannelOptions(isInbox ? InboxBufferCapacity : RoomBufferCapacity)
        {
            FullMode = isInbox ? BoundedChannelFullMode.DropWrite : BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });

    private static bool IsInboxEvent(string type) => type is
        "room_status" or "approval_requested" or "approval_resolved" or "task_updated" or
        "message_completed" or "message_deleted" or "run_progress";

    private sealed class Room
    {
        public Lock Gate { get; } = new();
        public List<Channel<SseEvent>> Subscribers { get; } = [];
        public Dictionary<long, TraceBuffer> Streaming { get; } = [];
        public bool Retired;
    }

    private sealed class Subscription(EventBus owner, string id, Channel<SseEvent> channel) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            owner.Unsubscribe(id, channel);
        }
    }
}
