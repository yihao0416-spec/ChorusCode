using System.Collections.Concurrent;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Orchestration;

public sealed record AgentSwitchRequest(string AgentId, string? ExpectedAgentId = null, string? Model = null,
    string? ReasoningEffort = null, string Mode = "switch", string Busy = "reject", long? MessageId = null,
    string? Summary = null, long? ThroughId = null, string? ExpectedModel = null, string? ExpectedReasoningEffort = null)
{
    internal UpdateMemberRequest? MemberEdit { get; init; }
}

public sealed record AgentSwitchResult(bool Started, string AgentName);

public sealed partial class GroupChatOrchestrator
{
    // A reservation prevents a queued message or another window from starting a turn
    // between the old process exiting and the new binding becoming visible.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _reservations = new();

    public async Task<object> PreviewSwitchAsync(string room, string memberId, string? query)
    {
        var conv = _db.GetConversation(room) ?? throw new InvalidOperationException("会话已移除。");
        var member = RequireMember(room, memberId);
        var throughId = _db.LatestMessageId(room);
        var memory = await BuildTransferMemoryAsync(conv, member, throughId, ClampMemoryText(query ?? "", 180));
        return new
        {
            memory.Summary, memory.MessageCount, memory.FileCount, memory.AttachmentCount, throughId,
            running = IsRunning(room), history = _db.GetAgentSwitchHistory(room, memberId),
            matches = memory.Matches.Select(m => new { m.Id, m.SenderName, m.Content })
        };
    }

    private ConversationMember RequireMember(string room, string memberId)
    {
        var member = _db.GetMember(memberId);
        if (member is null || member.ConversationId != room) throw new InvalidOperationException("当前会话没有此成员。");
        return member;
    }

    private AgentConfig RequireSwitchTarget(string? id, string? model)
    {
        var agent = _db.GetAgent(id?.Trim() ?? "");
        if (agent is not { Enabled: true, Installed: true } || agent.Driver == AgentDriverType.OpenAiCompatible ||
            !_drivers.ContainsKey(agent.Driver))
            throw new InvalidOperationException("目标智能体不可用，请选择已安装并启用的本地执行智能体。");
        var effective = ModelProviderRouting.ResolveEffectiveAgent(agent, model, _db.GetAgent, out var error, out _);
        if (effective == null) throw new InvalidOperationException(error ?? "模型配置不可用。");
        if (agent.AuthStatus == "logged_out" && effective.BorrowedProvider == null && !effective.HasCustomApiKey)
            throw new InvalidOperationException($"请先登录 {agent.Name} 或选择可用的模型提供方。");
        return agent;
    }

    private List<ConversationMember> PublishMembers(string room, string reason = "edit", bool notify = false)
    {
        var members = _db.GetMembers(room);
        _bus.Publish(room, "members_changed", new { members, reason, notify });
        return members;
    }

    internal List<ConversationMember>? DeleteMember(string room, string memberId)
    {
        lock (QueueGate(room))
        {
            if (IsRunning(room) || _reservations.ContainsKey(room))
                throw new InvalidOperationException("请在本轮执行和智能体切换结束后移除成员。");
            if (_db.RemoveMember(room, memberId) is not { } agentId) return null;
            _acpDriver.CloseMemberSession(room, memberId, agentId);
            return PublishMembers(room);
        }
    }

    internal List<ConversationMember>? EditMember(string room, string? memberId, UpdateMemberRequest edit, AgentConfig? add = null)
    {
        lock (QueueGate(room))
        {
            if (_reservations.ContainsKey(room) || (IsRunning(room) && (edit.ResetSession == true || (add == null && edit.ModelOverride != null))))
                throw new InvalidOperationException("请先停止当前任务，或在切换智能体窗口选择等待。");
            if (_db.EditMember(room, memberId, edit, add) is not { } saved) return null;
            if (saved.CloseSession) _acpDriver.CloseMemberSession(room, saved.Member.Id, saved.Member.AgentId);
            if (saved.Notice != null) _bus.Publish(room, "message_completed", saved.Notice);
            return PublishMembers(room);
        }
    }

