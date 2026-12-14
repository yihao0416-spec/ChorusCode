using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Storage;

namespace AgentCollab.Server.Orchestration;

/// <summary>
/// Orchestrates parallel two-agent Arena runs on isolated Git worktrees for side-by-side comparison and winner adoption.
/// </summary>
public sealed class ArenaService
{
    private readonly AppDatabase _db;
    private readonly DelegationService _delegation;
    private readonly GitWorktreeService _git;
    private readonly GroupChatOrchestrator _orchestrator;

    private readonly SemaphoreSlim _adoptionLock = new(1, 1);

    public ArenaService(AppDatabase db, DelegationService delegation, GitWorktreeService git, GroupChatOrchestrator orchestrator)
    {
        _db = db;
        _orchestrator = orchestrator;
        _delegation = delegation;
        _git = git;
    }

    public async Task<ArenaRun> StartArenaAsync(StartArenaRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Prompt))
            throw new InvalidOperationException("竞速任务提示词不能为空。");

        var agentA = _db.GetAgent(req.AgentAId) ?? throw new InvalidOperationException("找不到智能体 A。");
        var agentB = _db.GetAgent(req.AgentBId) ?? throw new InvalidOperationException("找不到智能体 B。");

        var convId = req.ConversationId;
        Conversation? conv = !string.IsNullOrWhiteSpace(convId) ? _db.GetConversation(convId) : null;
        var workspace = !string.IsNullOrWhiteSpace(req.WorkspacePath)
            ? req.WorkspacePath.Trim()
            : conv?.WorkspacePath ?? _db.GetAppSettings().DefaultWorkspace;

        if (convId is not null && conv is null) throw new InvalidOperationException("源会话不存在。");
        workspace = WorkspacePath.Require(workspace);
        if (agentA.Driver == AgentDriverType.OpenAiCompatible || agentB.Driver == AgentDriverType.OpenAiCompatible)
            throw new InvalidOperationException("模型提供方不能直接参与 Arena 对比，请选择本地 CLI 智能体并在模型列表中选用提供方模型。");
        if (!agentA.Enabled || !agentA.Installed || !agentB.Enabled || !agentB.Installed)
            throw new InvalidOperationException("请选择两个已启用、已安装的智能体。");
        var a = await _git.CreateWorktreeAsync(workspace, $"arena-A-{agentA.Handle}");
        if (!a.Ok) throw new InvalidOperationException(a.Error);
        var b = await _git.CreateWorktreeAsync(workspace, $"arena-B-{agentB.Handle}");
        if (!b.Ok)
        {
            var (_, cleanup) = await _git.CleanupWorktreeAsync(workspace, await _git.GetRepoRootAsync(a.WorktreePath) ?? a.WorktreePath, a.BranchName);
            throw new InvalidOperationException($"{b.Error} {cleanup}");
        }

        var dispA = ModelProviderRouting.FormatDisplayModel(req.ModelA, _db.GetAgent) ?? req.ModelA?.Trim() ?? "";
        var dispB = ModelProviderRouting.FormatDisplayModel(req.ModelB, _db.GetAgent) ?? req.ModelB?.Trim() ?? "";
        var labelA = string.IsNullOrWhiteSpace(dispA) ? agentA.Name : $"{agentA.Name} ({dispA})";
        var labelB = string.IsNullOrWhiteSpace(dispB) ? agentB.Name : $"{agentB.Name} ({dispB})";

        // Ensure an anchor conversation exists so DelegationService can store child threads & results cleanly
        if (conv is null)
        {
            var now = DateTimeOffset.UtcNow.ToString("O");
            convId = $"conv_{Guid.NewGuid():N}"[..17];
            conv = new Conversation
            {
                Id = convId,
                Title = string.IsNullOrWhiteSpace(req.Title) ? $"[Arena] {labelA} vs {labelB}" : req.Title.Trim(),
                Kind = ConversationKinds.Group,
                GroupMode = GroupModes.Mention,
                MaxAutoHops = 1,
                WorkspacePath = workspace,
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.InsertConversation(conv);
        }

        var arenaTitle = string.IsNullOrWhiteSpace(req.Title)
            ? $"{labelA} vs {labelB}"
            : req.Title.Trim();

        var taskA = await _delegation.StartDelegationAsync(conv.Id, "arena", agentA.Id, $"Arena A · {labelA}", req.Prompt, useWorktree: true, modelOverride: req.ModelA, preparedWorktree: (a.WorktreePath, a.BranchName), arenaWorkspace: workspace);
        var taskB = await _delegation.StartDelegationAsync(conv.Id, "arena", agentB.Id, $"Arena B · {labelB}", req.Prompt, useWorktree: true, modelOverride: req.ModelB, preparedWorktree: (b.WorktreePath, b.BranchName), arenaWorkspace: workspace);

        var run = new ArenaRun
        {
            Id = $"arena_{Guid.NewGuid():N}"[..16],
            ConversationId = conv.Id,
            Title = arenaTitle,
            Prompt = req.Prompt.Trim(),
            WorkspacePath = workspace,
            TaskAId = taskA.Id,
            TaskBId = taskB.Id,
            AgentAId = agentA.Id,
            AgentBId = agentB.Id,
            AgentAName = labelA,
            AgentBName = labelB,
            BranchA = taskA.BranchName,
            BranchB = taskB.BranchName,
            WorktreeA = taskA.WorkingDirectory,
            WorktreeB = taskB.WorkingDirectory,
            Status = "running",
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        };

        _db.InsertArenaRun(run);
        return run;
    }

    public async Task<ArenaDetailDto?> GetArenaDetailAsync(string arenaId)
    {
        var run = _db.GetArenaRun(arenaId);
        if (run is null) return null;

        var taskA = _db.GetTask(run.TaskAId);
        var taskB = _db.GetTask(run.TaskBId);

        if (run.Status == "running" &&
            taskA?.Status is not TaskStatuses.Running &&
            taskB?.Status is not TaskStatuses.Running)
        {
            _db.UpdateArenaRun(run.Id, "ready", run.WinnerBranch);
            run.Status = "ready";
        }

        var diffA = !string.IsNullOrWhiteSpace(run.WorktreeA) && Directory.Exists(run.WorktreeA)
            ? await _git.GetDiffSummaryAsync(run.WorktreeA, !string.IsNullOrWhiteSpace(run.BranchA))
            : null;
        var diffB = !string.IsNullOrWhiteSpace(run.WorktreeB) && Directory.Exists(run.WorktreeB)
            ? await _git.GetDiffSummaryAsync(run.WorktreeB, !string.IsNullOrWhiteSpace(run.BranchB))
            : null;

        var replyA = GetChildReply(taskA);
        var replyB = GetChildReply(taskB);
        var target = await _git.GetRepoRootAsync(run.WorkspacePath) == null ? "" : await GitWorktreeService.CurrentBranchAsync(run.WorkspacePath);
        return new ArenaDetailDto(run, taskA, taskB, diffA, diffB, replyA?.Content ?? taskA?.ResultSummary,
            replyB?.Content ?? taskB?.ResultSummary, target, replyA, replyB);
    }

    public async Task<object> CheckAsync(string id, ArenaCheckRequest req, WorkspaceToolService tools, CancellationToken ct)
    {
        var commands = req.Commands?.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        if (commands is not { Count: > 0 }) throw new InvalidOperationException("请输入检查命令。");
        await _adoptionLock.WaitAsync(ct);
        try
        {
            var detail = await GetArenaDetailAsync(id) ?? throw new InvalidOperationException("竞速记录不存在。");
            if (detail.Run.Status != "ready" || detail.TaskA == null || detail.TaskB == null ||
                _orchestrator.IsRunning(detail.TaskA.ChildConversationId) || _orchestrator.IsRunning(detail.TaskB.ChildConversationId))
                throw new InvalidOperationException("请等待双方执行结束。");
            var sides = new[] { detail.Run.WorktreeA, detail.Run.WorktreeB };
            foreach (var path in sides) WorkspacePath.Require(path);
            async Task<List<ArenaCheckResult>> RunChecks(string path)
            {
                var results = new List<ArenaCheckResult>();
                foreach (var command in commands)
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var result = await tools.RunTerminalCommandAsync(path, command, ct);
                    results.Add(new(command, result.ExitCode, clock.ElapsedMilliseconds, result.Output));
                }
                return results;
            }
            var results = await Task.WhenAll(sides.Select(RunChecks));
            return new { a = results[0], b = results[1] };
        }
        finally { _adoptionLock.Release(); }
    }

    public async Task<(bool Ok, string Message)> AdoptWinnerAsync(string arenaId, AdoptArenaRequest req)
    {
        await _adoptionLock.WaitAsync();
        try { return await AdoptAsync(arenaId, req); }
        finally { _adoptionLock.Release(); }
    }

    private async Task<(bool Ok, string Message)> AdoptAsync(string arenaId, AdoptArenaRequest req)
    {
        var run = _db.GetArenaRun(arenaId) ?? throw new InvalidOperationException("找不到该 Arena 对比记录。");
        var pickA = string.Equals(req.Side, "A", StringComparison.OrdinalIgnoreCase);
        if (!pickA && !string.Equals(req.Side, "B", StringComparison.OrdinalIgnoreCase)) return (false, "请选择 A 或 B。");
        if (run.Status == "adopted") return (false, "本场竞速已经采纳方案。");
        var taskA = _db.GetTask(run.TaskAId);
        var taskB = _db.GetTask(run.TaskBId);
        if (taskA is null || taskB is null || taskA.Status is TaskStatuses.Running or TaskStatuses.Queued ||
            taskB.Status is TaskStatuses.Running or TaskStatuses.Queued)
            return (false, "请等待双方任务结束后再采纳。");
        if ((pickA ? taskA : taskB).Status != TaskStatuses.Completed) return (false, "只能采纳成功完成的方案。");
        var roots = new[] { await _git.GetRepoRootAsync(run.WorktreeA), await _git.GetRepoRootAsync(run.WorktreeB) };
        if (_db.GetConversations().Any(c => _orchestrator.IsRunning(c.Id) && roots.Any(root => root is not null &&
                (WorkspacePath.Contains(root, c.WorktreePath) || WorkspacePath.Contains(root, c.WorkspacePath)))))
            return (false, "方案工作树中仍有会话在执行。");
        var winnerBranch = pickA ? run.BranchA : run.BranchB;
        var winnerWorktree = pickA ? run.WorktreeA : run.WorktreeB;

        var msg = "已标记获胜方案。";
        if (req.MergeToMain && !string.IsNullOrWhiteSpace(winnerBranch))
        {
            if (req.TargetBranch != null && await GitWorktreeService.CurrentBranchAsync(run.WorkspacePath) != req.TargetBranch)
                return (false, "目标分支已经改变，请刷新后确认。");
            var (ok, mergeMsg) = await _git.MergeWorktreeToMainAsync(
                run.WorkspacePath,
                winnerBranch,
                winnerWorktree,
                removeAfter: false,
                commitMessage: $"Adopt Arena winner ({(pickA ? run.AgentAName : run.AgentBName)})");
            if (!ok) return (false, mergeMsg);
            msg = mergeMsg;
        }

        if (req.CleanupWorktrees)
        {
            foreach (var task in new[] { pickA ? taskA : taskB, pickA ? taskB : taskA })
            {
                var otherConversations = _db.GetConversations().Where(c => c.Id != task.ChildConversationId).ToList();
                var root = await _git.GetRepoRootAsync(task.WorkingDirectory) ?? task.WorkingDirectory;
                var (removed, report) = await _git.CleanupWorktreeAsync(run.WorkspacePath, root, task.BranchName, true, otherConversations);
                msg += $"\n{task.BranchName} · {(removed ? "已清理" : "已保留")} · {report}";
                if (removed && _db.GetConversation(task.ChildConversationId) is { } child)
                {
                    child.WorktreePath = "";
                    child.BranchName = "";
                    _db.UpdateConversation(child);
                }
            }
        }

        _db.UpdateArenaRun(run.Id, "adopted", winnerBranch);
        return (true, msg);
    }

    private ChatMessage? GetChildReply(DelegationTask? task)
    {
        if (task is null || string.IsNullOrWhiteSpace(task.ChildConversationId)) return null;
        var msgs = _db.GetMessages(task.ChildConversationId);
        var lastAgent = msgs.LastOrDefault(m => m.SenderType == "agent");
        return lastAgent;
    }
}
