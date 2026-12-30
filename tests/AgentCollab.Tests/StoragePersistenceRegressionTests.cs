using System.Text;
using AgentCollab.Server.Models;
using AgentCollab.Server.Storage;
using Microsoft.Data.Sqlite;

namespace AgentCollab.Tests;

public sealed class StoragePersistenceRegressionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("chorus-storage-regression-").FullName;

    [Fact]
    public void ReopeningLegacyOrphansFinishesInterruptedRowsWithoutCountingThem()
    {
        var db = new AppDatabase(_root);
        ExecuteSql(db, """
            PRAGMA foreign_keys=OFF;
            DROP TRIGGER totals_insert;
            INSERT INTO messages(conversation_id,sender_type,status,created_at)
            VALUES('removed','agent','streaming','2026-01-01'),('removed','agent','completed','2026-01-01');
            """);
        var reopened = new AppDatabase(_root);
        Assert.All(reopened.GetMessages("removed"), m => Assert.NotEqual(MessageStatuses.Streaming, m.Status));
        Assert.Equal(0, reopened.GetUsageStats().TotalTurns);
    }

    [Fact]
    public void DamagedQueuedItemsStayRemovableAndCannotReplaceAnotherRoomsDraft()
    {
        var db = new AppDatabase(_root);
        db.InsertConversation(Conversation("one", _root));
        db.InsertConversation(Conversation("two", _root));
        db.AddPendingMessage(new("ok", "one", "ready", [], [], ""));
        db.AddPendingMessage(new("elsewhere", "two", "other room", [], [], ""));
        ExecuteSql(db, """
            INSERT INTO pending_messages(id,room,payload) VALUES('corrupt','one','{');
            INSERT INTO pending_messages(id,room,payload) SELECT 'copied','one',payload FROM pending_messages WHERE room='two';
            INSERT INTO pending_messages(room,payload) VALUES('one','{}');
            INSERT INTO pending_messages(id,room,payload) VALUES('legacy','one','{"Id":"legacy","ConversationId":"one","Content":"legacy text","CreatedAt":"2025-01-01"}');
            """);
        db = new AppDatabase(_root);
        var queued = db.ReadRoom("one", [], false)!.QueuedMessages!;
        Assert.Equal(["ok", "legacy"], queued.Where(q => !q.Unreadable).Select(q => q.Id));
        Assert.Equal(3, queued.Count(q => q.Unreadable));
        Assert.DoesNotContain(queued, q => q.Content == "other room");
        foreach (var id in queued.Where(q => q.Unreadable).Select(q => q.Id))
        {
            Assert.Null(db.TakePendingMessage("one", id));
            Assert.Equal(id, db.TakePendingMessage("one", id, discard: true)?.Id);
        }
        Assert.Equal("ready", db.TakePendingMessage("one", "ok")?.Content);
        Assert.Equal("legacy text", db.TakePendingMessage("one", "legacy")?.Content);
        Assert.Equal("other room", Assert.Single(db.GetPendingMessages("two")).Content);
    }

    [Fact]
    public void UnreadableLegacyProgressDoesNotBlockStartupOrHideMessages()
    {
        var db = new AppDatabase(_root);
        db.InsertConversation(Conversation("one", _root));
        var item = db.InsertMessage(new ChatMessage { ConversationId = "one", Content = "keep" });
        ExecuteSql(db, $"INSERT INTO run_progress(room,trigger_id,payload) VALUES('one',{item.Id},'{{broken')");
        var reopened = new AppDatabase(_root);
        Assert.Null(reopened.GetRunProgress("one"));
        Assert.Equal("keep", Assert.Single(reopened.ReadRoom("one", [], false)!.Messages).Content);
        Assert.Single(reopened.InboxActivity());
    }

    [Fact]
    public void MetadataRefreshDoesNotEvictUnchangedUsageOrHistory()
    {
        var db = new AppDatabase(_root);
        db.InsertConversation(Conversation("one", _root));
        var agent = new AgentConfig { Id = "writer", Name = "Writer", Handle = "writer" };
        db.UpsertAgent(agent);
        var turn = db.InsertMessage(new ChatMessage { ConversationId = "one", SenderType = "agent",
            SenderAgentId = agent.Id, SenderName = agent.Name, Content = "before", InputTokens = 12 });
        var first = Assert.Single(db.UsageBreakdown("agent", null));
        agent.Installed = true;
        db.UpsertAgent(agent);
        ExecuteSql(db, "UPDATE conversations SET title=title; UPDATE messages SET content='edited'");
        Assert.Same(first, Assert.Single(db.UsageBreakdown("agent", null)));
        var version = Scalar(db, "SELECT CAST(version AS TEXT) FROM history_revisions WHERE bucket=0");
        db.RecordUsage(turn, agent, 21, false, false, null);
        ExecuteSql(db, "UPDATE messages SET input_tokens=44");
        Assert.Equal(version, Scalar(db, "SELECT CAST(version AS TEXT) FROM history_revisions WHERE bucket=0"));
        var row = System.Text.Json.JsonSerializer.SerializeToElement(Assert.Single(db.UsageBreakdown("agent", null)));
        Assert.Equal(44, row.GetProperty("input").GetInt32());
        Assert.Equal(21, row.GetProperty("firstMs").GetInt32());
    }

    [Fact]
    public void UsageReportsFollowExternalWritesAndKeepCachedResultsPrivate()
    {
        var db = new AppDatabase(_root);
        db.InsertConversation(Conversation("one", _root));
        var other = new AppDatabase(_root);
        var turn = db.InsertMessage(new ChatMessage { ConversationId = "one", SenderType = "agent",
            SenderAgentId = "agent", SenderName = "before", OutputTokens = 80 });
        System.Text.Json.JsonElement Row(string group) =>
            System.Text.Json.JsonSerializer.SerializeToElement(Assert.Single(db.UsageBreakdown(group, null)));

        Assert.Equal("before", Row("agent").GetProperty("name").GetString());
        db.UsageBreakdown("agent", null).Clear();
        Assert.Equal(80, Row("agent").GetProperty("output").GetInt32());
        var agent = new AgentConfig { Id = "agent", Name = "renamed", Handle = "writer" };
        other.UpsertAgent(agent);
        Assert.Equal("renamed", Row("agent").GetProperty("name").GetString());
        other.RecordUsage(turn, agent, 55, false, true, null);
        Assert.Equal(55, Row("agent").GetProperty("firstMs").GetDouble());
        other.RecordUsage(turn, agent, 12, false, true, null);
        Assert.Equal(12, Row("agent").GetProperty("firstMs").GetDouble());
        Assert.Equal(_root, Row("project").GetProperty("name").GetString());
        ExecuteSql(other, "UPDATE conversations SET workspace_path='changed' WHERE id='one'");
        Assert.Equal("changed", Row("project").GetProperty("name").GetString());
        Assert.Equal("默认模型", Row("model").GetProperty("name").GetString());
        ExecuteSql(other, "UPDATE messages SET model_used='new model' WHERE conversation_id='one'");
        Assert.Equal("new model", Row("model").GetProperty("name").GetString());
        other.DeleteMessage(turn.Id);
        Assert.Empty(db.UsageBreakdown("agent", null));
    }

    [Fact]
    public void ReportsMergeRecentAndOlderTurnsWithoutAveragingAverages()
    {
        var db = new AppDatabase(_root);
        db.InsertConversation(Conversation("one", _root));
        var other = new AppDatabase(_root);
        var agent = new AgentConfig { Id = "agent", Name = "Agent" };
        ExecuteSql(db, """
            INSERT INTO messages(id,conversation_id,sender_type,sender_name,created_at,status,output_tokens)
            VALUES(1,'one','agent','Agent','','completed',1),(5,'one','agent','Agent','','error',2),
                  (128,'one','agent','Agent','','completed',3),(129,'one','agent','Agent','','completed',4);
            """);
        void Check(int turns, int output, int average, int missing)
        {
            foreach (var group in new[] { "project", "team", "model" })
            {
                var row = System.Text.Json.JsonSerializer.SerializeToElement(Assert.Single(db.UsageBreakdown(group, null)));
                Assert.Equal(turns, row.GetProperty("turns").GetInt32());
                Assert.Equal(output, row.GetProperty("output").GetInt32());
                Assert.Equal(average, row.GetProperty("firstMs").GetDouble(), 6);
                Assert.Equal(missing, row.GetProperty("estimated").GetInt32());
                Assert.Equal(1, row.GetProperty("failures").GetInt32());
            }
        }
        void Record(int id, int delay) => other.RecordUsage(other.GetMessage(id)!, agent, delay, false, false, null);
        Record(1, 10);
        Record(5, 20);
        Check(4, 10, 15, 2);
        Record(128, 60);
        Check(4, 10, 30, 1);
        Record(1, 40);
        Check(4, 10, 40, 1);
        other.DeleteMessage(129);
        Check(3, 6, 40, 0);
        other.DeleteMessage(128);
        Check(2, 3, 30, 0);
    }

    [Fact]
    public void AgentTotalsFollowFinalizationCorrectionsAndHistoryChangesAcrossReopens()
    {
        var db = new AppDatabase(_root);
        foreach (var room in new[] { "one", "two" }) db.InsertConversation(Conversation(room, _root));
        ChatMessage Add(string room, string status) => db.InsertMessage(new ChatMessage
        {
            ConversationId = room, SenderType = "agent", SenderAgentId = "a", SenderName = "Agent",
            Status = status, DurationMs = 10, InputTokens = 50, OutputTokens = 20, CostUsd = 0.125
        });
        var first = Add("one", MessageStatuses.Completed);
        var second = Add("one", MessageStatuses.Streaming);
        Add("two", MessageStatuses.Error);
        Assert.Equal(2, db.GetUsageStats().TotalTurns);
        db.UpdateMessage(second.Id, "answer", "", "[]", MessageStatuses.Completed, 25, 30, 40, 0.5);
        db.UpdateMessage(second.Id, "corrected", "", "[]", MessageStatuses.Completed, 30, 32, 45, 0.25);
        var stats = db.GetUsageStats("one");
        Assert.Equal((2, 40L, 82L, 65L, 0.375),
            (stats.TotalTurns, stats.TotalDurationMs, stats.TotalInputTokens, stats.TotalOutputTokens, stats.TotalCostUsd));
        Assert.Equal(3, Assert.Single(db.GetUsageStats().ByAgent).Turns);

        // Simulate the last release, which only stored individual messages.
        ExecuteSql(db, """
            DROP TRIGGER totals_insert;
            DROP TRIGGER totals_update;
            DROP TRIGGER totals_delete;
            DROP TABLE agent_totals;
            """);
        db = new AppDatabase(_root);
        Assert.Equal(3, db.GetUsageStats().TotalTurns);
        ExecuteSql(db, "DROP TRIGGER totals_update");
        db.UpdateMessage(second.Id, "reopened", "", "[]", MessageStatuses.Completed, costUsd: 1);
        db = new AppDatabase(_root);
        Assert.Equal(1.125, db.GetUsageStats("one").TotalCostUsd);
        db.UpdateMessage(second.Id, "final", "", "[]", MessageStatuses.Streaming);
        Assert.Equal(2, db.GetUsageStats().TotalTurns);
        // Startup closes an interrupted turn, which must count exactly once.
        Assert.Equal(3, new AppDatabase(_root).GetUsageStats().TotalTurns);
        ExecuteSql(db, "DROP TABLE agent_totals");
        Assert.Equal(3, new AppDatabase(_root).GetUsageStats().TotalTurns);
        ExecuteSql(db, """
            DROP TRIGGER totals_delete;
            CREATE TRIGGER totals_delete AFTER DELETE ON messages BEGIN SELECT 1; END;
            """);
        db = new AppDatabase(_root);
        db.DeleteMessagesAfter("one", first.Id);
        Assert.Equal(1, db.GetUsageStats("one").TotalTurns);
        Assert.Equal(0.125, db.GetUsageStats("one").TotalCostUsd);
        db.DeleteConversation("two");
        Assert.Equal(1, db.GetUsageStats().TotalTurns);
        db.DeleteMessage(first.Id);
        Assert.Empty(db.GetUsageStats().ByAgent);
    }

    [Fact]
    public void MessagePagesRoundTripTextWithEmbeddedNullsAndSupplementaryCharacters()
    {
        var db = new AppDatabase(_root);
        db.InsertConversation(Conversation("one", _root));
        const string text = "首段\0🌙 second";
        db.InsertMessage(new ChatMessage { ConversationId = "one", Content = text, Thinking = text });
        var read = Assert.Single(db.GetMessagePage("one").Messages);
        Assert.Equal(text, read.Content);
        Assert.Equal(text, read.Thinking);
        Assert.Equal(read.Id, Assert.Single(db.SearchMessagesGlobal("SECOND")).MessageId);
        Assert.Equal(read.Id, Assert.Single(db.SearchMessagesGlobal("🌙")).MessageId);
    }

    [Fact]
    public void TranslationEvictionAndInsertCommitTogether()
    {
        var db = new AppDatabase(_root);
        ExecuteSql(db, """
            WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<4000)
            INSERT INTO thinking_translations SELECT 'old-'||i, 'value', '2000-01-01' FROM seq;
            CREATE TRIGGER reject_eviction BEFORE DELETE ON thinking_translations
            BEGIN SELECT RAISE(ABORT, 'eviction failed'); END;
            """);
        Assert.Throws<SqliteException>(() => db.SaveCachedTranslation("new", "translation"));
        Assert.Null(db.GetCachedTranslation("new"));
        ExecuteSql(db, "DROP TRIGGER reject_eviction");
        db.SaveCachedTranslation("new", "translation");
        Assert.Equal("translation", db.GetCachedTranslation("new"));
        Assert.Null(db.GetCachedTranslation("old-1"));
        Assert.Equal("value", db.GetCachedTranslation("old-2"));
    }

    [Fact]
    public void ConversationWithMembersAndRecentWorkspaceCommitOrRollBackTogether()
    {
        var db = new AppDatabase(_root);
        db.UpsertAgent(CustomAgent("agent"));
        db.SaveAppSettings(new AppSettings { RecentWorkspaces = ["old-workspace"] });
        var committed = Conversation("committed", "committed-workspace");
        db.InsertConversationWithMembers(committed, [Member("member", committed.Id, "agent")]);

        Assert.NotNull(db.GetConversation(committed.Id));
        Assert.Single(db.GetMembers(committed.Id));
        Assert.Equal("committed-workspace", db.GetAppSettings().RecentWorkspaces[0]);

        ExecuteSql(db, """
            CREATE TRIGGER fail_room_settings
            BEFORE UPDATE OF value ON app_settings
            WHEN NEW.key = 'app_settings'
            BEGIN SELECT RAISE(ABORT, 'forced settings failure'); END;
            """);
        var blocked = Conversation("blocked", "blocked-workspace");
        Assert.Throws<SqliteException>(() => db.InsertConversationWithMembers(blocked,
            [Member("blocked-member", blocked.Id, "agent")]));

        Assert.Null(db.GetConversation(blocked.Id));
        Assert.Empty(db.GetMembers(blocked.Id));
        Assert.DoesNotContain("blocked-workspace", db.GetAppSettings().RecentWorkspaces);
    }

    [Fact]
    public void DeleteMemberRefusesTheLastRoleWithoutHidingAbsentMembers()
    {
        var db = new AppDatabase(_root);
        db.UpsertAgent(CustomAgent("agent"));
        var conv = Conversation("room", _root);
        db.InsertConversation(conv);
        db.UpsertMember(Member("first", conv.Id, "agent"));
        db.UpsertMember(Member("second", conv.Id, "agent"));

        Assert.False(db.DeleteMember(conv.Id, "missing"));
        Assert.True(db.DeleteMember(conv.Id, "first"));
        var error = Assert.Throws<InvalidOperationException>(() => db.DeleteMember(conv.Id, "second"));

        Assert.Contains("last member", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(db.GetMember("second"));
        Assert.False(db.DeleteMember("other-room", "second"));
    }

    [Fact]
    public void DeleteAgentGuardsBuiltInsMembersAndBothSidesOfTaskHistory()
    {
        var db = new AppDatabase(_root);
        Assert.False(db.DeleteAgent("absent"));

        var builtIn = CustomAgent("built-in");
        builtIn.IsCustom = false;
        db.UpsertAgent(builtIn);
        var builtInError = Assert.Throws<InvalidOperationException>(() => db.DeleteAgent("built-in"));
        Assert.Contains("Built-in", builtInError.Message);

        db.UpsertAgent(CustomAgent("unused"));
        Assert.True(db.DeleteAgent("unused"));

        db.UpsertAgent(CustomAgent("member-agent"));
        var memberRoom = Conversation("member-room", _root);
        db.InsertConversation(memberRoom);
        db.UpsertMember(Member("member", memberRoom.Id, "member-agent"));
        Assert.Throws<InvalidOperationException>(() => db.DeleteAgent("member-agent"));

        db.UpsertAgent(CustomAgent("parent-agent"));
        db.UpsertAgent(CustomAgent("target-agent"));
        var taskRoom = Conversation("task-room", _root);
        db.InsertConversation(taskRoom);
        db.InsertTask(new DelegationTask
        {
            Id = "task",
            ConversationId = taskRoom.Id,
            ParentAgentId = "parent-agent",
            TargetAgentId = "target-agent",
            Title = "task",
            Prompt = "prompt"
        });

        Assert.Throws<InvalidOperationException>(() => db.DeleteAgent("parent-agent"));
        Assert.Throws<InvalidOperationException>(() => db.DeleteAgent("target-agent"));
        Assert.NotNull(db.GetAgent("parent-agent"));
        Assert.NotNull(db.GetAgent("target-agent"));
    }

    [Fact]
    public void LegacyCaseOnlyPresetRowsAreDeduplicatedAndAllLaterIdOperationsIgnoreCase()
    {
        var dbPath = Path.Combine(_root, "agent-collab.db");
        using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=false"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE custom_presets (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    description TEXT NOT NULL DEFAULT '',
                    group_mode TEXT NOT NULL DEFAULT 'mention',
                    use_worktree INTEGER NOT NULL DEFAULT 0,
                    roles_json TEXT NOT NULL DEFAULT '[]',
                    created_at TEXT NOT NULL
                );
                INSERT INTO custom_presets(id, name, created_at) VALUES
                    ('Team', 'older', '2026-01-01'),
                    ('tEaM', 'newer', '2026-01-02');
                """;
            command.ExecuteNonQuery();
        }

        var db = new AppDatabase(_root);
        var migrated = Assert.Single(db.GetCustomPresets());
        Assert.Equal("tEaM", migrated.Id);
        Assert.Equal("newer", migrated.Name);

        var updated = db.UpsertCustomPreset(Preset("TEAM", "updated"));
        Assert.Equal("tEaM", updated.Id);
        Assert.Equal("updated", Assert.Single(db.GetCustomPresets()).Name);
        Assert.True(db.DeleteCustomPreset("team"));
        Assert.False(db.DeleteCustomPreset("TEAM"));
        Assert.Empty(db.GetCustomPresets());
    }

    [Fact]
    public void SavedFullStackCoderSplitsOnceAndPreservesBindingsAndOtherTeams()
    {
        const string fullStack = "team_mention_full";
        const string agile = "team_moderator_core";
        var db = new AppDatabase(_root);
        var original = new TeamPreset(fullStack, "My team", "My description", GroupModes.Mention, true,
        [
            new("Lead", "Custom assignment", true, "agent-A", "lead-model", "lead"),
            new("Writer", "Keep our project conventions", false, "agent-B", "coding-model", "coder"),
            new("QA", "Report to @coder. Keep @coder-tools and @coder.cs.", false, Handle: "qa")
        ], MaxAutoHops: 8);
        db.UpsertCustomPreset(original);
        db.UpsertCustomPreset(original with { Id = agile });
        // The previous release had no record of this upgrade.
        ExecuteSql(db, "DELETE FROM app_settings WHERE key = 'full_stack_split_coder_v1';");

        var upgraded = new AppDatabase(_root);
        var all = upgraded.GetCustomPresets();
        var migrated = Assert.Single(all, p => p.Id == fullStack);
        Assert.Equal(GroupModes.Moderator, migrated.GroupMode);
        Assert.Equal(original.Name, migrated.Name);
        Assert.Equal(original.Description, migrated.Description);
        Assert.True(migrated.UseWorktree);
        Assert.Equal(8, migrated.MaxAutoHops);
        Assert.Equal(new[] { "lead", "frontend", "backend", "qa" }, migrated.Roles.Select(r => r.Handle));
        Assert.Equal(original.Roles[0], migrated.Roles[0]);
        Assert.All(migrated.Roles.Skip(1).Take(2), r =>
        {
            Assert.Equal("agent-B", r.AgentId);
            Assert.Equal("coding-model", r.ModelOverride);
            Assert.Contains(original.Roles[1].RolePrompt, r.RolePrompt);
        });
        Assert.Equal("Report to @frontend 或 @backend. Keep @coder-tools and @coder.cs.", migrated.Roles[^1].RolePrompt);
        var other = Assert.Single(all, p => p.Id == agile);
        Assert.Equal(original.Roles, other.Roles);
        Assert.Equal(original.GroupMode, other.GroupMode);

        upgraded.UpsertCustomPreset(original);
        var afterRestart = Assert.Single(new AppDatabase(_root).GetCustomPresets(), p => p.Id == fullStack);
        Assert.Equal(original.GroupMode, afterRestart.GroupMode);
        Assert.Equal(original.Roles, afterRestart.Roles);
    }

    [Fact]
    public void DefaultRecipesPreserveImportedEditsAndRespectLaterDeletion()
    {
        var db = new AppDatabase(_root);
        db.UpsertPromptRecipe(new PromptRecipe { Id = "rec_tests", Title = "团队测试", Content = "原有内容" });
        var recipes = db.GetPromptRecipes();
        Assert.Equal("原有内容", Assert.Single(recipes, p => p.Id == "rec_tests").Content);
        Assert.Contains(recipes, p => p.Id == "rec_perf");
        Assert.True(db.DeletePromptRecipe("rec_tests"));
        Assert.DoesNotContain(new AppDatabase(_root).GetPromptRecipes(), p => p.Id == "rec_tests");
    }

    [Fact]
    public void LibraryImportPreservesDefaultsDeduplicatesTeamsAndRollsBackAllWrites()
    {
        var db = new AppDatabase(_root);
        db.UpsertPromptRecipe(new PromptRecipe { Id = "stable", Title = "stable", Content = "keep" });
        var prompt = new PromptRecipe { Title = "  imported  ", Category = "", Content = "body" };
        var preset = Preset("", "defaulted") with { GroupMode = "invalid", MaxAutoHops = 99 };

        db.ImportLibrary([prompt], [preset]);

        Assert.StartsWith("rec_", prompt.Id);
        Assert.False(string.IsNullOrWhiteSpace(prompt.CreatedAt));
        var storedPrompt = Assert.Single(db.GetPromptRecipes(), p => p.Id == prompt.Id);
        Assert.Equal("imported", storedPrompt.Title);
        Assert.Equal("通用", storedPrompt.Category);
        var storedPreset = Assert.Single(db.GetCustomPresets(), p => p.Name == "defaulted");
        Assert.StartsWith("pre_", storedPreset.Id);
        Assert.Equal(GroupModes.Mention, storedPreset.GroupMode);
        Assert.Equal(99, storedPreset.MaxAutoHops);

        db.ImportLibrary([], [Preset("Case_Id", "first"), Preset("case_id", "second")]);
        Assert.Equal("second", Assert.Single(db.GetCustomPresets(),
            p => p.Id.Equals("case_id", StringComparison.OrdinalIgnoreCase)).Name);

        ExecuteSql(db, """
            CREATE TRIGGER fail_library_import
            BEFORE INSERT ON prompt_recipes
            WHEN NEW.id = 'blocked'
            BEGIN SELECT RAISE(ABORT, 'forced import failure'); END;
            """);
        Assert.Throws<SqliteException>(() => db.ImportLibrary(
            [
                new PromptRecipe { Id = "transient", Title = "transient", Content = "discard" },
                new PromptRecipe { Id = "blocked", Title = "blocked", Content = "fail" }
            ],
            [Preset("rollback-team", "discard")]));

        Assert.DoesNotContain(db.GetPromptRecipes(), p => p.Id is "transient" or "blocked");
        Assert.DoesNotContain(db.GetCustomPresets(), p => p.Id == "rollback-team");
        Assert.Equal("keep", db.GetPromptRecipes().Single(p => p.Id == "stable").Content);
    }

    [Fact]
    public void DeleteMessagesAfterRollsBackMessagesCheckpointsAndReadPositionsTogether()
    {
        var db = new AppDatabase(_root);
        db.UpsertAgent(CustomAgent("agent"));
        var conv = Conversation("room", _root);
        db.InsertConversation(conv);
        db.UpsertMember(Member("member", conv.Id, "agent"));
        var keep = db.InsertMessage(new ChatMessage { ConversationId = conv.Id, Content = "keep" });
        var remove = db.InsertMessage(new ChatMessage { ConversationId = conv.Id, Content = "remove" });
        db.InsertCheckpoint(new CheckpointRecord { Id = "checkpoint", ConversationId = conv.Id, MessageId = remove.Id });
        db.UpdateMemberRuntime("member", lastSeenMessageId: remove.Id);
        ExecuteSql(db, """
            CREATE TRIGGER fail_checkpoint_delete
            BEFORE DELETE ON checkpoints
            BEGIN SELECT RAISE(ABORT, 'forced checkpoint failure'); END;
            """);

        Assert.Throws<SqliteException>(() => db.DeleteMessagesAfter(conv.Id, keep.Id));

        Assert.NotNull(db.GetMessage(remove.Id));
        Assert.NotNull(db.GetCheckpoint("checkpoint"));
        Assert.Equal(remove.Id, db.GetMember("member")!.LastSeenMessageId);

        ExecuteSql(db, "DROP TRIGGER fail_checkpoint_delete;");
        Assert.Equal(1, db.DeleteMessagesAfter(conv.Id, keep.Id));
        Assert.Null(db.GetMessage(remove.Id));
        Assert.Null(db.GetCheckpoint("checkpoint"));
        Assert.Equal(keep.Id, db.GetMember("member")!.LastSeenMessageId);
    }

    [Fact]
    public void StatsAndMarkdownExportUseWideTotalsAndEffectiveMemberLabels()
    {
        var db = new AppDatabase(_root);
        var agent = CustomAgent("agent");
        agent.Name = "Original";
        agent.Handle = "original";
        db.UpsertAgent(agent);
        var conv = Conversation("room", _root);
        db.InsertConversation(conv);
        var member = Member("member", conv.Id, agent.Id);
        member.DisplayName = "Edited role";
        member.MemberHandle = "edited";
        db.UpsertMember(member);
        db.InsertMessage(new ChatMessage
        {
            ConversationId = conv.Id,
            SenderType = "agent",
            SenderAgentId = agent.Id,
            SenderName = agent.Name,
            InputTokens = int.MaxValue,
            OutputTokens = int.MaxValue
        });

        const long expected = 2L * int.MaxValue;
        var stats = db.GetUsageStats();
        Assert.Equal(expected, stats.TotalInputTokens + stats.TotalOutputTokens);
        Assert.Equal(expected, Assert.Single(stats.ByAgent).TotalInputTokens + stats.ByAgent[0].TotalOutputTokens);
        var markdown = db.BuildConversationMarkdownExport(conv.Id);
        Assert.Contains("Edited role (@edited)", markdown);
        Assert.Contains($"Tokens {expected}", markdown);
    }

    [Fact]
    public void SecretScrubbingRetriesAfterARecoverableDatabaseLock()
    {
        var db = new AppDatabase(_root);
        var agent = CustomAgent("agent");
        db.UpsertAgent(agent);
        var plaintext = Guid.NewGuid().ToString("N");
        using (var connection = new SqliteConnection($"Data Source={db.DbPath};Pooling=false"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE agents SET custom_api_key = $key WHERE id = 'agent';";
            command.Parameters.AddWithValue("$key", plaintext);
            command.ExecuteNonQuery();
        }

        using (var held = new SqliteConnection($"Data Source={db.DbPath};Pooling=false"))
        {
            held.Open();
            using var transaction = held.BeginTransaction(deferred: true);
            using var select = held.CreateCommand();
            select.Transaction = transaction;
            select.CommandText = "SELECT custom_api_key FROM agents WHERE id = 'agent';";
            using var rows = select.ExecuteReader();
            Assert.True(rows.Read());
            var error = Assert.Throws<InvalidOperationException>(() => new AppDatabase(_root));
            Assert.Contains("database is in use", error.Message);
        }

        Assert.Equal("pending", Scalar(db, "SELECT value FROM app_settings WHERE key = 'secrets_scrubbed_v1';"));
        var recovered = new AppDatabase(_root);
        Assert.Equal(plaintext, recovered.GetAgent("agent")!.CustomApiKey);
        Assert.Equal("done", Scalar(recovered, "SELECT value FROM app_settings WHERE key = 'secrets_scrubbed_v1';"));
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(_root, "agent-collab.db*"))
            Assert.DoesNotContain(plaintext, Encoding.Latin1.GetString(File.ReadAllBytes(file)));
    }

    private static AgentConfig CustomAgent(string id) => new()
    {
        Id = id,
        Name = id,
        Handle = id,
        IsCustom = true
    };

    private static Conversation Conversation(string id, string workspace) => new()
    {
        Id = id,
        Title = id,
        WorkspacePath = workspace
    };

    private static ConversationMember Member(string id, string conversationId, string agentId) => new()
    {
        Id = id,
        ConversationId = conversationId,
        AgentId = agentId
    };

    private static TeamPreset Preset(string id, string name) =>
        new(id, name, string.Empty, GroupModes.Mention, false, [], IsCustom: true);

    private static void ExecuteSql(AppDatabase db, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={db.DbPath};Pooling=false");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string? Scalar(AppDatabase db, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={db.DbPath};Pooling=false");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() as string;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }
}
