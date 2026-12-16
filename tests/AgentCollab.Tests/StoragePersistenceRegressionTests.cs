using System.Text;
using AgentCollab.Server.Models;
using AgentCollab.Server.Storage;
using Microsoft.Data.Sqlite;

namespace AgentCollab.Tests;

public sealed class StoragePersistenceRegressionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("chorus-storage-regression-").FullName;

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
