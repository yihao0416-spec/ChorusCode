using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;

namespace AgentCollab.Tests;

public class WorkspaceAndStatsTests
{
    [Fact]
    public void WorkspaceToolService_SearchesFilesAndBlocksTraversal()
    {
        var root = Path.Combine(Path.GetTempPath(), $"chorus-ws-{Guid.NewGuid():N}");
        var ws = Path.Combine(root, "ws");
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(Path.Combine(ws, "src"));
        Directory.CreateDirectory(Path.Combine(ws, "node_modules", "pkg"));
        File.WriteAllText(Path.Combine(ws, "src", "Program.cs"), "Console.WriteLine(\"hi\");");
        File.WriteAllText(Path.Combine(ws, "node_modules", "pkg", "ignore.js"), "ignored");

        try
        {
            var svc = new WorkspaceToolService(data);
            var files = svc.SearchWorkspaceFiles(ws, "Program", 20);
            Assert.Single(files);
            Assert.Equal("src/Program.cs", files[0].RelativePath);

            var ignored = svc.SearchWorkspaceFiles(ws, "ignore", 20);
            Assert.Empty(ignored);

            var snippet = svc.ReadFileContextSnippet(ws, "src/Program.cs");
            Assert.NotNull(snippet);
            Assert.Contains("Console.WriteLine", snippet);

            Assert.Null(svc.ReadFileContextSnippet(ws, "../../Windows/System32/drivers/etc/hosts"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task WorkspaceToolService_SavesPngAndResolvesSafely()
    {
        var data = Path.Combine(Path.GetTempPath(), $"chorus-img-{Guid.NewGuid():N}");
        try
        {
            var svc = new WorkspaceToolService(data);
            // 1x1 transparent PNG base64
            var b64 = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
            var refItem = await svc.SaveBase64ImageAsync(b64, "shot.png");

            Assert.Equal("image", refItem.Kind);
            Assert.True(File.Exists(refItem.LocalPath));
            var storedName = Path.GetFileName(refItem.LocalPath);
            Assert.Equal(Path.GetFullPath(refItem.LocalPath), svc.ResolveAttachmentPath(storedName));
        }
        finally
        {
            if (Directory.Exists(data))
            {
                try { Directory.Delete(data, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task ApprovalService_HandlesApproveAndReject()
    {
        var bus = new EventBus();
        var approvals = new ApprovalService(bus);

        var tApprove = approvals.RequestApprovalAsync("c1", "kimi", "Kimi", "Write file", "foo.cs", CancellationToken.None);
        var pending = approvals.GetPending("c1");
        Assert.Single(pending);
        Assert.True(approvals.ResolveApproval(pending[0].Id, true));
        Assert.True(await tApprove);

        var tReject = approvals.RequestApprovalAsync("c1", "kimi", "Kimi", "Write file", "bar.cs", CancellationToken.None);
        var pending2 = approvals.GetPending("c1");
        Assert.Single(pending2);
        Assert.True(approvals.ResolveApproval(pending2[0].Id, false));
        Assert.False(await tReject);
    }

    [Fact]
    public void UsageStats_AndTeamPresets_WorkCleanly()
    {
        var data = Path.Combine(Path.GetTempPath(), $"chorus-stats-{Guid.NewGuid():N}");
        try
        {
            var db = new AppDatabase(data);
            db.UpsertAgent(new AgentConfig { Id = "claude", Name = "Claude Code", Handle = "claude", Color = "#D97757" });
            db.InsertConversation(new Conversation { Id = "c1", Title = "Test", Kind = "group", CreatedAt = "t", UpdatedAt = "t" });

            var msg = db.InsertMessage(new ChatMessage
            {
                ConversationId = "c1",
                SenderType = "agent",
                SenderAgentId = "claude",
                SenderName = "Claude Code",
                SenderColor = "#D97757",
                Content = "done",
                DurationMs = 1500,
                InputTokens = 120,
                OutputTokens = 80,
                CostUsd = 0.012,
                CreatedAt = "t"
            });
            Assert.True(msg.Id > 0);

            db.InsertMessage(new ChatMessage { ConversationId = "c1", SenderType = "agent",
                SenderAgentId = "claude", Status = MessageStatuses.Streaming });
            Assert.Single(db.UsageBreakdown("agent", msg.Id));
            Assert.Empty(db.UsageBreakdown("agent", long.MaxValue));
            Assert.Equal(1, db.GetUsageStats("c1").TotalTurns);
            var stats = db.GetUsageStats();
            Assert.Equal(1, stats.TotalTurns);
            Assert.Equal(1500, stats.TotalDurationMs);
            Assert.Equal(200, stats.TotalInputTokens + stats.TotalOutputTokens);
            Assert.Single(stats.ByAgent);

            var presets = WorkspaceToolService.GetBuiltInPresets();
            Assert.Equal(2, presets.Count);
            Assert.Equal("team_moderator_core", presets[0].Id);
            Assert.Equal(GroupModes.Moderator, presets[0].GroupMode);
            Assert.Equal(3, presets[0].Roles.Count);
            Assert.Equal("team_mention_full", presets[1].Id);
            Assert.Equal(GroupModes.Moderator, presets[1].GroupMode);
            Assert.Equal(new[] { "lead", "architect", "frontend", "backend", "reviewer", "qa" },
                presets[1].Roles.Select(role => role.Handle));
            Assert.Equal("lead", Assert.Single(presets[1].Roles, role => role.IsModerator).Handle);
            Assert.All(presets[1].Roles, role => Assert.DoesNotContain("@coder", role.RolePrompt));
            Assert.Equal(new[] { "lead", "coder", "reviewer" }, presets[0].Roles.Select(role => role.Handle));
        }
        finally
        {
            if (Directory.Exists(data))
            {
                try { Directory.Delete(data, recursive: true); } catch { }
            }
        }
    }
}
