using System.Text.Json;
using System.Text;
using System.Threading.Channels;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;
using Microsoft.Data.Sqlite;

namespace AgentCollab.Tests;

public sealed class CredentialRedactionTests
{
    [Fact]
    public void LiteralConfiguredDummyValuesCoverDocumentedVariantsOnly()
    {
        var dummyKey = NewDummyKey() + " / \"dummy\"";
        var agent = new AgentConfig { CustomApiKey = dummyKey };
        var redaction = CredentialRedactor.For(agent);
        var encoded = Uri.EscapeDataString(dummyKey);
        var jsonEscaped = JsonSerializer.Serialize(dummyKey)[1..^1];

        var redacted = redaction.Redact($"raw={dummyKey}; url={encoded}; json={jsonEscaped}; short=dummy");

        AssertNoDummyKey(dummyKey, encoded, jsonEscaped, redacted);
        Assert.Equal(3, redacted!.Split("[redacted credential:CUSTOM_API_KEY]").Length - 1);
        Assert.EndsWith("short=dummy", redacted);
    }

    [Fact]
    public void OrdinaryEnvironmentValuesRemainVerbatimWhileSecretLikeValuesAreRedacted()
    {
        var dummyKey = NewDummyKey();
        var dummyPath = $"dummy-path-{Guid.NewGuid():N}";
        var dummyHome = $"dummy-home-{Guid.NewGuid():N}";
        var dummyFlags = $"--dummy-flag-{Guid.NewGuid():N}";
        var dummyToken = $"dummy-token-{Guid.NewGuid():N}";
        var agent = new AgentConfig
        {
            CustomApiKey = dummyKey,
            EnvVars = new Dictionary<string, string>
            {
                ["PATH"] = dummyPath,
                ["HOME"] = dummyHome,
                ["DEBUG_FLAGS"] = dummyFlags,
                ["DUMMY_PROVIDER_TOKEN"] = dummyToken
            }
        };

        var redacted = CredentialRedactor.For(agent).Redact(
            $"{dummyPath}|{dummyHome}|{dummyFlags}|{dummyToken}|{dummyKey}");

        Assert.Contains(dummyPath, redacted);
        Assert.Contains(dummyHome, redacted);
        Assert.Contains(dummyFlags, redacted);
        Assert.DoesNotContain(dummyToken, redacted);
        Assert.DoesNotContain(dummyKey, redacted);
        Assert.Contains("[redacted credential:DUMMY_PROVIDER_TOKEN]", redacted);
        Assert.Contains("[redacted credential:CUSTOM_API_KEY]", redacted);
    }

    [Fact]
    public void SplitDummyDeltaIsRedactedWithoutDroppingOrdinaryText()
    {
        var dummyKey = NewDummyKey();
        var redaction = CredentialRedactor.For(new AgentConfig { CustomApiKey = dummyKey });
        var output = new StringBuilder();
        var carry = new StringBuilder();
        var splitAt = 18;
        foreach (var delta in new[] { "before ", dummyKey[..splitAt], dummyKey[splitAt..], " after" })
            output.Append(redaction.RedactDelta(delta, carry));
        output.Append(redaction.Flush(carry));

        Assert.Equal("before [redacted credential:CUSTOM_API_KEY] after", output.ToString());
        AssertNoDummyKey(dummyKey, output.ToString());
    }

    [Fact]
    public void PrefixLikeOrdinaryDeltaFlushesWithoutLoss()
    {
        var dummyKey = NewDummyKey();
        var redaction = CredentialRedactor.For(new AgentConfig { CustomApiKey = dummyKey });
        var carry = new StringBuilder();

        var ordinary = redaction.RedactDelta("ordinary dummy", carry);
        Assert.Equal("ordinary dummy", ordinary + redaction.Flush(carry));
        Assert.Equal("[redacted credential:CUSTOM_API_KEY]", redaction.RedactDelta(dummyKey, carry));
        var finalChunk = redaction.RedactDelta(" next", carry);
        AssertNoDummyKey(dummyKey, finalChunk);
        Assert.Equal(" next", finalChunk + redaction.Flush(carry));
    }

