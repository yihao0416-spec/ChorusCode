using System.Collections.Concurrent;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;

namespace AgentCollab.Tests;

public sealed class ThinkingTranslationTests
{
    [Fact]
    public async Task TranslationRunsInAnIsolatedTemporaryContextUsingOnlyRequestedSegments()
    {
        var root = Directory.CreateTempSubdirectory("chorus-translation-test-").FullName;
        try
        {
            var db = new AppDatabase(root);
            var agent = new AgentConfig { Id = "claude", Name = "Claude", Driver = AgentDriverType.Claude, Enabled = true, Installed = true, DefaultModel = "claude-sonnet" };
            db.UpsertAgent(agent);
            var room = new Conversation { Id = "room-translation", Title = "Translation", Kind = ConversationKinds.Direct, WorkspacePath = root };
            db.InsertConversation(room);
            var message = db.InsertMessage(new ChatMessage
            {
                ConversationId = room.Id, SenderType = "agent", SenderAgentId = agent.Id,
                ModelUsed = "claude-sonnet", ModelRoute = "claude-sonnet", Thinking = "KEEP-ONLY-ONE-SELECTED-BLOCK\nDO-NOT-SEND-THESE-OTHER-THOUGHTS"
            });
            var received = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CapturingDriver(request =>
            {
                received.Enqueue(request);
                return Events();
            });
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            var git = new GitWorktreeService(root);
            var delegation = new DelegationService(db, bus, git, [driver]);
            var orchestrator = new GroupChatOrchestrator(db, bus, delegation, git,
                new WorkspaceToolService(root), approvals, new AcpAgentDriver(approvals), [driver]);
            var translated = await orchestrator.TranslateThinkingAsync(room.Id, message.Id,
                new ThinkingTranslationRequest([new ThinkingRange(0, 28)]));
            var request = Assert.Single(received);
            Assert.Equal(["译文"], translated);
            Assert.True(request.IsTranslation);
            Assert.Equal(PermissionPolicies.Safe, request.PermissionPolicy);
            Assert.Null(request.ProviderSessionId);
            Assert.NotEqual(room.Id, request.ConversationId);
            Assert.StartsWith("translate-", request.MemberId);
            Assert.StartsWith(Path.GetTempPath(), request.WorkingDirectory, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("KEEP-ONLY-ONE-SELECTED-BLOCK", request.Prompt);
            Assert.DoesNotContain("DO-NOT-SEND-THESE-OTHER-THOUGHTS", request.Prompt);
            Assert.Equal("claude-sonnet", request.Agent.DefaultModel);
            Assert.True(request.IsTranslation);
            Assert.False(Directory.Exists(request.WorkingDirectory));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task TranslationRejectsOutOfRangeSegmentsBeforeStartingTheProvider()
    {
        var root = Directory.CreateTempSubdirectory("chorus-translation-bounds-").FullName;
        try
        {
            var db = new AppDatabase(root);
            db.UpsertAgent(new AgentConfig { Id = "claude", Name = "Claude", Driver = AgentDriverType.Claude, Enabled = true, Installed = true });
            var room = new Conversation { Id = "room-bounds", Title = "Bounds", Kind = ConversationKinds.Direct };
            db.InsertConversation(room);
            var msg = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent", SenderAgentId = "claude", Thinking = "safe" });
            var driver = new CapturingDriver(_ => Events());
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            var git = new GitWorktreeService(root);
            var orch = new GroupChatOrchestrator(db, bus, new DelegationService(db, bus, git, [driver]), git,
                new WorkspaceToolService(root), approvals, new AcpAgentDriver(approvals), [driver]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => orch.TranslateThinkingAsync(room.Id, msg.Id,
                new ThinkingTranslationRequest([new ThinkingRange(0, 9000)])));
            Assert.False(driver.Started);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static async IAsyncEnumerable<AgentStreamEvent> Events()
    {
        await Task.Yield();
        yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "[\"译文\"]");
        yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
    }

    private sealed class CapturingDriver(Func<AgentRunRequest, IAsyncEnumerable<AgentStreamEvent>> handler) : IAgentDriver
    {
        public bool Started { get; private set; }
        public AgentDriverType DriverType => AgentDriverType.Claude;
        public IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request)
        {
            Started = true;
            return handler(request);
        }
    }
}