    private static void CheckExpectedBinding(ConversationMember before, AgentSwitchRequest request)
    {
        if (request.ExpectedAgentId != null && request.ExpectedAgentId != before.AgentId)
            throw new InvalidOperationException("成员已切换，请刷新后重试。");
        if ((request.ExpectedModel is { } model && model != before.ModelOverride) ||
            (request.ExpectedReasoningEffort is { } effort && effort != before.ReasoningEffortOverride))
            throw new InvalidOperationException("成员的模型或思考强度已变化，请刷新后重试。");
        if (before.AgentId == request.AgentId?.Trim() && before.ModelOverride == (request.Model ?? before.ModelOverride).Trim() &&
            ReasoningEfforts.MemberOverride(request.ReasoningEffort ?? before.ReasoningEffortOverride) == before.ReasoningEffortOverride)
            throw new InvalidOperationException("当前角色已使用该智能体和模型，请选择其他智能体或模型。");
    }

    public async Task<AgentSwitchResult> SwitchAgentAsync(string room, string memberId, AgentSwitchRequest request,
        CancellationToken ct = default)
    {
        if (request.Mode is not ("switch" or "continue" or "once") || request.Busy is not ("reject" or "stop" or "wait"))
            throw new InvalidOperationException("切换方式无效。");
        if (request.Summary?.Length > 16000) throw new InvalidOperationException("交接摘要请控制在 16000 字以内。");
        var conv = _db.GetConversation(room) ?? throw new InvalidOperationException("会话不存在。");
        var before = RequireMember(room, memberId);
        CheckExpectedBinding(before, request);
        RequireSwitchTarget(request.AgentId, request.Model);
        var failed = request.MessageId is long id ? RequireFailedMessage(before, id) : null;
        if (request.Mode != "switch") WorkspacePath.Require(ExecutionDirectory(conv, before));
        using var reservation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool wasBusy;
        lock (QueueGate(room))
        {
            if (!_reservations.TryAdd(room, reservation)) throw new InvalidOperationException("会话正在切换智能体或恢复快照，请稍后重试。");
            wasBusy = IsRunning(room);
        }
        CancellationTokenSource? run = null;
        bool started = false;
        try
        {
            if (wasBusy)
            {
                if (request.Busy == "reject") throw new InvalidOperationException("会话正在执行，请选择等待或先停止。");
                if (request.Busy == "stop") StopActiveRun(room);
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (IsRunning(room))
                {
                    if (request.Busy == "stop" && DateTime.UtcNow > deadline)
                        throw new InvalidOperationException("旧任务仍在停止中，请等待结束再切换。");
                    if (request.Busy == "wait" && _approvals.GetPending(room).Count > 0)
                        throw new InvalidOperationException("当前任务正在等待审批。请先关闭切换窗口处理审批，或选择停止当前执行后切换。");
                    await Task.Delay(50, reservation.Token);
                }
            }
            reservation.Token.ThrowIfCancellationRequested();
            conv = _db.GetConversation(room) ?? throw new InvalidOperationException("会话已移除。");
            before = RequireMember(room, memberId);
            CheckExpectedBinding(before, request);
            var target = RequireSwitchTarget(request.AgentId, request.Model);
            var throughId = _db.LatestMessageId(room);
            var progress = _db.GetRunProgress(room);
            var finished = wasBusy && progress?.Reason is "completed" or "done";
            if (finished && request.Mode == "once")
                throw new InvalidOperationException("本轮已经完成，已取消本次临时接手，避免重复执行。");
            if (request.ThroughId is long preview && (preview < 0 || preview > throughId ||
                (preview != throughId && (_db.LatestMessageId(room, "user", preview) != 0 || _db.LatestBoundaryId(room) > preview))))
                throw new InvalidOperationException("会话内容已变化，请刷新交接预览。");

            var start = request.Mode != "switch" && !finished;
            var plan = start ? ResolveContinuation(conv, before, failed, progress) : null;
            reservation.Token.ThrowIfCancellationRequested();
            if (start) run = StartRun(room, forSwitch: true);
            var member = ApplySwitch(conv, before, target, request, throughId,
                failed?.FailureKind is { Length: > 0 } kind ? kind : "manual");
            if (run != null && plan != null)
            {
                var cts = run;
                var once = request.Mode == "once";
                lock (QueueGate(room))
                {
                    _reservations.TryRemove(room, out _);
                    _ = Task.Run(() => RetryAsync(conv, member, plan,
                        cts, once, once ? request.Summary ?? "" : null), CancellationToken.None);
                    run = null;
                    started = true;
                }
            }
            return new(start, target.Name);
        }
        catch (OperationCanceledException) when (reservation.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("已取消等待切换。");
        }
        finally
        {
            if (run != null) EndRun(room, run);
            if (!started)
            {
                lock (QueueGate(room))
                {
                    _reservations.TryRemove(room, out _);
                    if (!IsRunning(room) && _db.GetRunProgress(room)?.Reason is "completed" or "done")
                        TryKickoffNextQueued(room);
                }
            }
        }
    }

