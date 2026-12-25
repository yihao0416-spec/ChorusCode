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
}
