using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;

namespace AgentCollab.Tests;

public class ConversationMemoryTests
{
    private static readonly JsonSerializerOptions CamelOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public async Task BuildTransferMemory_CoversLongHistoryAndKeepsRecentBounded()
    {
        var root = Directory.CreateTempSubdirectory("chorus-memory-long-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, out var member);
            AddMessage(db, room.Id, "user", "必须保留 SQLite 持久化，禁止引入外部付费服务");
            AddMessage(db, room.Id, "Agent", "决定采用方案 A：每次交接都从数据库重建记忆，不缓存。");
            for (var i = 0; i < 520; i++)
                AddMessage(db, room.Id, i % 2 == 0 ? "user" : "Agent", $"第 {i + 2} 条普通消息，用于验证长会话覆盖。");
            AddMessage(db, room.Id, "Agent", "当前实现尚未验证并发写入；待确认是否需要迁移旧表。");
            var last = AddMessage(db, room.Id, "user", "请继续处理剩余事项。");

            var orch = CreateOrchestrator(db, root);
            var memory = await orch.BuildTransferMemoryAsync(room, member, last.Id);

            Assert.Equal(524, memory.MessageCount);
            Assert.True(memory.Summary.Length <= 4800, $"summary length {memory.Summary.Length}");
            Assert.Contains("SQLite 持久化", memory.Summary);
            Assert.Contains("用户要求", memory.Summary);
            Assert.Contains("决策", memory.Summary);
            Assert.Contains("方案 A", memory.Summary);
            Assert.Contains("待确认", memory.Summary);
            Assert.Contains("524", memory.Summary);
            Assert.InRange(memory.Recent.Count, 1, 16);
            Assert.Equal(last.Id, memory.Recent[^1].Id);
            Assert.Equal(memory.Recent.Select(m => m.Id).OrderBy(id => id), memory.Recent.Select(m => m.Id));
            Assert.True(RecentFootprint(memory.Recent) <= 6000, $"recent footprint {RecentFootprint(memory.Recent)}");
            Assert.DoesNotContain(memory.Recent, m => m.Content.Contains("SQLite 持久化"));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task BuildTransferMemory_StripsThinkingAndVerboseToolsWithoutMutatingDatabase()
    {
        var root = Directory.CreateTempSubdirectory("chorus-memory-tools-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, out var member);
            var attachments = new List<AttachmentRef>
            {
                new("att1", "diagram.png", @"C:\tmp\diagram.png", "/api/attachments/att1", "image"),
                new("att2", "report.pdf", @"C:\tmp\report.pdf", "/api/attachments/att2", "file")
            };
            var hugeOutput = new string('x', 60_000);
            var tools = new List<ToolCallEntry>
            {
                new() { Id = "t1", Name = "read_file", Input = "{\"path\":\"src/a.cs\"}", Status = "completed" },
                new() { Id = "t2", Name = "shell", Input = "dotnet test tests/AgentCollab.Tests/AgentCollab.Tests.csproj", Output = "Passed! - Failed: 0", Status = "completed" },
                new() { Id = "t3", Name = "write_file", Input = "{\"path\":\"src/b.cs\"}", Output = hugeOutput, Status = "completed" }
            };
            for (var i = 0; i < 9; i++)
                tools.Add(new ToolCallEntry { Id = $"x{i}", Name = "edit_file", Input = "{\"path\":\"src/bulk" + i + ".cs\"}", Output = hugeOutput, Status = "completed" });

            // A missing entry in an older payload must not hide its valid siblings.
            AddMessage(db, room.Id, "user", "分析图表并运行测试", attachments: JsonSerializer.Serialize(attachments, CamelOpts).Insert(1, "null,"));
            var toolPayload = JsonSerializer.Serialize(tools, CamelOpts).Insert(1, "null,");
            var agent = AddMessage(db, room.Id, "Agent", "测试已通过，详见报告。",
                thinking: "内部思考不应外泄", toolCalls: toolPayload);
            var last = AddMessage(db, room.Id, "user", "继续");

            var orch = CreateOrchestrator(db, root);
            var memory = await orch.BuildTransferMemoryAsync(room, member, last.Id);

            Assert.Equal(2, memory.AttachmentCount);
            // 2 个附件文件名 + 12 次工具调用涉及的文件（src/a.cs、src/b.cs、src/bulk0..8.cs = 11 个）= 13
            Assert.Equal(13, memory.FileCount);
            var agentClone = Assert.Single(memory.Recent, m => m.Id == agent.Id);
            Assert.NotSame(agent, agentClone);
            Assert.Equal(string.Empty, agentClone.Thinking);
            Assert.True(agentClone.ToolCallsJson.Length < 2500, $"tool json length {agentClone.ToolCallsJson.Length}");
            Assert.DoesNotContain("xxxx", agentClone.ToolCallsJson);
            var condensed = JsonSerializer.Deserialize<List<ToolCallEntry>>(agentClone.ToolCallsJson, CamelOpts)!;
            Assert.InRange(condensed.Count, 1, 4);
            Assert.All(condensed, entry => Assert.Equal(string.Empty, entry.Output));
            var userClone = Assert.Single(memory.Recent, m => m.SenderType == "user" && m.Content.StartsWith("分析图表", StringComparison.Ordinal));
            Assert.Contains("diagram.png", userClone.AttachmentsJson);
            Assert.Contains("report.pdf", userClone.AttachmentsJson);

            // 数据库内消息保持不变
            var stored = db.GetMessage(agent.Id)!;
            Assert.Equal("内部思考不应外泄", stored.Thinking);
            Assert.Contains("xxxx", stored.ToolCallsJson);
            Assert.Contains("write_file", stored.ToolCallsJson);
            Assert.Equal(toolPayload, stored.ToolCallsJson);

            Assert.Contains("最近工具调用与测试", memory.Summary);
            Assert.Contains("dotnet test", memory.Summary);
            Assert.Contains("通过", memory.Summary);
            Assert.Contains("工具调用共", memory.Summary);
            Assert.Contains("附件", memory.Summary);
            Assert.Contains("diagram.png", memory.Summary);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task BuildTransferMemory_CompactStronglyReducesSummaryAndRecentWithinBudget()
    {
        var root = Directory.CreateTempSubdirectory("chorus-memory-compact-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, out var member);
            var requirementPin = AddMessage(db, room.Id, "user", "固定要求：所有时间统一使用 UTC 存储。");
            db.SetPin(room.Id, requirementPin.Id, true, requirement: true);
            var fixedPin = AddMessage(db, room.Id, "user", "记住：用户偏好中文回复。");
            db.SetPin(room.Id, fixedPin.Id, true);

            var big = new string('长', 1500);
            var tools = JsonSerializer.Serialize(Enumerable.Range(0, 8).Select(i => new ToolCallEntry
            {
                Id = $"t{i}",
                Name = i == 7 ? "shell" : "edit_file",
                Input = i == 7 ? "dotnet test ChorusCode.slnx" : "{\"path\":\"src/file" + i + ".cs\"}",
                Output = new string('o', 5000),
                Status = "completed"
            }).ToList(), CamelOpts);
            for (var i = 0; i < 20; i++)
                AddMessage(db, room.Id, i % 2 == 0 ? "user" : "Agent", $"消息 {i}：必须保留关键信息。{big}",
                    thinking: new string('思', 500), toolCalls: tools);
            var last = AddMessage(db, room.Id, "user", "最后确认：按现有方案继续。");

            var orch = CreateOrchestrator(db, root);
            var normal = await orch.BuildTransferMemoryAsync(room, member, last.Id, compact: false);
            var compact = await orch.BuildTransferMemoryAsync(room, member, last.Id, compact: true);

            Assert.True(normal.Summary.Length <= 4800, $"normal summary {normal.Summary.Length}");
            Assert.True(compact.Summary.Length <= 1500, $"compact summary {compact.Summary.Length}");
            Assert.True(compact.Summary.Length < normal.Summary.Length);
            Assert.True(compact.Recent.Count <= normal.Recent.Count);
            Assert.InRange(compact.Recent.Count, 1, 5);
            Assert.All(compact.Recent, m => Assert.True(m.Content.Length <= 260, $"compact content {m.Content.Length}"));
            Assert.True(RecentFootprint(compact.Recent) <= 1800, $"compact footprint {RecentFootprint(compact.Recent)}");
            Assert.True(RecentFootprint(normal.Recent) <= 6000, $"normal footprint {RecentFootprint(normal.Recent)}");

            Assert.Contains("项目要求", normal.Summary);
            Assert.Contains("固定记忆", normal.Summary);
            Assert.Contains("UTC", compact.Summary);
            Assert.Contains("中文", compact.Summary);
            Assert.Contains("固定记忆", compact.Summary);
            Assert.Contains("最近测试", compact.Summary);
            Assert.Equal(normal.MessageCount, compact.MessageCount);
            Assert.Equal(normal.AttachmentCount, compact.AttachmentCount);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task BuildTransferMemory_RespectsCompactAndClearBoundaries()
    {
        var root = Directory.CreateTempSubdirectory("chorus-memory-boundary-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, out var member);
            var orch = CreateOrchestrator(db, root);
            var original = AddMessage(db, room.Id, "user", "原始决策：时间字段统一使用 UTC，禁止本地时区。");
            db.SetPin(room.Id, original.Id, true, requirement: true);
            var old1 = AddMessage(db, room.Id, "user", "旧的无关命令：临时探索方案 ZZZ，不需要继续。");
            var old2 = AddMessage(db, room.Id, "Agent", "旧的探索回复：方案 ZZZ 未采用。");
            for (var i = 0; i < 4; i++)
                AddMessage(db, room.Id, "user", $"压缩前的普通消息 {i}");

            var compactResult = await orch.ExecuteSlashCommandAsync(room.Id, "/compact");
            Assert.True(compactResult.Ok);
            var afterCompact = AddMessage(db, room.Id, "user", "压缩后的新指令：继续实现。");

            var memoryAfterCompact = await orch.BuildTransferMemoryAsync(room, member, afterCompact.Id);
            Assert.Equal(8, memoryAfterCompact.MessageCount);
            Assert.Contains("上下文边界：沿用最近一次 /compact", memoryAfterCompact.Summary);
            Assert.Contains("固定记忆", memoryAfterCompact.Summary);
            Assert.Contains("原始决策", memoryAfterCompact.Summary);
            Assert.Contains(memoryAfterCompact.Recent, m => m.Id == original.Id);
            Assert.Contains(memoryAfterCompact.Recent, m => m.Id == afterCompact.Id);
            Assert.DoesNotContain(memoryAfterCompact.Recent, m => m.Id == old1.Id || m.Id == old2.Id);
            Assert.DoesNotContain("方案 ZZZ 未采用", memoryAfterCompact.Summary);

            // /compact 之后仍可按 query 检索压缩前的旧消息
            var queried = await orch.BuildTransferMemoryAsync(room, member, afterCompact.Id, query: "临时探索方案 ZZZ");
            Assert.Contains("旧消息检索", queried.Summary);
            Assert.Contains("方案 ZZZ", queried.Summary);
            Assert.Contains(queried.Recent, m => m.Id == old1.Id || m.Id == old2.Id);

            db.InsertTask(new DelegationTask { Id = "old", ConversationId = room.Id, TargetAgentId = member.AgentId,
                Title = "PRE_RESET_DELEGATION", CreatedAt = DateTimeOffset.UtcNow.AddHours(-1).ToString("O") });
            var cleared = await orch.ExecuteSlashCommandAsync(room.Id, "/clear");
            Assert.True(cleared.Ok);
            var memoryAfterClear = await orch.BuildTransferMemoryAsync(room, member, cleared.SystemMessage!.Id);
            Assert.Equal(0, memoryAfterClear.MessageCount);
            Assert.Empty(memoryAfterClear.Recent);
            Assert.Contains("上下文边界：最近一次 /clear", memoryAfterClear.Summary);
            Assert.DoesNotContain("原始决策", memoryAfterClear.Summary);
            Assert.DoesNotContain("PRE_RESET_DELEGATION", memoryAfterClear.Summary);

            var newStart = AddMessage(db, room.Id, "user", "全新的会话主题：整理发布说明。");
            var memoryAfterNewStart = await orch.BuildTransferMemoryAsync(room, member, newStart.Id, query: "旧时区规则");
            Assert.Equal(1, memoryAfterNewStart.MessageCount);
            Assert.DoesNotContain(memoryAfterNewStart.Recent, m => m.Id == original.Id);
            Assert.DoesNotContain("原始决策", memoryAfterNewStart.Summary);
            Assert.Contains("未检索到匹配的历史消息", memoryAfterNewStart.Summary);
            Assert.Contains(memoryAfterNewStart.Recent, m => m.Id == newStart.Id);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task BuildTransferMemory_RetrievesOldMessagesByQueryAndRebuildsForNewQuery()
    {
        var root = Directory.CreateTempSubdirectory("chorus-memory-query-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, out var member);
            var target = AddMessage(db, room.Id, "user", "数据库迁移必须保持 schema_v2 向后兼容，回滚脚本放在 scripts/rollback.sql。");
            for (var i = 0; i < 40; i++)
                AddMessage(db, room.Id, i % 2 == 0 ? "user" : "Agent", $"普通进展消息 {i}：继续推进。");
            var last = AddMessage(db, room.Id, "user", "收尾。");

            var orch = CreateOrchestrator(db, root);
            var plain = await orch.BuildTransferMemoryAsync(room, member, last.Id);
            Assert.DoesNotContain("旧消息检索", plain.Summary);
            Assert.DoesNotContain(plain.Recent, m => m.Id == target.Id);

            var queried = await orch.BuildTransferMemoryAsync(room, member, last.Id, query: "数据库迁移 向后兼容");
            Assert.Contains("旧消息检索", queried.Summary);
            Assert.Contains("schema_v2", queried.Summary);
            var retrieved = Assert.Single(queried.Recent, m => m.Id == target.Id);
            Assert.Contains("schema_v2", retrieved.Content);
            Assert.Equal(last.Id, queried.Recent[^1].Id);
            Assert.Equal(plain.MessageCount, queried.MessageCount);
            Assert.Equal(queried.Recent.Select(m => m.Id).OrderBy(id => id), queried.Recent.Select(m => m.Id));
            Assert.DoesNotContain(plain.Recent, m => m.Id == target.Id); // 上一次结果不被后续调用修改

            var unrelated = await orch.BuildTransferMemoryAsync(room, member, last.Id, query: "完全不存在词xyz");
            Assert.Contains("未检索到匹配的历史消息", unrelated.Summary);
            Assert.DoesNotContain(unrelated.Recent, m => m.Id == target.Id);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task BuildTransferMemory_IncludesGitStatusWithoutReadingFileContents()
    {
        var root = Directory.CreateTempSubdirectory("chorus-memory-git-").FullName;
        try
        {
            var repo = Path.Combine(root, "repo");
            var worktree = Path.Combine(root, "wt");
            Directory.CreateDirectory(repo);
            Directory.CreateDirectory(worktree);
            await InitGitRepoAsync(repo, "main");
            File.WriteAllText(Path.Combine(repo, "README.md"), "# Demo\n");
            await RunGitAsync(repo, "add", "README.md");
            await RunGitAsync(repo, "commit", "-m", "init");

            var db = CreateDatabase(root, out var room, out var member, workspace: repo);
            var orch = CreateOrchestrator(db, root);

            var builder = new StringBuilder("# Demo\n");
            for (var i = 0; i < 200; i++)
                builder.Append($"- changed line {i} padding padding padding padding padding\n");
            builder.Append("SENTINEL_TAIL_MARKER\n");
            File.WriteAllText(Path.Combine(repo, "README.md"), builder.ToString());
            File.WriteAllText(Path.Combine(repo, "new-file.cs"), "public static class NewFile {}\n");
            Directory.CreateDirectory(Path.Combine(repo, "nested"));
            File.WriteAllText(Path.Combine(repo, "nested", "untracked.txt"), "hello\n");

            var memory = await orch.BuildTransferMemoryAsync(room, member, 0);
            Assert.Contains("工作目录与 Git 状态", memory.Summary);
            Assert.Contains("分支：main", memory.Summary);
            Assert.Contains("HEAD：", memory.Summary);
            Assert.Contains("README.md", memory.Summary);
            Assert.Contains("new-file.cs", memory.Summary);
            Assert.Contains("nested/untracked.txt", memory.Summary);
            Assert.Contains("变更文件", memory.Summary);
            Assert.Contains("新文件", memory.Summary);
            Assert.DoesNotContain("changed line", memory.Summary);
            Assert.DoesNotContain("public static class NewFile", memory.Summary);
            Assert.DoesNotContain("SENTINEL_TAIL_MARKER", memory.Summary);
            Assert.True(memory.Summary.Length <= 4800);
            Assert.True(memory.FileCount >= 3, $"file count {memory.FileCount}");
            File.WriteAllText(Path.Combine(repo, "after-preview.txt"), "added after preview");
            Assert.Contains("after-preview.txt", (await orch.BuildTransferMemoryAsync(room, member, 0)).Summary);

            // 成员工作树优先于会话工作目录
            await InitGitRepoAsync(worktree, "feature/memory-worktree");
            File.WriteAllText(Path.Combine(worktree, "wt.txt"), "worktree change\n");
            member.WorktreePath = worktree;
            var wtMemory = await orch.BuildTransferMemoryAsync(room, member, 0);
            Assert.Contains("分支：feature/memory-worktree", wtMemory.Summary);
            Assert.Contains("wt.txt", wtMemory.Summary);
            Assert.DoesNotContain("SENTINEL_TAIL_MARKER", wtMemory.Summary);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task BuildTransferMemory_HandlesNonGitAndMissingWorkspaceAndThroughId()
    {
        var root = Directory.CreateTempSubdirectory("chorus-memory-workspace-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, out var member);
            var m1 = AddMessage(db, room.Id, "user", "第一条：初始化项目。");
            var m2 = AddMessage(db, room.Id, "Agent", "第二条：已创建目录结构。");
            var m3 = AddMessage(db, room.Id, "user", "第三条：需要添加测试。");
            var m4 = AddMessage(db, room.Id, "Agent", "第四条：M4_MARKER。");
            Assert.True(m4.Id > m3.Id && m3.Id > m2.Id && m2.Id > m1.Id);
            var orch = CreateOrchestrator(db, root);

            room.WorkspacePath = Path.Combine(root, "does-not-exist");
            var missing = await orch.BuildTransferMemoryAsync(room, member, m3.Id);
            Assert.Equal(3, missing.MessageCount);
            Assert.Equal(m3.Id, missing.Recent[^1].Id);
            Assert.DoesNotContain(missing.Recent, m => m.Id == m4.Id);
            Assert.DoesNotContain("M4_MARKER", missing.Summary);
            Assert.Contains("工作目录不存在", missing.Summary);

            room.WorkspacePath = root; // 临时目录，不是 Git 仓库
            var nonGit = await orch.BuildTransferMemoryAsync(room, member, 0);
            Assert.Equal(4, nonGit.MessageCount);
            Assert.Contains("未检测到 Git 仓库", nonGit.Summary);
            Assert.Contains(nonGit.Recent, m => m.Id == m4.Id);
            Assert.DoesNotContain("M4_MARKER", nonGit.Summary);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task BuildTransferMemory_ReportsDelegationTasksInterruptionsAndRunProgress()
    {
        var root = Directory.CreateTempSubdirectory("chorus-memory-progress-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, out var member);
            var orch = CreateOrchestrator(db, root);
            AddMessage(db, room.Id, "user", "开始执行迁移任务。");
            AddMessage(db, room.Id, "Agent", "部分回复被用户停止。", status: MessageStatuses.Cancelled);
            AddMessage(db, room.Id, "Agent", "驱动错误：进程异常退出。", status: MessageStatuses.Error);
            db.InsertTask(new DelegationTask
            {
                Id = "task1",
                ConversationId = room.Id,
                ParentAgentId = "agent",
                TargetAgentId = "agent",
                TargetAgentName = "Agent",
                Title = "迁移数据库脚本",
                Prompt = "编写迁移脚本",
                Status = TaskStatuses.Running,
                CreatedAt = "2026-12-17T10:05:00Z"
            });
            db.SaveRunProgress(room.Id, new RunProgress(1, 1, 2, "interrupted", ["member"], [["member"]], Sequential: true));
            var last = AddMessage(db, room.Id, "user", "恢复后继续。");

            var memory = await orch.BuildTransferMemoryAsync(room, member, last.Id);
            Assert.Contains("任务进度与中断", memory.Summary);
            Assert.Contains("委派任务 1 个", memory.Summary);
            Assert.Contains("迁移数据库脚本", memory.Summary);
            Assert.Contains("running", memory.Summary);
            Assert.Contains("上一轮接力被中断", memory.Summary);
            Assert.Contains("用户中断 1 条", memory.Summary);
            Assert.Contains("失败 1 条", memory.Summary);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task BuildTransferMemory_IsDeterministicAndIndependentAcrossCalls()
    {
        var root = Directory.CreateTempSubdirectory("chorus-memory-deterministic-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, out var member);
            AddMessage(db, room.Id, "user", "必须输出稳定的交接摘要。");
            AddMessage(db, room.Id, "Agent", "决定采用纯本地确定性摘要，不调用模型。");
            var orch = CreateOrchestrator(db, root);

            var first = await orch.BuildTransferMemoryAsync(room, member, 0);
            var second = await orch.BuildTransferMemoryAsync(room, member, 0);
            Assert.Equal(first.Summary, second.Summary);
            Assert.Equal(first.MessageCount, second.MessageCount);
            Assert.Equal(first.FileCount, second.FileCount);
            Assert.Equal(first.AttachmentCount, second.AttachmentCount);
            Assert.Equal(first.Recent.Select(m => m.Id), second.Recent.Select(m => m.Id));
            Assert.All(first.Recent.Zip(second.Recent), pair => Assert.NotSame(pair.First, pair.Second));
            first.LatestUser!.Content = "mutated copy";
            Assert.DoesNotContain("mutated copy", second.LatestUser!.Content);

            var userId = first.LatestUser.Id;
            db.SetPin(room.Id, userId, true, true);
            Assert.Contains($"[项目要求] #{userId}", (await orch.BuildTransferMemoryAsync(room, member, 0)).Summary);
            db.UpdateMessage(userId, "corrected", "", "[]", MessageStatuses.Completed);
            Assert.Equal("corrected", (await orch.BuildTransferMemoryAsync(room, member, 0)).LatestUser!.Content);
            using var external = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + db.DbPath + ";Pooling=False");
            external.Open();
            using var change = external.CreateCommand();
            change.CommandText = "UPDATE messages SET content='other writer' WHERE id=$id";
            change.Parameters.AddWithValue("$id", userId);
            Assert.Equal(1, change.ExecuteNonQuery());
            Assert.Equal("other writer", (await orch.BuildTransferMemoryAsync(room, member, 0)).LatestUser!.Content);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task FrequentQueryRanksVisibleHitsAndRetrievesOlderEvidenceWithinTheSameSnapshot()
    {
        var root = Directory.CreateTempSubdirectory("chorus-memory-frequent-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, out var member);
            var orch = CreateOrchestrator(db, root);
            var oldest = AddMessage(db, room.Id, "user", "Echo echo echo");
            var messages = Enumerable.Range(1, 150).Select(i => AddMessage(db, room.Id, "Agent", $"echo {i}")).ToArray();
            db.SetPin(room.Id, messages[^11].Id, true);
            AddMessage(db, room.Id, "Agent", "echo echo echo", MessageStatuses.Error);
            AddMessage(db, room.Id, "system", "echo echo echo");
            var preview = await orch.BuildTransferMemoryAsync(room, member, 0, "EcHo");
            Assert.Equal(10, preview.Matches.Count);
            Assert.Equal(oldest.Id, preview.Matches[0].Id);
            Assert.Equal(messages[^1].Id, preview.Matches[1].Id);
            Assert.All(preview.Recent, m =>
            {
                Assert.Equal(room.Id, m.ConversationId);
                if (m.SenderType == "agent") Assert.Equal(member.AgentId, m.SenderAgentId);
            });
            Assert.Equal(room.Id, preview.LatestUser!.ConversationId);
            Assert.Contains(messages[^13].Id, preview.Recent.Select(m => m.Id));
            Assert.DoesNotContain(messages[^14].Id, preview.Recent.Select(m => m.Id));

            db.UpdateMessage(oldest.Id, "edited", "", "[]", MessageStatuses.Completed);
            preview = await orch.BuildTransferMemoryAsync(room, member, 0, "EcHo");
            Assert.Equal(messages[^1].Id, preview.Matches[0].Id);
            preview = await orch.BuildTransferMemoryAsync(room, member, messages[^2].Id, "EcHo");
            Assert.Equal(messages[^2].Id, preview.Matches[0].Id);
            Assert.DoesNotContain(preview.Matches, m => m.Id == oldest.Id);
            await orch.ExecuteSlashCommandAsync(room.Id, "/clear");
            Assert.Empty((await orch.BuildTransferMemoryAsync(room, member, 0, "EcHo")).Matches);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task SwitchPreviewAfterEditsMatchesAColdScanAcrossTheHistoryWindow()
    {
        var root = Directory.CreateTempSubdirectory("chorus-memory-window-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, out var member);
            var orch = CreateOrchestrator(db, root);
            var pin = AddMessage(db, room.Id, "user", "original task");
            db.SetPin(room.Id, pin.Id, true);
            for (var i = 1; i < 390; i++)
                AddMessage(db, room.Id, i % 4 == 0 ? "user" : "Agent", $"需要确认，决定采用方案 {i}",
                    i % 45 == 0 ? MessageStatuses.Error : MessageStatuses.Completed,
                    toolCalls: i % 15 == 0 ? """[{"name":"test","input":"npm test"}]""" : "[]");

            using var external = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + db.DbPath + ";Pooling=False");
            external.Open();
            using var edit = external.CreateCommand();
            async Task Check(long through = 0)
            {
                var preview = await orch.BuildTransferMemoryAsync(room, member, through);
                // Use a new orchestrator so the reference cannot reuse any cached blocks.
                var cold = await CreateOrchestrator(db, root).BuildTransferMemoryAsync(room, member, through, "unmatchabletoken");
                Assert.Empty(cold.Matches);
                Assert.Equal(cold.Summary.Split("\n\n### 旧消息检索")[0], preview.Summary);
                Assert.Equal(cold.MessageCount, preview.MessageCount);
                Assert.Equal(cold.FileCount, preview.FileCount);
                Assert.Equal(cold.LatestUser?.Content, preview.LatestUser?.Content);
                Assert.Equal(cold.Recent.Select(m => (m.Id, m.Content)), preview.Recent.Select(m => (m.Id, m.Content)));
            }

            await Check();
            var latest = AddMessage(db, room.Id, "user", "new task");
            await Check();
            db.UpdateMessage(latest.Id, "edited", "", "[]", MessageStatuses.Completed);
            await Check();
            edit.CommandText = """
                UPDATE messages SET parent_message_id=1, model_used='updated', output_tokens=23
                WHERE id=(SELECT MAX(id) FROM messages)
                """;
            Assert.Equal(1, edit.ExecuteNonQuery());
            var refreshed = (await orch.BuildTransferMemoryAsync(room, member, 0)).LatestUser!;
            Assert.Equal(1, refreshed.ParentMessageId);
            Assert.Equal("updated", refreshed.ModelUsed);
            Assert.Equal(23, refreshed.OutputTokens);
            db.SetPin(room.Id, pin.Id, true, true);
            await Check();
            edit.CommandText = "UPDATE messages SET content='edited oldest pin' WHERE id=1";
            Assert.Equal(1, edit.ExecuteNonQuery());
            Assert.Contains("edited oldest pin", (await orch.BuildTransferMemoryAsync(room, member, 0)).Summary);
            async Task<long[]> SearchIds(long through = 0) =>
                (await orch.BuildTransferMemoryAsync(room, member, through, "redwood")).Matches.Select(m => m.Id).ToArray();
            Assert.Empty(await SearchIds());
            edit.CommandText = "UPDATE messages SET content='redwood' WHERE id IN (2, 130, 387)";
            Assert.Equal(3, edit.ExecuteNonQuery());
            Assert.Equal<long[]>([387L, 130L, 2L], await SearchIds());
            Assert.Equal<long[]>([130L, 2L], await SearchIds(386));
            Assert.Equal<long[]>([2L], await SearchIds(129));
            Assert.Equal<long[]>([130L, 2L], await SearchIds(130));
            var appended = AddMessage(db, room.Id, "user", "redwood");
            Assert.Equal<long[]>([appended.Id, 387L, 130L, 2L], await SearchIds(appended.Id));
            Assert.True(db.DeleteMessage(appended.Id));
            db.UpdateMessage(130, "redwood redwood", "", "[]", MessageStatuses.Completed);
            Assert.Equal<long[]>([130L, 387L, 2L], await SearchIds());
            db.DeleteMessage(130);
            Assert.Equal<long[]>([387L, 2L], await SearchIds());
            db.DeleteMessage(40);
            await Check();
            await Check(160);
            await Check(128);
            await Check(127);
            await Check();
            await orch.ExecuteSlashCommandAsync(room.Id, "/compact");
            await Check();
            await orch.ExecuteSlashCommandAsync(room.Id, "/clear");
            await Check();
            Assert.Empty(await SearchIds());
            Assert.Equal<long[]>([387L, 2L], await SearchIds(390));
            Assert.Empty(await SearchIds());
            Assert.Empty((await orch.BuildTransferMemoryAsync(room, member, 0)).Recent);
        }
        finally { TryDelete(root); }
    }

    // ---- helpers ----

    private static AppDatabase CreateDatabase(string root, out Conversation room, out ConversationMember member, string workspace = "")
    {
        var db = new AppDatabase(root);
        db.UpsertAgent(new AgentConfig
        {
            Id = "agent",
            Name = "Agent",
            Handle = "agent",
            Driver = AgentDriverType.Claude,
            Enabled = true,
            Installed = true
        });
        room = new Conversation
        {
            Id = "room",
            Title = "记忆测试会话",
            Kind = ConversationKinds.Direct,
            WorkspacePath = workspace,
            CreatedAt = "2026-12-17T00:00:00Z",
            UpdatedAt = "2026-12-17T00:00:00Z"
        };
        db.InsertConversation(room);
        member = new ConversationMember
        {
            Id = "member",
            ConversationId = room.Id,
            AgentId = "agent",
            DisplayName = "Developer",
            MemberHandle = "dev"
        };
        db.UpsertMember(member);
        return db;
    }

    private static GroupChatOrchestrator CreateOrchestrator(AppDatabase db, string dataDir)
    {
        var bus = new EventBus();
        var git = new GitWorktreeService(dataDir);
        var approvals = new ApprovalService(bus);
        var delegation = new DelegationService(db, bus, git, []);
        var acp = new AcpAgentDriver(approvals);
        return new GroupChatOrchestrator(db, bus, delegation, git,
            new WorkspaceToolService(dataDir), approvals, acp, []);
    }

    private static ChatMessage AddMessage(
        AppDatabase db,
        string roomId,
        string sender,
        string content,
        string status = MessageStatuses.Completed,
        string thinking = "",
        string toolCalls = "[]",
        string attachments = "[]",
        string createdAt = "2026-12-17T10:00:00Z")
    {
        var senderType = sender switch
        {
            "user" => "user",
            "system" => "system",
            _ => "agent"
        };
        return db.InsertMessage(new ChatMessage
        {
            ConversationId = roomId,
            SenderType = senderType,
            SenderAgentId = senderType == "agent" ? "agent" : string.Empty,
            SenderName = senderType switch
            {
                "user" => "用户",
                "system" => "系统",
                _ => sender
            },
            Content = content,
            Status = status,
            Thinking = thinking,
            ToolCallsJson = toolCalls,
            AttachmentsJson = attachments,
            CreatedAt = createdAt
        });
    }

    private static int RecentFootprint(IEnumerable<ChatMessage> recent) =>
        recent.Sum(m => m.Content.Length + m.AttachmentsJson.Length + m.ToolCallsJson.Length + m.SenderName.Length + 24);

    private static async Task InitGitRepoAsync(string path, string branch)
    {
        await RunGitAsync(path, "init", "-b", branch);
        await RunGitAsync(path, "config", "user.email", "memory-test@example.invalid");
        await RunGitAsync(path, "config", "user.name", "Memory Test");
        await RunGitAsync(path, "config", "core.autocrlf", "false");
        await RunGitAsync(path, "config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(path, "seed.txt"), "seed\n");
        await RunGitAsync(path, "add", "seed.txt");
        await RunGitAsync(path, "commit", "-m", "seed");
    }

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
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stdout} {stderr}");
    }

    private static void TryDelete(string root)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(root, true);
        }
        catch { }
    }
}
