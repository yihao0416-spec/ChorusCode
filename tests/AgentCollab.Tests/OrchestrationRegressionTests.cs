using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;
using Microsoft.Data.Sqlite;

namespace AgentCollab.Tests;

public class OrchestrationRegressionTests
{
    [Fact]
    public async Task FailedDelegationInsertLeavesNoChildAndQueuedCancellationSurvivesDependencyCompletion()
    {
        var root = Directory.CreateTempSubdirectory("chorus-delegate-").FullName;
        var resume = NewSignal();
        try
        {
            var db = CreateDatabase(root, out var parent);
            async IAsyncEnumerable<AgentStreamEvent> Reply(AgentRunRequest request)
            {
                await resume.Task.WaitAsync(request.CancellationToken);
                yield return new(AgentEventKind.TextDelta, Text: "done");
            }
            var service = new DelegationService(db, new EventBus(), new GitWorktreeService(root), [new CallbackDriver(Reply)]);
            Task<DelegationTask> Start(string title, params string[] dependencies) =>
                service.StartDelegationAsync(parent.Id, "user", "agent", title, title, false, dependencies: [.. dependencies]);
            using var conn = new SqliteConnection("Data Source=" + db.DbPath);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TRIGGER reject_task BEFORE INSERT ON delegation_tasks WHEN NEW.title='fail'
                BEGIN SELECT RAISE(ABORT,'task insert failed'); END;
                """;
            cmd.ExecuteNonQuery();
            await Assert.ThrowsAsync<SqliteException>(() => Start("fail"));
            Assert.Equal(parent.Id, Assert.Single(db.GetConversations()).Id);
            var first = await Start("first");
            var queued = await Start("queued", first.Id);
            Assert.Equal(TaskStatuses.Queued, queued.Status);
            Assert.True(service.CancelTask(queued.Id));
            resume.SetResult();
            await WaitUntilAsync(() => !service.IsChildRunning(first.ChildConversationId));
            Assert.Equal(TaskStatuses.Cancelled, db.GetTask(queued.Id)?.Status);
            Assert.Empty(db.GetActiveTaskDirectories());
            Assert.Empty(db.GetMessages(queued.ChildConversationId));
            service.ChangeStep(first.Id, true);
            service.ChangeStep(first.Id, true);
            Assert.True(db.GetTask(first.Id)!.Accepted);
            service.ChangeStep(queued.Id, false);
            await WaitUntilAsync(() => !service.IsChildRunning(queued.ChildConversationId));
            Assert.Equal(TaskStatuses.Completed, db.GetTask(queued.Id)?.Status);
            Assert.Equal("done", Assert.Single(db.GetMessages(queued.ChildConversationId), m => m.SenderType == "agent").Content);
        }
        finally { resume.TrySetResult(); TryDelete(root); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DelegatedCancellationPreservesPartialMessage(bool viaChild)
    {
        var root = Directory.CreateTempSubdirectory("chorus-delegation-cancel-").FullName;
        try
        {
            var db = CreateDatabase(root, out var parent);
            var started = NewSignal();
            var driver = new CallbackDriver(request => CancelAfterPartial(request, started));
            var bus = new EventBus();
            var delegation = new DelegationService(db, bus, new GitWorktreeService(root), [driver]);

            var task = await delegation.StartDelegationAsync(parent.Id, "user", "agent", "cancel", "work", false);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(delegation.IsChildRunning(task.ChildConversationId));
            Assert.True(viaChild ? delegation.CancelChild(task.ChildConversationId) : delegation.CancelTask(task.Id));
            await WaitUntilAsync(() =>
                db.GetTask(task.Id)?.Status == TaskStatuses.Cancelled
                && !delegation.IsChildRunning(task.ChildConversationId)
                && db.GetMessages(parent.Id).Any(m => m.SenderType == "system"));
            Assert.False(delegation.CancelChild(task.ChildConversationId));

            var message = Assert.Single(db.GetMessages(task.ChildConversationId), m => m.SenderType == "agent");
            Assert.Equal(MessageStatuses.Cancelled, message.Status);
            Assert.Equal("partial reply", message.Content);
            Assert.Equal("partial thinking", message.Thinking);
            Assert.Contains("tool-1", message.ToolCallsJson);
            var report = Assert.Single(db.GetMessages(parent.Id), m => m.SenderType == "system");
            Assert.Contains(TaskStatuses.Cancelled, report.Content);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task TerminalCancellationPreservesOutput()
    {
        var root = Directory.CreateTempSubdirectory("chorus-terminal-cancel-").FullName;
        var service = new WorkspaceToolService(root);
        var runId = Guid.NewGuid().ToString("D");
        var marker = Path.Combine(root, "started.txt").Replace("'", "''");
        Task<(string RunId, int ExitCode, string Output)>? run = null;
        try
        {
            run = service.RunTerminalCommandAsync(root,
                $"[Console]::WriteLine('partial-output'); [IO.File]::WriteAllText('{marker}', 'started'); Start-Sleep -Seconds 30",
                CancellationToken.None, runId);
            await WaitUntilAsync(() => File.Exists(marker));
            Assert.True(service.KillTerminalRun(runId));

            var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(-1, result.ExitCode);
            Assert.Contains("partial-output", result.Output);
            Assert.Contains("[已取消或超时]", result.Output);
        }
        finally
        {
            if (run is not null && !run.IsCompleted) service.KillTerminalRun(runId);
            TryDelete(root);
        }
    }

    [Fact]
    public async Task StopConversationDoesNotDelegateFromCancelledReply()
    {
        var root = Directory.CreateTempSubdirectory("chorus-stop-delegate-").FullName;
        try
        {
            var db = CreateDatabase(root, out var parent);
            var started = NewSignal();
            var driver = new CallbackDriver(request => request.ConversationId == parent.Id
                ? ReturnCancelledDirective(request, started)
                : EmptyEvents());
            var bus = new EventBus();
            var git = new GitWorktreeService(root);
            var approvals = new ApprovalService(bus);
            var delegation = new DelegationService(db, bus, git, [driver]);
            var orchestrator = new GroupChatOrchestrator(db, bus, delegation, git,
                new WorkspaceToolService(root), approvals, new AcpAgentDriver(approvals), [driver]);

            await orchestrator.HandleUserMessageAsync(parent.Id, "start");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(orchestrator.StopConversation(parent.Id));
            await WaitUntilAsync(() => !orchestrator.IsRunning(parent.Id));

            Assert.Empty(db.GetTasks(parent.Id));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task ForkConversationRejectsRunningSource()
    {
        var root = Directory.CreateTempSubdirectory("chorus-running-fork-").FullName;
        try
        {
            var db = CreateDatabase(root, out var parent);
            var started = NewSignal();
            var driver = new CallbackDriver(request => WaitForCancellation(request, started));
            var bus = new EventBus();
            var git = new GitWorktreeService(root);
            var approvals = new ApprovalService(bus);
            var delegation = new DelegationService(db, bus, git, [driver]);
            var orchestrator = new GroupChatOrchestrator(db, bus, delegation, git,
                new WorkspaceToolService(root), approvals, new AcpAgentDriver(approvals), [driver]);

            await orchestrator.HandleUserMessageAsync(parent.Id, "start");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    orchestrator.ForkConversationAsync(parent.Id, new ForkConversationRequest()));
                Assert.Contains("停止", ex.Message);
            }
            finally
            {
                orchestrator.StopConversation(parent.Id);
                await WaitUntilAsync(() => !orchestrator.IsRunning(parent.Id));
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task RestoreFilesRejectsWorkspaceWithAnotherActiveConversation()
    {
        var root = Directory.CreateTempSubdirectory("chorus-shared-restore-").FullName;
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var workspace = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            await RunGit(workspace, "init");
            await RunGit(workspace, "config", "user.email", "test@chorus.local");
            await RunGit(workspace, "config", "user.name", "Test");
            var sourceFile = Path.Combine(workspace, "shared.txt");
            await File.WriteAllTextAsync(sourceFile, "base");
            await RunGit(workspace, "add", ".");
            await RunGit(workspace, "commit", "-m", "initial");

            var db = new AppDatabase(data);
            db.UpsertAgent(new AgentConfig
            {
                Id = "agent", Name = "Agent", Handle = "agent", Driver = AgentDriverType.Claude,
                Enabled = true, Installed = true
            });
            foreach (var id in new[] { "source", "other" })
            {
                db.InsertConversation(new Conversation
                {
                    Id = id, Title = id, Kind = ConversationKinds.Direct, WorkspacePath = workspace,
                    CreatedAt = "2026-12-03T00:00:00Z", UpdatedAt = "2026-12-03T00:00:00Z"
                });
                db.UpsertMember(new ConversationMember { Id = $"member-{id}", ConversationId = id, AgentId = "agent" });
            }
            var sourceMessage = db.InsertMessage(new ChatMessage { ConversationId = "source", Content = "source" });
            var git = new GitWorktreeService(data);
            var checkpoint = await git.CreateCheckpointSnapshotAsync(workspace, "cp-shared");
            Assert.True(checkpoint.Ok, checkpoint.Summary);
            db.InsertCheckpoint(new CheckpointRecord
            {
                Id = "cp-shared", ConversationId = "source", MessageId = sourceMessage.Id,
                GitRef = checkpoint.GitRef, HeadSha = checkpoint.HeadSha, WorkingDirectory = workspace
            });

            var started = NewSignal();
            var driver = new CallbackDriver(request => WaitForCancellation(request, started));
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            var delegation = new DelegationService(db, bus, git, [driver]);
            var orchestrator = new GroupChatOrchestrator(db, bus, delegation, git,
                new WorkspaceToolService(data), approvals, new AcpAgentDriver(approvals), [driver]);
            await orchestrator.HandleUserMessageAsync("other", "work");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await File.WriteAllTextAsync(sourceFile, "other active edit");
            try
            {
                var result = await orchestrator.RestoreCheckpointAsync("source", "cp-shared",
                    new RestoreCheckpointRequest(RestoreFiles: true, TruncateMessagesAfter: false));

                Assert.Equal("other active edit", await File.ReadAllTextAsync(sourceFile));
                Assert.False(result.Ok);
                Assert.Contains("另一会话", result.Message);
            }
            finally
            {
                orchestrator.StopConversation("other");
                await WaitUntilAsync(() => !orchestrator.IsRunning("other"));
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreFilesRejectsParentChildWorkspaceWithAnotherActiveConversation(bool otherIsParent)
    {
        var root = Directory.CreateTempSubdirectory("chorus-nested-restore-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var (db, git, repo, project, sourceFile) = await CreateRestoreRepositoryAsync(root);
            var sourceDirectory = otherIsParent ? project : repo;
            var otherDirectory = WithAlternateCaseAndSeparators(otherIsParent ? repo : project);
            AddRestoreConversations(db, sourceDirectory, otherDirectory);
            await CreateSourceCheckpointAsync(db, git, sourceDirectory);
            orchestrator = CreateOrchestrator(db, git, root);

            await orchestrator.HandleUserMessageAsync("other", "work");
            await WaitUntilAsync(() => orchestrator.IsRunning("other"));
            await File.WriteAllTextAsync(sourceFile, "other active nested edit");

            var result = await orchestrator.RestoreCheckpointAsync("source", "cp-shared",
                new RestoreCheckpointRequest(RestoreFiles: true, TruncateMessagesAfter: false));

            Assert.False(result.Ok);
            Assert.Contains("另一会话", result.Message);
            Assert.Equal("other active nested edit", await File.ReadAllTextAsync(sourceFile));
        }
        finally
        {
            if (orchestrator is not null) await StopConversationAsync(orchestrator, "other");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task FailedCheckpointCommitKeepsConcurrentEditsAndTheRollbackReference()
    {
        var root = Directory.CreateTempSubdirectory("chorus-checkpoint-edit-").FullName;
        try
        {
            var (_, git, repo, _, file) = await CreateRestoreRepositoryAsync(root);
            var target = await git.CreateCheckpointSnapshotAsync(repo, "target");
            Assert.True(target.Ok, target.Summary);
            await File.WriteAllTextAsync(file, "before restore");
            var note = Path.Combine(repo, "during.txt");
            var result = await git.RestoreCheckpointAsync(repo, target.GitRef, target.HeadSha, () =>
            {
                File.WriteAllText(file, "concurrent edit");
                File.WriteAllText(note, "new file");
                throw new InvalidOperationException("commit failed");
            });
            Assert.False(result.Ok);
            Assert.Equal("concurrent edit", await File.ReadAllTextAsync(file));
            Assert.Equal("new file", await File.ReadAllTextAsync(note));
            var backup = Assert.Single(Directory.GetFiles(Path.Combine(repo, ".git", "refs", "chorus", "cp"), "undo-*"));
            Assert.Contains(Path.GetFileName(backup), result.Error);
        }
        finally { TryDelete(root); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedCheckpointCommitRestoresIndexEditsAndUntrackedFiles(bool truncate)
    {
        var root = Directory.CreateTempSubdirectory("chorus-checkpoint-commit-").FullName;
        try
        {
            var (db, git, repo, project, file) = await CreateRestoreRepositoryAsync(root);
            AddRestoreConversations(db, repo, project);
            await CreateSourceCheckpointAsync(db, git, repo);
            var orch = CreateOrchestrator(db, git, root);
            var later = db.InsertMessage(new ChatMessage { ConversationId = "source", Content = "later" });
            await File.WriteAllTextAsync(file, "staged");
            await RunGit(repo, "add", "shared.txt");
            await File.WriteAllTextAsync(file, "unstaged");
            var note = Path.Combine(repo, "new.txt");
            await File.WriteAllTextAsync(note, "keep");
            using var conn = new SqliteConnection("Data Source=" + db.DbPath);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TRIGGER reject_restore BEFORE INSERT ON messages WHEN NEW.sender_name='Checkpoint 已恢复'
                BEGIN SELECT RAISE(ABORT,'test failure'); END
                """;
            cmd.ExecuteNonQuery();
            var request = new RestoreCheckpointRequest(true, truncate);
            var result = await orch.RestoreCheckpointAsync("source", "cp-shared", request);
            Assert.False(result.Ok);
            Assert.Equal("unstaged", await File.ReadAllTextAsync(file));
            Assert.Equal("keep", await File.ReadAllTextAsync(note));
            await RunGit(repo, "restore", "--worktree", "shared.txt");
            Assert.Equal("staged", await File.ReadAllTextAsync(file));
            Assert.NotNull(db.GetMessage(later.Id));
            Assert.False(orch.IsRunning("source"));

            cmd.CommandText = "DROP TRIGGER reject_restore";
            cmd.ExecuteNonQuery();
            var retried = await orch.RestoreCheckpointAsync("source", "cp-shared", request);
            Assert.True(retried.Ok, retried.Message);
            Assert.Equal("base", await File.ReadAllTextAsync(file));
            Assert.False(File.Exists(note));
            Assert.Equal(truncate, db.GetMessage(later.Id) is null);
            Assert.Single(Directory.GetFiles(Path.Combine(repo, ".git", "refs", "chorus", "cp")));
        }
        finally { TryDelete(root); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreFilesRejectsPersistedActiveDelegationWorkspaceOverlap(bool taskIsParent)
    {
        var root = Directory.CreateTempSubdirectory("chorus-task-restore-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var (db, git, repo, project, sourceFile) = await CreateRestoreRepositoryAsync(root);
            var sourceDirectory = taskIsParent ? project : repo;
            var taskDirectory = WithAlternateCaseAndSeparators(taskIsParent ? repo : project);
            var unrelated = Directory.CreateDirectory(Path.Combine(root, "unrelated")).FullName;
            AddRestoreConversations(db, sourceDirectory, unrelated);
            await CreateSourceCheckpointAsync(db, git, sourceDirectory);
            db.InsertTask(new DelegationTask
            {
                Id = "active-task", ConversationId = "other", TargetAgentId = "agent",
                WorkingDirectory = taskDirectory, Status = TaskStatuses.Running,
                ChildConversationId = "other", CreatedAt = "2026-12-03T00:00:00Z"
            });
            orchestrator = CreateOrchestrator(db, git, root);

            await orchestrator.HandleUserMessageAsync("other", "work");
            await WaitUntilAsync(() => orchestrator.IsRunning("other"));
            await File.WriteAllTextAsync(sourceFile, "active task edit");

            var result = await orchestrator.RestoreCheckpointAsync("source", "cp-shared",
                new RestoreCheckpointRequest(RestoreFiles: true, TruncateMessagesAfter: false));

            Assert.False(result.Ok);
            Assert.Contains("活动任务", result.Message);
            Assert.Equal("active task edit", await File.ReadAllTextAsync(sourceFile));
        }
        finally
        {
            if (orchestrator is not null) await StopConversationAsync(orchestrator, "other");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task RestoreFilesAllowsUnrelatedActiveWorkspaceWithSamePrefix()
    {
        var root = Directory.CreateTempSubdirectory("chorus-prefix-restore-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var (db, git, repo, _, sourceFile) = await CreateRestoreRepositoryAsync(root);
            var sibling = Directory.CreateDirectory(Path.Combine(root, "repo-copy")).FullName;
            AddRestoreConversations(db, repo, sibling);
            await CreateSourceCheckpointAsync(db, git, repo);
            db.InsertTask(new DelegationTask
            {
                Id = "sibling-task", ConversationId = "other", TargetAgentId = "agent",
                WorkingDirectory = Path.Combine(sibling, "nested"), Status = TaskStatuses.Running,
                ChildConversationId = "other", CreatedAt = "2026-12-03T00:00:00Z"
            });
            orchestrator = CreateOrchestrator(db, git, root);

            await orchestrator.HandleUserMessageAsync("other", "work");
            await WaitUntilAsync(() => orchestrator.IsRunning("other"));
            await File.WriteAllTextAsync(sourceFile, "source later edit");

            var result = await orchestrator.RestoreCheckpointAsync("source", "cp-shared",
                new RestoreCheckpointRequest(RestoreFiles: true, TruncateMessagesAfter: false));

            Assert.True(result.Ok, result.Message);
            Assert.Equal("base", await File.ReadAllTextAsync(sourceFile));
        }
        finally
        {
            if (orchestrator is not null) await StopConversationAsync(orchestrator, "other");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task UnbornHeadPublishesVisibleCheckpointWarningAndContinues()
    {
        var root = Directory.CreateTempSubdirectory("chorus-unborn-warning-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        IDisposable? subscription = null;
        Task? receiveEvents = null;
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            await RunGit(repo, "init");
            await File.WriteAllTextAsync(Path.Combine(repo, "first.txt"), "first snapshot content");
            var db = new AppDatabase(data);
            db.UpsertAgent(new AgentConfig
            {
                Id = "agent", Name = "Agent", Handle = "agent", Driver = AgentDriverType.Claude,
                Enabled = true, Installed = true
            });
            db.InsertConversation(new Conversation
            {
                Id = "source", Title = "source", Kind = ConversationKinds.Direct, WorkspacePath = repo,
                CreatedAt = "2026-12-03T00:00:00Z", UpdatedAt = "2026-12-03T00:00:00Z"
            });
            db.UpsertMember(new ConversationMember { Id = "member-source", ConversationId = "source", AgentId = "agent" });
            var bus = new EventBus();
            var driver = new CallbackDriver(_ => EmptyEvents());
            var approvals = new ApprovalService(bus);
            var git = new GitWorktreeService(data);
            var delegation = new DelegationService(db, bus, git, [driver]);
            orchestrator = new GroupChatOrchestrator(db, bus, delegation, git,
                new WorkspaceToolService(data), approvals, new AcpAgentDriver(approvals), [driver]);
            subscription = bus.Subscribe("source", out var events);
            var published = new List<string>();
            var publishedSignal = NewSignal();
            receiveEvents = Task.Run(async () =>
            {
                await foreach (var evt in events.ReadAllAsync())
                {
                    if (evt.Type != "message_completed" || evt.Payload is not ChatMessage message) continue;
                    published.Add(evt.Type);
                    if (message.SenderName == "快照未保存") publishedSignal.TrySetResult();
                }
            });

            await orchestrator.HandleUserMessageAsync("source", "first message");
            await publishedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => !orchestrator.IsRunning("source"));

            var warning = Assert.Single(db.GetMessages("source"), m => m.SenderName == "快照未保存");
            Assert.Contains("仓库尚无提交", warning.Content);
            Assert.Contains("message_completed", published);
            Assert.Empty(db.GetCheckpoints("source"));
            Assert.Equal("first snapshot content", await File.ReadAllTextAsync(Path.Combine(repo, "first.txt")));
        }
        finally
        {
            subscription?.Dispose();
            if (receiveEvents is not null) await receiveEvents;
            if (orchestrator is not null) await StopConversationAsync(orchestrator, "source");
            TryDelete(root);
        }
    }

    private static async Task<(AppDatabase Db, GitWorktreeService Git, string Repo, string Project, string SourceFile)>
        CreateRestoreRepositoryAsync(string root)
    {
        var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        var repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(repo, "project")).FullName;
        await RunGit(repo, "init");
        await RunGit(repo, "config", "user.email", "test@chorus.local");
        await RunGit(repo, "config", "user.name", "Test");
        var sourceFile = Path.Combine(repo, "shared.txt");
        await File.WriteAllTextAsync(sourceFile, "base");
        await RunGit(repo, "add", ".");
        await RunGit(repo, "commit", "-m", "initial");
        var db = new AppDatabase(data);
        db.UpsertAgent(new AgentConfig
        {
            Id = "agent", Name = "Agent", Handle = "agent", Driver = AgentDriverType.Claude,
            Enabled = true, Installed = true
        });
        return (db, new GitWorktreeService(data), repo, project, sourceFile);
    }

    private static void AddRestoreConversations(AppDatabase db, string sourceDirectory, string otherDirectory)
    {
        foreach (var (id, directory) in new[] { ("source", sourceDirectory), ("other", otherDirectory) })
        {
            db.InsertConversation(new Conversation
            {
                Id = id, Title = id, Kind = ConversationKinds.Direct, WorkspacePath = directory,
                CreatedAt = "2026-12-03T00:00:00Z", UpdatedAt = "2026-12-03T00:00:00Z"
            });
            db.UpsertMember(new ConversationMember { Id = $"member-{id}", ConversationId = id, AgentId = "agent" });
        }
    }

    private static async Task CreateSourceCheckpointAsync(AppDatabase db, GitWorktreeService git, string sourceDirectory)
    {
        var sourceMessage = db.InsertMessage(new ChatMessage { ConversationId = "source", Content = "source" });
        var checkpoint = await git.CreateCheckpointSnapshotAsync(sourceDirectory, "cp-shared");
        Assert.True(checkpoint.Ok, checkpoint.Summary);
        db.InsertCheckpoint(new CheckpointRecord
        {
            Id = "cp-shared", ConversationId = "source", MessageId = sourceMessage.Id,
            GitRef = checkpoint.GitRef, HeadSha = checkpoint.HeadSha, WorkingDirectory = sourceDirectory
        });
    }

    private static GroupChatOrchestrator CreateOrchestrator(AppDatabase db, GitWorktreeService git, string data, IAgentDriver? driver = null)
    {
        var bus = new EventBus();
        var approvals = new ApprovalService(bus);
        driver ??= new CallbackDriver(request => WaitForCancellation(request, NewSignal()));
        var delegation = new DelegationService(db, bus, git, [driver]);
        return new GroupChatOrchestrator(db, bus, delegation, git,
            new WorkspaceToolService(data), approvals, new AcpAgentDriver(approvals), [driver]);
    }

    private static string WithAlternateCaseAndSeparators(string path)
    {
        var parent = Directory.GetParent(path)!.FullName;
        return Path.Combine(parent, Path.GetFileName(path).ToUpperInvariant(), ".").Replace('\\', '/');
    }

    private static async Task StopConversationAsync(GroupChatOrchestrator orchestrator, string conversationId)
    {
        if (!orchestrator.IsRunning(conversationId)) return;
        orchestrator.StopConversation(conversationId);
        await WaitUntilAsync(() => !orchestrator.IsRunning(conversationId));
    }

    [Theory]
    [InlineData("cleared")]
    [InlineData("other-room")]
    [InlineData("other-parent")]
    public async Task StaleProgressCannotResumeAcrossRoomOrClearBoundary(string source)
    {
        var root = Directory.CreateTempSubdirectory("chorus-stale-progress-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            var orch = CreateOrchestrator(db, new GitWorktreeService(root), root);
            db.InsertConversation(new Conversation { Id = "other", Title = "Other", WorkspacePath = root });
            var trigger = db.InsertMessage(new ChatMessage { ConversationId = source == "other-room" ? "other" : room.Id,
                SenderType = "user", Content = "previous task" });
            var parent = source == "other-parent" ? db.InsertMessage(new ChatMessage {
                ConversationId = "other", SenderType = "agent", Content = "unrelated" }) : trigger;
            if (source == "cleared") Assert.True((await orch.ExecuteSlashCommandAsync(room.Id, "/clear")).Ok);
            for (var i = 0; i < 33; i++) db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent" });
            db.SaveRunProgress(room.Id, new RunProgress(trigger.Id, parent.Id, 0, "paused", [], [["member"]]));
            try
            {
                Assert.Throws<InvalidOperationException>(() => orch.ResumeRun(room.Id, trigger.Id));
                Assert.False(orch.IsRunning(room.Id));
            }
            finally { await StopConversationAsync(orch, room.Id); }
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task SummaryUsesOnlyCurrentContextAndKeepsPartialRepliesWithoutDiagnostics()
    {
        var root = Directory.CreateTempSubdirectory("chorus-summary-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            async IAsyncEnumerable<AgentStreamEvent> Capture(AgentRunRequest request)
            {
                await Task.Yield();
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: request.Prompt);
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
            }
            var orch = CreateOrchestrator(db, new GitWorktreeService(root), root, new CallbackDriver(Capture));
            var old = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "user", Content = "before-clear" });
            db.SetPin(room.Id, old.Id, true, true);
            Assert.True((await orch.ExecuteSlashCommandAsync(room.Id, "/clear")).Ok);
            db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "user", Content = "after-clear" });
            db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent",
                Content = "completed work\n[错误] upstream diagnostic", Status = MessageStatuses.Error });
            var prompt = await orch.GenerateSummaryAsync(room.Id, new SummarizeRequest());
            Assert.Contains("after-clear", prompt);
            Assert.Contains("completed work", prompt);
            Assert.DoesNotContain("before-clear", prompt);
            Assert.DoesNotContain("upstream diagnostic", prompt);
        }
        finally { TryDelete(root); }
    }

    private static AppDatabase CreateDatabase(string root, out Conversation parent, string kind = ConversationKinds.Direct)
    {
        var db = new AppDatabase(root);
        db.UpsertAgent(new AgentConfig
        {
            Id = "agent", Name = "Agent", Handle = "agent", Driver = AgentDriverType.Claude,
            Enabled = true, Installed = true
        });
        parent = new Conversation
        {
            Id = "parent", Title = "Parent", Kind = kind,
            WorkspacePath = root, CreatedAt = "2026-12-03T00:00:00Z", UpdatedAt = "2026-12-03T00:00:00Z"
        };
        db.InsertConversation(parent);
        db.UpsertMember(new ConversationMember { Id = "member", ConversationId = parent.Id, AgentId = "agent" });
        return db;
    }

    private static async IAsyncEnumerable<AgentStreamEvent> CancelAfterPartial(
        AgentRunRequest request, TaskCompletionSource started)
    {
        yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "partial reply");
        yield return new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: "partial thinking");
        yield return new AgentStreamEvent(AgentEventKind.ToolCall, ToolName: "tool", ToolCallId: "tool-1");
        started.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, request.CancellationToken);
    }

    private static async IAsyncEnumerable<AgentStreamEvent> ReturnCancelledDirective(
        AgentRunRequest request, TaskCompletionSource started)
    {
        yield return new AgentStreamEvent(AgentEventKind.TextDelta,
            Text: "<<<DELEGATE agent=\"agent\" title=\"late\">>>should not start<<<END_DELEGATE>>>");
        started.TrySetResult();
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, request.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Some providers acknowledge cancellation by returning normally.
        }
    }

    private static async IAsyncEnumerable<AgentStreamEvent> EmptyEvents()
    {
        await Task.CompletedTask;
        yield break;
    }

    private static async IAsyncEnumerable<AgentStreamEvent> WaitForCancellation(
        AgentRunRequest request, TaskCompletionSource started)
    {
        started.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, request.CancellationToken);
        yield break;
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        using var timeoutCts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(20, timeoutCts.Token);
    }

    private static async Task RunGit(string cwd, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(psi)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }

    private static void TryDelete(string root)
    {
        try { Directory.Delete(root, true); } catch { }
    }

    [Fact]
    public async Task ResumedClaudeTurnKeepsHistoryForOneFreshAttempt()
    {
        var root = Directory.CreateTempSubdirectory("chorus-resume-prompt-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            var prior = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "user", Content = "earlier context" });
            db.UpdateMemberRuntime("member", providerSessionId: "original-session", lastSeenMessageId: prior.Id);
            var observed = new TaskCompletionSource<AgentRunRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var driver = new CallbackDriver(request =>
            {
                observed.TrySetResult(request);
                return EmptyEvents();
            });
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            var git = new GitWorktreeService(root);
            using var acp = new AcpAgentDriver(approvals);
            var delegation = new DelegationService(db, bus, git, [driver]);
            var orchestrator = new GroupChatOrchestrator(db, bus, delegation, git, new WorkspaceToolService(root), approvals, acp, [driver]);

            await orchestrator.HandleUserMessageAsync(room.Id, "follow-up question");
            var run = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id));

            Assert.Equal("original-session", run.ProviderSessionId);
            Assert.Equal("follow-up question", run.Prompt);
            Assert.Contains("earlier context", run.FreshSessionPrompt);
            Assert.Contains("follow-up question", run.FreshSessionPrompt);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData(GroupModes.Mention, 0, 14)]
    [InlineData(GroupModes.Mention, 10, 10)]
    [InlineData(GroupModes.Moderator, 10, 10)]
    [InlineData(GroupModes.Mention, AutoHopLimits.Unlimited, 14)]
    [InlineData(GroupModes.Moderator, AutoHopLimits.Unlimited, 14)]
    public async Task RelayStopsAtConfiguredDepthOrWhenNobodyIsMentioned(string mode, int limit, int lastHop)
    {
        var root = Directory.CreateTempSubdirectory("chorus-relay-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group);
            room.GroupMode = mode;
            room.MaxAutoHops = limit;
            db.UpdateConversation(room);
            db.UpsertMember(new ConversationMember { Id = "member", ConversationId = room.Id, AgentId = "agent", MemberHandle = "lead", IsModerator = true });
            db.UpsertMember(new ConversationMember { Id = "peer", ConversationId = room.Id, AgentId = "agent", MemberHandle = "peer", SortOrder = 1 });

            var turns = 0;
            async IAsyncEnumerable<AgentStreamEvent> Reply(AgentRunRequest request)
            {
                await Task.Yield();
                var depth = Interlocked.Increment(ref turns) - 1;
                string target = request.MemberId == "member" ? "@peer" : "@lead";
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: depth < 14 ? target : "done");
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
            }

            var driver = new CallbackDriver(Reply);
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            using var acp = new AcpAgentDriver(approvals);
            var git = new GitWorktreeService(root);
            var delegation = new DelegationService(db, bus, git, [driver]);
            var orch = new GroupChatOrchestrator(db, bus, delegation, git, new WorkspaceToolService(root), approvals, acp, [driver]);
            await orch.HandleUserMessageAsync(room.Id, "@lead start");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id), TimeSpan.FromSeconds(20));
            var replies = db.GetMessages(room.Id).Where(m => m.SenderType == "agent").ToList();
            Assert.Equal(Enumerable.Range(0, lastHop + 1), replies.Select(m => m.HopDepth));
            Assert.All(replies, reply => Assert.Equal(MessageStatuses.Completed, reply.Status));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void WorkspacePreferencesSurviveRestartAndRespectInheritanceAndOptOut()
    {
        var root = Directory.CreateTempSubdirectory("chorus-prefs-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            var project = new ProjectPreferences(root, "agent", "first", PermissionPolicies.Safe, true);
            db.SaveProjectPreference(project);
            Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings(room.Id).PermissionPolicy);
            db.SaveRoomPermission(room.Id, PermissionPolicies.Auto);
            db.SaveDraft(new SavedDraft(root, room.Id, "draft-content"));
            var reopened = new AppDatabase(root);
            Assert.Equal(PermissionPolicies.Auto, reopened.GetEffectiveSettings(room.Id).PermissionPolicy);
            Assert.Contains("draft-content", System.Text.Json.JsonSerializer.Serialize(reopened.GetWorkspacePreferences()));
            reopened.SaveRoomPermission(room.Id, "");
            Assert.Equal(PermissionPolicies.Safe, reopened.GetEffectiveSettings(room.Id).PermissionPolicy);
            reopened.SaveProjectPreference(project with { KeepDrafts = false });
            reopened.SaveDraft(new SavedDraft(root, room.Id, "stale-write"));
            var prefs = System.Text.Json.JsonSerializer.Serialize(reopened.GetWorkspacePreferences());
            Assert.DoesNotContain("draft-content", prefs);
            Assert.DoesNotContain("stale-write", prefs);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task ForkPreservesRoleAndApprovalAndRemapsPinnedHistoryAcrossIdGaps()
    {
        var root = Directory.CreateTempSubdirectory("chorus-fork-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group);
            room.RequireStageApproval = true;
            db.UpdateConversation(room);
            db.SaveRoomPermission(room.Id, PermissionPolicies.Safe);
            var member = Assert.Single(db.GetMembers(room.Id));
            member.RoleKey = "coder";
            db.UpsertMember(member);
            db.UpdateMemberRuntime(member.Id, providerSessionId: "source-only", lastSeenMessageId: 7);
            var request = db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "request" });
            db.SetPin(room.Id, request.Id, true, requirement: true);
            db.InsertConversation(new Conversation { Id = "other", WorkspacePath = root });
            db.InsertMessage(new ChatMessage { ConversationId = "other", Content = "unrelated" });
            var reply = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent",
                SenderMemberId = member.Id, ParentMessageId = request.Id, Content = "answer", ModelRoute = "route" });
            db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "later" });
            var orch = CreateOrchestrator(db, new GitWorktreeService(root), root);
            var copy = await orch.ForkConversationAsync(room.Id, new ForkConversationRequest(reply.Id));
            Assert.True(db.GetConversation(copy.Id)!.RequireStageApproval);
            Assert.Equal(PermissionPolicies.Safe, db.GetRoomPermission(copy.Id));
            var role = Assert.Single(db.GetMembers(copy.Id));
            Assert.Equal("coder", role.RoleKey);
            Assert.NotEqual(member.Id, role.Id);
            Assert.Empty(role.ProviderSessionId);
            Assert.Equal(0, role.LastSeenMessageId);
            var history = db.GetMessages(copy.Id);
            Assert.Equal(3, history.Count);
            Assert.Equal("request", history[0].Content);
            Assert.Equal(history[0].Id, Assert.Single(db.GetProjectRequirementIds(copy.Id)));
            Assert.Equal(role.Id, history[1].SenderMemberId);
            Assert.Equal(history[0].Id, history[1].ParentMessageId);
            Assert.Equal("route", history[1].ModelRoute);
            Assert.Equal("会话分支", history[2].SenderName);
        }
        finally { TryDelete(root); }
    }

    [Theory]
    [InlineData("/clear")]
    [InlineData("/compact")]
    [InlineData("/model new-model")]
    [InlineData("/model @agent new-model")]
    [InlineData("/mode broadcast")]
    [InlineData("fork")]
    [InlineData("restore")]
    public async Task FailedHistoryChangeLeavesOriginalRoomIntactAndCanRetry(string operation)
    {
        var root = Directory.CreateTempSubdirectory("chorus-history-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            var orch = CreateOrchestrator(db, new GitWorktreeService(root), root);
            var member = Assert.Single(db.GetMembers(room.Id));
            var user = db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "request" });
            db.UpdateMemberRuntime(member.Id, providerSessionId: "session", lastSeenMessageId: user.Id);
            db.SaveRunProgress(room.Id, new RunProgress(user.Id, user.Id, 0, "failed", [], [[member.Id]]));
            var queued = orch.EnqueueUserMessage(room.Id, "old queued request");
            if (operation == "restore")
            {
                db.InsertCheckpoint(new CheckpointRecord { Id = "cp", ConversationId = room.Id, MessageId = user.Id });
                var later = db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "preserve on rollback" });
                db.SetPin(room.Id, later.Id, true, requirement: true);
            }
            using var conn = new SqliteConnection("Data Source=" + db.DbPath);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TRIGGER reject_history BEFORE INSERT ON messages WHEN NEW.sender_type='system'
                BEGIN SELECT RAISE(ABORT,'history insert failed'); END;
                """;
            cmd.ExecuteNonQuery();
            Task Apply() => operation switch
            {
                "fork" => orch.ForkConversationAsync(room.Id, new ForkConversationRequest()),
                "restore" => orch.RestoreCheckpointAsync(room.Id, "cp", new RestoreCheckpointRequest(false, true)),
                _ => orch.ExecuteSlashCommandAsync(room.Id, operation)
            };
            await Assert.ThrowsAsync<SqliteException>(Apply);
            Assert.Single(db.GetConversations());
            if (operation == "restore")
                Assert.Equal("preserve on rollback", db.GetMessage(Assert.Single(db.GetProjectRequirementIds(room.Id)))!.Content);
            else Assert.Single(db.GetMessages(room.Id));
            Assert.Equal("session", Assert.Single(db.GetMembers(room.Id)).ProviderSessionId);
            Assert.Equal(room.GroupMode, db.GetConversation(room.Id)!.GroupMode);
            Assert.Empty(db.GetMember(member.Id)!.ModelOverride);
            Assert.Equal(user.Id, db.GetRunProgress(room.Id)!.TriggerId);
            Assert.False(Assert.Single(orch.GetQueuedMessages(room.Id)).Recovered);
            cmd.CommandText = "DROP TRIGGER reject_history";
            cmd.ExecuteNonQuery();
            await Apply();
            var waiting = Assert.Single(orch.GetQueuedMessages(room.Id));
            Assert.Equal(queued.Id, waiting.Id);
            Assert.Equal(operation is "/clear" or "restore", waiting.Recovered);
            if (operation == "restore")
            {
                Assert.Empty(db.GetPins(room.Id));
                Assert.Null(db.GetRunProgress(room.Id));
                Assert.Equal("Checkpoint 已恢复", db.GetMessages(room.Id).Last().SenderName);
            }
            if (operation.StartsWith("/mode ", StringComparison.Ordinal))
            {
                Assert.Equal(GroupModes.Broadcast, db.GetConversation(room.Id)!.GroupMode);
                Assert.Equal("session", db.GetMember(member.Id)!.ProviderSessionId);
            }
            else if (operation == "fork") Assert.Equal(2, db.GetConversations().Count);
            else Assert.Empty(Assert.Single(db.GetMembers(room.Id)).ProviderSessionId);
            if (operation.StartsWith("/model")) Assert.Equal("new-model", db.GetMember(member.Id)!.ModelOverride);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task ModelCommandValidatesTheRecipientBeforeEditingAnyRole()
    {
        var root = Directory.CreateTempSubdirectory("chorus-model-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group);
            db.UpsertMember(new ConversationMember { Id = "review", ConversationId = room.Id,
                AgentId = "agent", MemberHandle = "review", ProviderSessionId = "native" });
            var orch = CreateOrchestrator(db, new GitWorktreeService(root), root);
            Assert.False((await orch.ExecuteSlashCommandAsync(room.Id, "/model @agent")).Ok);
            Assert.False((await orch.ExecuteSlashCommandAsync(room.Id, "/model @missing test")).Ok);
            Assert.Empty(db.GetMessages(room.Id));
            Assert.True((await orch.ExecuteSlashCommandAsync(room.Id, "/model @agent first")).Ok);
            Assert.Equal("first", db.GetMember("member")!.ModelOverride);
            Assert.Equal("native", db.GetMember("review")!.ProviderSessionId);
            Assert.True((await orch.ExecuteSlashCommandAsync(room.Id, "/model second")).Ok);
            Assert.All(db.GetMembers(room.Id), m => Assert.Equal("second", m.ModelOverride));
            Assert.True((await orch.ExecuteSlashCommandAsync(room.Id, "/model @review default")).Ok);
            Assert.Equal("second", db.GetMember("member")!.ModelOverride);
            Assert.Empty(db.GetMember("review")!.ModelOverride);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task PinsSurviveHistoryLimitCompactAndForkButRespectClear()
    {
        var root = Directory.CreateTempSubdirectory("chorus-pins-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            var orch = CreateOrchestrator(db, new GitWorktreeService(root), root);
            var decision = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "user", Content = "original-decision" });
            db.SetPin(room.Id, decision.Id, true);
            for (var i = 0; i < 40; i++) db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "user", Content = $"later-{i}" });
            Assert.Equal(decision.Id, db.GetFreshContext(room.Id, 32)[0].Id);
            var fork = await orch.ForkConversationAsync(room.Id, new ForkConversationRequest(decision.Id));
            var copy = Assert.Single(db.GetPins(fork.Id));
            Assert.Equal("original-decision", db.GetMessage(copy)?.Content);
            var compact = await orch.ExecuteSlashCommandAsync(room.Id, "/compact");
            Assert.Contains("original-decision", compact.SystemMessage!.Content);
            await orch.ExecuteSlashCommandAsync(room.Id, "/clear");
            Assert.DoesNotContain(db.GetFreshContext(room.Id, 32), m => m.Content.Contains("original-decision"));
            var cleared = await orch.ExecuteSlashCommandAsync(room.Id, "/compact");
            Assert.DoesNotContain("original-decision", cleared.SystemMessage!.Content);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task HandoffCarriesOnlySelectedContextAndRejectsUnavailableFilesBeforeCreatingRoom()
    {
        var root = Directory.CreateTempSubdirectory("chorus-handoff-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            db.SaveRoomPermission(room.Id, PermissionPolicies.Safe);
            var orch = CreateOrchestrator(db, new GitWorktreeService(root), root);
            var file = new AttachmentRef("file-id", "notes.txt", "notes.txt", "", "file");
            db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "user", Content = "excluded-message",
                AttachmentsJson = System.Text.Json.JsonSerializer.Serialize(new[] { file }) });
            var request = new HandoffRequest("agent", null, null, Summary: "edited summary", AttachmentIds: [file.Id], Model: "backup");
            await Assert.ThrowsAsync<InvalidOperationException>(() => orch.CreateHandoffAsync(room.Id, request));
            await Assert.ThrowsAsync<InvalidOperationException>(() => orch.CreateHandoffAsync(room.Id, request with { AttachmentIds = ["other"] }));
            Assert.Single(db.GetConversations());
            await File.WriteAllTextAsync(Path.Combine(root, file.LocalPath), "file-content");
            var handoff = await orch.CreateHandoffAsync(room.Id, request);
            var messages = db.GetMessages(handoff.Id);
            Assert.Contains("edited summary", messages[0].Content);
            Assert.DoesNotContain(messages, m => m.Content.Contains("excluded-message"));
            Assert.Contains(file.Id, messages[1].AttachmentsJson);
            Assert.Equal("backup", Assert.Single(db.GetMembers(handoff.Id)).ModelOverride);
            Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings(handoff.Id).PermissionPolicy);
            Assert.False(orch.IsRunning(handoff.Id));
            var reopened = new AppDatabase(root);
            var prompts = new List<string>();
            async IAsyncEnumerable<AgentStreamEvent> Reply(AgentRunRequest request)
            {
                prompts.Add(request.Prompt);
                await Task.Yield();
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "received");
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
            }
            var afterRestart = CreateOrchestrator(reopened, new GitWorktreeService(root), root, new CallbackDriver(Reply));
            var first = await afterRestart.HandleUserMessageAsync(handoff.Id, "continue");
            await WaitUntilAsync(() => !afterRestart.IsRunning(handoff.Id));
            Assert.Contains("file-content", Assert.Single(prompts));
            Assert.Contains(file.Id, first.AttachmentsJson);
            var second = await afterRestart.HandleUserMessageAsync(handoff.Id, "follow up");
            await WaitUntilAsync(() => !afterRestart.IsRunning(handoff.Id));
            Assert.DoesNotContain(file.Id, second.AttachmentsJson);
            Assert.True((await orch.ExecuteSlashCommandAsync(room.Id, "/clear")).Ok);
            await Assert.ThrowsAsync<InvalidOperationException>(() => orch.CreateHandoffAsync(room.Id, request));
            await Assert.ThrowsAsync<InvalidOperationException>(() => orch.CreateHandoffAsync(room.Id,
                request with { ClearId = 0, AttachmentIds = null }));
            Assert.Equal(2, db.GetConversations().Count);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task AlternateRetryKeepsTheRoleAndOriginalProviderSession()
    {
        var root = Directory.CreateTempSubdirectory("chorus-retry-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room);
            db.SaveRoomPermission(room.Id, PermissionPolicies.Safe);
            db.UpdateMemberRuntime("member", providerSessionId: "original-session", modelOverride: "original-model");
            var trigger = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "user", Content = "retry-input" });
            var failed = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent", SenderAgentId = "agent",
                SenderName = "Agent", Status = MessageStatuses.Error, ParentMessageId = trigger.Id });
            db.SaveRunProgress(room.Id, new RunProgress(trigger.Id, trigger.Id, 0, "failed", [], [["member"]]));
            db.RecordUsage(failed, db.GetAgent("agent")!, null, true, false, "original failure");
            AgentRunRequest? captured = null;
            async IAsyncEnumerable<AgentStreamEvent> Reply(AgentRunRequest request)
            {
                captured = request;
                await Task.Yield();
                yield return new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: "temporary-session");
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "success");
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
            }
            var driver = new CallbackDriver(Reply);
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            using var acp = new AcpAgentDriver(approvals);
            var git = new GitWorktreeService(root);
            var orch = new GroupChatOrchestrator(db, bus, new DelegationService(db, bus, git, [driver]), git,
                new WorkspaceToolService(root), approvals, acp, [driver]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => orch.RetryAgentMessageAsync(room.Id, failed.Id, "missing", "backup"));
            Assert.NotNull(db.GetMessage(failed.Id));
            await orch.RetryAgentMessageAsync(room.Id, failed.Id, "agent", "backup");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            Assert.NotNull(captured);
            Assert.Null(captured.ProviderSessionId);
            Assert.Equal(PermissionPolicies.Safe, captured.PermissionPolicy);
            Assert.Equal("backup", captured.Agent.DefaultModel);
            Assert.Contains(trigger.Content, captured.Prompt);
            var member = Assert.Single(db.GetMembers(room.Id));
            Assert.Equal("original-model", member.ModelOverride);
            Assert.Equal("original-session", member.ProviderSessionId);
            Assert.Equal("success", db.GetMessages(room.Id)[^1].Content);
            Assert.Equal(MessageStatuses.Error, db.GetMessage(failed.Id)!.Status);
            Assert.Single(db.UsageBreakdown("agent", failed.Id));
            Assert.Equal("completed", db.GetRunProgress(room.Id)!.Reason);
            Assert.Empty(db.GetRunProgress(room.Id)!.Stages);
            Assert.Throws<InvalidOperationException>(() => orch.ResumeRun(room.Id, trigger.Id));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void UsageGroupsTeamSessionsRegardlessOfRoomTitleAndPreservesLegacyRooms()
    {
        var root = Directory.CreateTempSubdirectory("chorus-team-usage-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group);
            var team = new TeamPreset("delivery", "交付团队", "", GroupModes.Moderator, false, []);
            foreach (var id in new[] { room.Id, "frontend", "backend" })
            {
                if (id != room.Id)
                    db.InsertConversationWithMembers(new Conversation { Id = id, Title = id, Kind = ConversationKinds.Group, WorkspacePath = root }, [], team);
                db.InsertMessage(new ChatMessage { ConversationId = id, SenderType = "agent", SenderAgentId = "agent", Content = "done" });
            }
            var rows = System.Text.Json.JsonSerializer.SerializeToElement(new AppDatabase(root).UsageBreakdown("team", null));
            Assert.Equal(2, rows.GetArrayLength());
            Assert.Equal("交付团队", rows[0].GetProperty("name").GetString());
            Assert.Equal(2, rows[0].GetProperty("turns").GetInt32());
            Assert.Equal(room.Title, rows[1].GetProperty("name").GetString());
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task RecoveredReviewGoesOnlyToTheSelectedRoleInModeratorMode()
    {
        var root = Directory.CreateTempSubdirectory("chorus-directed-review-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group);
            room.GroupMode = GroupModes.Moderator;
            db.UpdateConversation(room);
            db.UpsertMember(new ConversationMember { Id = "member", ConversationId = room.Id, AgentId = "agent", IsModerator = true });
            db.UpsertMember(new ConversationMember { Id = "peer", ConversationId = room.Id, AgentId = "agent", MemberHandle = "peer", SortOrder = 1 });
            db.AddPendingMessage(new QueuedMessageDto("queued", room.Id, "@peer 3 条审查意见", [], [], "2026-12-13", RecipientMemberId: "peer"));
            db = new AppDatabase(root);
            var calls = new List<string>();
            async IAsyncEnumerable<AgentStreamEvent> Reply(AgentRunRequest request)
            {
                calls.Add(request.MemberId!);
                await Task.Yield();
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "fixed");
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
            }
            var driver = new CallbackDriver(Reply);
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            using var acp = new AcpAgentDriver(approvals);
            var git = new GitWorktreeService(root);
            var orch = new GroupChatOrchestrator(db, bus, new DelegationService(db, bus, git, [driver]), git,
                new WorkspaceToolService(root), approvals, acp, [driver]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => orch.SubmitUserMessageAsync(room.Id, "wrong", recipientMemberId: "removed"));
            Assert.Empty(db.GetMessages(room.Id));
            await orch.PromoteQueuedMessageAsync(room.Id, "queued");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            Assert.Equal("peer", Assert.Single(calls));
            Assert.Empty(orch.GetQueuedMessages(room.Id));
            Assert.Empty(db.GetRunProgress(room.Id)!.Stages);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task RetryOnModeratorAutoContinuesScheduledHopsWithoutManualResume()
    {
        var root = Directory.CreateTempSubdirectory("chorus-retry-autohop-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group);
            room.GroupMode = GroupModes.Moderator;
            room.MaxAutoHops = 3;
            db.UpdateConversation(room);

            db.UpsertAgent(new AgentConfig
            {
                Id = "coder", Name = "Coder", Handle = "coder", Driver = AgentDriverType.Claude,
                Enabled = true, Installed = true
            });
            db.UpsertMember(new ConversationMember
            {
                Id = "member", ConversationId = room.Id, AgentId = "agent",
                DisplayName = "主持", MemberHandle = "lead", IsModerator = true, SortOrder = 0
            });
            db.UpsertMember(new ConversationMember
            {
                Id = "coder-member", ConversationId = room.Id, AgentId = "coder",
                DisplayName = "代码实现", MemberHandle = "coder", IsModerator = false, SortOrder = 1
            });

            var trigger = db.InsertMessage(new ChatMessage
            {
                ConversationId = room.Id, SenderType = "user", Content = "implement feature"
            });
            var failed = db.InsertMessage(new ChatMessage
            {
                ConversationId = room.Id, SenderType = "agent", SenderAgentId = "agent",
                SenderName = "主持", Status = MessageStatuses.Error, ParentMessageId = trigger.Id
            });
            db.SaveRunProgress(room.Id, new RunProgress(trigger.Id, trigger.Id, 0, "failed", [], [["member"]]));

            var calls = new List<string>();
            async IAsyncEnumerable<AgentStreamEvent> Reply(AgentRunRequest request)
            {
                calls.Add(request.MemberId ?? request.Agent.Id);
                await Task.Yield();
                if (request.MemberId == "member")
                {
                    var text = request.Prompt.Contains("最终总结交付")
                        ? "已汇总交付。\n<<<DONE>>>"
                        : "安排给 @coder 落地\n<<<NEXT: @coder>>>";
                    yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: text);
                }
                else
                {
                    yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "已完成实现");
                }
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
            }

            var driver = new CallbackDriver(Reply);
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            using var acp = new AcpAgentDriver(approvals);
            var git = new GitWorktreeService(root);
            var orch = new GroupChatOrchestrator(db, bus, new DelegationService(db, bus, git, [driver]), git,
                new WorkspaceToolService(root), approvals, acp, [driver]);

            await orch.RetryAgentMessageAsync(room.Id, failed.Id);
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));

            Assert.Equal(["member", "coder-member", "member"], calls);
            var msgs = db.GetMessages(room.Id);
            Assert.Contains(msgs, m => m.Status == MessageStatuses.Completed && m.Content.Contains("<<<NEXT: @coder>>>"));
            Assert.Contains(msgs, m => m.Status == MessageStatuses.Completed && m.SenderAgentId == "coder" && m.Content.Contains("已完成实现"));
            Assert.Contains(msgs, m => m.Status == MessageStatuses.Completed && m.Content.Contains("已汇总交付"));

            var progress = db.GetRunProgress(room.Id);
            Assert.NotNull(progress);
            Assert.Equal("done", progress.Reason);
            Assert.Empty(progress.Stages);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task ReworkCircuitBreaker_TripsAfterConfiguredReworkLoops()
    {
        var root = Directory.CreateTempSubdirectory("chorus-rework-breaker-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group);
            room.GroupMode = GroupModes.Moderator;
            room.MaxAutoHops = 20;
            db.UpdateConversation(room);
            var settings = db.GetAppSettings();
            settings.MaxReworkLoops = 1;
            db.SaveAppSettings(settings);

            db.UpsertMember(new ConversationMember { Id = "lead", ConversationId = room.Id, AgentId = "agent", RoleKey = "lead", DisplayName = "主持", MemberHandle = "lead", IsModerator = true, SortOrder = 0 });
            db.UpsertMember(new ConversationMember { Id = "coder", ConversationId = room.Id, AgentId = "agent", RoleKey = "coder", DisplayName = "实现", MemberHandle = "coder", SortOrder = 1 });
            db.UpsertMember(new ConversationMember { Id = "rev", ConversationId = room.Id, AgentId = "agent", RoleKey = "reviewer", DisplayName = "审查", MemberHandle = "reviewer", SortOrder = 2 });

            async IAsyncEnumerable<AgentStreamEvent> Reply(AgentRunRequest request)
            {
                await Task.Yield();
                string text = request.MemberId switch
                {
                    "lead" => "<<<NEXT: @coder>>>",
                    "coder" => "<<<NEXT: @reviewer>>>",
                    _ => "有问题需修改\n<<<NEXT: @coder>>>"
                };
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: text);
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
            }

            var driver = new CallbackDriver(Reply);
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            using var acp = new AcpAgentDriver(approvals);
            var git = new GitWorktreeService(root);
            var orch = new GroupChatOrchestrator(db, bus, new DelegationService(db, bus, git, [driver]), git,
                new WorkspaceToolService(root), approvals, acp, [driver]);

            await orch.HandleUserMessageAsync(room.Id, "start");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));

            var progress = db.GetRunProgress(room.Id);
            Assert.NotNull(progress);
            Assert.Equal("rework_limit", progress!.Reason);
            Assert.Equal(2, progress.ReworkCount);
            Assert.Contains("返工", progress.Detail);

            // Resuming grants a fresh rework budget without tripping immediately on wave 0
            orch.ResumeRun(room.Id, progress.TriggerId, mode: "step");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            var afterStep = db.GetRunProgress(room.Id);
            Assert.NotNull(afterStep);
            Assert.Equal("limit", afterStep!.Reason);
            Assert.Contains("单步放行", afterStep.Detail);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task StageApprovalGate_PausesBeforeStage2CodingAndContinuesAfterApproval()
    {
        var root = Directory.CreateTempSubdirectory("chorus-stage-gate-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group);
            room.GroupMode = GroupModes.Moderator;
            room.MaxAutoHops = 6;
            room.RequireStageApproval = true;
            db.UpdateConversation(room);

            db.UpsertMember(new ConversationMember { Id = "lead", ConversationId = room.Id, AgentId = "agent", RoleKey = "lead", DisplayName = "主持", MemberHandle = "lead", IsModerator = true, SortOrder = 0 });
            db.UpsertMember(new ConversationMember { Id = "arch", ConversationId = room.Id, AgentId = "agent", RoleKey = "architect", DisplayName = "架构", MemberHandle = "architect", SortOrder = 1 });
            db.UpsertMember(new ConversationMember { Id = "coder", ConversationId = room.Id, AgentId = "agent", RoleKey = "coder", DisplayName = "实现", MemberHandle = "coder", SortOrder = 2 });

            var calls = new List<string>();
            async IAsyncEnumerable<AgentStreamEvent> Reply(AgentRunRequest request)
            {
                calls.Add(request.MemberId!);
                await Task.Yield();
                string text = request.MemberId switch
                {
                    "lead" => calls.Count == 1 ? "先调研方案\n<<<NEXT: @architect>>>" : "汇总完成\n<<<DONE>>>",
                    "arch" => "方案已出\n<<<NEXT: @coder>>>",
                    _ => "编码已完成\n<<<DONE>>>"
                };
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: text);
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
            }

            var driver = new CallbackDriver(Reply);
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            using var acp = new AcpAgentDriver(approvals);
            var git = new GitWorktreeService(root);
            var orch = new GroupChatOrchestrator(db, bus, new DelegationService(db, bus, git, [driver]), git,
                new WorkspaceToolService(root), approvals, acp, [driver]);

            await orch.HandleUserMessageAsync(room.Id, "design and implement");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));

            // Architect ran (stage 1), paused right before Coder (stage 2)
            Assert.Equal(["lead", "arch"], calls);
            var gated = db.GetRunProgress(room.Id);
            Assert.NotNull(gated);
            Assert.Equal("stage_approval", gated!.Reason);
            Assert.Single(gated.Stages);
            Assert.Equal(["coder"], gated.Stages[0]);

            orch.ResumeRun(room.Id, gated.TriggerId, mode: "continue");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));

            Assert.Equal(["lead", "arch", "coder", "lead"], calls);
            var finished = db.GetRunProgress(room.Id);
            Assert.Equal("done", finished!.Reason);
            Assert.Empty(finished.Stages);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task ResumeRun_SupportsAddHopsAndSummarizeModes()
    {
        var root = Directory.CreateTempSubdirectory("chorus-resume-modes-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group);
            room.GroupMode = GroupModes.Moderator;
            room.MaxAutoHops = 1;
            db.UpdateConversation(room);

            db.UpsertMember(new ConversationMember { Id = "lead", ConversationId = room.Id, AgentId = "agent", RoleKey = "lead", DisplayName = "主持", MemberHandle = "lead", IsModerator = true, SortOrder = 0 });
            db.UpsertMember(new ConversationMember { Id = "coder", ConversationId = room.Id, AgentId = "agent", RoleKey = "coder", DisplayName = "实现", MemberHandle = "coder", SortOrder = 1 });
            db.UpsertMember(new ConversationMember { Id = "rev", ConversationId = room.Id, AgentId = "agent", RoleKey = "reviewer", DisplayName = "审查", MemberHandle = "reviewer", SortOrder = 2 });

            var capturedPrompts = new List<(string MemberId, string Prompt)>();
            async IAsyncEnumerable<AgentStreamEvent> Reply(AgentRunRequest request)
            {
                capturedPrompts.Add((request.MemberId!, request.Prompt));
                await Task.Yield();
                string text = request.MemberId switch
                {
                    "lead" => request.Prompt.Contains("跳过剩余接力步骤") || request.Prompt.Contains("最终总结交付")
                        ? "已汇总收口\n<<<DONE>>>"
                        : "<<<NEXT: @coder>>>",
                    "coder" => "<<<NEXT: @reviewer>>>",
                    _ => "继续核对\n<<<DONE>>>"
                };
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: text);
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
            }

            var driver = new CallbackDriver(Reply);
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            using var acp = new AcpAgentDriver(approvals);
            var git = new GitWorktreeService(root);
            var orch = new GroupChatOrchestrator(db, bus, new DelegationService(db, bus, git, [driver]), git,
                new WorkspaceToolService(root), approvals, acp, [driver]);

            // Start: lead (hop 0) -> coder (hop 1) -> hits limit before rev (hop 2 > 1)
            await orch.HandleUserMessageAsync(room.Id, "go");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            var limited = db.GetRunProgress(room.Id)!;
            Assert.Equal("limit", limited.Reason);
            Assert.Equal(["rev"], limited.Stages[0]);

            // Test add_hops (+3) updates DB MaxAutoHops from 1 -> 4 and runs remaining reviewer
            orch.ResumeRun(room.Id, limited.TriggerId, mode: "add_hops", extraHops: 3);
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            Assert.Equal(4, db.GetConversation(room.Id)!.MaxAutoHops);
            Assert.Equal("done", db.GetRunProgress(room.Id)!.Reason);

            // Test summarize mode on a synthetic pending progress
            var trigger = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "user", Content = "another" });
            db.SaveRunProgress(room.Id, new RunProgress(trigger.Id, trigger.Id, 2, "limit", ["lead", "coder"], [["rev"]]));
            orch.ResumeRun(room.Id, trigger.Id, mode: "summarize");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            Assert.Equal("done", db.GetRunProgress(room.Id)!.Reason);
            Assert.Contains(capturedPrompts, p => p.MemberId == "lead" && p.Prompt.Contains("跳过剩余接力步骤"));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task ModeratorAutoSummarizesAfterReviewerCompletes_EvenWhenReviewerWritesDoneAndAtHopLimit()
    {
        var root = Directory.CreateTempSubdirectory("chorus-mod-summary-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group);
            room.GroupMode = GroupModes.Moderator;
            room.MaxAutoHops = 2; // Hop 0=lead, Hop 1=coder, Hop 2=reviewer -> exempt +1 hop 3=lead summary!
            db.UpdateConversation(room);

            db.UpsertMember(new ConversationMember { Id = "lead", ConversationId = room.Id, AgentId = "agent", RoleKey = "lead", DisplayName = "主持分工", MemberHandle = "lead", IsModerator = true, SortOrder = 0 });
            db.UpsertMember(new ConversationMember { Id = "coder", ConversationId = room.Id, AgentId = "agent", RoleKey = "coder", DisplayName = "代码实现", MemberHandle = "coder", SortOrder = 1 });
            db.UpsertMember(new ConversationMember { Id = "rev", ConversationId = room.Id, AgentId = "agent", RoleKey = "reviewer", DisplayName = "代码审查", MemberHandle = "reviewer", SortOrder = 2 });

            var calls = new List<(string MemberId, int Hop, string Prompt)>();
            async IAsyncEnumerable<AgentStreamEvent> Reply(AgentRunRequest request)
            {
                var step = calls.Count;
                calls.Add((request.MemberId!, step, request.Prompt));
                await Task.Yield();
                string text = request.MemberId switch
                {
                    "lead" => request.Prompt.Contains("最终总结交付")
                        ? "已汇总改动与审查结论，交付完成。\n<<<DONE>>>"
                        : "请实现功能\n<<<NEXT: @coder>>>",
                    "coder" => "代码已完成\n<<<NEXT: @reviewer>>>",
                    _ => "代码审查通过，未发现阻塞问题。\n<<<DONE>>>"
                };
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: text);
                yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
            }

            var driver = new CallbackDriver(Reply);
            var bus = new EventBus();
            var approvals = new ApprovalService(bus);
            using var acp = new AcpAgentDriver(approvals);
            var git = new GitWorktreeService(root);
            var orch = new GroupChatOrchestrator(db, bus, new DelegationService(db, bus, git, [driver]), git,
                new WorkspaceToolService(root), approvals, acp, [driver]);

            await orch.HandleUserMessageAsync(room.Id, "实现并审查模块");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));

            Assert.Equal(["lead", "coder", "rev", "lead"], calls.Select(c => c.MemberId).ToArray());
            Assert.Contains("最终总结交付", calls[^1].Prompt);
            var msgs = db.GetMessages(room.Id).Where(m => m.SenderType == "agent").ToList();
            Assert.Equal(4, msgs.Count);
            Assert.Contains("已汇总改动与审查结论", msgs[^1].Content);
            Assert.Equal(3, msgs[^1].HopDepth);

            var progress = db.GetRunProgress(room.Id);
            Assert.NotNull(progress);
            Assert.Equal("done", progress!.Reason);
            Assert.Empty(progress.Stages);
        }
        finally { TryDelete(root); }
    }

    private sealed class CallbackDriver(Func<AgentRunRequest, IAsyncEnumerable<AgentStreamEvent>> handler) : IAgentDriver
    {
        public AgentDriverType DriverType => AgentDriverType.Claude;
        public IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request) => handler(request);
    }
}
