using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Storage;

namespace AgentCollab.Server.Orchestration;

public sealed record ParsedDelegateDirective(
    string AgentHandle,
    string Title,
    bool UseWorktree,
    string Prompt
);

/// <summary>
/// Handles task delegation (`delegate_task` equivalent): spawns isolated child threads
/// (optionally in dedicated Git worktrees), streams progress, and reports summaries back.
/// </summary>
public sealed partial class DelegationService
{
    private readonly AppDatabase _db;
    private readonly EventBus _bus;
    private readonly GitWorktreeService _git;
    private readonly IReadOnlyDictionary<AgentDriverType, IAgentDriver> _drivers;
    private readonly Dictionary<string, CancellationTokenSource> _activeTasks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _childTasks = new();
    private readonly object _gate = new();
    private Func<string, string, string?, Task>? _notifyAsync;

    [GeneratedRegex(@"<<<DELEGATE\s+([^>]+)>>>\s*(.*?)\s*<<<END_DELEGATE>>>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex DelegateBlockRegex();

    [GeneratedRegex(@"(\w+)\s*=\s*(?:""([^""]*)""|'([^']*)'|(\S+))", RegexOptions.IgnoreCase)]
    private static partial Regex AttrRegex();

    public DelegationService(
        AppDatabase db,
        EventBus bus,
        GitWorktreeService git,
        IEnumerable<IAgentDriver> drivers)
    {
        _db = db;
        _bus = bus;
        _git = git;
        _drivers = drivers.ToDictionary(d => d.DriverType);
    }

    public void SetNotifier(Func<string, string, string?, Task>? notifyAsync) =>
        _notifyAsync = Notifications.BestEffort(notifyAsync);

    public static List<ParsedDelegateDirective> ParseDirectives(string text)
    {
        var results = new List<ParsedDelegateDirective>();
        if (string.IsNullOrWhiteSpace(text)) return results;

        foreach (Match m in DelegateBlockRegex().Matches(text))
        {
            var attrsRaw = m.Groups[1].Value;
            var body = m.Groups[2].Value.Trim();
            if (string.IsNullOrEmpty(body)) continue;

            string? agent = null;
            string? title = null;
            var useWorktree = false;

            foreach (Match am in AttrRegex().Matches(attrsRaw))
            {
                var key = am.Groups[1].Value.ToLowerInvariant();
                var val = am.Groups[2].Success ? am.Groups[2].Value
                    : am.Groups[3].Success ? am.Groups[3].Value
                    : am.Groups[4].Value;

                switch (key)
                {
                    case "agent":
                        agent = val.Trim().TrimStart('@');
                        break;
                    case "title":
                        title = val.Trim();
                        break;
                    case "worktree":
                        useWorktree = val.Equals("true", StringComparison.OrdinalIgnoreCase) || val == "1";
                        break;
                }
            }

            if (!string.IsNullOrWhiteSpace(agent))
            {
                results.Add(new ParsedDelegateDirective(
                    AgentHandle: agent,
                    Title: string.IsNullOrWhiteSpace(title) ? $"委派给 @{agent}" : title,
                    UseWorktree: useWorktree,
                    Prompt: body
                ));
            }
        }
        return results;
    }

    public async Task<DelegationTask> StartDelegationAsync(
        string parentConversationId,
        string parentAgentId,
        string targetAgentIdOrHandle,
        string title,
        string prompt,
        bool useWorktree,
        CancellationToken parentCt = default,
        string? modelOverride = null,
        (string Path, string Branch)? preparedWorktree = null,
        string? arenaWorkspace = null,
        List<string>? dependencies = null)
    {
        var parentConv = _db.GetConversation(parentConversationId)
            ?? throw new InvalidOperationException("Parent conversation not found.");
        var prerequisites = dependencies?.Distinct().ToList() ?? [];
        if (prerequisites.Any(id => _db.GetTask(id)?.ConversationId != parentConversationId))
            throw new InvalidOperationException("前置任务不属于此会话。");

        var allAgents = _db.GetAgents();
        var targetAgent = allAgents.FirstOrDefault(a =>
                a.Driver != AgentDriverType.OpenAiCompatible &&
                (a.Id.Equals(targetAgentIdOrHandle, StringComparison.OrdinalIgnoreCase) ||
                a.Handle.Equals(targetAgentIdOrHandle, StringComparison.OrdinalIgnoreCase) ||
                a.Name.Equals(targetAgentIdOrHandle, StringComparison.OrdinalIgnoreCase)))
            ?? throw new InvalidOperationException($"找不到可执行的目标智能体: {targetAgentIdOrHandle}");
        var resolvedTarget = ModelProviderRouting.ResolveEffectiveAgent(targetAgent, modelOverride, _db.GetAgent, out var provErr, out _)
            ?? throw new InvalidOperationException(provErr ?? "模型提供方配置异常。");

        var workDir = !string.IsNullOrWhiteSpace(parentConv.WorktreePath)
            ? parentConv.WorktreePath
            : parentConv.WorkspacePath;
        var branchName = string.Empty;

        var workspace = WorkspacePath.Require(arenaWorkspace ?? parentConv.WorkspacePath);
        workDir = WorkspacePath.Require(arenaWorkspace ?? workDir);
        if (preparedWorktree is { } prepared)
            (workDir, branchName) = prepared;
        else if (useWorktree)
        {
            var (ok, wtPath, branch, error) = await _git.CreateWorktreeAsync(workDir, $"{targetAgent.Handle}-{title}");
            if (!ok) throw new InvalidOperationException(error);
            (workDir, branchName) = (wtPath, branch);
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        var childConvId = $"conv_{Guid.NewGuid():N}"[..17];
        var childConv = new Conversation
        {
            Id = childConvId,
            Title = $"[子任务] {title}",
            Kind = ConversationKinds.Direct,
            GroupMode = GroupModes.Mention,
            MaxAutoHops = 1,
            WorkspacePath = workspace,
            WorktreePath = branchName != "" ? workDir : parentConv.WorktreePath,
            BranchName = branchName,
            CreatedAt = now,
            UpdatedAt = now
        };
        var childMember = new ConversationMember
        {
            Id = $"mem_{Guid.NewGuid():N}"[..16],
            ConversationId = childConvId,
            AgentId = targetAgent.Id,
            RolePrompt = $"你正在执行主会话委派的独立子任务：{title}。请专注完成并在最后给出清晰的结果摘要。",
            ModelOverride = modelOverride?.Trim() ?? "",
            SortOrder = 0
        };

        var task = new DelegationTask
        {
            Id = $"task_{Guid.NewGuid():N}"[..16],
            ConversationId = parentConversationId,
            ParentAgentId = parentAgentId,
            TargetAgentId = targetAgent.Id,
            TargetAgentName = targetAgent.Name,
            TargetAgentColor = targetAgent.Color,
            Title = title,
            Prompt = prompt,
            UseWorktree = useWorktree && branchName != "",
            WorkingDirectory = workDir,
            BranchName = branchName,
            Dependencies = prerequisites,
            Status = prerequisites.Count > 0 ? TaskStatuses.Queued : TaskStatuses.Running,
            ChildConversationId = childConvId,
            CreatedAt = now
        };
        try
        {
            lock (_gate)
            {
                _db.InsertDelegation(task, childConv, childMember);
                _bus.Publish(parentConversationId, "task_updated", task);
                if (task.Status != TaskStatuses.Queued)
                    Launch(task, childConv, childMember, resolvedTarget, parentCt);
            }
        }
        catch
        {
            if (preparedWorktree == null && branchName.Length > 0 && _db.GetTask(task.Id) == null)
                await _git.CleanupWorktreeAsync(workspace, await _git.GetRepoRootAsync(workDir) ?? workDir, branchName);
            throw;
        }

        if (task.Status == TaskStatuses.Queued)
        {
            StartAvailable(parentConversationId);
            return _db.GetTask(task.Id)!;
        }
        return task;
    }

    // Called with the gate held from the database transition through runner registration.
    private void Launch(DelegationTask task, Conversation childConv, ConversationMember childMember, AgentConfig effectiveAgent, CancellationToken parentCt)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
        _activeTasks[task.Id] = cts;
        _childTasks[childConv.Id] = cts;
        _bus.Publish(childConv.Id, "room_status", new { running = true });
        _ = Task.Run(() => ExecuteDelegatedTaskAsync(task, childConv, childMember, effectiveAgent, cts), CancellationToken.None);
    }

    private void StartAvailable(string room)
    {
        var tasks = _db.GetTasks(room);
        var completed = tasks.Where(t => t.Status == TaskStatuses.Completed).Select(t => t.Id).ToHashSet();
        foreach (var task in tasks)
        {
            if (task.Status != TaskStatuses.Queued || !task.Dependencies.All(completed.Contains)) continue;
            try { StartExisting(task); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (_db.FinishQueuedTask(task.Id, TaskStatuses.Failed, ex.Message)) PublishTaskUpdate(task.Id);
            }
        }
    }

    private void StartExisting(DelegationTask task)
    {
        var child = _db.GetConversation(task.ChildConversationId) ?? throw new InvalidOperationException("子会话已删除。");
        var member = _db.GetMembers(child.Id).FirstOrDefault(m => m.AgentId == task.TargetAgentId)
            ?? throw new InvalidOperationException("原负责人已移除。");
        var agent = _db.GetAgent(task.TargetAgentId) ?? throw new InvalidOperationException("智能体不可用。");
        if (agent.Driver == AgentDriverType.OpenAiCompatible)
            throw new InvalidOperationException("模型提供方不能直接执行委派任务。");
        var resolvedAgent = ModelProviderRouting.ResolveEffectiveAgent(agent, member.ModelOverride, _db.GetAgent, out var provErr, out _)
            ?? throw new InvalidOperationException(provErr ?? "模型提供方配置异常。");
        WorkspacePath.Require(task.WorkingDirectory);
        lock (_gate)
        {
            if (_activeTasks.ContainsKey(task.Id) || !_db.TransitionTask(task.Id, task.Status, false))
                throw new InvalidOperationException("该步骤的状态已变化。");
            var running = _db.GetTask(task.Id) ?? throw new InvalidOperationException("步骤已删除。");
            _bus.Publish(running.ConversationId, "task_updated", running);
            Launch(running, child, member, resolvedAgent, CancellationToken.None);
        }
    }

    public void ChangeStep(string id, bool accept)
    {
        var task = _db.GetTask(id) ?? throw new InvalidOperationException("步骤不存在。");
        if (task.ParentAgentId == "arena") throw new InvalidOperationException("请在 Arena 中处理该方案。");
        if (accept && task.Status == TaskStatuses.Completed)
        {
            if (!task.Accepted && !_db.TransitionTask(id, task.Status, true) &&
                _db.GetTask(id) is not { Status: TaskStatuses.Completed, Accepted: true })
                throw new InvalidOperationException("该操作不适用于当前状态。");
            PublishTaskUpdate(id);
            return;
        }
        if (accept || task.Status is not (TaskStatuses.Failed or TaskStatuses.Cancelled))
            throw new InvalidOperationException("该操作不适用于当前状态。");
        if (task.Dependencies.Any(id => _db.GetTask(id)?.Status != TaskStatuses.Completed))
            throw new InvalidOperationException("请先完成前置步骤。");
        StartExisting(task);
    }

    public bool IsChildRunning(string id) => _childTasks.ContainsKey(id);

    public bool CancelChild(string id) =>
        _childTasks.TryGetValue(id, out var run) && CancelRun(run);

    public bool CancelTask(string taskId)
    {
        CancellationTokenSource? active;
        lock (_gate)
        {
            if (!_activeTasks.TryGetValue(taskId, out active))
            {
                if (!_db.FinishQueuedTask(taskId, TaskStatuses.Cancelled, "任务已取消。")) return false;
                PublishTaskUpdate(taskId);
                return true;
            }
        }
        return CancelRun(active);
    }

    // A retry can already own the same task ID when a driver callback completes.
    private static bool CancelRun(CancellationTokenSource run)
    {
        try { run.Cancel(); return true; }
        catch (ObjectDisposedException) { return false; }
    }

    private string BuildTaskPrompt(DelegationTask task)
    {
        if (task.Dependencies.Count == 0) return task.Prompt;
        var prompt = new StringBuilder(task.Prompt);
        prompt.AppendLine().AppendLine().AppendLine("前置步骤结果（供参考）");
        foreach (var id in task.Dependencies)
        {
            var previous = _db.GetTask(id);
            if (previous?.ConversationId != task.ConversationId || previous.Status != TaskStatuses.Completed)
                throw new InvalidOperationException("前置步骤已发生变化，请刷新看板。");
            prompt.AppendLine($"- {previous.Title} · {previous.TargetAgentId}");
            if (!string.IsNullOrEmpty(previous.BranchName)) prompt.AppendLine($"分支 {previous.BranchName} · {previous.WorkingDirectory}");
            var summary = previous.ResultSummary;
            prompt.AppendLine(summary.Length > 2000 ? summary[..2000] + "…" : summary);
        }
        return prompt.ToString();
    }

    private async Task ExecuteDelegatedTaskAsync(
        DelegationTask task,
        Conversation childConv,
        ConversationMember childMember,
        AgentConfig agent,
        CancellationTokenSource cts)
    {
        ChatMessage? agentMsg = null;
        var redaction = CredentialRedactor.For(agent);
        var trace = new MessageTrace(_bus, childConv.Id, redaction);
        var sw = new Stopwatch();
        var messageSaved = false;
        var messagePublished = false;
        var taskSaved = false;
        try
        {
            var prompt = BuildTaskPrompt(task);
            var userMsg = _db.InsertMessage(new ChatMessage
            {
                ConversationId = childConv.Id,
                SenderType = "user",
                SenderName = "委派任务",
                SenderColor = "#3B82F6",
                Content = prompt,
                Status = MessageStatuses.Completed,
                CreatedAt = DateTimeOffset.UtcNow.ToString("O")
            });
            _bus.Publish(childConv.Id, "message_completed", userMsg);

            if (!agent.Enabled || !agent.Installed || !_drivers.TryGetValue(agent.Driver, out var driver))
            {
                var errMsg = $"目标智能体 {agent.Name} 未启用或未安装。";
                _db.UpdateTask(task.Id, TaskStatuses.Failed, errMsg);
                PublishTaskUpdate(task.Id);
                return;
            }

            var appSettings = _db.GetEffectiveSettings(childConv.Id);
            var effort = ReasoningEffortResolver.ResolveEffectiveRequestedEffort(appSettings, agent, null);
            agentMsg = _db.InsertMessage(new ChatMessage
            {
                ConversationId = childConv.Id,
                SenderType = "agent",
                SenderAgentId = agent.Id,
                SenderName = agent.Name,
                SenderColor = agent.Color,
                Status = MessageStatuses.Streaming,
                ModelUsed = string.IsNullOrWhiteSpace(agent.DefaultModel) ? agent.CliDefaultModel ?? "" : agent.DefaultModel,
                ModelRoute = GroupChatOrchestrator.TranslationModelRoute(agent, effort),
                ParentMessageId = userMsg.Id,
                CreatedAt = DateTimeOffset.UtcNow.ToString("O")
            });
            _bus.Publish(childConv.Id, "message_started", agentMsg);

            sw.Start();
            var policy = appSettings.PermissionPolicy;

            var req = new AgentRunRequest(
                ConversationId: childConv.Id,
                Agent: agent,
                Prompt: prompt,
                WorkingDirectory: task.WorkingDirectory,
                ProviderSessionId: null,
                CancellationToken: cts.Token,
                PermissionPolicy: policy,
                ReasoningEffort: effort
            );

            var errText = await trace.CollectAsync(agentMsg.Id, driver, req, sw,
                session => _db.UpdateMemberRuntime(childMember.Id, providerSessionId: session));
            var finalContent = trace.Content;
            var toolsJson = JsonSerializer.Serialize(trace.Tools, JsonSerializerOptions.Web);
            var msgStatus = cts.IsCancellationRequested ? MessageStatuses.Cancelled
                : errText is not null ? MessageStatuses.Error
                : MessageStatuses.Completed;
            if (errText is not null && string.IsNullOrWhiteSpace(finalContent))
                finalContent = $"[错误] {errText}";

            var blocksJson = trace.SerializeBlocks(finalContent, JsonSerializerOptions.Web);
            _db.UpdateMessage(agentMsg.Id, finalContent, trace.Thinking, toolsJson, msgStatus, sw.ElapsedMilliseconds, trace.InputTokens, trace.OutputTokens, trace.CostUsd, blocksJson: blocksJson);
            messageSaved = true;
            _db.UpdateMemberRuntime(childMember.Id, lastSeenMessageId: agentMsg.Id);
            var completedMsg = _db.GetMessage(agentMsg.Id)!;
            _db.RecordUsage(completedMsg, agent, trace.FirstTokenMs, trace.Estimated, trace.CostKnown, errText);
            _bus.Publish(childConv.Id, "message_completed", completedMsg);
            messagePublished = true;

            var taskStatus = cts.IsCancellationRequested ? TaskStatuses.Cancelled
                : errText is not null ? TaskStatuses.Failed
                : TaskStatuses.Completed;
            var summary = finalContent.Length > 1500 ? finalContent[..1500] + "\n..." : finalContent;
            _db.UpdateTask(task.Id, taskStatus, summary);
            taskSaved = true;
            PublishTaskUpdate(task.Id);

            if (task.ParentAgentId != "arena")
            {
                PublishTaskReport(task, agent, taskStatus, summary);
            }

            if (_notifyAsync is not null)
            {
                var nTitle = taskStatus == TaskStatuses.Completed ? $"子任务完成 · {agent.Name}" : $"子任务异常 · {agent.Name}";
                _ = _notifyAsync(nTitle, task.Title, task.ConversationId);
            }
        }
        catch (Exception ex)
        {
            var cancelled = cts.IsCancellationRequested;
            var status = cancelled ? TaskStatuses.Cancelled : TaskStatuses.Failed;
            var summary = cancelled ? "任务已取消。" : redaction.Redact(ex.Message) ?? "执行失败";
            if (agentMsg is not null && !messagePublished)
            {
                try
                {
                    if (!messageSaved)
                    {
                        var partialContent = trace.Content;
                        var finalContent = string.IsNullOrWhiteSpace(partialContent) ? summary : partialContent;
                        _db.UpdateMessage(agentMsg.Id, finalContent, trace.Thinking,
                            JsonSerializer.Serialize(trace.Tools, JsonSerializerOptions.Web),
                            cancelled ? MessageStatuses.Cancelled : MessageStatuses.Error,
                            sw.ElapsedMilliseconds, trace.InputTokens, trace.OutputTokens, trace.CostUsd,
                            blocksJson: trace.SerializeBlocks(finalContent, JsonSerializerOptions.Web));
                    }
                    _bus.Publish(childConv.Id, "message_completed", _db.GetMessage(agentMsg.Id)!);
                }
                catch (Exception messageEx)
                {
                    Trace.TraceWarning("Delegated message finalization failed: {0}", messageEx.GetType().Name);
                }
            }

            if (!taskSaved)
            {
                _db.UpdateTask(task.Id, status, summary);
                PublishTaskUpdate(task.Id);
                if (agentMsg is not null && task.ParentAgentId != "arena")
                    PublishTaskReport(task, agent, status, summary);
            }
        }
        finally
        {
            lock (_gate)
            {
                _activeTasks.Remove(task.Id);
                if (_childTasks.TryRemove(new KeyValuePair<string, CancellationTokenSource>(childConv.Id, cts)))
                    _bus.Publish(childConv.Id, "room_status", new { running = false });
            }
            cts.Dispose();
            try
            {
                if (_db.GetTask(task.Id)?.Status == TaskStatuses.Completed) StartAvailable(task.ConversationId);
            }
            catch (Exception availEx)
            {
                Trace.TraceWarning("Starting available delegated tasks failed: {0}", availEx.GetType().Name);
            }
        }
    }

    private void PublishTaskUpdate(string taskId)
    {
        var t = _db.GetTask(taskId);
        if (t is not null)
            _bus.Publish(t.ConversationId, "task_updated", t);
    }

    private void PublishTaskReport(DelegationTask task, AgentConfig agent, string status, string summary)
    {
        var branchTag = string.IsNullOrEmpty(task.BranchName) ? "" : $"（分支 `{task.BranchName}`）";
        var report = _db.InsertMessage(new ChatMessage
        {
            ConversationId = task.ConversationId,
            SenderType = "system",
            SenderAgentId = agent.Id,
            SenderName = $"子任务完成 · {agent.Name}",
            SenderColor = agent.Color,
            Content = $"**委派任务「{task.Title}」{branchTag}** 状态：`{status}`\n\n{summary}",
            Status = MessageStatuses.Completed,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        });
        _bus.Publish(task.ConversationId, "message_completed", report);
        _db.TouchConversation(task.ConversationId);
    }
}
