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
}
