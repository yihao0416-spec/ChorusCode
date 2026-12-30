using System.Diagnostics;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;

namespace AgentCollab.Tests;

public class ExtendedFeaturesTests
{
    private static async Task RunGitAsync(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        await proc.WaitForExitAsync();
        Assert.Equal(0, proc.ExitCode);
    }

    [Fact]
    public void GenericStreamJsonDriver_BuildArgs_MatchesGrokAndQoderFlavors()
    {
        var grokReq = new AgentRunRequest(
            ConversationId: "c1",
            Agent: new AgentConfig { Id = "grok", Name = "Grok", Handle = "grok", CommandPath = "grok.exe", DefaultModel = "grok-4" },
            WorkingDirectory: ".",
            Prompt: "hi",
            ProviderSessionId: "s-grok",
            CancellationToken: CancellationToken.None,
            PermissionPolicy: PermissionPolicies.Auto);
        var grokArgs = GenericStreamJsonDriver.BuildArgs(grokReq);
        Assert.Contains("-p", grokArgs);
        Assert.Contains("stream-json", grokArgs);
        Assert.Contains("--include-partial-messages", grokArgs);
        Assert.Contains("--always-approve", grokArgs);
        Assert.Contains("-r", grokArgs);
        Assert.Contains("s-grok", grokArgs);
        Assert.Contains("-m", grokArgs);
        Assert.Contains("grok-4", grokArgs);

        var qoderReq = new AgentRunRequest(
            ConversationId: "c2",
            Agent: new AgentConfig { Id = "qoder_cn", Name = "Qoder CN", Handle = "qoder_cn", CommandPath = "qoderclicn.exe" },
            WorkingDirectory: ".",
            Prompt: "hi",
            ProviderSessionId: null,
            CancellationToken: CancellationToken.None,
            PermissionPolicy: PermissionPolicies.Auto);
        var qoderArgs = GenericStreamJsonDriver.BuildArgs(qoderReq);
        Assert.Contains("--dangerously-skip-permissions", qoderArgs);
        Assert.DoesNotContain("--always-approve", qoderArgs);

        var genericSafeReq = new AgentRunRequest(
            ConversationId: "c3",
            Agent: new AgentConfig { Id = "gemini", Name = "Gemini CLI", Handle = "gemini", CommandPath = "gemini.exe" },
            WorkingDirectory: ".",
            Prompt: "hi",
            ProviderSessionId: "g1",
            CancellationToken: CancellationToken.None,
            PermissionPolicy: PermissionPolicies.Safe);
        var genericArgs = GenericStreamJsonDriver.BuildArgs(genericSafeReq);
        Assert.Contains("--resume", genericArgs);
        Assert.Contains("g1", genericArgs);
        Assert.DoesNotContain("-y", genericArgs);
    }

    [Fact]
    public void GenericStreamJsonDriver_ParseLine_HandlesMultipleShapes()
    {
        bool txt = false, thk = false;

        // 1. Generic/Gemini session + message
        var msgEvents = GenericStreamJsonDriver.ParseLine(
            """{"type":"message","role":"assistant","session_id":"gem-1","content":"Hello"}""",
            ref txt, ref thk);
        Assert.Contains(msgEvents, e => e.Kind == AgentEventKind.SessionStarted && e.SessionId == "gem-1");
        Assert.Contains(msgEvents, e => e.Kind == AgentEventKind.TextDelta && e.Text == "Hello");
        Assert.True(txt);

        // 2. Final response event (does not duplicate already-streamed text)
        var resEvents = GenericStreamJsonDriver.ParseLine(
            """{"type":"result","response":"Hello"}""",
            ref txt, ref thk);
        Assert.Contains(resEvents, e => e.Kind == AgentEventKind.TurnCompleted);

        // 3. Claude-compatible stream_event delegation
        bool txt2 = false, thk2 = false;
        var claudeEvents = GenericStreamJsonDriver.ParseLine(
            """{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"World"}}}""",
            ref txt2, ref thk2);
        Assert.Contains(claudeEvents, e => e.Kind == AgentEventKind.TextDelta && e.Text == "World");

        // 4. Plain-text fallback
        var plainEvents = GenericStreamJsonDriver.ParseLine("plain output line", ref txt2, ref thk2);
        Assert.Contains(plainEvents, e => e.Kind == AgentEventKind.TextDelta && e.Text == "plain output line\n");
    }

