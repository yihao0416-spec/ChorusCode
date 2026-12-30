using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;

namespace AgentCollab.Tests;

public class InterjectQueueTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryUsesTheCurrentTaskEvenWhenACompletedRunPredatesTheHistoryWindow(bool group)
    {
        var root = Directory.CreateTempSubdirectory("chorus-retry-window-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, group ? ConversationKinds.Group : ConversationKinds.Direct);
            if (group) db.UpsertMember(new ConversationMember { Id = "member", ConversationId = room.Id, AgentId = "agent" });
            var prior = db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "previous task", SenderType = "user" });
            db.SaveRunProgress(room.Id, new RunProgress(prior.Id, prior.Id, 0, "completed", ["member"], []));
            File.WriteAllText(Path.Combine(root, "requirements.txt"), "keep the launch screen");
            var current = db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "latest task @file:requirements.txt", SenderType = "user" });
            for (int i = 0; i < 33; i++) db.InsertMessage(ChatMessage.Notice(room.Id, "log", "step"));
            var parent = group ? db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "assignment",
                SenderType = "agent", SenderMemberId = "lead", ParentMessageId = current.Id }) : current;
            var failed = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent",
                SenderAgentId = "agent", SenderMemberId = "member", ParentMessageId = parent.Id, Status = MessageStatuses.Error });
            string? prompt = null;
            var orch = CreateOrchestrator(root, db, new CallbackDriver(req => { prompt = req.Prompt; return EmptyEvents(); }));
            await orch.RetryAgentMessageAsync(room.Id, failed.Id);
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            Assert.Contains(current.Content, prompt);
            Assert.Contains("keep the launch screen", prompt);
            Assert.DoesNotContain(prior.Content, prompt);
            if (group) Assert.Contains(parent.Content, prompt);
        }
        finally { TryDelete(root); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryingAfterFileChangedUsesCurrentAttachmentContents(bool separateWorktree)
    {
        var root = Directory.CreateTempSubdirectory("chorus-refresh-files-").FullName;
        try
        {
            var worktree = separateWorktree ? Directory.CreateDirectory(Path.Combine(root, "branch")).FullName : "";
            var db = CreateDatabase(root, out var room, worktree: worktree);
            if (separateWorktree) File.WriteAllText(Path.Combine(root, "sample.txt"), "wrong workspace");
            var path = Path.Combine(separateWorktree ? worktree : root, "sample.txt");
            File.WriteAllText(path, "obsolete version");
            string? prompt = null;
            async IAsyncEnumerable<AgentStreamEvent> Fail(AgentRunRequest req)
            {
                prompt = req.Prompt;
                await Task.Yield();
                yield return new AgentStreamEvent(AgentEventKind.Error, Text: "driver stopped");
            }
            var orch = CreateOrchestrator(root, db, new CallbackDriver(Fail));
            await orch.HandleUserMessageAsync(room.Id, "read @file:sample.txt");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            Assert.Contains("obsolete version", prompt);
            Assert.DoesNotContain("wrong workspace", prompt);
            var reply = Assert.Single(db.GetMessages(room.Id), message => message.SenderType == "agent");
            File.WriteAllText(path, "corrected version");
            await orch.RetryAgentMessageAsync(room.Id, reply.Id);
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            Assert.Contains("corrected version", prompt);
            Assert.DoesNotContain("obsolete version", prompt);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task RestartRestoresClaimedAndPendingMessagesWithoutAutomaticReplay()
    {
        var root = Directory.CreateTempSubdirectory("chorus-queue-restart-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            var calls = 0;
            async IAsyncEnumerable<AgentStreamEvent> Reply(AgentRunRequest request)
            {
                Interlocked.Increment(ref calls);
                await Task.Yield();
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "ack");
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
            }
            var driver = new CallbackDriver(Reply);
            var orch = CreateOrchestrator(root, db, driver);
            await File.WriteAllTextAsync(Path.Combine(root, "notes.txt"), "notes");
            var first = orch.EnqueueUserMessage(room.Id, "first", ["notes.txt"]);
            var second = orch.EnqueueUserMessage(room.Id, "second");
            Assert.NotNull(db.TakePendingMessage(room.Id, first.Id));
            var reopened = new AppDatabase(root);
            var resumed = CreateOrchestrator(root, reopened, driver);
            var restored = resumed.GetQueuedMessages(room.Id);
            Assert.Equal([first.Id, second.Id], restored.Select(m => m.Id));
            Assert.All(restored, m => Assert.True(m.Recovered));
            Assert.Equal(0, calls);
            await resumed.PromoteQueuedMessageAsync(room.Id, first.Id);
            await WaitUntilAsync(() => !resumed.IsRunning(room.Id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => resumed.PromoteQueuedMessageAsync(room.Id, first.Id));
            Assert.Equal(1, calls);
            var last = new AppDatabase(root);
            Assert.Equal(second.Id, Assert.Single(last.GetPendingMessages(room.Id)).Id);
            Assert.Contains("notes.txt", Assert.Single(last.GetMessages(room.Id), m => m.SenderType == "user").AttachmentsJson);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task ApprovalChangesPublishAnInboxEventWithoutMessageDeltas()
    {
        var bus = new EventBus();
        var approvals = new ApprovalService(bus);
        using var subscription = bus.Subscribe(EventBus.Inbox, out var events);
        bus.Publish("child", "text_delta", new MessageDelta(5, "delta"));
        Assert.False(events.TryRead(out _));
        var decision = approvals.RequestApprovalAsync("child", "agent", "Agent", "action", "detail", CancellationToken.None);
        Assert.True(events.TryRead(out var requested));
        Assert.Equal("changes", requested.Type);
        var pending = Assert.Single(approvals.GetPending("child"));
        Assert.True(approvals.ResolveApproval(pending.Id, true));
        Assert.True(await decision);
        Assert.True(events.TryRead(out _));
        Assert.Empty(approvals.GetPending("child"));
        Assert.False(approvals.ResolveApproval(pending.Id, false));
    }

    [Fact]
    public async Task SubmitWhileRunningQueuesAndDrainsAfterNormalCompletion()
    {
        var root = Directory.CreateTempSubdirectory("chorus-queue-drain-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            var turn1Started = NewSignal();
            var allowTurn1Finish = NewSignal();
            var turn2Completed = NewSignal();
            var seenPrompts = new List<string>();
            var gate = new object();

            var turnIndex = 0;

            async IAsyncEnumerable<AgentStreamEvent> Handle(AgentRunRequest req)
            {
                var currentTurn = Interlocked.Increment(ref turnIndex);
                lock (gate) seenPrompts.Add(req.Prompt);
                if (currentTurn == 1)
                {
                    turn1Started.TrySetResult();
                    await allowTurn1Finish.Task;
                    yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "reply-1");
                    yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
                    yield break;
                }

                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "reply-2");
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
                turn2Completed.TrySetResult();
            }

            var orchestrator = CreateOrchestrator(root, db, new CallbackDriver(Handle));
            var (firstMsg, firstQueued, _) = await orchestrator.SubmitUserMessageAsync(room.Id, "first");
            Assert.NotNull(firstMsg);
            Assert.Null(firstQueued);

            await turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(orchestrator.IsRunning(room.Id));

            var (secondMsg, secondQueued, queueSnapshot) = await orchestrator.SubmitUserMessageAsync(room.Id, "second queued", mode: "auto");
            Assert.Null(secondMsg);
            Assert.NotNull(secondQueued);
            Assert.Single(queueSnapshot);
            Assert.Single(orchestrator.GetQueuedMessages(room.Id));

            allowTurn1Finish.TrySetResult();
            await turn2Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id) && orchestrator.GetQueuedMessages(room.Id).Count == 0);

            var msgs = db.GetMessages(room.Id);
            Assert.Contains(msgs, m => m.SenderType == "user" && m.Content == "first");
            Assert.Contains(msgs, m => m.SenderType == "user" && m.Content == "second queued");
            Assert.Contains(msgs, m => m.SenderType == "agent" && m.Content == "reply-1");
            Assert.Contains(msgs, m => m.SenderType == "agent" && m.Content == "reply-2");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData("UPDATE ON run_progress", MessageStatuses.Error)]
    [InlineData("INSERT ON run_progress WHEN json_extract(NEW.payload,'$.Reason') <> 'running'", MessageStatuses.Completed)]
    [InlineData("INSERT ON message_usage", MessageStatuses.Completed)]
    [InlineData("UPDATE OF last_seen_message_id ON conversation_members", MessageStatuses.Completed)]
    public async Task FailedMetadataWriteReleasesRoomAndDeliversGeneratedText(string condition, string expectedStatus)
    {
        var root = Directory.CreateTempSubdirectory("chorus-progress-failure-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + db.DbPath);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"CREATE TRIGGER reject_progress BEFORE {condition} BEGIN SELECT RAISE(ABORT,'write failure'); END;";
            cmd.ExecuteNonQuery();

            static async IAsyncEnumerable<AgentStreamEvent> Reply(AgentRunRequest request)
            {
                await Task.Yield();
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "generated text");
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
            }
            var bus = new EventBus();
            using var subscription = bus.Subscribe(room.Id, out var events);
            var orch = CreateOrchestrator(root, db, new CallbackDriver(Reply), bus);
            await orch.SubmitUserMessageAsync(room.Id, "first");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            var reply = Assert.Single(db.GetMessages(room.Id), message => message.SenderType == "agent");
            Assert.Contains("generated text", reply.Content);
            Assert.Equal(expectedStatus, reply.Status);
            var delivered = new List<ChatMessage>();
            while (events.TryRead(out var evt))
                if (evt is { Type: "message_completed", Payload: ChatMessage { SenderType: "agent" } msg }) delivered.Add(msg);
            Assert.Equal(reply.Content, Assert.Single(delivered).Content);
            if (expectedStatus == MessageStatuses.Error)
                Assert.Equal("member", Assert.Single(Assert.Single(db.GetRunProgress(room.Id)!.Stages)));
            if (condition == "INSERT ON message_usage") Assert.Equal("completed", db.GetRunProgress(room.Id)?.Reason);

            cmd.CommandText = "DROP TRIGGER reject_progress";
            cmd.ExecuteNonQuery();
            await orch.SubmitUserMessageAsync(room.Id, "next");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            Assert.Equal("completed", db.GetRunProgress(room.Id)?.Reason);
        }
        finally { TryDelete(root); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("missing")]
    public async Task UnavailableFileCheckpointKeepsHistoryAndQueue(string gitRef)
    {
        var root = Directory.CreateTempSubdirectory("chorus-checkpoint-queue-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            var orch = CreateOrchestrator(root, db, new CallbackDriver(_ => EmptyEvents()));
            var first = db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "checkpoint" });
            db.InsertCheckpoint(new CheckpointRecord
            {
                Id = "cp", ConversationId = room.Id, MessageId = first.Id, WorkingDirectory = root, GitRef = gitRef
            });
            var next = db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "keep" });
            var pending = orch.EnqueueUserMessage(room.Id, "still pending");
            var result = await orch.RestoreCheckpointAsync(room.Id, "cp", new RestoreCheckpointRequest(true, true));
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            Assert.False(result.Ok);
            Assert.Equal(next.Id, db.GetMessages(room.Id).Last().Id);
            Assert.Equal(pending.Id, Assert.Single(orch.GetQueuedMessages(room.Id)).Id);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void QueueRemovePreservesRemainingOrder()
    {
        var root = Directory.CreateTempSubdirectory("chorus-queue-order-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            var orchestrator = CreateOrchestrator(root, db, new CallbackDriver(_ => EmptyEvents()));

            var q1 = orchestrator.EnqueueUserMessage(room.Id, "msg-1");
            var q2 = orchestrator.EnqueueUserMessage(room.Id, "msg-2");
            var q3 = orchestrator.EnqueueUserMessage(room.Id, "msg-3");

            Assert.Equal(["msg-1", "msg-2", "msg-3"], orchestrator.GetQueuedMessages(room.Id).Select(x => x.Content));
            Assert.True(orchestrator.RemoveQueuedMessage(room.Id, q2.Id, out var removed));
            Assert.Equal("msg-2", removed?.Content);
            Assert.Equal(["msg-1", "msg-3"], orchestrator.GetQueuedMessages(room.Id).Select(x => x.Content));

            orchestrator.ClearQueuedMessages(room.Id);
            Assert.Empty(orchestrator.GetQueuedMessages(room.Id));
            Assert.NotEqual(q1.Id, q3.Id);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task InterjectWhileRunningCancelsActiveTurnAndStartsImmediately()
    {
        var root = Directory.CreateTempSubdirectory("chorus-interject-now-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            var turn1Started = NewSignal();
            var interjectCompleted = NewSignal();

            var turnIndex = 0;

            async IAsyncEnumerable<AgentStreamEvent> Handle(AgentRunRequest req)
            {
                var currentTurn = Interlocked.Increment(ref turnIndex);
                if (currentTurn == 1)
                {
                    yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "partial-slow");
                    turn1Started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, req.CancellationToken);
                    yield break;
                }

                Assert.Contains("此轮在中途被用户停止", req.Prompt);
                Assert.Contains("urgent interject", req.Prompt);

                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "fast-interjected-reply");
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
                interjectCompleted.TrySetResult();
            }

            var orchestrator = CreateOrchestrator(root, db, new CallbackDriver(Handle));
            await orchestrator.SubmitUserMessageAsync(room.Id, "slow task");
            await turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var (msg, queued, _) = await orchestrator.SubmitUserMessageAsync(room.Id, "urgent interject", mode: "interject");
            Assert.NotNull(msg);
            Assert.Null(queued);
            Assert.Equal("urgent interject", msg!.Content);

            await interjectCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id));

            var agentMsgs = db.GetMessages(room.Id).Where(m => m.SenderType == "agent").ToList();
            Assert.Contains(agentMsgs, m => m.Status == MessageStatuses.Cancelled && m.Content == "partial-slow");
            Assert.Contains(agentMsgs, m => m.Status == MessageStatuses.Completed && m.Content == "fast-interjected-reply");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task PromoteQueuedMessageInterjectsImmediately()
    {
        var root = Directory.CreateTempSubdirectory("chorus-promote-queue-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            var turn1Started = NewSignal();
            var promotedCompleted = NewSignal();

            var turnIndex = 0;

            async IAsyncEnumerable<AgentStreamEvent> Handle(AgentRunRequest req)
            {
                var currentTurn = Interlocked.Increment(ref turnIndex);
                if (currentTurn == 1)
                {
                    turn1Started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, req.CancellationToken);
                    yield break;
                }

                Assert.Contains("promote me", req.Prompt);

                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "promoted-done");
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
                promotedCompleted.TrySetResult();
            }

            var orchestrator = CreateOrchestrator(root, db, new CallbackDriver(Handle));
            await orchestrator.SubmitUserMessageAsync(room.Id, "initial");
            await turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var (_, queued, _) = await orchestrator.SubmitUserMessageAsync(room.Id, "promote me", mode: "queue");
            Assert.NotNull(queued);

            var promotedMsg = await orchestrator.PromoteQueuedMessageAsync(room.Id, queued!.Id);
            Assert.Equal("promote me", promotedMsg.Content);
            Assert.Empty(orchestrator.GetQueuedMessages(room.Id));

            await promotedCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id));

            Assert.Contains(db.GetMessages(room.Id), m => m.SenderType == "agent" && m.Content == "promoted-done");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task QueuedMessageDuringModeratorWaveInjectsBetweenWaves()
    {
        var root = Directory.CreateTempSubdirectory("chorus-wave-inject-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group);
            room.GroupMode = GroupModes.Moderator;
            room.MaxAutoHops = 5;
            db.UpdateConversation(room);

            db.UpsertMember(new ConversationMember { Id = "lead", ConversationId = room.Id, AgentId = "agent", DisplayName = "Lead", MemberHandle = "lead", IsModerator = true, SortOrder = 0 });
            db.UpsertMember(new ConversationMember { Id = "coder", ConversationId = room.Id, AgentId = "agent", DisplayName = "Coder", MemberHandle = "coder", SortOrder = 1 });
            db.UpsertMember(new ConversationMember { Id = "reviewer", ConversationId = room.Id, AgentId = "agent", DisplayName = "Reviewer", MemberHandle = "reviewer", SortOrder = 2 });

            var leadStarted = NewSignal();
            var allowLeadFinish = NewSignal();
            var speakers = new List<string>();
            var gate = new object();

            async IAsyncEnumerable<AgentStreamEvent> Handle(AgentRunRequest req)
            {
                lock (gate) speakers.Add(req.MemberId ?? "");
                if (req.MemberId == "lead" && speakers.Count == 1)
                {
                    leadStarted.TrySetResult();
                    await allowLeadFinish.Task;
                    // Lead originally wanted coder -> reviewer, but user queued "@reviewer override"
                    yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "<<<PIPELINE: @coder -> @reviewer>>>");
                    yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
                    yield break;
                }

                await Task.CompletedTask;
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: $"<<<DONE>>> ack from {req.MemberId}");
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
            }

            var orchestrator = CreateOrchestrator(root, db, new CallbackDriver(Handle));
            await orchestrator.SubmitUserMessageAsync(room.Id, "build feature");
            await leadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Queue mid-wave redirection to @reviewer before lead finishes
            var (_, queued, _) = await orchestrator.SubmitUserMessageAsync(room.Id, "@reviewer switch target", mode: "queue");
            Assert.NotNull(queued);

            allowLeadFinish.TrySetResult();
            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id));

            Assert.Equal(["lead", "reviewer"], speakers);
            Assert.Empty(orchestrator.GetQueuedMessages(room.Id));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static GroupChatOrchestrator CreateOrchestrator(string root, AppDatabase db, IAgentDriver driver, EventBus? bus = null)
    {
        bus ??= new EventBus();
        var approvals = new ApprovalService(bus);
        var git = new GitWorktreeService(root);
        var delegation = new DelegationService(db, bus, git, [driver]);
        return new GroupChatOrchestrator(db, bus, delegation, git,
            new WorkspaceToolService(root), approvals, new AcpAgentDriver(approvals), [driver]);
    }

    private static AppDatabase CreateDatabase(string root, out Conversation room, string kind = ConversationKinds.Direct, string worktree = "")
    {
        var db = new AppDatabase(root);
        db.UpsertAgent(new AgentConfig
        {
            Id = "agent", Name = "Agent", Handle = "agent", Driver = AgentDriverType.Claude,
            Enabled = true, Installed = true
        });
        room = new Conversation
        {
            Id = "room1", Title = "Room", Kind = kind,
            WorkspacePath = root, CreatedAt = "2026-12-07T00:00:00Z", UpdatedAt = "2026-12-07T00:00:00Z"
        };
        db.InsertConversation(room);
        if (kind == ConversationKinds.Direct)
            db.UpsertMember(new ConversationMember { Id = "member", ConversationId = room.Id, AgentId = "agent", WorktreePath = worktree });
        return db;
    }

    private static async IAsyncEnumerable<AgentStreamEvent> EmptyEvents()
    {
        await Task.CompletedTask;
        yield break;
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(20, timeout.Token);
    }

    private static void TryDelete(string root)
    {
        try { Directory.Delete(root, true); } catch { }
    }

    private sealed class CallbackDriver(Func<AgentRunRequest, IAsyncEnumerable<AgentStreamEvent>> handler) : IAgentDriver
    {
        public AgentDriverType DriverType => AgentDriverType.Claude;
        public IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request) => handler(request);
    }
}
