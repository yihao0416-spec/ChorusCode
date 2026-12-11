using System.Text;
using System.Text.Json;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;
using Microsoft.Data.Sqlite;

namespace AgentCollab.Tests;

public sealed class RecoveryAndPrivacyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("chorus-regression-").FullName;

    [Fact]
    public void LegacySecretsMigrateAndRemainAvailableToDriversOnly()
    {
        var db = new AppDatabase(_root);
        db.UpsertAgent(new AgentConfig { Id = "fixture", Name = "fixture", Handle = "local" });
        var testKey = Guid.NewGuid().ToString("N");
        var testEnv = Guid.NewGuid().ToString("N");
        using (var connection = new SqliteConnection($"Data Source={db.DbPath}"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE agents SET custom_api_key=$key, env_vars_json=$env";
            cmd.Parameters.AddWithValue("$key", testKey);
            cmd.Parameters.AddWithValue("$env", JsonSerializer.Serialize(new { TEST_TOKEN = testEnv }));
            cmd.ExecuteNonQuery();
        }

        db = new AppDatabase(_root);
        var config = db.GetAgent("fixture")!;
        Assert.Equal(testKey, config.CustomApiKey);
        Assert.Equal(testEnv, config.EnvVars["TEST_TOKEN"]);
        var json = JsonSerializer.Serialize(config, JsonSerializerOptions.Web);
        Assert.DoesNotContain(testKey, json);
        Assert.DoesNotContain(testEnv, json);
        Assert.Contains("TEST_TOKEN", json);
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(_root, "agent-collab.db*"))
        {
            var bytes = Encoding.Latin1.GetString(File.ReadAllBytes(file));
            Assert.DoesNotContain(testKey, bytes);
            Assert.DoesNotContain(testEnv, bytes);
        }
        config.CustomApiKey = "replacement";
        db.UpsertAgent(config);
        Assert.Equal("replacement", new AppDatabase(_root).GetAgent("fixture")!.CustomApiKey);
    }

    [Fact]
    public void RestartFinalizesOnlyUnfinishedRepliesAndTasks()
    {
        var db = new AppDatabase(_root);
        db.UpsertAgent(new AgentConfig { Id = "fixture", Name = "fixture", Handle = "local" });
        db.InsertConversation(new Conversation { Id = "room", WorkspacePath = _root });
        var partial = db.InsertMessage(new ChatMessage { ConversationId = "room", SenderType = "agent", Content = "partial", Status = MessageStatuses.Streaming });
        var complete = db.InsertMessage(new ChatMessage { ConversationId = "room", SenderType = "agent", Content = "done", Status = MessageStatuses.Completed });
        db.InsertTask(new DelegationTask { Id = "task", ConversationId = "room", TargetAgentId = "fixture", Status = TaskStatuses.Running });
        var restored = new AppDatabase(_root);
        Assert.Equal(MessageStatuses.Cancelled, restored.GetMessage(partial.Id)!.Status);
        Assert.Equal("partial", restored.GetMessage(partial.Id)!.Content);
        Assert.Equal(MessageStatuses.Completed, restored.GetMessage(complete.Id)!.Status);
        Assert.Equal(TaskStatuses.Cancelled, restored.GetTask("task")!.Status);
    }

    [Fact]
    public void FileSnippetsReadOnlyChildrenOfTheRequestedWorkspace()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(_root, "repo-other")).FullName;
        File.WriteAllText(Path.Combine(workspace, "note"), "inside");
        File.WriteAllText(Path.Combine(sibling, "note"), "outside");
        var tools = new WorkspaceToolService(_root);
        Assert.Contains("inside", tools.ReadFileContextSnippet(workspace, "note"));
        Assert.Null(tools.ReadFileContextSnippet(workspace, "../repo-other/note"));
        Assert.Null(tools.ReadFileContextSnippet(workspace, Path.Combine(sibling, "note")));
    }

    [Fact]
    public void PagesKeepStableBoundariesWithGapsFromOtherRooms()
    {
        var db = new AppDatabase(_root);
        foreach (var id in new[] { "a", "b" }) db.InsertConversation(new Conversation { Id = id, WorkspacePath = _root });
        for (var i = 0; i < 53; i++)
            foreach (var id in new[] { "a", "b" }) db.InsertMessage(new ChatMessage { ConversationId = id, Content = i.ToString() });
        var latest = db.GetMessagePage("a");
        Assert.Equal(50, latest.Messages.Count);
        Assert.True(latest.HasOlder);
        Assert.False(latest.HasNewer);
        var first = db.GetMessagePage("a", before: latest.Messages[0].Id);
        Assert.Equal(3, first.Messages.Count);
        Assert.True(first.HasNewer);
        Assert.False(first.HasOlder);
        Assert.Equal(latest.Messages.Select(m => m.Id), db.GetMessagePage("a", after: first.Messages[^1].Id).Messages.Select(m => m.Id));
        db.SetLastViewed("a");
        db.TouchConversation("b");
        Assert.Equal("a", db.GetLastViewed());
        db.DeleteConversation("a");
        Assert.Null(db.GetLastViewed());
    }

    [Fact]
    public void AgentModelDiscoveryStatusIsPersistedAcrossReads()
    {
        var db = new AppDatabase(_root);
        db.UpsertAgent(new AgentConfig
        {
            Id = "catalog-fixture", Name = "Relay", Handle = "relay", Driver = AgentDriverType.OpenAiCompatible,
            IsCustom = true, ModelDiscoveryStatus = "API 返回 2 个模型",
            AvailableModels = [new AgentModelOption("model-a", "Model A", "custom-endpoint")]
        });
        Assert.Equal("API 返回 2 个模型", Assert.Single(db.GetAgents(), a => a.Id == "catalog-fixture").ModelDiscoveryStatus);
        Assert.Single(db.GetAgent("catalog-fixture")!.AvailableModels);
    }

    [Fact]
    public void ABackgroundProbeCannotOverwriteAnEditOrReviveADeletedAgent()
    {
        var db = new AppDatabase(_root);
        db.UpsertAgent(new AgentConfig { Id = "fixture", Name = "fixture", Handle = "local", IsCustom = true });
        var before = db.GetAgent("fixture")!;
        var probe = db.GetAgent("fixture")!;
        var userEdit = db.GetAgent("fixture")!;
        userEdit.DefaultModel = "new-model";
        db.UpsertAgent(userEdit);
        Assert.False(db.SaveAgentProbe(probe, before));
        Assert.Equal("new-model", db.GetAgent("fixture")!.DefaultModel);
        db.DeleteAgent("fixture");
        Assert.False(db.SaveAgentProbe(probe, before));
        Assert.Null(db.GetAgent("fixture"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }
}