    [Fact]
    public void WorkspaceToolService_ProjectRules_SavesReadsAndRejectsInvalidNames()
    {
        var root = Path.Combine(Path.GetTempPath(), $"chorus-rules-{Guid.NewGuid():N}");
        var ws = Path.Combine(root, "ws");
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(ws);

        try
        {
            var svc = new WorkspaceToolService(data);
            var savedChorus = svc.SaveProjectRuleFile(ws, "CHORUS.md", "# Project Rules\nUse clean architecture.");
            var savedAgents = svc.SaveProjectRuleFile(ws, "AGENTS.md", "Keep tests green.");

            Assert.Equal("CHORUS.md", savedChorus.FileName);
            Assert.Equal("AGENTS.md", savedAgents.FileName);

            var (resp, combined) = svc.LoadProjectRules(ws, autoInjectEnabled: true);
            Assert.True(resp.AutoInjectProjectRules);
            Assert.Equal(2, resp.DetectedFiles.Count);
            Assert.Contains("Use clean architecture", resp.ChorusMdContent);
            Assert.Contains("Keep tests green", resp.AgentsMdContent);
            Assert.Contains("CHORUS.md", combined);
            Assert.Contains("AGENTS.md", combined);

            var (disabledResp, _) = svc.LoadProjectRules(ws, autoInjectEnabled: false);
            Assert.False(disabledResp.AutoInjectProjectRules);

            Assert.Throws<InvalidOperationException>(() => svc.SaveProjectRuleFile(ws, "../evil.md", "bad"));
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
    public void AppDatabase_PromptRecipes_CustomPresets_Search_AndMarkdownExport()
    {
        var data = Path.Combine(Path.GetTempPath(), $"chorus-extdb-{Guid.NewGuid():N}");
        try
        {
            var db = new AppDatabase(data);

            // Seeded recipes exist
            var initialRecipes = db.GetPromptRecipes();
            Assert.True(initialRecipes.Count >= 4);

            var custom = db.UpsertPromptRecipe(new PromptRecipe
            {
                Title = "API Security Audit",
                Category = "Security",
                Content = "Check auth and SQL injection across endpoints."
            });
            Assert.Contains(db.GetPromptRecipes(), r => r.Id == custom.Id && r.Title == "API Security Audit");
            Assert.True(db.DeletePromptRecipe(custom.Id));
            Assert.DoesNotContain(db.GetPromptRecipes(), r => r.Id == custom.Id);

            // Custom preset CRUD
            var preset = db.UpsertCustomPreset(new TeamPreset(
                Id: "",
                Name: "Frontend Duo",
                Description: "2 devs",
                GroupMode: "broadcast",
                UseWorktree: false,
                Roles: [new PresetRoleTemplate("UI", "Build UI", true)],
                IsCustom: true));
            Assert.True(preset.IsCustom);
            Assert.Contains(db.GetCustomPresets(), p => p.Id == preset.Id && p.Name == "Frontend Duo");
            Assert.True(db.DeleteCustomPreset(preset.Id));

            // Global search & Markdown export
            db.InsertConversation(new Conversation
            {
                Id = "conv-ext",
                Title = "Payment Refactor",
                Kind = "group",
                GroupMode = "mention",
                WorkspacePath = @"E:\repo\demo",
                CreatedAt = "2026-12-01T10:00:00Z",
                UpdatedAt = "2026-12-01T10:00:00Z"
            });
            var m1 = db.InsertMessage(new ChatMessage
            {
                ConversationId = "conv-ext",
                SenderType = "user",
                SenderName = "我",
                Content = "Please inspect idempotency_token handling.",
                CreatedAt = "2026-12-01T10:01:00Z"
            });

            var hits = db.SearchMessagesGlobal("idempotency_token", 10);
            Assert.Single(hits);
            Assert.Equal("conv-ext", hits[0].ConversationId);
            Assert.Equal(m1.Id, hits[0].MessageId);
            var m2 = db.InsertMessage(new ChatMessage
            {
                ConversationId = "conv-ext", SenderType = "agent", SenderName = "审阅",
                Content = "长文", Thinking = new string('甲', 200) + "🌟" + new string('乙', 47) + "A%_\nB"
            });
            var found = Assert.Single(db.SearchMessagesGlobal("a%_\nB", project: @"e:\repo\demo", role: "审阅"));
            Assert.Equal(m2.Id, found.MessageId);
            Assert.Contains("A%_ B", found.Snippet);
            Assert.DoesNotContain("甲", found.Snippet);
            Assert.Equal(found.Snippet, System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(found.Snippet)));
            Assert.Empty(db.SearchMessagesGlobal("a%_\nB", project: "other"));
            Assert.Empty(db.SearchMessagesGlobal("a%_\nB", role: "我"));
            Assert.Throws<OperationCanceledException>(() => db.SearchMessagesGlobal("Payment", ct: new CancellationToken(true)));
            Assert.Equal(2, db.SearchMessagesGlobal("Payment").Count);
            var largeQuery = string.Concat(Enumerable.Repeat("中文%_a", 9000));
            Assert.Empty(db.SearchMessagesGlobal(largeQuery));
            var largeMessage = db.InsertMessage(new ChatMessage { ConversationId = "conv-ext", Thinking = largeQuery });
            Assert.Equal(largeMessage.Id, Assert.Single(db.SearchMessagesGlobal(largeQuery)).MessageId);

            var md = db.BuildConversationMarkdownExport("conv-ext");
            Assert.NotNull(md);
            Assert.Contains("# Payment Refactor", md);
            Assert.Contains("idempotency_token", md);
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
    public async Task GitWorktreeService_AuditWorktreesAsync_DetectsCrossBranchConflictsAndOrphans()
    {
        var root = Path.Combine(Path.GetTempPath(), $"chorus-wtaudit-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(root, "_data");
        var repoDir = Path.Combine(root, "repo");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(dataDir);

        try
        {
            await RunGitAsync(repoDir, "init");
            await RunGitAsync(repoDir, "config", "user.email", "test@chorus.local");
            await RunGitAsync(repoDir, "config", "user.name", "ChorusTest");
            await File.WriteAllTextAsync(Path.Combine(repoDir, "shared.cs"), "public class Shared {}\n");
            await RunGitAsync(repoDir, "add", ".");
            await RunGitAsync(repoDir, "commit", "-m", "init");

            var svc = new GitWorktreeService(dataDir);
            var (ok1, wt1, b1, err1) = await svc.CreateWorktreeAsync(repoDir, "agent-a");
            var (ok2, wt2, b2, err2) = await svc.CreateWorktreeAsync(repoDir, "agent-b");
            Assert.True(ok1, err1);
            Assert.True(ok2, err2);

            await File.WriteAllTextAsync(Path.Combine(wt1, "shared.cs"), "public class Shared { int A; }\n");
            await File.WriteAllTextAsync(Path.Combine(wt2, "shared.cs"), "public class Shared { int B; }\n");

            var linkedConvs = new List<Conversation>
            {
                new() { Id = "c1", Title = "Linked Conv", Kind = "group", WorktreePath = wt1, CreatedAt = "t", UpdatedAt = "t" }
            };

            var audit = await svc.AuditWorktreesAsync(repoDir, linkedConvs);
            Assert.True(audit.IsGitRepo);
            Assert.Equal(3, audit.Worktrees.Count); // main + wt1 + wt2
            Assert.Contains(audit.Worktrees, w => w.Branch == b1 && !w.IsOrphan && w.ConversationId == "c1");
            Assert.Contains(audit.Worktrees, w => w.Branch == b2 && w.IsOrphan);
            Assert.Contains(audit.Conflicts, c => c.FilePath == "shared.cs" && c.Branches.Contains(b1) && c.Branches.Contains(b2));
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
    public async Task AppDatabase_UpdateMemberRuntime_SwitchesAgentAndResetsContext_AndFileAttachmentSaves()
    {
        var root = Path.Combine(Path.GetTempPath(), $"chorus-ux-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var db = new AppDatabase(root);
            db.UpsertAgent(new AgentConfig { Id = "claude", Name = "Claude Code", Handle = "claude", Driver = AgentDriverType.Claude, Installed = true, Enabled = true });
            db.UpsertAgent(new AgentConfig { Id = "codex", Name = "Codex CLI", Handle = "codex", Driver = AgentDriverType.Codex, Installed = true, Enabled = true });

            db.InsertConversation(new Conversation
            {
                Id = "conv-switch",
                Title = "Switch Test",
                Kind = "direct",
                GroupMode = "mention",
                WorkspacePath = root,
                CreatedAt = "2026-12-02T10:00:00Z",
                UpdatedAt = "2026-12-02T10:00:00Z"
            });

            var mem = db.UpsertMember(new ConversationMember
            {
                Id = "mem-1",
                ConversationId = "conv-switch",
                AgentId = "claude",
                ProviderSessionId = "sess-old",
                LastSeenMessageId = 42,
                ModelOverride = "claude-sonnet-4-5",
                SortOrder = 0
            });
            Assert.Equal("claude", mem.AgentId);

            // Switch agent mid-conversation: clear provider session + reset lastSeenMessageId = 0 + clear stale model
            db.UpdateMemberRuntime(
                mem.Id,
                agentId: "codex",
                clearSession: true,
                lastSeenMessageId: 0,
                modelOverride: "",
                memberHandle: "codex"
            );

            var reloaded = db.GetMember(mem.Id);
            Assert.NotNull(reloaded);
            Assert.Equal("codex", reloaded.AgentId);
            Assert.Equal("", reloaded.ProviderSessionId);
            Assert.Equal(0, reloaded.LastSeenMessageId);
            Assert.Equal("", reloaded.ModelOverride);

            // Message delete helper works cleanly
            var errMsg = db.InsertMessage(new ChatMessage
            {
                ConversationId = "conv-switch",
                SenderType = "agent",
                SenderAgentId = "codex",
                SenderName = "Codex CLI",
                Content = "[错误] timeout",
                Status = MessageStatuses.Error,
                CreatedAt = "2026-12-02T10:02:00Z"
            });
            Assert.NotNull(db.GetMessage(errMsg.Id));
            Assert.True(db.DeleteMessage(errMsg.Id));
            Assert.Null(db.GetMessage(errMsg.Id));

            // Dragged file attachment upload saves and resolves safely
            var wsSvc = new WorkspaceToolService(root);
            var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("console.log('hello');"));
            var fileRef = await wsSvc.SaveBase64FileAsync($"data:text/javascript;base64,{b64}", "demo.js");
            Assert.Equal("file", fileRef.Kind);
            Assert.Equal("demo.js", fileRef.FileName);
            Assert.True(File.Exists(fileRef.LocalPath));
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
    public async Task Orchestrator_ClearAndRestoreCheckpoint_ManageMemberContextCleanly_AndHandlesDeduplicate()
    {
        var root = Path.Combine(Path.GetTempPath(), $"chorus-orch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var db = new AppDatabase(root);
            var bus = new EventBus();
            var git = new GitWorktreeService(root);
            var wsSvc = new WorkspaceToolService(root);
            var approvals = new ApprovalService(bus);
            var acp = new AcpAgentDriver(approvals);
            var drivers = Array.Empty<IAgentDriver>();
            var delegation = new DelegationService(db, bus, git, drivers);
            var orch = new GroupChatOrchestrator(db, bus, delegation, git, wsSvc, approvals, acp, drivers);

            db.UpsertAgent(new AgentConfig { Id = "claude", Name = "Claude", Handle = "claude", Driver = AgentDriverType.Claude, Installed = true, Enabled = true });
            db.InsertConversation(new Conversation
            {
                Id = "conv-orch",
                Title = "Orch Context Test",
                Kind = "group",
                GroupMode = "mention",
                WorkspacePath = root,
                CreatedAt = "2026-12-02T10:00:00Z",
                UpdatedAt = "2026-12-02T10:00:00Z"
            });
            var mem = db.UpsertMember(new ConversationMember
            {
                Id = "mem-orch",
                ConversationId = "conv-orch",
                AgentId = "claude",
                ProviderSessionId = "sess-before",
                LastSeenMessageId = 1,
                SortOrder = 0
            });
            var u1 = db.InsertMessage(new ChatMessage
            {
                ConversationId = "conv-orch",
                SenderType = "user",
                SenderName = "你",
                Content = "step 1",
                CreatedAt = "2026-12-02T10:01:00Z"
            });
            _ = db.InsertMessage(new ChatMessage
            {
                ConversationId = "conv-orch",
                SenderType = "agent",
                SenderAgentId = "claude",
                SenderName = "Claude",
                Content = "reply 1",
                CreatedAt = "2026-12-02T10:02:00Z"
            });

            // 1. /clear inserts divider and advances lastSeenMessageId past that divider
            var (okClear, _, sysClear) = await orch.ExecuteSlashCommandAsync("conv-orch", "/clear");
            Assert.True(okClear);
            Assert.NotNull(sysClear);
            var afterClear = db.GetMember(mem.Id)!;
            Assert.Equal("", afterClear.ProviderSessionId);
            Assert.True(afterClear.LastSeenMessageId >= sysClear!.Id);
            Assert.Empty(db.GetMessages("conv-orch", afterClear.LastSeenMessageId));

            // 2. RestoreCheckpointAsync with TruncateMessagesAfter resets lastSeenMessageId = 0 and clears providerSessionId
            db.UpdateMemberRuntime(mem.Id, providerSessionId: "sess-later", lastSeenMessageId: 99);
            db.InsertCheckpoint(new CheckpointRecord
            {
                Id = "cp-1",
                ConversationId = "conv-orch",
                MessageId = u1.Id,
                WorkingDirectory = root,
                Summary = "snap",
                CreatedAt = "2026-12-02T10:01:00Z"
            });

            var (okCp, _, _) = await orch.RestoreCheckpointAsync("conv-orch", "cp-1", new RestoreCheckpointRequest(RestoreFiles: false, TruncateMessagesAfter: true));
            Assert.True(okCp);
            var afterRestore = db.GetMember(mem.Id)!;
            Assert.Equal("", afterRestore.ProviderSessionId);
            Assert.Equal(0, afterRestore.LastSeenMessageId);

            // 3. MakeUniqueMemberHandle deduplicates collisions
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "coder" };
            Assert.Equal("coder-2", AgentCollab.Server.ServerHost.MakeUniqueMemberHandle(used, "coder", "claude"));
            Assert.Equal("coder-3", AgentCollab.Server.ServerHost.MakeUniqueMemberHandle(used, "@coder", "claude"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }
}
