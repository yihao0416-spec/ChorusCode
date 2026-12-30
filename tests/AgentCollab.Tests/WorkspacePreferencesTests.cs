using System.Text.Json;
using AgentCollab.Server.Models;
using AgentCollab.Server.Storage;
using Microsoft.Data.Sqlite;

namespace AgentCollab.Tests;

/// <summary>
/// Regression coverage for the workspace preference layer of <see cref="AppDatabase"/>:
/// the per-project local draft switch, draft isolation between rooms and projects,
/// room over project over global permission precedence, and the permission copied to a new room.
/// </summary>
public sealed class WorkspacePreferencesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("chorus-workspace-prefs-").FullName;

    [Fact]
    public void RelayStatusBelongsToTheTestedConfiguration()
    {
        var db = new AppDatabase(_root);
        var relay = new AgentConfig { Id = "relay", Driver = AgentDriverType.OpenAiCompatible,
            Name = "Relay", Handle = "relay", CustomBaseUrl = "http://localhost/v1", CustomApiKey = "first" };
        db.UpsertAgent(relay);
        db.RecordRelayCheck(relay.Id, "preview", 5, true);
        db.EditAgent(relay.Id, false, saved => saved.Name = "renamed");
        Assert.True(Read<JsonElement>(db, "relays").GetProperty(relay.Id).GetProperty("ok").GetBoolean());
        db.EditAgent(relay.Id, false, saved => saved.CustomApiKey = "updated");
        Assert.False(db.RecordRelayCheck(relay.Id, "preview", 10, true, relay));
        Assert.False(Read<JsonElement>(db, "relays").TryGetProperty(relay.Id, out _));
        Assert.True(db.RecordRelayCheck(relay.Id, "preview", 11, true, db.GetAgent(relay.Id)!));
        var saved = db.GetAgent(relay.Id)!;
        var probe = saved.Clone();
        probe.CliDefaultModel = "new-default";
        Assert.True(db.SaveAgentProbe(probe, saved));
        Assert.False(Read<JsonElement>(db, "relays").TryGetProperty(relay.Id, out _));
        Assert.True(db.RecordRelayCheck(relay.Id, "new-default", 10, true, probe));
        probe.Protocol = "anthropic-messages";
        db.UpsertAgent(probe);
        Assert.False(Read<JsonElement>(db, "relays").TryGetProperty(relay.Id, out _));
    }

    [Fact]
    public void ProjectDraftSwitchKeepsDraftsPerRoomAndProjectAcrossRestarts()
    {
        var projectA = Project("project-a");
        var projectB = Project("project-b");
        var db = new AppDatabase(_root);
        InsertRoom(db, "room-a", projectA);
        InsertRoom(db, "room-b", projectA);
        InsertRoom(db, "room-c", projectB);

        // Without a project preference nothing is stored, not even for the pseudo rooms.
        db.SaveDraft(new SavedDraft(projectA, "room-a", "before-switch"));
        db.SaveDraft(new SavedDraft(projectA, "home", "home-before"));
        Assert.Empty(Drafts(db));

        var saved = db.SaveProjectPreference(
            new ProjectPreferences(projectA + Path.DirectorySeparatorChar, KeepDrafts: true));
        Assert.Equal(projectA, saved.WorkspacePath);

        db.SaveDraft(new SavedDraft(projectA, "room-a", "a-1"));
        db.SaveDraft(new SavedDraft(projectA, "room-b", "b-1"));
        db.SaveDraft(new SavedDraft(projectA, "home", "home-1"));
        // Rooms of another project and unknown rooms can never write into this project.
        db.SaveDraft(new SavedDraft(projectA, "room-c", "foreign-room"));
        db.SaveDraft(new SavedDraft(projectA, "missing-room", "unknown-room"));
        db.SaveDraft(new SavedDraft(projectB, "room-a", "other-project"));

        var reopened = new AppDatabase(_root);
        var drafts = Drafts(reopened);
        Assert.Equal(new[] { "home", "room-a", "room-b" }, drafts.Select(d => d.Room));
        Assert.Equal(new[] { "home-1", "a-1", "b-1" }, drafts.Select(d => d.Content));
        Assert.All(drafts, d => Assert.Equal(projectA, d.WorkspacePath));

        // An empty draft clears only that room.
        reopened.SaveDraft(new SavedDraft(projectA, "room-a", ""));
        Assert.Equal(new[] { "home", "room-b" }, Drafts(reopened).Select(d => d.Room));

        // Switching the project off drops its drafts and blocks later writes.
        reopened.SaveProjectPreference(saved with { KeepDrafts = false });
        Assert.Empty(Drafts(reopened));
        reopened.SaveDraft(new SavedDraft(projectA, "room-b", "stale"));
        reopened.SaveDraft(new SavedDraft(projectA, "home", "stale-home"));
        Assert.Empty(Drafts(reopened));

        // The switch is per project, and switching back on never resurrects dropped drafts.
        reopened.SaveProjectPreference(new ProjectPreferences(projectB, KeepDrafts: true));
        reopened.SaveDraft(new SavedDraft(projectB, "room-c", "c-1"));
        reopened.SaveProjectPreference(new ProjectPreferences(projectA, KeepDrafts: true));
        reopened.SaveDraft(new SavedDraft(projectA, "room-a", "a-2"));
        reopened.SaveDraft(new SavedDraft(projectA, "home", "home-2"));
        var mixed = Drafts(reopened);
        Assert.Equal(new[] { "home", "room-a", "room-c" }, mixed.Select(d => d.Room));
        Assert.Equal(new[] { projectA, projectA, projectB }, mixed.Select(d => d.WorkspacePath));

        // Deleting a room removes its drafts and leaves the other rooms alone.
        Assert.True(reopened.DeleteConversation("room-a"));
        Assert.Equal(new[] { "home", "room-c" }, Drafts(reopened).Select(d => d.Room));
    }

    [Fact]
    public void RoomPermissionWinsOverProjectAndFallsBackToProjectThenGlobal()
    {
        var projectA = Project("project-a");
        var projectB = Project("project-b");
        var db = new AppDatabase(_root);
        db.SaveAppSettings(new AppSettings { PermissionPolicy = PermissionPolicies.Safe });
        InsertRoom(db, "inherits", projectA);
        InsertRoom(db, "override", projectA);
        InsertRoom(db, "elsewhere", projectB);

        // Without a project preference rooms use the global policy.
        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("inherits").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("elsewhere").PermissionPolicy);

        // An empty project permission keeps the global policy.
        var project = db.SaveProjectPreference(new ProjectPreferences(projectA, Permission: ""));
        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("inherits").PermissionPolicy);

        // The project policy wins over the global one for every room of that project.
        project = db.SaveProjectPreference(project with { Permission = PermissionPolicies.Auto });
        Assert.Equal(PermissionPolicies.Auto, db.GetEffectiveSettings("inherits").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Auto, db.GetEffectiveSettings("override").PermissionPolicy);
        // Another project still uses the global policy.
        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("elsewhere").PermissionPolicy);

        // The room override wins over its project.
        db.SaveRoomPermission("override", PermissionPolicies.Safe);
        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("override").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Auto, db.GetEffectiveSettings("inherits").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("elsewhere").PermissionPolicy);

        // Both layers survive a restart.
        var reopened = new AppDatabase(_root);
        Assert.Equal(PermissionPolicies.Safe, reopened.GetEffectiveSettings("override").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Auto, reopened.GetEffectiveSettings("inherits").PermissionPolicy);

        // Clearing the room override falls back to the project policy.
        reopened.SaveRoomPermission("override", "");
        Assert.Empty(RoomPermissions(reopened));
        Assert.Equal(PermissionPolicies.Auto, reopened.GetEffectiveSettings("override").PermissionPolicy);

        // A room moved to another project immediately loses the old project policy.
        var moved = reopened.GetConversation("override")!;
        moved.WorkspacePath = projectB;
        reopened.UpdateConversation(moved);
        Assert.Equal(PermissionPolicies.Safe, reopened.GetEffectiveSettings("override").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Auto, reopened.GetEffectiveSettings("inherits").PermissionPolicy);

        // Deleting a room drops its override, so a reused room id starts from the project again.
        reopened.SaveRoomPermission("override", PermissionPolicies.Auto);
        Assert.True(reopened.DeleteConversation("override"));
        InsertRoom(reopened, "override", projectB);
        Assert.Equal(PermissionPolicies.Safe, reopened.GetEffectiveSettings("override").PermissionPolicy);
    }

    [Fact]
    public void ProjectPreferenceMatchesRoomPathsIgnoringCaseAndTrailingSeparators()
    {
        var projectA = Project("project-a");
        var projectB = Project("project-b");
        var db = new AppDatabase(_root);
        db.SaveAppSettings(new AppSettings { PermissionPolicy = PermissionPolicies.Auto });
        db.SaveProjectPreference(new ProjectPreferences(projectA, Permission: PermissionPolicies.Safe, KeepDrafts: true));
        InsertRoom(db, "trailing", projectA + Path.DirectorySeparatorChar);
        InsertRoom(db, "other-case", AlternateCase(projectA));
        InsertRoom(db, "neighbour", projectB);

        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("trailing").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("other-case").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Auto, db.GetEffectiveSettings("neighbour").PermissionPolicy);

        // Drafts are filed under the stored project path, whatever spelling the caller used.
        db.SaveDraft(new SavedDraft(projectA, "trailing", "trailing-draft"));
        db.SaveDraft(new SavedDraft(AlternateCase(projectA), "other-case", "other-case-draft"));
        var drafts = Drafts(db);
        Assert.Equal(new[] { "other-case", "trailing" }, drafts.Select(d => d.Room));
        Assert.All(drafts, d => Assert.Equal(projectA, d.WorkspacePath));

        // Re-saving the same project normalizes the path, keeps a single row and still clears its drafts.
        db.SaveProjectPreference(new ProjectPreferences(
            projectA + Path.DirectorySeparatorChar, Permission: PermissionPolicies.Safe, KeepDrafts: false));
        var project = Assert.Single(Projects(db));
        Assert.Equal(projectA, project.WorkspacePath);
        Assert.False(project.KeepDrafts);
        Assert.Empty(Drafts(db));
        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("other-case").PermissionPolicy);
    }

    [Fact]
    public void CopiedRoomPermissionIsASnapshotAndNeverOverwritesTheTarget()
    {
        var projectA = Project("project-a");
        var projectB = Project("project-b");
        var db = new AppDatabase(_root);
        db.SaveAppSettings(new AppSettings { PermissionPolicy = PermissionPolicies.Safe });
        db.SaveProjectPreference(new ProjectPreferences(projectA, Permission: PermissionPolicies.Auto, KeepDrafts: true));
        db.SaveProjectPreference(new ProjectPreferences(projectB, Permission: PermissionPolicies.Auto));
        InsertRoom(db, "source", projectA);
        InsertRoom(db, "fork", projectA);
        InsertRoom(db, "own", projectA);
        InsertRoom(db, "empty-source", projectA);
        InsertRoom(db, "untouched", projectA);
        InsertRoom(db, "cross-project", projectB);
        InsertRoom(db, "sibling", projectB);

        db.SaveRoomPermission("source", PermissionPolicies.Safe);
        db.SaveRoomPermission("own", PermissionPolicies.Auto);
        db.SaveDraft(new SavedDraft(projectA, "source", "source-draft"));

        db.CopyRoomPermission("source", "fork");
        db.CopyRoomPermission("source", "own");
        db.CopyRoomPermission("source", "cross-project");
        db.CopyRoomPermission("empty-source", "untouched");

        var rooms = RoomPermissions(db);
        Assert.Equal(PermissionPolicies.Safe, rooms["fork"]);
        Assert.Equal(PermissionPolicies.Auto, rooms["own"]);
        Assert.Equal(PermissionPolicies.Safe, rooms["cross-project"]);
        Assert.False(rooms.ContainsKey("untouched"));
        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("fork").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Auto, db.GetEffectiveSettings("own").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("cross-project").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Auto, db.GetEffectiveSettings("sibling").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Auto, db.GetEffectiveSettings("untouched").PermissionPolicy);

        // The copy is a snapshot: later source edits never leak into it.
        db.SaveRoomPermission("source", PermissionPolicies.Auto);
        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("fork").PermissionPolicy);
        db.SaveRoomPermission("source", "");
        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("fork").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Auto, db.GetEffectiveSettings("source").PermissionPolicy);

        // Copying a permission never copies the source drafts.
        var draft = Assert.Single(Drafts(db));
        Assert.Equal("source", draft.Room);
        Assert.Equal("source-draft", draft.Content);

        // The copied overrides keep working after a restart.
        var reopened = new AppDatabase(_root);
        Assert.Equal(PermissionPolicies.Safe, reopened.GetEffectiveSettings("fork").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Safe, reopened.GetEffectiveSettings("cross-project").PermissionPolicy);
        Assert.Equal(PermissionPolicies.Auto, reopened.GetEffectiveSettings("own").PermissionPolicy);
    }

    [Fact]
    public void InvalidPreferenceInputsAreRejectedWithoutChangingStoredValues()
    {
        var projectA = Project("project-a");
        var db = new AppDatabase(_root);
        db.UpsertAgent(new AgentConfig { Id = "agent", Name = "Agent", Handle = "agent", IsCustom = true });
        InsertRoom(db, "room", projectA);
        db.SaveProjectPreference(new ProjectPreferences(projectA, "agent", " model ",
            PermissionPolicies.Safe, KeepDrafts: true));
        db.SaveRoomPermission("room", PermissionPolicies.Safe);
        db.SaveDraft(new SavedDraft(projectA, "room", "kept"));

        var badProjectPermission = Assert.Throws<InvalidOperationException>(() =>
            db.SaveProjectPreference(new ProjectPreferences(projectA, Permission: "always")));
        Assert.Contains("项目权限", badProjectPermission.Message);
        var badAgent = Assert.Throws<InvalidOperationException>(() =>
            db.SaveProjectPreference(new ProjectPreferences(projectA, AgentId: "missing")));
        Assert.Contains("智能体", badAgent.Message);
        var badPath = Assert.Throws<InvalidOperationException>(() =>
            db.SaveProjectPreference(new ProjectPreferences(Path.Combine(projectA, "missing-directory"))));
        Assert.Contains("工作目录", badPath.Message);
        var badRoomPermission = Assert.Throws<InvalidOperationException>(() =>
            db.SaveRoomPermission("room", "always"));
        Assert.Contains("会话权限", badRoomPermission.Message);
        var missingRoom = Assert.Throws<InvalidOperationException>(() =>
            db.SaveRoomPermission("missing-room", PermissionPolicies.Safe));
        Assert.Contains("会话不存在", missingRoom.Message);
        Assert.Throws<InvalidOperationException>(() => db.SaveDraft(new SavedDraft(projectA, " ", "x")));
        Assert.Throws<InvalidOperationException>(() => db.SaveDraft(new SavedDraft(projectA, "room", null!)));
        Assert.Throws<InvalidOperationException>(() =>
            db.SaveDraft(new SavedDraft(projectA, "room", new string('x', 2_000_001))));

        var project = Assert.Single(Projects(db));
        Assert.Equal(projectA, project.WorkspacePath);
        Assert.Equal("agent", project.AgentId);
        Assert.Equal("model", project.Model);
        Assert.Equal(PermissionPolicies.Safe, project.Permission);
        Assert.True(project.KeepDrafts);
        var roomPermission = Assert.Single(RoomPermissions(db));
        Assert.Equal("room", roomPermission.Key);
        Assert.Equal(PermissionPolicies.Safe, roomPermission.Value);
        Assert.Equal("kept", Assert.Single(Drafts(db)).Content);
        Assert.Equal(PermissionPolicies.Safe, db.GetEffectiveSettings("room").PermissionPolicy);
    }

    private string Project(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static Conversation InsertRoom(AppDatabase db, string id, string workspace)
    {
        var room = new Conversation { Id = id, Title = id, WorkspacePath = workspace };
        db.InsertConversation(room);
        return room;
    }

    private static string AlternateCase(string path) =>
        Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileName(path).ToUpperInvariant());

    private static List<ProjectPreferences> Projects(AppDatabase db) =>
        Read<List<ProjectPreferences>>(db, "projects");

    private static List<SavedDraft> Drafts(AppDatabase db) =>
        Read<List<SavedDraft>>(db, "drafts").OrderBy(d => d.Room, StringComparer.Ordinal).ToList();

    private static Dictionary<string, string> RoomPermissions(AppDatabase db) =>
        Read<Dictionary<string, string>>(db, "rooms");

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private static T Read<T>(AppDatabase db, string section)
    {
        using var preferences = JsonDocument.Parse(JsonSerializer.Serialize(db.GetWorkspacePreferences()));
        return JsonSerializer.Deserialize<T>(preferences.RootElement.GetProperty(section).GetRawText(), ReadOptions)!;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
