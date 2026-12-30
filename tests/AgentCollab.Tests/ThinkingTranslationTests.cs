using System.Collections.Concurrent;
using System.Net;
using System.Text;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;

namespace AgentCollab.Tests;

public sealed class ThinkingTranslationTests
{
    [Fact]
    public async Task TranslationRunsInAnIsolatedTemporaryContextUsingPlainTextAndOnlyRequestedSegment()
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
            var plainOutput = "包含 \"引号\"、[方括号]\n和换行的译文";
            var driver = new CapturingDriver(request =>
            {
                received.Enqueue(request);
                return Events(plainOutput);
            });
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            var git = new GitWorktreeService(root);
            var delegation = new DelegationService(db, bus, git, [driver]);
            var orchestrator = new GroupChatOrchestrator(db, bus, delegation, git,
                new WorkspaceToolService(root), approvals, new AcpAgentDriver(approvals), [driver]);
            var translated = await orchestrator.TranslateThinkingAsync(room.Id, message.Id,
                new ThinkingTranslationRequest([new ThinkingRange(0, 28)], Provider: ThinkingTranslationProviders.Agent));
            var request = Assert.Single(received);
            Assert.Equal([plainOutput], translated);
            Assert.True(request.IsTranslation);
            Assert.Equal(PermissionPolicies.Safe, request.PermissionPolicy);
            Assert.Null(request.ProviderSessionId);
            Assert.NotEqual(room.Id, request.ConversationId);
            Assert.StartsWith("translate-", request.MemberId);
            Assert.StartsWith(Path.GetTempPath(), request.WorkingDirectory, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("KEEP-ONLY-ONE-SELECTED-BLOCK", request.Prompt);
            Assert.DoesNotContain("DO-NOT-SEND-THESE-OTHER-THOUGHTS", request.Prompt);
            Assert.Equal("claude-sonnet", request.Agent.DefaultModel);
            Assert.False(Directory.Exists(request.WorkingDirectory));

            // Second identical request hits durable SQLite cache without invoking the driver again.
            var cached = await orchestrator.TranslateThinkingAsync(room.Id, message.Id,
                new ThinkingTranslationRequest([new ThinkingRange(0, 28)], Provider: ThinkingTranslationProviders.Agent));
            Assert.Equal([plainOutput], cached);
            Assert.Single(received);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task TranslationSupportsOpenAiCompatibleAgentProvider()
    {
        var root = Directory.CreateTempSubdirectory("chorus-translation-oai-").FullName;
        try
        {
            var db = new AppDatabase(root);
            var agent = new AgentConfig { Id = "oai", Name = "OpenAI", Driver = AgentDriverType.OpenAiCompatible, Enabled = true, Installed = true, DefaultModel = "gpt-test" };
            db.UpsertAgent(agent);
            var room = new Conversation { Id = "room-oai", Title = "OAI", Kind = ConversationKinds.Direct, WorkspacePath = root };
            db.InsertConversation(room);
            var message = db.InsertMessage(new ChatMessage
            {
                ConversationId = room.Id, SenderType = "agent", SenderAgentId = agent.Id,
                ModelUsed = "gpt-test", ModelRoute = "gpt-test", Thinking = "Check the build pipeline."
            });
            var driver = new CapturingDriver(_ => Events("检查构建流水线。"), AgentDriverType.OpenAiCompatible);
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            var git = new GitWorktreeService(root);
            var orch = new GroupChatOrchestrator(db, bus, new DelegationService(db, bus, git, [driver]), git,
                new WorkspaceToolService(root), approvals, new AcpAgentDriver(approvals), [driver]);

            var translated = await orch.TranslateThinkingAsync(room.Id, message.Id,
                new ThinkingTranslationRequest([new ThinkingRange(0, 25)], AgentId: agent.Id, Model: "gpt-test", Provider: ThinkingTranslationProviders.Agent));
            Assert.Equal(["检查构建流水线。"], translated);
            Assert.True(driver.Started);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task BingAndGoogleProvidersTranslateWithDurableCacheAndClearErrors()
    {
        var root = Directory.CreateTempSubdirectory("chorus-translation-http-").FullName;
        var prevFactory = GroupChatOrchestrator.TranslationHttpHandlerFactory;
        try
        {
            var calls = 0;
            GroupChatOrchestrator.TranslationHttpHandlerFactory = () => new StubHandler(async req =>
            {
                calls++;
                var url = req.RequestUri!.ToString();
                if (url.Contains("edge.microsoft.com/translate/translatetext", StringComparison.OrdinalIgnoreCase))
                {
                    var body = await req.Content!.ReadAsStringAsync();
                    Assert.Equal("[\"Hello world\"]", body);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""[{"translations":[{"text":"你好世界","to":"zh-Hans"}]}]""", Encoding.UTF8, "application/json")
                    };
                }
                if (url.Contains("translate.googleapis.com/translate_a/single", StringComparison.OrdinalIgnoreCase))
                {
                    var body = await req.Content!.ReadAsStringAsync();
                    Assert.Contains("q=Hello+world", body);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""[[["你好","Hello",null,null,1],["世界"," world",null,null,1]]]""", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var db = new AppDatabase(root);
            var room = new Conversation { Id = "room-free-tr", Title = "FreeTr", Kind = ConversationKinds.Direct };
            db.InsertConversation(room);
            var msg = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent", SenderAgentId = "claude", Thinking = "Hello world\n\nHello world" });
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            var git = new GitWorktreeService(root);
            var orch = new GroupChatOrchestrator(db, bus, new DelegationService(db, bus, git, []), git,
                new WorkspaceToolService(root), approvals, new AcpAgentDriver(approvals), []);

            // Default provider is Bing.
            var bing1 = await orch.TranslateThinkingAsync(room.Id, msg.Id, new ThinkingTranslationRequest(
                [new ThinkingRange(0, 11), new ThinkingRange(11, 2), new ThinkingRange(13, 11)]));
            Assert.Equal(["你好世界", "\n\n", "你好世界"], bing1);
            Assert.Equal(1, calls);

            // Second call hits SQLite cache.
            var bing2 = await orch.TranslateThinkingAsync(room.Id, msg.Id, new ThinkingTranslationRequest([new ThinkingRange(0, 11)], Provider: "bing"));
            Assert.Equal(["你好世界"], bing2);
            Assert.Equal(1, calls);

            // Google concatenates segments.
            var google = await orch.TranslateThinkingAsync(room.Id, msg.Id, new ThinkingTranslationRequest([new ThinkingRange(0, 11)], Provider: "google"));
            Assert.Equal(["你好世界"], google);
            Assert.Equal(2, calls);

            // Clear HTTP error message on failure.
            GroupChatOrchestrator.TranslationHttpHandlerFactory = () => new StubHandler(_ =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
            var msg2 = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent", SenderAgentId = "claude", Thinking = "Rate limit test" });
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orch.TranslateThinkingAsync(room.Id, msg2.Id, new ThinkingTranslationRequest([new ThinkingRange(0, 15)], Provider: "bing")));
            Assert.Contains("429", ex.Message);
        }
        finally
        {
            GroupChatOrchestrator.TranslationHttpHandlerFactory = prevFactory;
            try { Directory.Delete(root, true); } catch { }
        }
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
            var driver = new CapturingDriver(_ => Events("译文"));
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

    private static async IAsyncEnumerable<AgentStreamEvent> Events(string text)
    {
        await Task.Yield();
        yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: text);
        yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }

    private sealed class CapturingDriver(Func<AgentRunRequest, IAsyncEnumerable<AgentStreamEvent>> handler, AgentDriverType driverType = AgentDriverType.Claude) : IAgentDriver
    {
        public bool Started { get; private set; }
        public AgentDriverType DriverType => driverType;
        public IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request)
        {
            Started = true;
            return handler(request);
        }
    }
}
