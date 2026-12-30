using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;
using Microsoft.Data.Sqlite;

namespace AgentCollab.Tests;

public sealed class SwitchingStorageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("chorus-switching-").FullName;

    [Fact]
    public void ChatMessagesPersistSenderMemberAndDeriveFailureKindOnRead()
    {
        var (db, member) = Seed();
        var placeholder = db.InsertMessage(new ChatMessage
        {
            ConversationId = "room",
            SenderType = "agent",
            SenderAgentId = "claude",
            SenderMemberId = member.Id,
            SenderName = "Claude Code",
            Content = "",
            Status = MessageStatuses.Streaming,
            CreatedAt = "2026-12-17T00:01:00Z"
        });

        var streaming = db.GetMessage(placeholder.Id)!;
        Assert.Equal(member.Id, streaming.SenderMemberId);
        Assert.Equal(string.Empty, streaming.FailureKind);

        const string failureText = "[错误] 429 quota exceeded";
        db.UpdateMessage(placeholder.Id, failureText, "", "[]", MessageStatuses.Error);
        var failed = db.GetMessage(placeholder.Id)!;
        Assert.Equal(member.Id, failed.SenderMemberId);
        Assert.Equal(MessageStatuses.Error, failed.Status);
        Assert.Equal(AgentFailover.Quota, AgentFailover.Classify(failureText));
        Assert.Equal(AgentFailover.Quota, failed.FailureKind);

        // Non-failure messages never surface a failure kind even when the text resembles an error.
        var completed = db.InsertMessage(new ChatMessage
        {
            ConversationId = "room",
            SenderType = "agent",
            SenderAgentId = "claude",
            SenderMemberId = member.Id,
            Content = failureText,
            Status = MessageStatuses.Completed,
            CreatedAt = "2026-12-17T00:02:00Z"
        });
        Assert.Equal(string.Empty, db.GetMessage(completed.Id)!.FailureKind);

        var list = db.GetMessages("room");
        Assert.Equal(2, list.Count);
        Assert.All(list, m => Assert.Equal(member.Id, m.SenderMemberId));

        // The fresh-context projection reads the same message projection after history truncation.
        for (var i = 0; i < 40; i++)
        {
            db.InsertMessage(new ChatMessage
            {
                ConversationId = "room",
                SenderType = "user",
                SenderMemberId = member.Id,
                Content = $"msg-{i}",
                CreatedAt = "2026-12-17T00:03:00Z"
            });
        }
        var fresh = db.GetFreshContext("room", 8);
        Assert.Equal(8, fresh.Count);
        Assert.All(fresh, m => Assert.Equal(member.Id, m.SenderMemberId));
    }

    [Fact]
    public void PinsTrackProjectRequirementsAndUnpinClearsRequirement()
    {
        var (db, _) = Seed();
        var requirement = db.InsertMessage(new ChatMessage
        {
            ConversationId = "room",
            SenderType = "user",
            Content = "Keep rounded corners at 10px",
            CreatedAt = "2026-12-17T00:01:00Z"
        });
        var note = db.InsertMessage(new ChatMessage
        {
            ConversationId = "room",
            SenderType = "user",
            Content = "Random note",
            CreatedAt = "2026-12-17T00:02:00Z"
        });

        db.SetPin("room", requirement.Id, true, requirement: true);
        db.SetPin("room", note.Id, true);

        Assert.Equal(new HashSet<long> { requirement.Id, note.Id }, db.GetPins("room"));
        Assert.Equal(new HashSet<long> { requirement.Id }, db.GetProjectRequirementIds("room"));
        Assert.Empty(db.GetProjectRequirementIds("other-room"));

        // Re-pinning an existing requirement does not silently drop its requirement flag.
        db.SetPin("room", requirement.Id, true);
        Assert.Equal(new HashSet<long> { requirement.Id }, db.GetProjectRequirementIds("room"));

        db.SetPin("room", requirement.Id, false, requirement: true);
        Assert.Empty(db.GetProjectRequirementIds("room"));
        Assert.Contains(requirement.Id, db.GetPins("room"));
        db.SetPin("room", requirement.Id, true, requirement: true);

        // Unpinning clears both the pin and the requirement flag.
        db.SetPin("room", requirement.Id, false);
        Assert.Equal(new HashSet<long> { note.Id }, db.GetPins("room"));
        Assert.Empty(db.GetProjectRequirementIds("room"));

        Assert.Throws<InvalidOperationException>(() => db.SetPin("other-room", note.Id, true, requirement: true));
    }

    [Fact]
    public void CommitAgentSwitchPersistentUpdatesBindingPreservesRoleAndSavesSessionHistory()
    {
        var (db, member) = Seed();
        var before = db.GetMember(member.Id)!;
        var after = new ConversationMember
        {
            Id = member.Id,
            ConversationId = "room",
            AgentId = "codex",
            RolePrompt = "must not overwrite role",
            IsModerator = false,
            SortOrder = 99,
            WorktreePath = "/wrong/worktree",
            RoleKey = "wrong-key",
            ModelOverride = "  gpt-5-codex  ",
            ReasoningEffortOverride = " medium ",
            DisplayName = " Codex 执行 ",
            MemberHandle = " codex ",
            ProviderSessionId = "sess-codex-new",
            LastSeenMessageId = 7
        };

        db.CommitAgentSwitch(before, after, "permanent", "quota exhausted", "handoff summary", 50, preserveSession: true);

        var reloaded = db.GetMember(member.Id)!;
        Assert.Equal("codex", reloaded.AgentId);
        Assert.Equal("gpt-5-codex", reloaded.ModelOverride);
        Assert.Equal("medium", reloaded.ReasoningEffortOverride);
        Assert.Equal("Codex 执行", reloaded.DisplayName);
        Assert.Equal("codex", reloaded.MemberHandle);
        Assert.Equal("sess-codex-new", reloaded.ProviderSessionId);
        Assert.Equal(7, reloaded.LastSeenMessageId);

        // Role, moderation, ordering and worktree identity stay with the member row.
        Assert.Equal("You are the architect", reloaded.RolePrompt);
        Assert.True(reloaded.IsModerator);
        Assert.Equal(2, reloaded.SortOrder);
        Assert.Equal("/wt/architect", reloaded.WorktreePath);
        Assert.Equal("architect", reloaded.RoleKey);
        Assert.Equal("room", reloaded.ConversationId);

        var saved = db.GetAgentSession(member.Id, "claude", "claude-sonnet-4-5");
        Assert.NotNull(saved);
        Assert.Equal("sess-claude-1", saved.Value.SessionId);
        Assert.Equal(42, saved.Value.LastSeen);
        Assert.Null(db.GetAgentSession(member.Id, "codex", "gpt-5-codex"));
        Assert.Null(db.GetAgentSession(member.Id, "claude", "claude-opus-4-1"));
        Assert.Null(db.GetAgentSession("other-member", "claude", "claude-sonnet-4-5"));

        var pending = db.GetPendingTransfer(member.Id);
        Assert.NotNull(pending);
        Assert.Equal("handoff summary", pending.Value.Summary);
        Assert.Equal(50, pending.Value.ThroughId);
        Assert.Null(db.GetPendingTransfer("other-member"));

        var entry = Assert.Single(db.GetAgentSwitchHistory("room", member.Id));
        Assert.True(entry.Id > 0);
        Assert.Equal("Claude Code", entry.FromName);
        Assert.Equal("Codex CLI", entry.ToName);
        Assert.Equal("permanent", entry.Mode);
        Assert.Equal("quota exhausted", entry.Reason);
        Assert.False(string.IsNullOrWhiteSpace(entry.CreatedAt));
        Assert.Empty(db.GetAgentSwitchHistory("other-room", member.Id));
        Assert.Empty(db.GetAgentSwitchHistory("room", "other-member"));

        // Everything survives a restart.
        var reopened = new AppDatabase(_root);
        Assert.Equal("codex", reopened.GetMember(member.Id)!.AgentId);
        Assert.Equal("sess-claude-1", reopened.GetAgentSession(member.Id, "claude", "claude-sonnet-4-5")!.Value.SessionId);
        Assert.Equal("handoff summary", reopened.GetPendingTransfer(member.Id)!.Value.Summary);
        Assert.Single(reopened.GetAgentSwitchHistory("room", member.Id));
    }

    [Fact]
    public void CommitAgentSwitchRejectsStaleBeforeAgentWithoutSideEffects()
    {
        var (db, member) = Seed();
        var staleBefore = db.GetMember(member.Id)!;
        db.CommitAgentSwitch(staleBefore, new ConversationMember
        {
            Id = member.Id,
            ConversationId = "room",
            AgentId = "codex",
            ModelOverride = "gpt-5-codex",
            ProviderSessionId = "sess-codex-1",
            LastSeenMessageId = 3
        }, "permanent", "first", "first summary", 20, preserveSession: true);

        var beforeFailure = db.GetMember(member.Id)!;
        var pendingBefore = db.GetPendingTransfer(member.Id);

        var error = Assert.Throws<InvalidOperationException>(() => db.CommitAgentSwitch(staleBefore, new ConversationMember
        {
            Id = member.Id,
            ConversationId = "room",
            AgentId = "gemini",
            ModelOverride = "gemini-3-pro",
            ProviderSessionId = "sess-gemini",
            LastSeenMessageId = 1
        }, "permanent", "stale", "stale summary", 99, preserveSession: true));
        Assert.Contains("绑定", error.Message);

        var afterFailure = db.GetMember(member.Id)!;
        Assert.Equal("codex", afterFailure.AgentId);
        Assert.Equal(beforeFailure.ProviderSessionId, afterFailure.ProviderSessionId);
        Assert.Equal(beforeFailure.LastSeenMessageId, afterFailure.LastSeenMessageId);
        Assert.Equal(beforeFailure.DisplayName, afterFailure.DisplayName);
        Assert.Equal(beforeFailure.ModelOverride, afterFailure.ModelOverride);
        Assert.Equal(pendingBefore, db.GetPendingTransfer(member.Id));
        Assert.Single(db.GetAgentSwitchHistory("room", member.Id));
        Assert.Null(db.GetAgentSession(member.Id, "gemini", "gemini-3-pro"));
        Assert.Null(db.GetAgentSession(member.Id, "codex", "gemini-3-pro"));
    }

    [Fact]
    public void CommitAgentSwitchOnceOnlyRecordsHistoryAndLeavesBindingAndPendingUntouched()
    {
        var (db, member) = Seed();
        var before = db.GetMember(member.Id)!;
        var after = new ConversationMember
        {
            Id = member.Id,
            ConversationId = "room",
            AgentId = "codex",
            ModelOverride = "gpt-5-codex",
            ReasoningEffortOverride = "high",
            DisplayName = "Temp Codex",
            MemberHandle = "temp-codex",
            ProviderSessionId = "sess-temp",
            LastSeenMessageId = 0
        };

        db.CommitAgentSwitch(before, after, "once", "try one reply", "one-off summary", 33, preserveSession: true);

        var current = db.GetMember(member.Id)!;
        Assert.Equal("claude", current.AgentId);
        Assert.Equal("claude-sonnet-4-5", current.ModelOverride);
        Assert.Equal("high", current.ReasoningEffortOverride);
        Assert.Equal("架构师", current.DisplayName);
        Assert.Equal("architect", current.MemberHandle);
        Assert.Equal("sess-claude-1", current.ProviderSessionId);
        Assert.Equal(42, current.LastSeenMessageId);

        Assert.Null(db.GetPendingTransfer(member.Id));
        Assert.Null(db.GetAgentSession(member.Id, "claude", "claude-sonnet-4-5"));
        Assert.Null(db.GetAgentSession(member.Id, "codex", "gpt-5-codex"));

        var entry = Assert.Single(db.GetAgentSwitchHistory("room", member.Id));
        Assert.Equal("once", entry.Mode);
        Assert.Equal("Claude Code", entry.FromName);
        Assert.Equal("Codex CLI", entry.ToName);
        Assert.Equal("try one reply", entry.Reason);

        // A stale one-time switch is rejected just like a persistent one.
        var staleBefore = new ConversationMember { Id = member.Id, ConversationId = "room", AgentId = "codex" };
        Assert.Throws<InvalidOperationException>(() =>
            db.CommitAgentSwitch(staleBefore, after, "once", "stale", "", 34, preserveSession: true));
        Assert.Single(db.GetAgentSwitchHistory("room", member.Id));
    }

    [Fact]
    public void SwitchingBackRestoresSavedSessionAndPreserveFalseDeletesBackup()
    {
        var (db, member) = Seed();
        var beforeClaude = db.GetMember(member.Id)!;
        db.CommitAgentSwitch(beforeClaude, new ConversationMember
        {
            Id = member.Id,
            ConversationId = "room",
            AgentId = "codex",
            ModelOverride = "gpt-5-codex",
            DisplayName = "架构师",
            MemberHandle = "architect",
            ProviderSessionId = "sess-codex-1",
            LastSeenMessageId = 60
        }, "permanent", "quota", "handoff", 60, preserveSession: true);

        var beforeCodex = db.GetMember(member.Id)!;
        var claudeSession = db.GetAgentSession(member.Id, "claude", "claude-sonnet-4-5");
        Assert.NotNull(claudeSession);

        db.CommitAgentSwitch(beforeCodex, new ConversationMember
        {
            Id = member.Id,
            ConversationId = "room",
            AgentId = "claude",
            ModelOverride = "claude-sonnet-4-5",
            ReasoningEffortOverride = "high",
            DisplayName = "架构师",
            MemberHandle = "architect",
            ProviderSessionId = claudeSession.Value.SessionId,
            LastSeenMessageId = claudeSession.Value.LastSeen
        }, "permanent", "switched back", "", 70, preserveSession: true);

        var restored = db.GetMember(member.Id)!;
        Assert.Equal("claude", restored.AgentId);
        Assert.Equal("sess-claude-1", restored.ProviderSessionId);
        Assert.Equal(42, restored.LastSeenMessageId);

        var codexSession = db.GetAgentSession(member.Id, "codex", "gpt-5-codex");
        Assert.NotNull(codexSession);
        Assert.Equal("sess-codex-1", codexSession.Value.SessionId);
        Assert.Equal(60, codexSession.Value.LastSeen);

        var pending = db.GetPendingTransfer(member.Id);
        Assert.NotNull(pending);
        Assert.Equal(string.Empty, pending.Value.Summary);
        Assert.Equal(70, pending.Value.ThroughId);

        // Preservation off drops the outgoing agent's backup but leaves other saved sessions intact.
        var beforeClaudeAgain = db.GetMember(member.Id)!;
        db.CommitAgentSwitch(beforeClaudeAgain, new ConversationMember
        {
            Id = member.Id,
            ConversationId = "room",
            AgentId = "gemini",
            ModelOverride = "gemini-3-pro",
            ProviderSessionId = "sess-gemini-1",
            LastSeenMessageId = 80
        }, "permanent", "switch", "again", 80, preserveSession: false);

        Assert.Null(db.GetAgentSession(member.Id, "claude", "claude-sonnet-4-5"));
        Assert.NotNull(db.GetAgentSession(member.Id, "codex", "gpt-5-codex"));
        Assert.Equal("gemini", db.GetMember(member.Id)!.AgentId);
    }

    [Fact]
    public void SwitchingNeverRestoresAClearedSessionFromAnOldMemberCopy()
    {
        var (db, member) = Seed();
        var before = db.GetMember(member.Id)!;
        db.UpdateMemberRuntime(member.Id, clearSession: true, lastSeenMessageId: 0);
        var next = new ConversationMember { Id = member.Id, AgentId = "codex" };
        db.CommitAgentSwitch(before, next, "permanent", "", "", 45, preserveSession: true);
        Assert.Null(db.GetAgentSession(member.Id, "claude", before.ModelOverride));
    }

    [Theory]
    [InlineData("permanent")]
    [InlineData("once")]
    public void SwitchingRejectsChangedModelOnSameAgent(string mode)
    {
        var (db, member) = Seed();
        var before = db.GetMember(member.Id)!;
        db.UpdateMemberRuntime(member.Id, modelOverride: "updated-model", clearSession: true);
        var after = new ConversationMember { Id = member.Id, AgentId = "codex" };
        Assert.Throws<InvalidOperationException>(() =>
            db.CommitAgentSwitch(before, after, mode, "", "stale", 45, preserveSession: true));
        Assert.Equal("updated-model", db.GetMember(member.Id)!.ModelOverride);
        Assert.Empty(db.GetAgentSwitchHistory("room", member.Id));
        Assert.Null(db.GetPendingTransfer(member.Id));
        Assert.Null(db.GetAgentSession(member.Id, "claude", "updated-model"));
    }

    [Fact]
    public void SwitchHistoryWriteFailureRollsBackMemberSessionAndHandoff()
    {
        var (db, member) = Seed();
        using var conn = new SqliteConnection($"Data Source={db.DbPath};Pooling=false");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TRIGGER reject_history BEFORE INSERT ON agent_switch_history
            BEGIN SELECT RAISE(ABORT,'history unavailable'); END;
            """;
        cmd.ExecuteNonQuery();
        var before = db.GetMember(member.Id)!;
        var after = new ConversationMember { Id = member.Id, AgentId = "codex" };
        void Switch() => db.CommitAgentSwitch(before, after, "permanent", "", "handoff", 45, true);
        Assert.Contains("history unavailable", Assert.Throws<SqliteException>(Switch).Message);
        var current = db.GetMember(member.Id)!;
        Assert.Equal((before.AgentId, before.ProviderSessionId), (current.AgentId, current.ProviderSessionId));
        Assert.Null(db.GetPendingTransfer(member.Id));
        Assert.Null(db.GetAgentSession(member.Id, before.AgentId, before.ModelOverride));
        cmd.CommandText = "DROP TRIGGER reject_history";
        cmd.ExecuteNonQuery();
        Switch();
        Assert.Single(db.GetAgentSwitchHistory("room", member.Id));
        Assert.Equal("handoff", db.GetPendingTransfer(member.Id)!.Value.Summary);
    }

    [Fact]
    public void CommitAgentSwitchBacksUpLatestPersistedSessionProgress()
    {
        var (db, member) = Seed();
        var staleBefore = db.GetMember(member.Id)!;
        db.UpdateMemberRuntime(member.Id, providerSessionId: "sess-claude-2", lastSeenMessageId: 77);

        db.CommitAgentSwitch(staleBefore, new ConversationMember
        {
            Id = member.Id,
            ConversationId = "room",
            AgentId = "codex",
            ModelOverride = "gpt-5-codex",
            ProviderSessionId = "sess-codex-1",
            LastSeenMessageId = 78
        }, "permanent", "continue", "summary", 78, preserveSession: true);

        var saved = db.GetAgentSession(member.Id, "claude", "claude-sonnet-4-5");
        Assert.NotNull(saved);
        Assert.Equal("sess-claude-2", saved.Value.SessionId);
        Assert.Equal(77, saved.Value.LastSeen);
    }

    [Fact]
    public void PendingTransferKeepsLatestPersistentSwitchAndCompletesIndependently()
    {
        var (db, member) = Seed();
        var before1 = db.GetMember(member.Id)!;
        db.CommitAgentSwitch(before1, new ConversationMember
        {
            Id = member.Id,
            ConversationId = "room",
            AgentId = "codex",
            ModelOverride = "gpt-5-codex",
            ProviderSessionId = "sess-codex-1",
            LastSeenMessageId = 1
        }, "permanent", "first", "first summary", 10, preserveSession: true);

        // A one-time switch must neither replace nor clear an existing persistent handoff.
        var beforeOnce = db.GetMember(member.Id)!;
        db.CommitAgentSwitch(beforeOnce, new ConversationMember
        {
            Id = member.Id,
            ConversationId = "room",
            AgentId = "gemini",
            ModelOverride = "gemini-3-pro"
        }, "once", "peek", "once summary", 15, preserveSession: true);

        var pending = db.GetPendingTransfer(member.Id);
        Assert.NotNull(pending);
        Assert.Equal("first summary", pending.Value.Summary);
        Assert.Equal(10, pending.Value.ThroughId);
        Assert.Equal("codex", db.GetMember(member.Id)!.AgentId);

        // The next persistent switch replaces the pending transfer; an empty summary is still pending.
        var before2 = db.GetMember(member.Id)!;
        db.CommitAgentSwitch(before2, new ConversationMember
        {
            Id = member.Id,
            ConversationId = "room",
            AgentId = "gemini",
            ModelOverride = "gemini-3-pro",
            ProviderSessionId = "",
            LastSeenMessageId = 0
        }, "permanent", "second", "", 25, preserveSession: true);

        var pending2 = db.GetPendingTransfer(member.Id);
        Assert.NotNull(pending2);
        Assert.Equal(string.Empty, pending2.Value.Summary);
        Assert.Equal(25, pending2.Value.ThroughId);

        var historyCount = db.GetAgentSwitchHistory("room", member.Id).Count;
        var savedCodex = db.GetAgentSession(member.Id, "codex", "gpt-5-codex");
        Assert.NotNull(savedCodex);

        db.CompleteTransfer(member.Id);
        Assert.Null(db.GetPendingTransfer(member.Id));
        Assert.Equal(historyCount, db.GetAgentSwitchHistory("room", member.Id).Count);
        Assert.Equal(savedCodex, db.GetAgentSession(member.Id, "codex", "gpt-5-codex"));
        Assert.Equal("gemini", db.GetMember(member.Id)!.AgentId);

        // Completing an absent transfer is a harmless no-op.
        db.CompleteTransfer(member.Id);
        db.CompleteTransfer("missing-member");
    }

    [Fact]
    public void ClearAgentSessionsClearsPointersAndPendingPerRoomOrMemberButKeepsHistory()
    {
        var db = new AppDatabase(_root);
        db.UpsertAgent(Agent("claude", "Claude Code"));
        db.UpsertAgent(Agent("codex", "Codex CLI"));
        db.InsertConversation(Room("room-a"));
        db.InsertConversation(Room("room-b"));

        db.UpsertMember(new ConversationMember
        {
            Id = "mem-1", ConversationId = "room-a", AgentId = "claude",
            ModelOverride = "m-claude", ProviderSessionId = "sess-a1", LastSeenMessageId = 5
        });
        db.UpsertMember(new ConversationMember
        {
            Id = "mem-2", ConversationId = "room-a", AgentId = "claude",
            ModelOverride = "m-claude", ProviderSessionId = "sess-a2", LastSeenMessageId = 6
        });
        db.UpsertMember(new ConversationMember
        {
            Id = "mem-3", ConversationId = "room-b", AgentId = "claude",
            ModelOverride = "m-claude", ProviderSessionId = "sess-b1", LastSeenMessageId = 7
        });

        foreach (var (memberId, room) in new[] { ("mem-1", "room-a"), ("mem-2", "room-a"), ("mem-3", "room-b") })
        {
            var before = db.GetMember(memberId)!;
            db.CommitAgentSwitch(before, new ConversationMember
            {
                Id = memberId, ConversationId = room, AgentId = "codex", ModelOverride = "m-codex"
            }, "permanent", "reset test", $"summary-{memberId}", 20, preserveSession: true);
        }

        Assert.NotNull(db.GetAgentSession("mem-1", "claude", "m-claude"));
        Assert.NotNull(db.GetPendingTransfer("mem-1"));
        Assert.NotNull(db.GetAgentSession("mem-2", "claude", "m-claude"));
        Assert.NotNull(db.GetPendingTransfer("mem-2"));
        Assert.NotNull(db.GetAgentSession("mem-3", "claude", "m-claude"));
        Assert.NotNull(db.GetPendingTransfer("mem-3"));

        db.ClearAgentSessions("room-a", "mem-1");
        Assert.Null(db.GetAgentSession("mem-1", "claude", "m-claude"));
        Assert.Null(db.GetPendingTransfer("mem-1"));
        Assert.Single(db.GetAgentSwitchHistory("room-a", "mem-1"));
        Assert.NotNull(db.GetAgentSession("mem-2", "claude", "m-claude"));
        Assert.NotNull(db.GetPendingTransfer("mem-2"));
        Assert.NotNull(db.GetAgentSession("mem-3", "claude", "m-claude"));
        Assert.NotNull(db.GetPendingTransfer("mem-3"));

        db.ClearAgentSessions("room-a");
        Assert.Null(db.GetAgentSession("mem-2", "claude", "m-claude"));
        Assert.Null(db.GetPendingTransfer("mem-2"));
        Assert.Single(db.GetAgentSwitchHistory("room-a", "mem-2"));
        Assert.NotNull(db.GetAgentSession("mem-3", "claude", "m-claude"));
        Assert.NotNull(db.GetPendingTransfer("mem-3"));
        Assert.Single(db.GetAgentSwitchHistory("room-b", "mem-3"));

        // A member id from another room cannot clear that member's state through this room.
        db.ClearAgentSessions("room-a", "mem-3");
        Assert.NotNull(db.GetAgentSession("mem-3", "claude", "m-claude"));
        Assert.NotNull(db.GetPendingTransfer("mem-3"));
    }

    [Fact]
    public void SwitchHistoryReturnsNewestFiftyEntriesForRoomAndMember()
    {
        var (db, member) = Seed();
        var before = db.GetMember(member.Id)!;
        var after = new ConversationMember
        {
            Id = member.Id,
            ConversationId = "room",
            AgentId = "codex",
            ModelOverride = "gpt-5-codex"
        };
        for (var i = 0; i < 55; i++)
        {
            db.CommitAgentSwitch(before, after, "once", $"reason-{i}", "", i, preserveSession: true);
        }

        var history = db.GetAgentSwitchHistory("room", member.Id);
        Assert.Equal(50, history.Count);
        Assert.Equal("reason-54", history[0].Reason);
        Assert.Equal("reason-5", history[^1].Reason);
        Assert.All(history.Zip(history.Skip(1), (a, b) => (a, b)), pair =>
        {
            Assert.True(pair.a.Id > pair.b.Id);
            Assert.True(string.CompareOrdinal(pair.a.CreatedAt, pair.b.CreatedAt) >= 0);
        });
        Assert.All(history, entry =>
        {
            Assert.Equal("Claude Code", entry.FromName);
            Assert.Equal("Codex CLI", entry.ToName);
            Assert.Equal("once", entry.Mode);
        });
    }

    [Fact]
    public void DeletingMemberCascadesSwitchingStateWhileOtherMembersRemain()
    {
        var (db, member) = Seed();
        db.UpsertMember(new ConversationMember
        {
            Id = "mem-keep", ConversationId = "room", AgentId = "claude",
            ModelOverride = "m-claude", ProviderSessionId = "sess-keep", LastSeenMessageId = 2
        });
        var before = db.GetMember(member.Id)!;
        db.CommitAgentSwitch(before, new ConversationMember
        {
            Id = member.Id, ConversationId = "room", AgentId = "codex", ModelOverride = "gpt-5-codex"
        }, "permanent", "r", "s", 12, preserveSession: true);

        var keepBefore = db.GetMember("mem-keep")!;
        db.CommitAgentSwitch(keepBefore, new ConversationMember
        {
            Id = "mem-keep", ConversationId = "room", AgentId = "codex", ModelOverride = "gpt-5-codex"
        }, "permanent", "r2", "s2", 13, preserveSession: true);

        Assert.True(db.DeleteMember("room", member.Id));
        Assert.Null(db.GetAgentSession(member.Id, "claude", "claude-sonnet-4-5"));
        Assert.Null(db.GetPendingTransfer(member.Id));
        Assert.Empty(db.GetAgentSwitchHistory("room", member.Id));

        Assert.NotNull(db.GetAgentSession("mem-keep", "claude", "m-claude"));
        Assert.NotNull(db.GetPendingTransfer("mem-keep"));
        Assert.Single(db.GetAgentSwitchHistory("room", "mem-keep"));
    }

    [Fact]
    public void LegacyDatabaseGainsSwitchingTablesAndMessageMemberColumn()
    {
        var legacyRoot = Path.Combine(_root, "legacy");
        Directory.CreateDirectory(legacyRoot);
        var dbPath = Path.Combine(legacyRoot, "agent-collab.db");
        using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=false"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE agents (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, handle TEXT NOT NULL, driver TEXT NOT NULL,
                    command_path TEXT NOT NULL DEFAULT '', command_args_json TEXT NOT NULL DEFAULT '[]',
                    default_model TEXT NOT NULL DEFAULT '', permission_mode TEXT NOT NULL DEFAULT 'default',
                    color TEXT NOT NULL DEFAULT '#60A5FA', enabled INTEGER NOT NULL DEFAULT 1,
                    installed INTEGER NOT NULL DEFAULT 0, version TEXT NOT NULL DEFAULT '',
                    status_message TEXT NOT NULL DEFAULT '', is_custom INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE conversations (
                    id TEXT PRIMARY KEY, title TEXT NOT NULL, kind TEXT NOT NULL,
                    group_mode TEXT NOT NULL DEFAULT 'mention', max_auto_hops INTEGER NOT NULL DEFAULT 3,
                    workspace_path TEXT NOT NULL DEFAULT '', worktree_path TEXT NOT NULL DEFAULT '',
                    branch_name TEXT NOT NULL DEFAULT '', created_at TEXT NOT NULL, updated_at TEXT NOT NULL
                );
                CREATE TABLE conversation_members (
                    id TEXT PRIMARY KEY,
                    conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                    agent_id TEXT NOT NULL REFERENCES agents(id) ON DELETE CASCADE,
                    role_prompt TEXT NOT NULL DEFAULT '', is_moderator INTEGER NOT NULL DEFAULT 0,
                    sort_order INTEGER NOT NULL DEFAULT 0, provider_session_id TEXT NOT NULL DEFAULT '',
                    last_seen_message_id INTEGER NOT NULL DEFAULT 0, worktree_path TEXT NOT NULL DEFAULT '',
                    model_override TEXT NOT NULL DEFAULT '', reasoning_effort_override TEXT NOT NULL DEFAULT '',
                    display_name TEXT NOT NULL DEFAULT '', member_handle TEXT NOT NULL DEFAULT '',
                    role_key TEXT NOT NULL DEFAULT ''
                );
                CREATE TABLE messages (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                    sender_type TEXT NOT NULL, sender_agent_id TEXT NOT NULL DEFAULT '',
                    sender_name TEXT NOT NULL DEFAULT '', sender_color TEXT NOT NULL DEFAULT '#3B82F6',
                    content TEXT NOT NULL DEFAULT '', thinking TEXT NOT NULL DEFAULT '',
                    tool_calls_json TEXT NOT NULL DEFAULT '[]', status TEXT NOT NULL DEFAULT 'completed',
                    hop_depth INTEGER NOT NULL DEFAULT 0, parent_message_id INTEGER NULL,
                    created_at TEXT NOT NULL,
                    attachments_json TEXT NOT NULL DEFAULT '[]', duration_ms INTEGER NOT NULL DEFAULT 0,
                    input_tokens INTEGER NOT NULL DEFAULT 0, output_tokens INTEGER NOT NULL DEFAULT 0,
                    cost_usd REAL NOT NULL DEFAULT 0, model_used TEXT NOT NULL DEFAULT ''
                );
                CREATE TABLE context_pins (
                    message_id INTEGER PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE
                );
                CREATE TABLE app_settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO agents(id,name,handle,driver,is_custom) VALUES ('claude','Claude Code','claude','Claude',1);
                INSERT INTO conversations(id,title,kind,created_at,updated_at)
                    VALUES ('room','Legacy','direct','2026-01-01T00:00:00Z','2026-01-01T00:00:00Z');
                INSERT INTO conversation_members(id,conversation_id,agent_id,provider_session_id,last_seen_message_id)
                    VALUES ('mem-legacy','room','claude','sess-legacy',9);
                INSERT INTO messages(conversation_id,sender_type,sender_agent_id,sender_name,content,status,created_at)
                    VALUES ('room','agent','claude','Claude Code','old message','completed','2026-01-01T00:00:01Z');
                INSERT INTO context_pins(message_id) VALUES (1);
                """;
            command.ExecuteNonQuery();
        }

        var db = new AppDatabase(legacyRoot);
        var oldMessage = db.GetMessage(1)!;
        Assert.Equal("old message", oldMessage.Content);
        Assert.Equal(string.Empty, oldMessage.SenderMemberId);
        Assert.Equal(string.Empty, oldMessage.FailureKind);
        Assert.Equal(new HashSet<long> { 1 }, db.GetPins("room"));
        Assert.Empty(db.GetProjectRequirementIds("room"));

        db.SetPin("room", 1, true, requirement: true);
        Assert.Equal(new HashSet<long> { 1 }, db.GetProjectRequirementIds("room"));
        db.SetPin("room", 1, false);
        Assert.Empty(db.GetPins("room"));
        Assert.Empty(db.GetProjectRequirementIds("room"));

        var inserted = db.InsertMessage(new ChatMessage
        {
            ConversationId = "room", SenderType = "agent", SenderAgentId = "claude",
            SenderMemberId = "mem-legacy", Content = "new message", CreatedAt = "2026-01-01T00:00:02Z"
        });
        Assert.Equal("mem-legacy", db.GetMessage(inserted.Id)!.SenderMemberId);

        db.UpsertAgent(Agent("codex", "Codex CLI"));
        var before = db.GetMember("mem-legacy")!;
        db.CommitAgentSwitch(before, new ConversationMember
        {
            Id = "mem-legacy", ConversationId = "room", AgentId = "codex", ModelOverride = "gpt-5-codex"
        }, "permanent", "migrated", "summary", 2, preserveSession: true);
        Assert.Equal("codex", db.GetMember("mem-legacy")!.AgentId);
        Assert.Equal("sess-legacy", db.GetAgentSession("mem-legacy", "claude", "")!.Value.SessionId);
        Assert.Single(db.GetAgentSwitchHistory("room", "mem-legacy"));
    }

    private (AppDatabase Db, ConversationMember Member) Seed()
    {
        var db = new AppDatabase(_root);
        db.UpsertAgent(Agent("claude", "Claude Code"));
        db.UpsertAgent(Agent("codex", "Codex CLI"));
        db.UpsertAgent(Agent("gemini", "Gemini CLI"));
        db.InsertConversation(Room("room"));
        var member = db.UpsertMember(new ConversationMember
        {
            Id = "mem-1",
            ConversationId = "room",
            AgentId = "claude",
            RolePrompt = "You are the architect",
            IsModerator = true,
            SortOrder = 2,
            WorktreePath = "/wt/architect",
            RoleKey = "architect",
            ModelOverride = "claude-sonnet-4-5",
            ReasoningEffortOverride = "high",
            DisplayName = "架构师",
            MemberHandle = "architect",
            ProviderSessionId = "sess-claude-1",
            LastSeenMessageId = 42
        });
        return (db, member);
    }

    private static AgentConfig Agent(string id, string name) => new()
    {
        Id = id,
        Name = name,
        Handle = id,
        IsCustom = true,
        Installed = true,
        Enabled = true
    };

    private static Conversation Room(string id) => new()
    {
        Id = id,
        Title = id,
        Kind = ConversationKinds.Direct,
        WorkspacePath = Path.GetTempPath(),
        CreatedAt = "2026-12-17T00:00:00Z",
        UpdatedAt = "2026-12-17T00:00:00Z"
    };

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
