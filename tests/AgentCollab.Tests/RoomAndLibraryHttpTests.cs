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
    [InlineData(10)]
    [InlineData(AutoHopLimits.Unlimited)]
    public async Task HopLimitSurvivesSettingsPresetLaunchAndRoomUpdate(int limit)
    {
        using var settings = await _client.PutAsJsonAsync("/api/settings", new AppSettings { DefaultMaxAutoHops = limit, DefaultWorkspace = _directory });
        settings.EnsureSuccessStatusCode();
        Assert.Equal(limit, (await _client.GetFromJsonAsync<AppSettings>("/api/settings"))!.DefaultMaxAutoHops);

        var request = new CreatePresetRequest("Relay", "", GroupModes.Mention, false,
            [new PresetRoleTemplate("Writer", "", true, "available")], limit);
        using var saved = await _client.PostAsJsonAsync("/api/presets", request);
        saved.EnsureSuccessStatusCode();
        var preset = Assert.Single(_db.GetCustomPresets());
        Assert.Equal(limit, preset.MaxAutoHops);
        var exported = await _client.GetFromJsonAsync<LibraryExportBundle>("/api/library/export");
        Assert.Equal(limit, Assert.Single(exported!.Presets).MaxAutoHops);

        using var launch = await _client.PostAsJsonAsync($"/api/teams/{preset.Id}/launch", new { workspacePath = _directory });
        launch.EnsureSuccessStatusCode();
        var room = Assert.Single(_db.GetConversations());
        Assert.Equal(limit, room.MaxAutoHops);
        var changed = limit == 10 ? AutoHopLimits.Unlimited : 10;
        using var edit = await _client.PatchAsJsonAsync($"/api/conversations/{room.Id}", new { maxAutoHops = changed });
        edit.EnsureSuccessStatusCode();
        Assert.Equal(changed, new AppDatabase(_directory).GetConversation(room.Id)!.MaxAutoHops);

        using var created = await _client.PostAsJsonAsync("/api/conversations", new { title = "From defaults", kind = "group", workspacePath = _directory });
        created.EnsureSuccessStatusCode();
        Assert.Equal(limit, (await created.Content.ReadFromJsonAsync<ConversationDetailDto>())!.Conversation.MaxAutoHops);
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