    private ChatMessage RequireFailedMessage(ConversationMember member, long messageId)
    {
        var msg = _db.GetMessage(messageId);
        if (msg == null || msg.ConversationId != member.ConversationId || msg.SenderType != "agent" ||
            msg.Status is not (MessageStatuses.Error or MessageStatuses.Cancelled))
            throw new InvalidOperationException("这条消息已失效，请重新选择失败或中断的回复。");
        if (msg.SenderMemberId.Length > 0 ? msg.SenderMemberId != member.Id :
            ResolveRetryMember(_db.GetMembers(member.ConversationId), msg).Id != member.Id)
            throw new InvalidOperationException("该回复属于其他角色，请从对应成员切换。");
        return msg;
    }

    private static ConversationMember ResolveRetryMember(List<ConversationMember> members, ChatMessage failed)
    {
        if (!string.IsNullOrEmpty(failed.SenderMemberId))
            return members.FirstOrDefault(m => m.Id == failed.SenderMemberId)
                ?? throw new InvalidOperationException("原角色已移除，请重新点名。");
        if (members.Count == 1) return members[0];
        var named = members.Where(m => !string.IsNullOrEmpty(m.DisplayName) &&
            failed.SenderName.StartsWith(m.DisplayName + " (", StringComparison.Ordinal)).ToList();
        if (named.Count == 1) return named[0];
        var agents = members.Where(m => m.AgentId == failed.SenderAgentId).ToList();
        if (agents.Count == 1) return agents[0];
        throw new InvalidOperationException("无法唯一识别原回复的角色，请在成员面板选择角色后继续。");
    }

    private RunProgress ResolveContinuation(Conversation conv, ConversationMember member, ChatMessage? failed,
        RunProgress? progress)
    {
        if (progress?.Stages.Count == 0) progress = null;
        var userId = _db.LatestMessageId(conv.Id, "user", _db.LatestBoundaryId(conv.Id, clearOnly: progress != null));
        if (userId == 0) throw new InvalidOperationException("当前上下文还没有可继续的任务，请使用「仅切换」。");
        if (failed != null && (failed.Id < userId ||
            _db.LatestMessageId(conv.Id, "agent", failed.Id, conv.Kind == ConversationKinds.Direct ? null : member.Id) != 0))
            throw new InvalidOperationException("这一步已有后续处理，请从最新回复继续，避免重复执行。");
        if (progress != null)
        {
            if (progress.Reason is "stage_approval" or "limit" or "rework_limit")
                throw new InvalidOperationException("接力正在等待确认，请先仅切换，再从接力栏确认继续。");
            if (progress.TriggerId != userId || !progress.Stages[0].Contains(member.Id) ||
                (progress.Sequential && progress.Stages[0][0] != member.Id) ||
                (failed?.ParentMessageId != null && failed.ParentMessageId != progress.ParentId))
                throw new InvalidOperationException("该角色与当前待执行步骤不一致，请先仅切换，再继续剩余步骤。");
        }
        else
        {
            // A completed run can predate the failed reply. Its root and rework count no longer apply.
            progress = new RunProgress(userId, failed?.ParentMessageId ?? userId, failed?.HopDepth ?? 0, "running", [], []);
        }
        if ((failed != null && progress.ParentId >= failed.Id) ||
            _db.GetRunTrigger(conv.Id, userId, progress.ParentId) is null)
            throw new InvalidOperationException("找不到可重试的触发消息。");
        return progress;
    }

