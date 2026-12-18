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
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeTasks = new();
    private readonly ConcurrentDictionary<string, string> _childTasks = new();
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

    public void SetNotifier(Func<string, string, string?, Task>? notifyAsync)
    {
        _notifyAsync = notifyAsync;
    }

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
        _db.InsertConversation(childConv);
        _db.CopyRoomPermission(parentConv.Id, childConvId);

        var childMember = _db.UpsertMember(new ConversationMember
        {
            Id = $"mem_{Guid.NewGuid():N}"[..16],
            ConversationId = childConvId,
            AgentId = targetAgent.Id,
            RolePrompt = $"你正在执行主会话委派的独立子任务：{title}。请专注完成并在最后给出清晰的结果摘要。",
            ModelOverride = modelOverride?.Trim() ?? "",
            SortOrder = 0
        });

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
        _db.InsertTask(task);
        _bus.Publish(parentConversationId, "task_updated", task);
        if (task.Status == TaskStatuses.Queued)
        {
            StartAvailable(parentConversationId);
            return _db.GetTask(task.Id)!;
        }
        Launch(task, childConv, childMember, resolvedTarget, parentCt);
        return task;
    }

    private void Launch(DelegationTask task, Conversation childConv, ConversationMember childMember, AgentConfig effectiveAgent, CancellationToken parentCt)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
        _activeTasks[task.Id] = cts;
        _childTasks[childConv.Id] = task.Id;
        _bus.Publish(childConv.Id, "room_status", new { running = true });
        _ = Task.Run(() => ExecuteDelegatedTaskAsync(task, childConv, childMember, effectiveAgent, cts), CancellationToken.None);
    }

    private void StartAvailable(string room)
    {
        foreach (var task in _db.GetTasks(room).Where(t => t.Status == TaskStatuses.Queued))
        {
            if (task.Dependencies.Any(id => _db.GetTask(id)?.Status != TaskStatuses.Completed)) continue;
            try { StartExisting(task); }
            catch (InvalidOperationException ex)
            {
                if (_db.GetTask(task.Id)?.Status != TaskStatuses.Queued) continue;
                _db.UpdateTask(task.Id, TaskStatuses.Failed, ex.Message);
                PublishTaskUpdate(task.Id);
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
        if (_activeTasks.ContainsKey(task.Id) || !_db.TransitionTask(task.Id, task.Status, false))
            throw new InvalidOperationException("该步骤的状态已变化。");
        PublishTaskUpdate(task.Id);
        Launch(_db.GetTask(task.Id)!, child, member, resolvedAgent, CancellationToken.None);
    }

    public void ChangeStep(string id, bool accept)
    {
        var task = _db.GetTask(id) ?? throw new InvalidOperationException("步骤不存在。");
        if (task.ParentAgentId == "arena") throw new InvalidOperationException("请在 Arena 中处理该方案。");
        if (accept && task.Status == TaskStatuses.Completed && _db.TransitionTask(id, task.Status, true))
        {
            PublishTaskUpdate(id);
            return;
        }
        if (accept || task.Status is not (TaskStatuses.Failed or TaskStatuses.Cancelled))
            throw new InvalidOperationException("该操作不适用于当前状态。");
        if (task.Dependencies.Any(dep => _db.GetTask(dep)?.Status != TaskStatuses.Completed))
            throw new InvalidOperationException("请先完成前置步骤。");
        StartExisting(task);
    }

    public bool IsChildRunning(string id) => _childTasks.ContainsKey(id);
    public bool CancelChild(string id) => _childTasks.TryGetValue(id, out var taskId) && CancelTask(taskId);

    public bool CancelTask(string taskId)
    {
        if (!_activeTasks.TryGetValue(taskId, out var cts)) return false;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { return false; }
        return true;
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
        var content = new StringBuilder();
        var thinking = new StringBuilder();
        var tools = new List<ToolCallEntry>();
        var redaction = CredentialRedactor.For(agent);
        var textCarry = new StringBuilder();
        var thinkingCarry = new StringBuilder();
        int inputTokens = 0;
        int outputTokens = 0;
        double costUsd = 0;
        var sw = new Stopwatch();
        long? firstTokenMs = null;
        bool costKnown = false;
        bool estimated = true;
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

            agentMsg = _db.InsertMessage(new ChatMessage
            {
                ConversationId = childConv.Id,
                SenderType = "agent",
                SenderAgentId = agent.Id,
                SenderName = agent.Name,
                SenderColor = agent.Color,
                Status = MessageStatuses.Streaming,
                ModelUsed = string.IsNullOrWhiteSpace(agent.DefaultModel) ? agent.CliDefaultModel ?? "" : agent.DefaultModel,
                ParentMessageId = userMsg.Id,
                CreatedAt = DateTimeOffset.UtcNow.ToString("O")
            });
            _bus.Publish(childConv.Id, "message_started", agentMsg);

            string? sessionId = null;
            string? errText = null;
            sw.Start();
            var appSettings = _db.GetEffectiveSettings(childConv.Id);
            var policy = appSettings.PermissionPolicy;

            var req = new AgentRunRequest(
                ConversationId: childConv.Id,
                Agent: agent,
                Prompt: prompt,
                WorkingDirectory: task.WorkingDirectory,
                ProviderSessionId: null,
                CancellationToken: cts.Token,
                PermissionPolicy: policy,
                ReasoningEffort: ReasoningEffortResolver.ResolveEffectiveRequestedEffort(appSettings, agent, null)
            );

            await foreach (var rawEvent in driver.RunWithReasoningRetryAsync(req))
            {
                var evt = CredentialRedactor.Redact(rawEvent, redaction);
                switch (evt.Kind)
                {
                    case AgentEventKind.SessionStarted when !string.IsNullOrEmpty(evt.SessionId):
                        sessionId = evt.SessionId;
                        _db.UpdateMemberRuntime(childMember.Id, providerSessionId: sessionId);
                        break;
                    case AgentEventKind.Phase when evt.Text == ReasoningRetry.Phase:
                        _bus.Publish(childConv.Id, "agent_phase", new { messageId = agentMsg.Id, phase = evt.Text });
                        break;
                    case AgentEventKind.TextDelta when !string.IsNullOrEmpty(evt.Text):
                        firstTokenMs ??= sw.ElapsedMilliseconds;
                        var textDelta = redaction.RedactDelta(evt.Text, textCarry);
                        if (textDelta.Length > 0)
                        {
                            content.Append(textDelta);
                            _bus.Publish(childConv.Id, "text_delta", new MessageDelta(agentMsg.Id, textDelta));
                        }
                        break;
                    case AgentEventKind.ThinkingDelta when !string.IsNullOrEmpty(evt.Text):
                        var thinkingDelta = redaction.RedactDelta(evt.Text, thinkingCarry);
                        if (thinkingDelta.Length > 0)
                        {
                            thinking.Append(thinkingDelta);
                            _bus.Publish(childConv.Id, "thinking_delta", new MessageDelta(agentMsg.Id, thinkingDelta));
                        }
                        break;
                    case AgentEventKind.ToolCall:
                        var tc = new ToolCallEntry
                        {
                            Id = evt.ToolCallId ?? Guid.NewGuid().ToString("N")[..8],
                            Name = evt.ToolName ?? "tool",
                            Input = evt.ToolInput ?? "{}"
                        };
                        tools.Add(tc);
                        _bus.Publish(childConv.Id, "tool_call", new ToolUpdate(agentMsg.Id, tc with { }));
                        break;
                    case AgentEventKind.ToolResult:
                        var match = tools.LastOrDefault(t => t.Id == evt.ToolCallId) ?? tools.LastOrDefault();
                        if (match is not null)
                        {
                            match.Output = evt.ToolOutput ?? "";
                            match.IsError = evt.IsError;
                            match.Status = evt.IsError ? "error" : "completed";
                            _bus.Publish(childConv.Id, "tool_result", new ToolUpdate(agentMsg.Id, match with { }));
                        }
                        break;
                    case AgentEventKind.TurnCompleted:
                        costKnown = evt.CostUsd.HasValue;
                        estimated = evt.UsageEstimated || !evt.InputTokens.HasValue || !evt.OutputTokens.HasValue;
                        if (evt.CostUsd.HasValue) costUsd = evt.CostUsd.Value;
                        if (evt.InputTokens.HasValue) inputTokens = evt.InputTokens.Value;
                        if (evt.OutputTokens.HasValue) outputTokens = evt.OutputTokens.Value;
                        break;
                    case AgentEventKind.Error:
                        costKnown = evt.CostUsd.HasValue;
                        estimated = evt.UsageEstimated || !evt.InputTokens.HasValue || !evt.OutputTokens.HasValue;
                        errText = evt.Text ?? "执行失败";
                        if (evt.CostUsd.HasValue) costUsd = evt.CostUsd.Value;
                        if (evt.InputTokens.HasValue) inputTokens = evt.InputTokens.Value;
                        if (evt.OutputTokens.HasValue) outputTokens = evt.OutputTokens.Value;
                        break;
                }
            }

            sw.Stop();
            FlushRedactedDelta(childConv.Id, agentMsg.Id, "text_delta", textCarry, content, redaction);
            FlushRedactedDelta(childConv.Id, agentMsg.Id, "thinking_delta", thinkingCarry, thinking, redaction);
            var finalContent = content.ToString();
            var toolsJson = JsonSerializer.Serialize(tools, JsonSerializerOptions.Web);
            var msgStatus = cts.IsCancellationRequested ? MessageStatuses.Cancelled
                : errText is not null ? MessageStatuses.Error
                : MessageStatuses.Completed;
            if (errText is not null && string.IsNullOrWhiteSpace(finalContent))
                finalContent = $"[错误] {errText}";

            if (estimated && inputTokens == 0) inputTokens = Math.Max(1, prompt.Length / 3);
            if (estimated && outputTokens == 0 && content.Length > 0) outputTokens = Math.Max(1, content.Length / 3);

            _db.UpdateMessage(agentMsg.Id, finalContent, thinking.ToString(), toolsJson, msgStatus, sw.ElapsedMilliseconds, inputTokens, outputTokens, costUsd);
            _db.UpdateMemberRuntime(childMember.Id, lastSeenMessageId: agentMsg.Id);
            var completedMsg = _db.GetMessage(agentMsg.Id)!;
            _db.RecordUsage(completedMsg, agent, firstTokenMs, estimated, costKnown, errText);
            _bus.Publish(childConv.Id, "message_completed", completedMsg);

            var taskStatus = cts.IsCancellationRequested ? TaskStatuses.Cancelled
                : errText is not null ? TaskStatuses.Failed
                : TaskStatuses.Completed;
            var summary = finalContent.Length > 1500 ? finalContent[..1500] + "\n..." : finalContent;
            _db.UpdateTask(task.Id, taskStatus, summary);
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
            sw.Stop();
            FlushRedactedDelta(childConv.Id, agentMsg?.Id ?? 0, "text_delta", textCarry, content, redaction);
            FlushRedactedDelta(childConv.Id, agentMsg?.Id ?? 0, "thinking_delta", thinkingCarry, thinking, redaction);
            var errorMessage = redaction.Redact(ex.Message) ?? "执行失败";
            if (agentMsg is not null)
            {
                var partialContent = content.ToString();
                var finalContent = string.IsNullOrWhiteSpace(partialContent)
                    ? cancelled ? "任务已取消。" : errorMessage
                    : partialContent;
                _db.UpdateMessage(agentMsg.Id, finalContent, thinking.ToString(),
                    JsonSerializer.Serialize(tools, JsonSerializerOptions.Web),
                    cancelled ? MessageStatuses.Cancelled : MessageStatuses.Error,
                    sw.ElapsedMilliseconds, inputTokens, outputTokens, costUsd);
                _bus.Publish(childConv.Id, "message_completed", _db.GetMessage(agentMsg.Id)!);
            }
            _db.UpdateTask(task.Id, cancelled ? TaskStatuses.Cancelled : TaskStatuses.Failed, cancelled ? "任务已取消。" : errorMessage);
            PublishTaskUpdate(task.Id);
            if (agentMsg is not null && task.ParentAgentId != "arena")
                PublishTaskReport(task, agent,
                    cancelled ? TaskStatuses.Cancelled : TaskStatuses.Failed,
                    cancelled ? "任务已取消。" : errorMessage);
        }
        finally
        {
            _activeTasks.TryRemove(task.Id, out _);
            _childTasks.TryRemove(childConv.Id, out _);
            _bus.Publish(childConv.Id, "room_status", new { running = false });
            cts.Dispose();
            if (_db.GetTask(task.Id)?.Status == TaskStatuses.Completed) StartAvailable(task.ConversationId);
        }
    }

    private void FlushRedactedDelta(
        string conversationId,
        long messageId,
        string eventType,
        StringBuilder carry,
        StringBuilder target,
        CredentialRedactionScope redaction)
    {
        if (messageId == 0) { carry.Clear(); return; }
        var delta = redaction.Flush(carry);
        if (delta.Length == 0) return;
        target.Append(delta);
        _bus.Publish(conversationId, eventType, new MessageDelta(messageId, delta));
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
