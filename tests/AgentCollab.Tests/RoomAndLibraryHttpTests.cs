using System.Net;
using System.Net.Http.Json;
using AgentCollab.Server;
using AgentCollab.Server.Models;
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

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _db.DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString());
        SqliteConnection.ClearPool(connection);
        Directory.Delete(_directory, recursive: true);
    }
}
