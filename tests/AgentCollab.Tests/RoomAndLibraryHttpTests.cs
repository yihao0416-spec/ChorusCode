using System.Net;
using System.Net.Http.Json;
using AgentCollab.Server;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace AgentCollab.Tests;

public sealed class RoomAndLibraryHttpTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"chorus-http-{Guid.NewGuid():N}");
    private WebApplication _app = null!;
    private AppDatabase _db = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _app = ServerHost.CreateWebApplication(["--urls", "http://127.0.0.1:0"], _directory);
        _db = _app.Services.GetRequiredService<AppDatabase>();
        _db.UpsertAgent(new AgentConfig { Id = "available", Name = "Available", Handle = "available", Installed = true, Enabled = true });
        await _app.StartAsync();
        var addresses = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
        _client = new HttpClient { BaseAddress = new Uri(addresses.Addresses.Single()) };
    }

    [Fact]
    public async Task DeletingRoomPreservesPendingMessagesOnRollbackAndAcceptsHistoryOnlyCheckpoints()
    {
        const string url = "/api/conversations/delete-me";
        _db.InsertConversation(new Conversation { Id = "delete-me", WorkspacePath = _directory });
        var m = _db.InsertMessage(new ChatMessage { ConversationId = "delete-me", Content = "request" });
        _db.AddPendingMessage(new("draft", "delete-me", "my draft", [], [], ""));
        using var conn = new SqliteConnection($"Data Source={_db.DbPath};Pooling=false");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TRIGGER reject_delete BEFORE DELETE ON conversations BEGIN SELECT RAISE(ABORT,'busy'); END";
        cmd.ExecuteNonQuery();
        using var blocked = await _client.DeleteAsync(url);
        Assert.False(blocked.IsSuccessStatusCode);
        Assert.Equal("my draft", Assert.Single(_db.GetPendingMessages("delete-me")).Content);
        cmd.CommandText = "DROP TRIGGER reject_delete";
        cmd.ExecuteNonQuery();
        _db.InsertCheckpoint(new CheckpointRecord { Id = "history", ConversationId = "delete-me", MessageId = m.Id });
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync(url + "/checkpoints/history")).StatusCode);
        Assert.Null(_db.GetCheckpoint("history"));
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync(url)).StatusCode);
        Assert.Empty(_db.GetPendingMessages("delete-me"));
    }

    [Fact]
    public async Task InboxKeepsApprovalsActionableWhenDesktopNotificationFails()
    {
        _db.InsertConversation(new Conversation { Id = "review", WorkspacePath = _directory, Title = "验收" });
        var approvals = _app.Services.GetRequiredService<ApprovalService>();
        approvals.SetNotifier((_, _, _) => throw new InvalidOperationException("notification unavailable"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<bool> Ask(CancellationToken ct) =>
            approvals.RequestApprovalAsync("review", "available", "Agent", "写入", "文件", ct);
        Assert.False(await Ask(new CancellationToken(canceled: true)));
        var pending = Ask(timeout.Token);
        var inbox = await _client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/inbox");
        var item = Assert.Single(inbox.GetProperty("approvals").EnumerateArray());
        var id = item.GetProperty("id").GetString()!;
        Assert.True(approvals.ResolveApproval(id, true));
        Assert.True(await pending);
        Assert.False(approvals.ResolveApproval(id, false));
        Assert.Empty(approvals.GetPending("review"));
    }

    [Fact]
    public async Task ReconnectStreamsOneSnapshotThenOrderedEventsWithEmbeddedLineBreaks()
    {
        _db.InsertConversation(new Conversation { Id = "wire", WorkspacePath = _directory, Title = "历史" });
        var m = _db.InsertMessage(new ChatMessage { ConversationId = "wire", SenderType = "agent",
            Status = MessageStatuses.Streaming });
        var bus = _app.Services.GetRequiredService<EventBus>();
        bus.Publish("wire", "message_started", m);
        bus.Publish("wire", "text_delta", new MessageDelta(m.Id, "before"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stream = await _client.GetStreamAsync("/api/conversations/wire/events", cts.Token);
        using var reader = new StreamReader(stream);
        async Task<string> Line() => (await reader.ReadLineAsync(cts.Token))!;
        async Task<System.Text.Json.JsonElement> ReadEvent(string type)
        {
            Assert.Equal("event: " + type, await Line());
            var data = await Line();
            Assert.StartsWith("data: ", data);
            Assert.Equal("", await Line());
            return System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(data.AsSpan(6));
        }
        Assert.Equal(": connected", await Line());
        Assert.Equal("", await Line());
        var snapshot = await ReadEvent("sync");
        Assert.Equal("before", snapshot.GetProperty("messages")[0].GetProperty("content").GetString());
        var chunks = new[] { "后续\n输出", new string('甲', 80_000), "\r\nevent: text_delta", "尾声" };
        foreach (var chunk in chunks) bus.Publish("wire", "text_delta", new MessageDelta(m.Id, chunk));
        foreach (var chunk in chunks) Assert.Equal(chunk, (await ReadEvent("text_delta")).GetProperty("delta").GetString());
    }

    [Fact]
    public async Task ReconnectReadsOneRevisionOfConversationMembersAndMessages()
    {
        var orch = _app.Services.GetRequiredService<GroupChatOrchestrator>();
        _db.InsertConversation(new Conversation { Id = "snapshot", Title = "0", WorkspacePath = _directory });
        _db.UpsertMember(new ConversationMember
        {
            Id = "m", ConversationId = "snapshot", AgentId = "available", DisplayName = "0"
        });
        _db.InsertMessage(new ChatMessage { ConversationId = "snapshot", Content = "0" });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(() =>
        {
            using var conn = new SqliteConnection($"Data Source={_db.DbPath};Pooling=false");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                BEGIN IMMEDIATE;
                UPDATE conversations SET title=$n WHERE id='snapshot';
                UPDATE conversation_members SET display_name=$n WHERE id='m';
                UPDATE messages SET content=$n WHERE conversation_id='snapshot';
                COMMIT;
                """;
            var value = cmd.Parameters.Add("$n", SqliteType.Text);
            for (int i = 1; !stop.IsCancellationRequested; i++)
            {
                value.Value = i.ToString();
                cmd.ExecuteNonQuery();
                started.TrySetResult();
            }
        });
        try
        {
            await started.Task.WaitAsync(stop.Token);
            for (int i = 0; i < 50; i++)
            {
                var room = orch.GetDetail("snapshot")!;
                Assert.Equal(room.Conversation.Title, Assert.Single(room.Messages).Content);
                Assert.Equal(room.Conversation.Title, Assert.Single(room.Members).DisplayName);
            }
        }
        finally
        {
            stop.Cancel();
            await writer;
        }
    }

    [Fact]
    public async Task DeleteMemberKeepsTheLastRoleAndPublishesOnlyCommittedChanges()
    {
        const string url = "/api/conversations/team/members/";
        _db.InsertConversation(new Conversation { Id = "team", Kind = "group", WorkspacePath = _directory });
        _db.UpsertMember(new ConversationMember { Id = "lead", ConversationId = "team", AgentId = "available" });
        using var subscription = _app.Services.GetRequiredService<EventBus>().Subscribe("team", out var events);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync(url + "unknown")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.DeleteAsync(url + "lead")).StatusCode);
        Assert.False(events.TryRead(out _));
        _db.UpsertMember(new ConversationMember { Id = "dev", ConversationId = "team", AgentId = "available" });
        using var response = await _client.DeleteAsync(url + "dev");
        response.EnsureSuccessStatusCode();
        Assert.Equal("lead", Assert.Single((await response.Content.ReadFromJsonAsync<ConversationMember[]>())!).Id);
        Assert.True(events.TryRead(out var change));
        Assert.Equal("members_changed", change.Type);
        Assert.Null(_db.GetMember("dev"));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync(url + "dev")).StatusCode);
        Assert.False(events.TryRead(out _));
    }

    [Theory]
    [InlineData("add")]
    [InlineData("model")]
    [InlineData("switch")]
    public async Task MemberEditsCommitWithModeratorAndSessionChanges(string operation)
    {
        const string url = "/api/conversations/team/members";
        _db.InsertConversation(new Conversation { Id = "team", Kind = "group", WorkspacePath = _directory });
        _db.UpsertAgent(new AgentConfig { Id = "other", Name = "Other", Handle = "other", Installed = true, Enabled = true });
        _db.UpsertMember(new ConversationMember
            { Id = "lead", ConversationId = "team", AgentId = "available", IsModerator = true, MemberHandle = "lead" });
        _db.UpsertMember(new ConversationMember
            { Id = "dev", ConversationId = "team", AgentId = "available", MemberHandle = "dev", ProviderSessionId = "original" });
        _db.InsertMessage(new ChatMessage { ConversationId = "team", Content = "request" });
        using var conn = new SqliteConnection($"Data Source={_db.DbPath};Pooling=false");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = operation == "model" ? """
            CREATE TRIGGER reject_edit BEFORE INSERT ON messages WHEN NEW.sender_name='model_switch'
            BEGIN SELECT RAISE(ABORT,'notice failed'); END;
            """ : """
            CREATE TRIGGER reject_edit BEFORE UPDATE OF is_moderator ON conversation_members WHEN OLD.id='lead'
            BEGIN SELECT RAISE(ABORT,'moderator failed'); END;
            """;
        cmd.ExecuteNonQuery();
        Task<HttpResponseMessage> Save() => operation == "add"
            ? _client.PostAsJsonAsync(url, new { agentId = "other", memberHandle = "lead", isModerator = true })
            : _client.PatchAsJsonAsync(url + "/dev", new { agentId = operation == "switch" ? "other" : "available",
                modelOverride = "new-model", memberHandle = "lead", isModerator = true, resetSession = true });

        using var rejected = await Save();
        Assert.False(rejected.IsSuccessStatusCode);
        Assert.Equal(2, _db.GetMembers("team").Count);
        Assert.Equal("lead", Assert.Single(_db.GetMembers("team"), m => m.IsModerator).Id);
        var dev = _db.GetMember("dev")!;
        Assert.Equal(("available", "", "dev", "original"), (dev.AgentId, dev.ModelOverride, dev.MemberHandle, dev.ProviderSessionId));
        Assert.Single(_db.GetMessages("team"));
        Assert.Null(_db.GetPendingTransfer("dev"));
        cmd.CommandText = "DROP TRIGGER reject_edit";
        cmd.ExecuteNonQuery();
        using var saved = await Save();
        saved.EnsureSuccessStatusCode();
        var moderator = Assert.Single(_db.GetMembers("team"), m => m.IsModerator);
        Assert.Equal("lead-2", moderator.MemberHandle);
        Assert.Equal(operation == "model" ? "available" : "other", moderator.AgentId);
        Assert.Empty(moderator.ProviderSessionId);
        Assert.Null(_db.GetPendingTransfer(moderator.Id));
        Assert.Equal(operation == "model" ? 2 : 1, _db.GetMessages("team").Count);
    }

    [Fact]
    public async Task WorkspaceChangeCommitsTogetherWithMemberResetAndWorkspaceHistory()
    {
        const string url = "/api/conversations/move";
        var target = Directory.CreateDirectory(Path.Combine(_directory, "other")).FullName;
        _db.InsertConversation(new Conversation { Id = "move", Title = "Initial", WorkspacePath = _directory });
        _db.UpsertMember(new ConversationMember
        {
            Id = "m", ConversationId = "move", AgentId = "available", ProviderSessionId = "original", LastSeenMessageId = 12
        });
        using var conn = new SqliteConnection($"Data Source={_db.DbPath};Pooling=false");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TRIGGER reject_move BEFORE UPDATE OF workspace_path ON conversations
            BEGIN SELECT RAISE(ABORT,'write failed'); END;
            """;
        cmd.ExecuteNonQuery();
        var changes = new { workspacePath = target, title = "Moved" };
        using var rejected = await _client.PatchAsJsonAsync(url, changes);
        Assert.False(rejected.IsSuccessStatusCode);
        Assert.Equal(_directory, _db.GetConversation("move")!.WorkspacePath);
        Assert.Equal("original", _db.GetMember("m")!.ProviderSessionId);
        Assert.DoesNotContain(target, _db.GetAppSettings().RecentWorkspaces);

        cmd.CommandText = "DROP TRIGGER reject_move";
        cmd.ExecuteNonQuery();
        using var moved = await _client.PatchAsJsonAsync(url, changes);
        moved.EnsureSuccessStatusCode();
        Assert.Contains(target, _db.GetAppSettings().RecentWorkspaces);
        Assert.Equal(0, _db.GetMember("m")!.LastSeenMessageId);
        Assert.Empty(_db.GetMember("m")!.ProviderSessionId);
        _db.InsertMessage(new ChatMessage { ConversationId = "move", Content = "lock" });
        using var blocked = await _client.PatchAsJsonAsync(url, new { workspacePath = _directory, title = "Stale" });
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal("Moved", _db.GetConversation("move")!.Title);
    }

    [Fact]
    public async Task SettingsPatchesMergeConcurrentWindowsAndRejectBadValuesAtomically()
    {
        var first = _client.PatchAsJsonAsync("/api/settings", new { reasoningEffort = "max",
            modelDefaultEfforts = new Dictionary<string, string> { ["writer::example"] = "high" },
            quickChatAgentIds = new[] { "available" } });
        var second = _client.PatchAsJsonAsync("/api/settings", new { defaultWorkspace = _directory, sendOnEnter = false,
            modelDefaultEfforts = new Dictionary<string, string> { ["reviewer::other"] = "medium" } });
        foreach (var response in await Task.WhenAll(first, second))
        {
            using (response) Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }
        using var rejected = await _client.PatchAsJsonAsync("/api/settings", new { reasoningEffort = "low", sendOnEnter = "invalid" });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var current = await _client.GetFromJsonAsync<AppSettings>("/api/settings");
        Assert.Equal("max", current!.ReasoningEffort);
        Assert.Equal("high", current.ModelDefaultEfforts["writer::example"]);
        Assert.Equal("medium", current.ModelDefaultEfforts["reviewer::other"]);
        using var reset = await _client.PatchAsJsonAsync("/api/settings", new {
            modelDefaultEfforts = new Dictionary<string, string> { ["WRITER::example"] = "auto" } });
        reset.EnsureSuccessStatusCode();
        var updated = await _client.GetFromJsonAsync<AppSettings>("/api/settings");
        Assert.Equal("reviewer::other", Assert.Single(updated!.ModelDefaultEfforts).Key);
        Assert.Equal(["available"], current.QuickChatAgentIds);
        Assert.False(current.SendOnEnter);
        Assert.Equal(_directory, current.DefaultWorkspace);
        Assert.Contains(_directory, current.RecentWorkspaces);
    }

    [Theory]
    [InlineData("unavailable", HttpStatusCode.Conflict)]
    [InlineData(null, HttpStatusCode.OK)]
    public async Task LaunchHonorsExplicitAndAutomaticRoles(string? selectedAgent, HttpStatusCode expected)
    {
        _db.UpsertCustomPreset(new TeamPreset("team", "Team", "", GroupModes.Mention, false,
            [new PresetRoleTemplate("Writer", "", true, selectedAgent)]));
        using var response = await _client.PostAsJsonAsync("/api/teams/team/launch", new { workspacePath = _directory });
        Assert.Equal(expected, response.StatusCode);
        if (selectedAgent is null)
        {
            var room = Assert.Single(_db.GetConversations());
            Assert.Equal("available", Assert.Single(_db.GetMembers(room.Id)).AgentId);
        }
        else
        {
            Assert.Empty(_db.GetConversations());
        }
    }

    [Fact]
    public async Task InvalidImportKeepsEarlierRecipesOutOfTheLibrary()
    {
        var existing = _db.GetPromptRecipes().Select(p => p.Id).ToArray();
        var bundle = new { prompts = new object?[] { new { id = "first", title = "Recipe", content = "hello" }, null } };
        using var response = await _client.PostAsJsonAsync("/api/library/import", bundle);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(existing, _db.GetPromptRecipes().Select(p => p.Id));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(12)]
    [InlineData(99)]
    public async Task HopLimitSurvivesSettingsPresetLaunchAndRoomUpdate(int limit)
    {
        var expected = limit <= 0 ? AutoHopLimits.Unlimited : limit;
        using var settings = await _client.PutAsJsonAsync("/api/settings", new AppSettings { DefaultMaxAutoHops = limit, DefaultWorkspace = _directory });
        settings.EnsureSuccessStatusCode();
        Assert.Equal(expected, (await _client.GetFromJsonAsync<AppSettings>("/api/settings"))!.DefaultMaxAutoHops);

        var request = new CreatePresetRequest("Relay", "", GroupModes.Mention, false,
            [new PresetRoleTemplate("Writer", "", true, "available")], limit);
        using var saved = await _client.PostAsJsonAsync("/api/presets", request);
        saved.EnsureSuccessStatusCode();
        var preset = Assert.Single(_db.GetCustomPresets());
        Assert.Equal(expected, preset.MaxAutoHops);
        var exported = await _client.GetFromJsonAsync<LibraryExportBundle>("/api/library/export");
        Assert.Equal(expected, Assert.Single(exported!.Presets).MaxAutoHops);

        using var launch = await _client.PostAsJsonAsync($"/api/teams/{preset.Id}/launch", new { workspacePath = _directory });
        launch.EnsureSuccessStatusCode();
        var room = Assert.Single(_db.GetConversations());
        Assert.Equal(expected, room.MaxAutoHops);
        var changed = limit > 0 ? 0 : 12;
        var expectedChanged = changed <= 0 ? AutoHopLimits.Unlimited : changed;
        using var edit = await _client.PatchAsJsonAsync($"/api/conversations/{room.Id}", new { maxAutoHops = changed });
        edit.EnsureSuccessStatusCode();
        Assert.Equal(expectedChanged, new AppDatabase(_directory).GetConversation(room.Id)!.MaxAutoHops);

        using var created = await _client.PostAsJsonAsync("/api/conversations", new { title = "From defaults", kind = "group", workspacePath = _directory });
        created.EnsureSuccessStatusCode();
        Assert.Equal(expected, (await created.Content.ReadFromJsonAsync<ConversationDetailDto>())!.Conversation.MaxAutoHops);
    }

    [Fact]
    public async Task TeamRolesCatalogAndDuplicateBuiltInRolesPersistAndLaunchWithUniqueHandles()
    {
        var catalog = await _client.GetFromJsonAsync<List<BuiltInTeamRole>>("/api/team-roles");
        Assert.NotNull(catalog);
        Assert.Equal(10, catalog!.Count);
        Assert.Contains(catalog, r => r.Key == "designer" && r.Stage == 1 && r.DefaultHandle == "designer");

        var createReq = new CreatePresetRequest("双编码交叉审查团队", "验证同岗位自动编号", GroupModes.Moderator, false,
        [
            new PresetRoleTemplate("", "", true, "available", RoleKey: "lead"),
            new PresetRoleTemplate("", "", false, "available", RoleKey: "coder"),
            new PresetRoleTemplate("", "", false, "available", RoleKey: "coder"),
            new PresetRoleTemplate("", "只审并发与边界", false, "available", RoleKey: "reviewer")
        ], 5);

        using var postRes = await _client.PostAsJsonAsync("/api/presets", createReq);
        postRes.EnsureSuccessStatusCode();
        var saved = await postRes.Content.ReadFromJsonAsync<TeamPreset>();
        Assert.NotNull(saved);
        Assert.Equal(new[] { "lead", "coder", "coder-2", "reviewer" }, saved!.Roles.Select(r => r.Handle));
        Assert.Equal(new[] { "lead", "coder", "coder", "reviewer" }, saved.Roles.Select(r => r.RoleKey));
        Assert.Equal(new[] { "主持分工", "代码实现", "代码实现", "代码审查" }, saved.Roles.Select(r => r.RoleTitle));
        Assert.False(string.IsNullOrWhiteSpace(saved.Roles[0].RolePrompt));
        Assert.Equal("只审并发与边界", saved.Roles[3].RolePrompt);

        using var launchRes = await _client.PostAsJsonAsync($"/api/teams/{saved.Id}/launch", new { workspacePath = _directory });
        launchRes.EnsureSuccessStatusCode();
        var detail = await launchRes.Content.ReadFromJsonAsync<ConversationDetailDto>();
        Assert.NotNull(detail);
        Assert.Equal(new[] { "lead", "coder", "coder-2", "reviewer" }, detail!.Members.Select(m => m.MemberHandle));
        Assert.Equal(new[] { "lead", "coder", "coder", "reviewer" }, detail.Members.Select(m => m.RoleKey));

        var reloadedMembers = new AppDatabase(_directory).GetMembers(detail.Conversation.Id);
        Assert.Equal(new[] { "lead", "coder", "coder", "reviewer" }, reloadedMembers.Select(m => m.RoleKey));
    }

    [Fact]
    public async Task RequireStageApprovalAndMaxReworkLoops_PersistAcrossSettingsPresetAndConversation()
    {
        var updatedSettings = new AppSettings
        {
            DefaultWorkspace = _directory,
            MaxReworkLoops = 4,
            DefaultRequireStageApproval = true
        };
        using var putSettings = await _client.PutAsJsonAsync("/api/settings", updatedSettings);
        putSettings.EnsureSuccessStatusCode();
        var loadedSettings = await _client.GetFromJsonAsync<AppSettings>("/api/settings");
        Assert.Equal(4, loadedSettings!.MaxReworkLoops);
        Assert.True(loadedSettings.DefaultRequireStageApproval);

        var presetReq = new CreatePresetRequest(
            "带阶段确认的团队", "", GroupModes.Moderator, false,
            [new PresetRoleTemplate("", "", true, "available", RoleKey: "lead")],
            MaxAutoHops: 5,
            RequireStageApproval: true);
        using var postPreset = await _client.PostAsJsonAsync("/api/presets", presetReq);
        postPreset.EnsureSuccessStatusCode();
        var savedPreset = await postPreset.Content.ReadFromJsonAsync<TeamPreset>();
        Assert.True(savedPreset!.RequireStageApproval);

        using var launchRes = await _client.PostAsJsonAsync($"/api/teams/{savedPreset.Id}/launch", new { workspacePath = _directory });
        launchRes.EnsureSuccessStatusCode();
        var detail = await launchRes.Content.ReadFromJsonAsync<ConversationDetailDto>();
        Assert.True(detail!.Conversation.RequireStageApproval);

        using var patchRes = await _client.PatchAsJsonAsync($"/api/conversations/{detail.Conversation.Id}", new { requireStageApproval = false });
        patchRes.EnsureSuccessStatusCode();
        var patched = await patchRes.Content.ReadFromJsonAsync<Conversation>();
        Assert.False(patched!.RequireStageApproval);
        Assert.False(new AppDatabase(_directory).GetConversation(detail.Conversation.Id)!.RequireStageApproval);
    }

    [Fact]
    public async Task ConsolidatedHelpersKeepValidationStatusCodesAndBuiltInIsolation()
    {
        var builtIn = ServerHost.GetMergedTeams(_db).First(t => t.IsBuiltIn);
        Assert.True(ServerHost.IsBuiltInTeamId(builtIn.Id.ToUpperInvariant()));
        builtIn.Roles.Clear();
        Assert.NotEmpty(ServerHost.GetMergedTeams(_db).First(t => t.Id == builtIn.Id).Roles);

        using var badPrompt = await _client.PutAsJsonAsync("/api/prompts/p1", new UpsertPromptRecipeRequest("p1", "Title", null, " "));
        Assert.Equal(HttpStatusCode.BadRequest, badPrompt.StatusCode);
        using var goodPrompt = await _client.PutAsJsonAsync("/api/prompts/p1", new UpsertPromptRecipeRequest("ignored", "Title", null, "Body"));
        goodPrompt.EnsureSuccessStatusCode();
        var saved = _db.GetPromptRecipes();
        Assert.Equal("Body", Assert.Single(saved, recipe => recipe.Id == "p1").Content);
        Assert.DoesNotContain(saved, recipe => recipe.Id == "ignored");

        foreach (var action in new[] { "refresh-auth", "refresh-models" })
        {
            using var missing = await _client.PostAsync($"/api/agents/missing-agent/{action}", null);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        using var retryMissing = await _client.PostAsync("/api/conversations/missing-room/messages/1/retry", null);
        Assert.Equal(HttpStatusCode.BadRequest, retryMissing.StatusCode);
        using var interjectMissing = await _client.PostAsync("/api/conversations/missing-room/queue/q_missing/interject", null);
        Assert.Equal(HttpStatusCode.NotFound, interjectMissing.StatusCode);
    }

    [Fact]
    public async Task HandoffPagesPreserveTheFirstRequestAndPinsAndExcludeClearedHistory()
    {
        _db.InsertConversation(new Conversation { Id = "handoff", WorkspacePath = _directory, Title = "History" });
        ChatMessage Add(string content, string sender = "user", string name = "", string status = "completed") =>
            _db.InsertMessage(new ChatMessage { ConversationId = "handoff", SenderType = sender, SenderName = name,
                Content = content, Status = status, AttachmentsJson = "[{}]", CreatedAt = "2026-03-01T10:00:00Z" });
        _db.SetPin("handoff", Add("old").Id, true);
        var clear = Add("reset", "system", MemoryBoundary.Clear);
        var first = Add("first");
        _db.SetPin("handoff", Add("decision", "agent").Id, true);
        var middle = Add("middle");
        Add("end", "agent");
        Add("waiting", "agent", status: MessageStatuses.Streaming);
        foreach (var day in new[] { "2026-02-28", "2026-03-02" })
            _db.InsertTask(new DelegationTask { Id = day, Title = day, ConversationId = "handoff",
                TargetAgentId = "available", CreatedAt = day + "T10:00:00Z" });

        const string url = "/api/conversations/handoff/context";
        var page = await _client.GetFromJsonAsync<System.Text.Json.JsonElement>(url + "?limit=2");
        Assert.Equal(2, page.GetProperty("messages").GetArrayLength());
        Assert.True(page.GetProperty("hasOlder").GetBoolean());
        Assert.Equal(clear.Id, page.GetProperty("clearId").GetInt64());
        Assert.Equal(first.Id, page.GetProperty("first").GetProperty("id").GetInt64());
        Assert.Equal("decision", Assert.Single(page.GetProperty("pins").EnumerateArray()).GetString());
        Assert.Equal("2026-03-02", Assert.Single(page.GetProperty("tasks").EnumerateArray()).GetProperty("title").GetString());
        var prior = await _client.GetFromJsonAsync<System.Text.Json.JsonElement>(url + $"?limit=2&before={middle.Id}");
        Assert.False(prior.GetProperty("hasOlder").GetBoolean());
        Assert.Equal(["first", "decision"], prior.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()));
        Assert.Equal("[]", prior.GetProperty("messages")[1].GetProperty("attachmentsJson").GetString());
        var full = await _client.GetFromJsonAsync<System.Text.Json.JsonElement>(url);
        Assert.Equal(4, full.GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task RoomCreationMatchesExactAgentIdsAndReturnsJoinedMembers()
    {
        var wrongCase = new CreateConversationRequest("Wrong case", ConversationKinds.Group, null, null, _directory,
            Members: [new CreateMemberInput("AVAILABLE")]);
        using var rejected = await _client.PostAsJsonAsync("/api/conversations", wrongCase);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Empty(_db.GetConversations());

        var exact = wrongCase with { Members = [new CreateMemberInput("available", DisplayName: "Writer", RoleKey: "coder")] };
        using var created = await _client.PostAsJsonAsync("/api/conversations", exact);
        created.EnsureSuccessStatusCode();
        var detail = (await created.Content.ReadFromJsonAsync<ConversationDetailDto>())!;
        var member = Assert.Single(detail.Members);
        Assert.Equal("available", member.AgentId);
        Assert.Equal("Available", member.AgentName);
        Assert.Equal("available", member.AgentHandle);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }
}