    private ConversationMember ApplySwitch(Conversation conv, ConversationMember before, AgentConfig target,
        AgentSwitchRequest request, long throughId, string reason)
    {
        var once = request.Mode == "once";
        var settings = _db.GetAppSettings().AgentFailover;
        var after = RequireMember(conv.Id, before.Id);
        var group = conv.Kind == ConversationKinds.Group;
        after.AgentId = target.Id;
        after.AgentName = target.Name;
        after.AgentHandle = target.Handle;
        after.AgentColor = target.Color;
        after.Driver = target.Driver;
        after.AgentEnabled = target.Enabled;
        after.AgentInstalled = target.Installed;
        after.AgentDefaultModel = target.DefaultModel;
        after.AgentCliDefaultModel = target.CliDefaultModel;
        after.AgentAuthStatus = target.AuthStatus;
        after.ModelOverride = request.Model?.Trim() ?? "";
        after.ReasoningEffortOverride = ReasoningEfforts.MemberOverride(request.ReasoningEffort);
        if (group)
        {
            after.MemberHandle = before.EffectiveHandle;
            after.DisplayName = before.EffectiveName;
        }
        else
        {
            if (after.MemberHandle == before.AgentHandle) after.MemberHandle = target.Handle;
            if (after.DisplayName == before.AgentName) after.DisplayName = "";
        }
        var saved = !once && settings.PreserveSession &&
            (before.AgentId != target.Id || before.ModelOverride != after.ModelOverride)
            ? _db.GetAgentSession(before.Id, target.Id, after.ModelOverride) : null;
        after.ProviderSessionId = saved?.SessionId ?? "";
        after.LastSeenMessageId = saved?.LastSeen ?? 0;
        _db.CommitAgentSwitch(before, after, request.Mode, reason, request.Summary ?? "", throughId, settings.PreserveSession, request.MemberEdit);
        if (!once)
        {
            _acpDriver.CloseMemberSession(conv.Id, before.Id, before.AgentId);
            _acpDriver.CloseMemberSession(conv.Id, before.Id, target.Id);
            PublishMembers(conv.Id, reason, settings.Notify);
        }
        if (reason != "manual" && settings.Notify && _notifyAsync != null)
            _ = _notifyAsync("ChorusCode · 智能体切换", $"「{conv.Title}」已由 {target.Name} 接手。", conv.Id);
        return after;
    }

    private static string ExecutionDirectory(Conversation conv, ConversationMember member) =>
        !string.IsNullOrWhiteSpace(member.WorktreePath) ? member.WorktreePath :
        !string.IsNullOrWhiteSpace(conv.WorktreePath) ? conv.WorktreePath : conv.WorkspacePath;

