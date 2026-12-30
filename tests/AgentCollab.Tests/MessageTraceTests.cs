using System.Text.Json;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;

namespace AgentCollab.Tests;

public sealed class MessageTraceTests
{
    [Fact]
    public void TracePersistsThinkingAndToolOrderWithOffsets()
    {
        var bus = new EventBus();
        var conversationId = "trace-order";
        bus.Publish(conversationId, "message_started", new ChatMessage { Id = 1, ConversationId = conversationId });
        var trace = new MessageTrace(bus, conversationId, CredentialRedactor.For(new AgentConfig()));
        trace.Append(1, new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: "first"));
        trace.Append(1, new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: "call", ToolName: "bash", ToolInput: "dotnet test"));
        trace.Append(1, new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: "call", ToolOutput: "passed"));
        trace.Append(1, new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: "second") { StartsThinkingBlock = true });
        trace.Flush(1);

        var tool = Assert.Single(trace.Tools);
        Assert.Equal(5, tool.ThinkingOffset);
        Assert.Equal("completed", tool.Status);
        Assert.Equal("passed", tool.Output);
        Assert.Equal("first\n\nsecond", trace.Thinking);
    }

    [Fact]
    public void TracePropagatesExitCodeAndLiveToolUpdates()
    {
        var bus = new EventBus();
        var conversationId = "trace-exit-code";
        bus.Publish(conversationId, "message_started", new ChatMessage { Id = 2, ConversationId = conversationId });
        var trace = new MessageTrace(bus, conversationId, CredentialRedactor.For(new AgentConfig()));

        trace.Append(2, new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: "c1", ToolName: "tool", ToolInput: "{}"));
        trace.Append(2, new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: "c1", ToolName: "bash", ToolInput: """{"command":"dotnet test"}"""));
        trace.Append(2, new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: "c1", ToolOutput: "boom\n[exit code: 1]", IsError: false));

        trace.Append(2, new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: "c2", ToolName: "bash", ToolInput: "exit 2"));
        trace.Append(2, new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: "c2", ToolOutput: """{"exit_code":2,"stderr":"fail"}""", IsError: false));

        trace.Append(2, new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: "c3", ToolName: "bash", ToolInput: "exit 7"));
        trace.Append(2, new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: "c3", ToolOutput: "error text", IsError: true, ExitCode: 7));

        Assert.Equal(3, trace.Tools.Count);

        var t1 = trace.Tools[0];
        Assert.Equal("bash", t1.Name);
        Assert.Equal("""{"command":"dotnet test"}""", t1.Input);
        Assert.Equal(1, t1.ExitCode);
        Assert.True(t1.IsError);
        Assert.Equal("error", t1.Status);

        var t2 = trace.Tools[1];
        Assert.Equal(2, t2.ExitCode);
        Assert.True(t2.IsError);
        Assert.Equal("error", t2.Status);

        var t3 = trace.Tools[2];
        Assert.Equal(7, t3.ExitCode);
        Assert.True(t3.IsError);
        Assert.Equal("error", t3.Status);
    }

    [Fact]
    public void TraceRecordsInterleavedChronologicalBlocksAndReconcilesAppendedError()
    {
        var bus = new EventBus();
        var conversationId = "trace-interleaved";
        bus.Publish(conversationId, "message_started", new ChatMessage { Id = 3, ConversationId = conversationId });
        var trace = new MessageTrace(bus, conversationId, CredentialRedactor.For(new AgentConfig()));

        trace.Append(3, new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: "step-"));
        trace.Append(3, new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: "one"));
        trace.RecordText(0, 6);
        trace.RecordText(6, 5);
        trace.Append(3, new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: "t1", ToolName: "Read", ToolInput: "a.cs"));
        trace.Append(3, new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: "t1", ToolOutput: "ok"));
        trace.Append(3, new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: "step-two") { StartsThinkingBlock = true });
        trace.RecordText(13, 8);
        trace.Append(3, new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: "t2", ToolName: "bash", ToolInput: "dotnet test"));
        trace.Append(3, new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: "t2", ToolOutput: "ok"));
        trace.RecordText(23, 4);
        trace.Flush(3);

        Assert.Equal(7, trace.Blocks.Count);
        Assert.Equal(["thinking", "text", "tool", "thinking", "text", "tool", "text"], trace.Blocks.Select(b => b.Kind));
        Assert.Equal(0, trace.Blocks[0].Start);
        Assert.Equal(8, trace.Blocks[0].Length); // "step-one"
        Assert.Equal(0, trace.Blocks[1].Start);
        Assert.Equal(11, trace.Blocks[1].Length); // merged 6 + 5

        var serialized = trace.SerializeBlocks("0123456789A\n\n01234567\n\n0123\n\n[错误] boom", System.Text.Json.JsonSerializerOptions.Web);
        var reconciled = System.Text.Json.JsonSerializer.Deserialize<List<MessageBlock>>(serialized, System.Text.Json.JsonSerializerOptions.Web)!;
        Assert.Equal(8, reconciled.Count);
        Assert.Equal("text", reconciled[^1].Kind);
        Assert.Equal("[错误] boom", "0123456789A\n\n01234567\n\n0123\n\n[错误] boom".Substring(reconciled[^1].Start, reconciled[^1].Length));
    }

    [Fact]
    public void InboxSubscriberSurvivesNotificationBursts()
    {
        var bus = new EventBus();
        using var subscription = bus.Subscribe(EventBus.Inbox, out var reader);

        for (var i = 0; i < 2_000; i++)
            bus.Publish($"room-{i % 8}", "run_progress", new { index = i });

        var drained = 0;
        while (reader.TryRead(out _)) drained++;
        Assert.InRange(drained, 1, 512);

        bus.Publish("room-final", "room_status", new { running = true });
        Assert.True(reader.TryRead(out var last));
        Assert.Equal("changes", last!.Type);
    }

    [Fact]
    public async Task SlowRoomSubscriberStillDrainsBufferedEventsWithoutHarmingOtherSubscribers()
    {
        var bus = new EventBus();
        var slowSub = bus.Subscribe("room", out var slow);
        using var fastSub = bus.Subscribe("room", out var fast);

        for (var i = 0; i < 600; i++)
        {
            bus.Publish("room", "thinking_delta", new MessageDelta(1, "x"));
            Assert.True(fast.TryRead(out _));
        }

        var buffered = 0;
        while (slow.TryRead(out _)) buffered++;
        Assert.Equal(512, buffered);
        Assert.False(await slow.WaitToReadAsync());

        slowSub.Dispose();
        slowSub.Dispose();
        bus.Publish("room", "message_completed", new ChatMessage { Id = 1, ConversationId = "room" });
        Assert.True(fast.TryRead(out var afterSlowClosed));
        Assert.Equal("message_completed", afterSlowClosed!.Type);
    }

    [Fact]
    public async Task SnapshotForOneRoomDoesNotBlockPublishesToAnotherRoom()
    {
        var bus = new EventBus();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        var subscribeTask = Task.Run(() => bus.Subscribe("room-a", out _, () =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return null;
        }));

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var publishTask = Task.Run(() =>
        {
            for (var i = 0; i < 100; i++)
                bus.Publish("room-b", "room_status", new { running = true });
        });

        var finishedBeforeRelease = await Task.WhenAny(publishTask, Task.Delay(TimeSpan.FromSeconds(2))) == publishTask;
        release.Set();
        var subscription = await subscribeTask;
        subscription.Dispose();
        await publishTask;

        Assert.True(finishedBeforeRelease, "Publish to room-b was blocked by room-a's snapshot callback.");
    }

    [Fact]
    public void ReconnectSyncMatchesLiveTraceAndAppendsOnlyPostSubscribeEvents()
    {
        var bus = new EventBus();
        const string room = "reconnect-room";
        const long messageId = 77;
        bus.Publish(room, "message_started", new ChatMessage { Id = messageId, ConversationId = room, Status = MessageStatuses.Streaming });
        var trace = new MessageTrace(bus, room, CredentialRedactor.For(new AgentConfig()));

        trace.Append(messageId, new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: "think-"));
        trace.Append(messageId, new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: "one"));
        trace.RecordText(2, 5);
        bus.Publish(room, "text_delta", new MessageDelta(messageId, "\n\nHello", SepLen: 2));
        trace.RecordText(7, 6);
        bus.Publish(room, "text_delta", new MessageDelta(messageId, " world"));
        trace.Append(messageId, new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: "c1", ToolName: "bash", ToolInput: "echo hi"));
        trace.Append(messageId, new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: "c1", ToolOutput: "hi"));

        // A MessageDelta payload with another event type must not be mistaken for thinking output.
        bus.Publish(room, "custom_progress", new MessageDelta(messageId, "SHOULD-NOT-LEAK"));

        ConversationDetailDto BuildDetail() => new(
            new Conversation { Id = room },
            [],
            [new ChatMessage
            {
                Id = messageId,
                ConversationId = room,
                Status = MessageStatuses.Streaming,
                Content = "stale-db-content",
                Thinking = "stale-db-thinking"
            }],
            []);

        using var subscription = bus.Subscribe(room, out var reader, BuildDetail);
        bus.Publish(room, "text_delta", new MessageDelta(messageId, "!"));

        Assert.True(reader.TryRead(out var first));
        Assert.Equal("sync", first!.Type);
        var detail = Assert.IsType<ConversationDetailDto>(first.Payload);
        var message = Assert.Single(detail.Messages);
        Assert.Equal("\n\nHello world", message.Content);
        Assert.Equal("think-one", message.Thinking);

        var blocks = JsonSerializer.Deserialize<List<MessageBlock>>(message.BlocksJson, JsonSerializerOptions.Web)!;
        Assert.Equal(trace.Blocks.Select(b => b.Kind), blocks.Select(b => b.Kind));
        Assert.Equal(trace.Blocks.Select(b => (b.Start, b.Length, b.ToolId)), blocks.Select(b => (b.Start, b.Length, b.ToolId)));
        Assert.Equal(["thinking", "text", "tool"], blocks.Select(b => b.Kind));

        var tools = JsonSerializer.Deserialize<List<ToolCallEntry>>(message.ToolCallsJson, JsonSerializerOptions.Web)!;
        var tool = Assert.Single(tools);
        Assert.Equal("c1", tool.Id);
        Assert.Equal("completed", tool.Status);

        Assert.True(reader.TryRead(out var next));
        Assert.Equal("text_delta", next!.Type);
        Assert.False(reader.TryRead(out _));
    }

    [Fact]
    public void TerminalDatabaseStatusAndDeletionClearLiveStreamState()
    {
        var bus = new EventBus();
        const string room = "cleanup-room";
        bus.Publish(room, "message_started", new ChatMessage { Id = 1, ConversationId = room, Status = MessageStatuses.Streaming });
        bus.Publish(room, "thinking_delta", new MessageDelta(1, "abc"));
        bus.Publish(room, "message_started", new ChatMessage { Id = 1, ConversationId = room, Status = MessageStatuses.Streaming });
        Assert.Equal("abc", bus.GetStreamingThinking(room, 1));
        Assert.Null(bus.GetStreamingThinking("other", 1));

        using var inbox = bus.Subscribe(EventBus.Inbox, out var inboxReader);
        bus.Publish(room, "message_deleted", new MessageDelta(1, ""));
        Assert.Null(bus.GetStreamingThinking(room, 1));
        Assert.True(inboxReader.TryRead(out var inboxEvent));
        Assert.Equal("changes", inboxEvent!.Type);

        // Simulate a turn interrupted after the DB write but before message_completed was published.
        bus.Publish(room, "message_started", new ChatMessage { Id = 2, ConversationId = room, Status = MessageStatuses.Streaming });
        bus.Publish(room, "thinking_delta", new MessageDelta(2, "unflushed"));
        var detail = new ConversationDetailDto(
            new Conversation { Id = room },
            [],
            [new ChatMessage
            {
                Id = 2,
                ConversationId = room,
                Status = MessageStatuses.Cancelled,
                Content = "persisted-content",
                Thinking = "persisted-thinking"
            }],
            []);
        using var sub = bus.Subscribe(room, out var reader, () => detail);
        Assert.True(reader.TryRead(out var sync));
        Assert.Equal("sync", sync!.Type);
        var synced = Assert.Single(((ConversationDetailDto)sync.Payload).Messages);
        Assert.Equal("persisted-content", synced.Content);
        Assert.Equal("persisted-thinking", synced.Thinking);
        Assert.Null(bus.GetStreamingThinking(room, 2));
    }

    [Fact]
    public void TraceIgnoresUnrelatedEventsAndKeepsThinkingBreaksConsistent()
    {
        var bus = new EventBus();
        const string room = "robust-trace";
        using var subscription = bus.Subscribe(room, out var reader);
        var trace = new MessageTrace(bus, room, CredentialRedactor.For(new AgentConfig()));

        trace.Append(5, new AgentStreamEvent(AgentEventKind.Phase, Text: "phase"));
        trace.Append(5, new AgentStreamEvent(AgentEventKind.Error, Text: "error"));
        trace.Append(5, new AgentStreamEvent(AgentEventKind.TextDelta, Text: "text"));
        Assert.Empty(trace.Tools);

        trace.Append(5, new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: "first"));
        trace.Append(5, new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: "") { StartsThinkingBlock = true });
        trace.Flush(5);
        Assert.Equal("first", trace.Thinking);

        trace.Append(5, new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: "t1", ToolName: "bash"));
        trace.Append(5, new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: "t2", ToolName: "read"));
        trace.Append(5, new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: null, ToolOutput: "fallback"));
        Assert.Equal(2, trace.Tools.Count);
        Assert.Equal("running", trace.Tools[0].Status);
        Assert.Equal("completed", trace.Tools[1].Status);
        Assert.Equal("fallback", trace.Tools[1].Output);

        var publishedTypes = new List<string>();
        while (reader.TryRead(out var evt)) publishedTypes.Add(evt.Type);
        Assert.Equal(["thinking_delta", "tool_call", "tool_call", "tool_result"], publishedTypes);
    }

    [Fact]
    public void SerializeBlocksClampsShrunkContentAndSkipsWhitespaceOnlyTails()
    {
        var bus = new EventBus();
        var trace = new MessageTrace(bus, "blocks", CredentialRedactor.For(new AgentConfig()));
        trace.RecordText(0, 5);
        trace.RecordText(7, 6);

        var shrunk = JsonSerializer.Deserialize<List<MessageBlock>>(
            trace.SerializeBlocks("hello\n\nxy", JsonSerializerOptions.Web), JsonSerializerOptions.Web)!;
        Assert.Equal(2, shrunk.Count);
        Assert.Equal(5, shrunk[0].Length);
        Assert.Equal(7, shrunk[1].Start);
        Assert.Equal(2, shrunk[1].Length);

        var tailTrace = new MessageTrace(bus, "blocks", CredentialRedactor.For(new AgentConfig()));
        tailTrace.RecordText(0, 5);
        var whitespaceTail = JsonSerializer.Deserialize<List<MessageBlock>>(
            tailTrace.SerializeBlocks("hello\n\n   \n", JsonSerializerOptions.Web), JsonSerializerOptions.Web)!;
        Assert.Single(whitespaceTail);

        var uncovered = JsonSerializer.Deserialize<List<MessageBlock>>(
            trace.SerializeBlocks("hello\n\nworld!\n\nextra", JsonSerializerOptions.Web), JsonSerializerOptions.Web)!;
        Assert.Equal(3, uncovered.Count);
        Assert.Equal("extra", "hello\n\nworld!\n\nextra".Substring(uncovered[^1].Start, uncovered[^1].Length));
    }

    [Fact]
    public void RestoreStreamingFillsLiveMessagesWithSubscribePatchSemantics()
    {
        var bus = new EventBus();
        const string room = "restore-room";
        bus.Publish(room, "message_started", new ChatMessage { Id = 10, ConversationId = room, Status = MessageStatuses.Streaming });
        bus.Publish(room, "thinking_delta", new MessageDelta(10, "think"));
        bus.Publish(room, "text_delta", new MessageDelta(10, "answer"));

        var live = new ChatMessage
        {
            Id = 10,
            ConversationId = room,
            Status = MessageStatuses.Streaming,
            Content = "stale",
            Thinking = "stale"
        };
        var completed = new ChatMessage
        {
            Id = 11,
            ConversationId = room,
            Status = MessageStatuses.Completed,
            Content = "final-db",
            Thinking = "final-thinking"
        };
        var otherRoom = new ChatMessage
        {
            Id = 12,
            ConversationId = "different-room",
            Status = MessageStatuses.Streaming,
            Content = "untouched"
        };

        bus.RestoreStreaming([live, completed, otherRoom]);

        Assert.Equal("answer", live.Content);
        Assert.Equal("think", live.Thinking);
        Assert.Equal("[]", live.ToolCallsJson);
        Assert.NotEqual("[]", live.BlocksJson);
        Assert.Equal("final-db", completed.Content);
        Assert.Equal("final-thinking", completed.Thinking);
        Assert.Equal("untouched", otherRoom.Content);

        // Same fill interface as Subscribe's sync snapshot.
        var detail = new ConversationDetailDto(new Conversation { Id = room }, [],
            [new ChatMessage { Id = 10, ConversationId = room, Status = MessageStatuses.Streaming, Content = "stale" }], []);
        using var sub = bus.Subscribe(room, out var reader, () => detail);
        Assert.True(reader.TryRead(out var sync));
        var syncMessage = Assert.Single(((ConversationDetailDto)sync!.Payload).Messages);
        Assert.Equal(syncMessage.Content, live.Content);
        Assert.Equal(syncMessage.Thinking, live.Thinking);
        Assert.Equal(syncMessage.BlocksJson, live.BlocksJson);
        Assert.Equal(syncMessage.ToolCallsJson, live.ToolCallsJson);
    }

    [Fact]
    public void StreamingThinkingIndexTracksActiveMessagesAcrossRooms()
    {
        var bus = new EventBus();
        for (long id = 1; id <= 300; id++)
        {
            var room = $"room-{id % 25}";
            bus.Publish(room, "message_started", new ChatMessage { Id = id, ConversationId = room });
            bus.Publish(room, "thinking_delta", new MessageDelta(id, $"thinking-{id}"));
        }

        for (long id = 1; id <= 300; id += 2)
            bus.Publish($"room-{id % 25}", "message_completed", new ChatMessage { Id = id });

        for (long id = 1; id <= 300; id++)
        {
            if (id % 2 == 1) Assert.Null(bus.GetStreamingThinking($"room-{id % 25}", id));
            else Assert.Equal($"thinking-{id}", bus.GetStreamingThinking($"room-{id % 25}", id));
        }
    }

    [Fact]
    public async Task ConcurrentSubscribeDisposeAndPublishKeepsSyncFirstAndOrderMonotonic()
    {
        var bus = new EventBus();
        const string room = "stress-room";
        bus.Publish(room, "message_started", new ChatMessage { Id = 1, ConversationId = room });

        var publishers = new[]
        {
            Task.Run(() =>
            {
                for (var i = 1; i <= 1_000; i++)
                    bus.Publish(room, "thinking_delta", new MessageDelta(1, i.ToString()));
            }),
            Task.Run(() =>
            {
                for (var i = 0; i < 300; i++)
                    bus.Publish(room, "room_status", new { running = true });
            })
        };

        var consumers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var round = 0; round < 15; round++)
            {
                using var sub = bus.Subscribe(room, out var reader, () => new ConversationDetailDto(
                    new Conversation { Id = room }, [],
                    [new ChatMessage { Id = 1, ConversationId = room, Status = MessageStatuses.Streaming }], []));

                var seen = 0;
                var last = 0;
                while (reader.TryRead(out var evt))
                {
                    if (seen == 0) Assert.Equal("sync", evt!.Type);
                    else if (evt!.Type == "thinking_delta" && evt.Payload is MessageDelta delta)
                    {
                        var value = int.Parse(delta.Delta);
                        Assert.True(value > last, $"Out-of-order delta {value} after {last}");
                        last = value;
                    }
                    seen++;
                }
            }
        })).ToArray();

        await Task.WhenAll(publishers.Concat(consumers));
    }
}