    [Fact]
    public async Task OrdinaryEnvVarEchoSurvivesEventPayloadAndHistoryVerbatim()
    {
        var root = Directory.CreateTempSubdirectory("chorus-credential-ordinary-env-").FullName;
        try
        {
            var dummyKey = NewDummyKey();
            var ordinaryValues = new Dictionary<string, string>
            {
                ["PATH"] = $"dummy-path-{Guid.NewGuid():N}",
                ["HOME"] = $"dummy-home-{Guid.NewGuid():N}",
                ["DEBUG_FLAGS"] = $"--dummy-flag-{Guid.NewGuid():N}",
                ["DUMMY_PROVIDER_TOKEN"] = $"dummy-token-{Guid.NewGuid():N}"
            };
            var db = CreateDatabase(root, dummyKey, out var parent);
            var agent = db.GetAgent("agent")!;
            agent.EnvVars = ordinaryValues;
            db.UpsertAgent(agent);
            var driver = new CallbackDriver(request => OrdinaryEnvironmentResults(request));
            var bus = new EventBus();
            var git = new GitWorktreeService(root);
            var approvals = new ApprovalService(bus);
            var delegation = new DelegationService(db, bus, git, [driver]);
            using var acp = new AcpAgentDriver(approvals);
            var orchestrator = new GroupChatOrchestrator(db, bus, delegation, git,
                new WorkspaceToolService(root), approvals, acp, [driver]);
            using var subscription = bus.Subscribe(parent.Id, out var reader);

            await orchestrator.HandleUserMessageAsync(parent.Id, "start ordinary environment echo");
            await WaitUntilAsync(() => !orchestrator.IsRunning(parent.Id));

            var message = Assert.Single(db.GetMessages(parent.Id), m => m.SenderType == "agent");
            var events = SerializeEvents(reader);
            foreach (var name in new[] { "PATH", "HOME", "DEBUG_FLAGS" })
            {
                Assert.Contains(ordinaryValues[name], message.Content);
                Assert.Contains(ordinaryValues[name], message.ToolCallsJson);
                Assert.Contains(ordinaryValues[name], events);
            }
            Assert.DoesNotContain(ordinaryValues["DUMMY_PROVIDER_TOKEN"], message.Content);
            Assert.DoesNotContain(ordinaryValues["DUMMY_PROVIDER_TOKEN"], events);
            Assert.Contains("[redacted credential:DUMMY_PROVIDER_TOKEN]", message.Content);
            AssertNoDummyKey(dummyKey, message.Content, message.ToolCallsJson, events);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task GroupProviderErrorAndToolResultsDoNotExposeConfiguredDummyKey()
    {
        var root = Directory.CreateTempSubdirectory("chorus-credential-group-").FullName;
        try
        {
            var dummyKey = NewDummyKey();
            var db = CreateDatabase(root, dummyKey, out var parent);
            var driver = new CallbackDriver(request => NormalProviderResults(request, includeText: false));
            var bus = new EventBus();
            var git = new GitWorktreeService(root);
            var approvals = new ApprovalService(bus);
            var delegation = new DelegationService(db, bus, git, [driver]);
            using var acp = new AcpAgentDriver(approvals);
            var orchestrator = new GroupChatOrchestrator(db, bus, delegation, git,
                new WorkspaceToolService(root), approvals, acp, [driver]);
            using var subscription = bus.Subscribe(parent.Id, out var reader);

            await orchestrator.HandleUserMessageAsync(parent.Id, "start normal simulated provider turn");
            await WaitUntilAsync(() => !orchestrator.IsRunning(parent.Id));

            var message = Assert.Single(db.GetMessages(parent.Id), m => m.SenderType == "agent");
            Assert.Equal(MessageStatuses.Error, message.Status);
            AssertNoDummyKey(dummyKey, message.Content, message.Thinking, message.ToolCallsJson);
            AssertNoDummyKeyInPersistedMessages(db, dummyKey, parent.Id);
            Assert.Contains("[redacted credential:CUSTOM_API_KEY]", message.Content);
            Assert.Contains("[redacted credential:CUSTOM_API_KEY]", message.Thinking);
            AssertNoDummyKey(dummyKey, SerializeEvents(reader));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData("user", false)]
    [InlineData("arena", true)]
    public async Task DelegationAndArenaDriverResultsDoNotExposeConfiguredDummyKey(
        string parentAgentId,
        bool includeText)
    {
        var root = Directory.CreateTempSubdirectory("chorus-credential-delegation-").FullName;
        try
        {
            var dummyKey = NewDummyKey();
            var db = CreateDatabase(root, dummyKey, out var parent);
            var releaseDriver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var driver = new CallbackDriver(request => NormalProviderResults(request, includeText, releaseDriver.Task));
            var bus = new EventBus();
            var delegation = new DelegationService(db, bus, new GitWorktreeService(root), [driver]);

            var task = await delegation.StartDelegationAsync(
                parent.Id, parentAgentId, "agent", "dummy credential regression", "work", false);
            using var childSubscription = bus.Subscribe(task.ChildConversationId, out var childReader);
            using var parentSubscription = bus.Subscribe(parent.Id, out var parentReader);
            releaseDriver.SetResult();
            await WaitUntilAsync(() => db.GetTask(task.Id)?.Status == TaskStatuses.Failed);

            var childMessage = Assert.Single(db.GetMessages(task.ChildConversationId), m => m.SenderType == "agent");
            Assert.Equal(MessageStatuses.Error, childMessage.Status);
            AssertNoDummyKey(dummyKey, childMessage.Content, childMessage.Thinking, childMessage.ToolCallsJson);
            AssertNoDummyKeyInPersistedMessages(db, dummyKey, task.ChildConversationId);
            AssertNoDummyKeyInPersistedMessages(db, dummyKey, parent.Id);
            AssertNoDummyKey(dummyKey, db.GetTask(task.Id)!.ResultSummary);
            Assert.Contains("[redacted credential:", db.GetTask(task.Id)!.ResultSummary);
            AssertNoDummyKey(dummyKey, SerializeEvents(childReader), SerializeEvents(parentReader));
            if (parentAgentId != "arena")
            {
                var report = Assert.Single(db.GetMessages(parent.Id), m => m.SenderType == "system");
                AssertNoDummyKey(dummyKey, report.Content);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task SummaryDriverErrorDoesNotExposeConfiguredDummyKey()
    {
        var root = Directory.CreateTempSubdirectory("chorus-credential-summary-").FullName;
        try
        {
            var dummyKey = NewDummyKey();
            var db = CreateDatabase(root, dummyKey, out var parent);
            var driver = new CallbackDriver(request => SummaryProviderError(request));
            var bus = new EventBus();
            var git = new GitWorktreeService(root);
            var approvals = new ApprovalService(bus);
            var delegation = new DelegationService(db, bus, git, [driver]);
            using var acp = new AcpAgentDriver(approvals);
            var orchestrator = new GroupChatOrchestrator(db, bus, delegation, git,
                new WorkspaceToolService(root), approvals, acp, [driver]);

            var summary = await orchestrator.GenerateSummaryAsync(parent.Id, new SummarizeRequest());

            AssertNoDummyKey(dummyKey, summary);
            Assert.Contains("[redacted credential:CUSTOM_API_KEY]", summary);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static AppDatabase CreateDatabase(string root, string dummyKey, out Conversation parent)
    {
        var db = new AppDatabase(root);
        db.UpsertAgent(new AgentConfig
        {
            Id = "agent",
            Name = "Agent",
            Handle = "agent",
            Driver = AgentDriverType.Claude,
            Enabled = true,
            Installed = true,
            CustomApiKey = dummyKey,
            EnvVars = new Dictionary<string, string> { ["DUMMY_PROVIDER_TOKEN"] = dummyKey }
        });
        parent = new Conversation
        {
            Id = "parent",
            Title = "Parent",
            Kind = ConversationKinds.Direct,
            WorkspacePath = root,
            CreatedAt = "2026-12-03T00:00:00Z",
            UpdatedAt = "2026-12-03T00:00:00Z"
        };
        db.InsertConversation(parent);
        db.UpsertMember(new ConversationMember { Id = "member", ConversationId = parent.Id, AgentId = "agent" });
        return db;
    }

    private static async IAsyncEnumerable<AgentStreamEvent> NormalProviderResults(
        AgentRunRequest request,
        bool includeText,
        Task? gate = null)
    {
        if (gate is not null) await gate;
        var dummyKey = request.Agent.CustomApiKey;
        yield return new AgentStreamEvent(AgentEventKind.ToolCall, ToolName: "provider_tool",
            ToolCallId: "tool-1", ToolInput: $"{{\"credential\":\"{dummyKey}\"}}");
        if (includeText)
            yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: $"assistant received {dummyKey}");
        yield return new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: $"provider context {dummyKey}");
        yield return new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: "tool-1",
            ToolOutput: $"ordinary tool error: {dummyKey}", IsError: true);
        yield return new AgentStreamEvent(AgentEventKind.Error, Text: $"ordinary provider error: {dummyKey}");
    }

    private static async IAsyncEnumerable<AgentStreamEvent> SummaryProviderError(AgentRunRequest request)
    {
        await Task.CompletedTask;
        yield return new AgentStreamEvent(AgentEventKind.Error,
            Text: $"ordinary summary provider error: {request.Agent.CustomApiKey}");
    }

    private static async IAsyncEnumerable<AgentStreamEvent> OrdinaryEnvironmentResults(AgentRunRequest request)
    {
        await Task.CompletedTask;
        var text = string.Join("|", request.Agent.EnvVars.Select(pair => $"{pair.Key}={pair.Value}"));
        yield return new AgentStreamEvent(AgentEventKind.ToolCall, ToolName: "provider_tool",
            ToolCallId: "tool-ordinary", ToolInput: "{}");
        yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: text);
        yield return new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: "tool-ordinary", ToolOutput: text);
        yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
    }

    private static string NewDummyKey() => $"dummy-only-api-key-{Guid.NewGuid():N}";

    private static string SerializeEvents(ChannelReader<SseEvent> reader)
    {
        var json = new List<string>();
        while (reader.TryRead(out var evt))
            json.Add(JsonSerializer.Serialize(evt, JsonSerializerOptions.Web));
        return string.Join("\n", json);
    }

    private static void AssertNoDummyKey(string dummyKey, params string?[] values)
    {
        foreach (var value in values)
            Assert.DoesNotContain(dummyKey, value ?? string.Empty, StringComparison.Ordinal);
    }

    private static void AssertNoDummyKeyInPersistedMessages(AppDatabase db, string dummyKey, string conversationId)
    {
        using var connection = new SqliteConnection($"Data Source={db.DbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT content, thinking, tool_calls_json FROM messages WHERE conversation_id=$conversation";
        command.Parameters.AddWithValue("$conversation", conversationId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            AssertNoDummyKey(dummyKey, reader.GetString(0), reader.GetString(1), reader.GetString(2));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(20, timeout.Token);
    }

    private static void TryDelete(string root)
    {
        try
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
        catch { }
    }

    private sealed class CallbackDriver(Func<AgentRunRequest, IAsyncEnumerable<AgentStreamEvent>> handler) : IAgentDriver
    {
        public AgentDriverType DriverType => AgentDriverType.Claude;
        public IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request) => handler(request);
    }
}