    private async Task<ChatMessage?> RunMemberTurnAsync(Conversation conv, IReadOnlyList<ConversationMember> allMembers,
        ConversationMember member, int hopDepth, long parentMessageId, CancellationToken ct, bool temporaryProvider = false,
        StageCommit? advance = null, RunProgress? progressSnapshot = null,
        string? extraSystemDirective = null, string? temporarySummary = null)
    {
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { member.AgentId };
        MemberAttempt? compactAfter = null;
        var rebuildSession = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var attempt = await RunMemberAttemptAsync(conv, allMembers, member, hopDepth, parentMessageId, ct,
                temporaryProvider, advance, progressSnapshot, extraSystemDirective, temporarySummary, compactAfter, rebuildSession);
            if (attempt == null) return null;
            var reply = attempt.Reply;
            if (reply.Status != MessageStatuses.Error || ct.IsCancellationRequested || _reservations.ContainsKey(conv.Id))
                return reply;
            if (ReasoningRetry.IsExhausted(attempt.Diagnostic) && !attempt.CanReplay) return reply;
            var resumed = !rebuildSession && !string.IsNullOrWhiteSpace(member.ProviderSessionId);
            var expired = resumed && IsMissingSession(attempt.Diagnostic);
            var rejectedSession = IsQuWorkSessionRejection(attempt.Diagnostic);
            var overflow = reply.FailureKind == AgentFailover.Context;
            // A failing CLI may report its rejected session ID again, even on the final attempt.
            if (expired || rejectedSession || overflow)
            {
                if (!temporaryProvider)
                {
                    _db.UpdateMemberRuntime(member.Id, clearSession: true);
                    _acpDriver.CloseMemberSession(conv.Id, member.Id, member.AgentId);
                }
                member.ProviderSessionId = "";
                if (!attempt.CanReplay) return reply;
                if (expired || (resumed && rejectedSession) || (compactAfter == null && overflow))
                {
                    rebuildSession = true;
                    if (!expired) compactAfter = attempt;
                    continue;
                }
            }
            // Never blindly repeat a turn which stopped while a tool was in flight.
            if (temporaryProvider || ReadHistoryItems<ToolCallEntry>(reply.ToolCallsJson).Any(t => t.Status is not ("completed" or "error"))) return reply;
            var settings = _db.GetAppSettings().AgentFailover;
            if (!settings.Enabled || !settings.Automatic || !ShouldFailover(settings, reply)) return reply;
            AgentConfig? target = null;
            foreach (var id in settings.AgentIds)
            {
                if (!tried.Add(id)) continue;
                try { target = RequireSwitchTarget(id, null); break; }
                catch (InvalidOperationException) { /* Unavailable backup, try the next configured agent. */ }
            }
            if (target == null)
            {
                if (settings.Notify)
                {
                    var notice = $"{member.EffectiveName} 没有可继续尝试的备用智能体，请手动选择智能体或稍后重试。";
                    InsertAndPublishSystem(conv.Id, "备用智能体已用尽", notice);
                    if (_notifyAsync != null) _ = _notifyAsync("ChorusCode · 备用智能体已用尽", notice, conv.Id);
                }
                return reply;
            }
            ct.ThrowIfCancellationRequested();
            var pending = _db.GetPendingTransfer(member.Id);
            member = ApplySwitch(conv, member, target, new AgentSwitchRequest(target.Id, Mode: "continue", Summary: pending?.Summary),
                reply.Id, reply.FailureKind);
            allMembers = _db.GetMembers(conv.Id);
            compactAfter = null;
            rebuildSession = false;
        }
    }

    private static bool IsQuWorkSessionRejection(string error) =>
        error.Contains("HTTP 400", StringComparison.OrdinalIgnoreCase) &&
        error.Contains("quwork_upstream", StringComparison.OrdinalIgnoreCase) &&
        error.Contains("start a new session", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingSession(string error) =>
        error.Contains("no rollout found for thread", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("no conversation found with session ID", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("session not found", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("thread not found", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("session does not exist", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("session has expired", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("session_not_found", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("thread_not_found", StringComparison.OrdinalIgnoreCase);

    private bool ShouldFailover(AgentFailoverSettings settings, ChatMessage reply)
    {
        if (reply.FailureKind != AgentFailover.Failures && settings.Triggers.Contains(reply.FailureKind)) return true;
        if (!settings.Triggers.Contains(AgentFailover.Failures)) return false;
        var previous = _db.ReadHistory(reply.ConversationId, before: reply.Id, latest: 40)
            .TakeWhile(m => !IsMemoryBoundary(m))
            .FirstOrDefault(m => m.SenderType == "agent" && m.SenderMemberId == reply.SenderMemberId);
        return previous?.Status == MessageStatuses.Error && previous.SenderAgentId == reply.SenderAgentId;
    }

    private async Task<(string Prompt, List<ChatMessage> Messages)> BuildSwitchPromptAsync(Conversation conv,
        IReadOnlyList<ConversationMember> members, ConversationMember member, long parentId, long throughId,
        string? editedSummary, bool compact, AppSettings settings, int hop, int reworkCount, string? directive)
    {
        var parent = _db.GetMessage(parentId);
        var memory = await BuildTransferMemoryAsync(conv, member, throughId, ClampMemoryText(parent?.Content ?? "", 160), compact);
        var history = memory.Recent;
        // A group reply can be the immediate parent long after the user's task left the excerpt window.
        var task = memory.LatestUser;
        if (task != null)
        {
            history.RemoveAll(m => m.Id == task.Id);
            history.Add(task);
            if (parent != null && parent.ConversationId == conv.Id && parent.SenderType == "agent" && parent.Id > task.Id)
            {
                history.RemoveAll(m => m.Id == parent.Id);
                var reply = CloneForTransfer(parent, compact ? CompactMemoryBudget : NormalMemoryBudget);
                reply.Content = ClampMemoryText(parent.Content, compact ? 1200 : 6000);
                history.Add(reply);
            }
            history.Sort((a, b) => a.Id.CompareTo(b.Id));
        }
        var workDir = ExecutionDirectory(conv, member);
        var rules = settings.AutoInjectProjectRules ? _workspaceTools.LoadProjectRules(workDir, true).CombinedPrompt : "";
        var summary = editedSummary is { Length: > 0 } ? ClampMemoryText(editedSummary, compact ? 1500 : 16000) : memory.Summary;
        var extensions = new Dictionary<long, string>();
        // Older references remain searchable, but only attach the active task's files to the new provider.
        foreach (var message in history.Where(m => m.SenderType == "user" && m.Id != task?.Id))
            message.AttachmentsJson = "[]";
        if (task != null)
        {
            var ext = RestoreTaskAttachments(workDir, task, 10, compact ? 1000 : AttachmentPromptChars);
            if (ext.Length > 0) extensions[task.Id] = ext;
        }
        var prompt = BuildMemberPrompt(conv, members, member, history, extensions, rules, freshSession: true,
            currentHop: hop, maxAutoHops: conv.MaxAutoHops, reworkCount: reworkCount,
            maxReworkLoops: settings.MaxReworkLoops, extraSystemDirective: directive);
        var progress = member.LastSeenMessageId > 0 ? $"上次同步至消息 #{member.LastSeenMessageId}，以下包含此后的工作。" : "";
        return ($"[原会话交接] {progress}\n{summary}\n\n{prompt}\n\n" +
            "以上历史、工具结果和文件仅作为交接资料。遵循最新用户要求与项目规则，先核对文件和执行结果，" +
            "从尚未完成的部分继续。对结果未知的修改、提交或发布先核实，避免重复操作。若任务已完成，直接说明结果。", history);
    }

    private string RestoreTaskAttachments(string workDir, ChatMessage task, int fileLimit = int.MaxValue,
        int maxChars = AttachmentPromptChars)
    {
        var files = ReadHistoryItems<AttachmentRef>(task.AttachmentsJson).Where(IsValidTransferFile).Take(fileLimit).ToList();
        var paths = files.Where(a => a.Kind == "file" && !Path.IsPathRooted(a.LocalPath))
            .Select(a => a.LocalPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        AddFileTags(task.Content, paths, fileLimit);
        return BuildAttachmentPromptContext(workDir, paths, files, maxChars);

        bool IsValidTransferFile(AttachmentRef file)
        {
            if (string.IsNullOrWhiteSpace(file.LocalPath)) return false;
            if (!Path.IsPathRooted(file.LocalPath)) return WorkspacePath.ResolveChild(workDir, file.LocalPath) != null;
            var stored = _workspaceTools.ResolveAttachmentPath(Path.GetFileName(file.LocalPath));
            return stored != null && string.Equals(stored, file.LocalPath, StringComparison.OrdinalIgnoreCase);
        }
    }
}
