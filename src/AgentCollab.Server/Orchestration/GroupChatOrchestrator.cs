using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Storage;

namespace AgentCollab.Server.Orchestration;

public sealed record MentionParseResult(
    bool MentionsAll,
    List<ConversationMember> Targets
);

public sealed record RoutingDecision(
    List<ConversationMember> Targets,
    bool Sequential
);

public sealed record FollowUpDispatchPlan(
    List<List<ConversationMember>> Stages,
    bool ExplicitlyDone = false,
    bool UsedStructuredDirective = false
);

/// <summary>
/// Pure routing helpers for group chat `@mention` parsing and collaboration mode dispatch.
/// </summary>
public static partial class GroupChatRouter
{
    [GeneratedRegex(@"(?<![\p{L}\p{N}._-])@([\p{L}\p{N}_-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MentionRegex();

    [GeneratedRegex(@"```[\s\S]*?(?:```|$)|`[^`\r\n]*`|\[[^\]\r\n]*\]\([^)\s]*(?:\s+(?:""[^""\r\n]*""|'[^'\r\n]*'))?\)")]
    private static partial Regex MentionLiteralRegex();

    [GeneratedRegex(@"<<<\s*DONE\s*>>>", RegexOptions.IgnoreCase)]
    private static partial Regex DoneDirectiveRegex();

    [GeneratedRegex(@"<<<\s*(NEXT|PARALLEL|PIPELINE)\s*:\s*((?:(?!>>>)[^\r\n])+?)\s*>>>", RegexOptions.IgnoreCase)]
    private static partial Regex RouteDirectiveRegex();

    [GeneratedRegex(@"(完成后|实现后|写完后|开发完(?:成)?后|修改完(?:成)?后|构建完(?:成)?后|改完后|待[^。；\n]{0,18}?完成|之后再|然后再|随后交由|并交由|再交由|最后交由|完成后交由|交由|然后交给|再交给|之后交给|after\b[^.!?\n]{0,24}|then\s+|once\b[^.!?\n]{0,24}done)", RegexOptions.IgnoreCase)]
    private static partial Regex DeferredContextRegex();

    public static MentionParseResult ExtractMentions(string text, IReadOnlyList<ConversationMember> members)
    {
        if (string.IsNullOrWhiteSpace(text) || members.Count == 0)
            return new MentionParseResult(false, []);

        var mentionsAll = false;
        var matched = new List<ConversationMember>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var literalRanges = MentionLiteralRegex().Matches(text);
        foreach (Match m in MentionRegex().Matches(text))
        {
            if (literalRanges.Any(literal => m.Index < literal.Index + literal.Length && literal.Index < m.Index + m.Length))
                continue;
            var next = m.Index + m.Length < text.Length ? text[m.Index + m.Length] : '\0';
            if (next is '/' or '\\' || next == '.' && m.Index + m.Length + 1 < text.Length &&
                (char.IsLetterOrDigit(text[m.Index + m.Length + 1]) || text[m.Index + m.Length + 1] is '_' or '-'))
                continue;
            var token = m.Groups[1].Value.Trim();
            if (token.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("everyone", StringComparison.OrdinalIgnoreCase) ||
                token == "所有人" ||
                token == "全体")
            {
                mentionsAll = true;
                continue;
            }

            var member = members.FirstOrDefault(mem =>
                    (!string.IsNullOrWhiteSpace(mem.MemberHandle) && mem.MemberHandle.Equals(token, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(mem.DisplayName) && mem.DisplayName.Replace(" ", "").Equals(token, StringComparison.OrdinalIgnoreCase)))
                ?? members.FirstOrDefault(mem =>
                    mem.AgentHandle.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                    mem.AgentId.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                    mem.AgentName.Replace(" ", "").Equals(token, StringComparison.OrdinalIgnoreCase));

            if (member is not null && seenIds.Add(member.Id))
                matched.Add(member);
        }

        if (mentionsAll)
            return new MentionParseResult(true, [.. members]);

        return new MentionParseResult(false, matched);
    }

    public static RoutingDecision ResolveInitialTargets(
        Conversation conv,
        IReadOnlyList<ConversationMember> members,
        string userMessage)
    {
        var active = members.Where(m => m.AgentEnabled).ToList();
        if (active.Count == 0) return new RoutingDecision([], false);

        if (conv.Kind == ConversationKinds.Direct || active.Count == 1)
            return new RoutingDecision([active[0]], Sequential: false);

        var mentions = ExtractMentions(userMessage, active);

        return conv.GroupMode switch
        {
            GroupModes.Broadcast => new RoutingDecision(active, Sequential: false),
            GroupModes.RoundRobin => new RoutingDecision(active, Sequential: true),
            GroupModes.Moderator => ResolveModeratorStart(active),
            _ => ResolveMentionMode(active, mentions)
        };
    }

    public static int ResolveMemberStage(ConversationMember m)
    {
        if (m.IsModerator) return 0;
        var sig = $"{m.EffectiveHandle} {m.DisplayName} {m.AgentHandle}".ToLowerInvariant();
        if (sig.Contains("lead") || sig.Contains("coordinator") || sig.Contains("主持"))
            return 0;
        if (sig.Contains("architect") || sig.Contains("research") || sig.Contains("plan") || sig.Contains("架构") || sig.Contains("调研"))
            return 1;
        if (sig.Contains("review") || sig.Contains("audit") || sig.Contains("qa") || sig.Contains("test") ||
            sig.Contains("审查") || sig.Contains("评审") || sig.Contains("测试") || sig.Contains("验收"))
            return 3;
        return 2;
    }

    private static ConversationMember? MatchMemberToken(string token, IReadOnlyList<ConversationMember> active, string speakerId, bool hasMemberIdMatch)
    {
        var clean = token.Trim().TrimStart('@');
        if (string.IsNullOrEmpty(clean)) return null;
        var member = active.FirstOrDefault(mem =>
                (!string.IsNullOrWhiteSpace(mem.MemberHandle) && mem.MemberHandle.Equals(clean, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(mem.DisplayName) && mem.DisplayName.Replace(" ", "").Equals(clean, StringComparison.OrdinalIgnoreCase)))
            ?? active.FirstOrDefault(mem =>
                mem.AgentHandle.Equals(clean, StringComparison.OrdinalIgnoreCase) ||
                mem.AgentId.Equals(clean, StringComparison.OrdinalIgnoreCase) ||
                mem.AgentName.Replace(" ", "").Equals(clean, StringComparison.OrdinalIgnoreCase));
        if (member is null) return null;
        var isSelf = hasMemberIdMatch
            ? member.Id.Equals(speakerId, StringComparison.OrdinalIgnoreCase)
            : member.AgentId.Equals(speakerId, StringComparison.OrdinalIgnoreCase);
        return isSelf ? null : member;
    }

    public static FollowUpDispatchPlan ResolveFollowUpPlan(
        Conversation conv,
        IReadOnlyList<ConversationMember> members,
        string speakerId,
        string replyText,
        int nextHopDepth)
    {
        if (conv.Kind != ConversationKinds.Group || !AutoHopLimits.Allows(conv.MaxAutoHops, nextHopDepth) || string.IsNullOrWhiteSpace(replyText))
            return new FollowUpDispatchPlan([]);

        var active = members.Where(m => m.AgentEnabled).ToList();
        if (active.Count == 0)
            return new FollowUpDispatchPlan([]);

        var hasMemberIdMatch = active.Any(m => m.Id.Equals(speakerId, StringComparison.OrdinalIgnoreCase));

        // 1. Check explicit structured directives outside fenced/inline code literals
        var sanitized = MentionLiteralRegex().Replace(replyText, match => new string(' ', match.Length));
        var routeMatches = RouteDirectiveRegex().Matches(sanitized);
        if (routeMatches.Count > 0)
        {
            var last = routeMatches[^1];
            var kind = last.Groups[1].Value.ToUpperInvariant();
            var body = last.Groups[2].Value;
            if (kind == "PIPELINE")
            {
                var stages = new List<List<ConversationMember>>();
                foreach (var seg in body.Split(["->", "=>", "→"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var stageMembers = new List<ConversationMember>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var tok in seg.Split([',', '，', '+', '&', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var mem = MatchMemberToken(tok, active, speakerId, hasMemberIdMatch);
                        if (mem is not null && seen.Add(mem.Id))
                            stageMembers.Add(mem);
                    }
                    if (stageMembers.Count > 0)
                        stages.Add(stageMembers);
                }
                if (stages.Count > 0)
                    return new FollowUpDispatchPlan(stages, ExplicitlyDone: false, UsedStructuredDirective: true);
            }
            else
            {
                var stageMembers = new List<ConversationMember>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var tok in body.Split([',', '，', '+', '&', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var mem = MatchMemberToken(tok, active, speakerId, hasMemberIdMatch);
                    if (mem is not null && seen.Add(mem.Id))
                        stageMembers.Add(mem);
                }
                if (stageMembers.Count > 0)
                    return new FollowUpDispatchPlan([stageMembers], ExplicitlyDone: false, UsedStructuredDirective: true);
            }
        }

        if (DoneDirectiveRegex().IsMatch(sanitized))
            return new FollowUpDispatchPlan([], ExplicitlyDone: true, UsedStructuredDirective: true);

        // 2. Fallback: natural-language @mentions with deferred-context filtering + stage gate
        var mentions = ExtractMentions(replyText, active);
        if (mentions.MentionsAll && conv.GroupMode is not (GroupModes.Mention or GroupModes.Moderator))
            return new FollowUpDispatchPlan([]);

        var eligible = mentions.Targets
            .Where(m => hasMemberIdMatch
                ? !m.Id.Equals(speakerId, StringComparison.OrdinalIgnoreCase)
                : !m.AgentId.Equals(speakerId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (eligible.Count <= 1)
            return new FollowUpDispatchPlan(eligible.Count == 1 ? [eligible] : []);

        // Detect which non-deferred targets exist when mentions appear after deferred phrasing ("完成后交由 @reviewer")
        var literalRanges = MentionLiteralRegex().Matches(replyText);
        var immediateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var anyNonDeferred = false;
        foreach (Match m in MentionRegex().Matches(replyText))
        {
            if (literalRanges.Any(literal => m.Index < literal.Index + literal.Length && literal.Index < m.Index + m.Length))
                continue;
            var next = m.Index + m.Length < replyText.Length ? replyText[m.Index + m.Length] : '\0';
            if (next is '/' or '\\' || (next == '.' && m.Index + m.Length + 1 < replyText.Length && char.IsLetterOrDigit(replyText[m.Index + m.Length + 1])))
                continue;
            var matched = MatchMemberToken(m.Groups[1].Value, eligible, speakerId, hasMemberIdMatch);
            if (matched is null) continue;

            var ctxStart = Math.Max(0, m.Index - 38);
            var prefix = replyText[ctxStart..m.Index];
            if (!DeferredContextRegex().IsMatch(prefix))
            {
                anyNonDeferred = true;
                immediateIds.Add(matched.Id);
            }
        }

        if (anyNonDeferred && immediateIds.Count > 0)
        {
            var filtered = eligible.Where(m => immediateIds.Contains(m.Id)).ToList();
            if (filtered.Count > 0)
                eligible = filtered;
        }

        // Stage gate in Moderator mode (and when mixed implementer+reviewer appear together):
        // Never launch Stage 3 (reviewer/qa) in parallel with Stage 1/2 (architect/coder).
        var minStage = eligible.Min(ResolveMemberStage);
        var firstStageTargets = eligible.Where(m => ResolveMemberStage(m) == minStage).ToList();
        return new FollowUpDispatchPlan([firstStageTargets]);
    }

    public static List<ConversationMember> ResolveFollowUpTargets(
        Conversation conv,
        IReadOnlyList<ConversationMember> members,
        string speakerId,
        string replyText,
        int nextHopDepth)
    {
        var plan = ResolveFollowUpPlan(conv, members, speakerId, replyText, nextHopDepth);
        return plan.Stages.Count > 0 ? plan.Stages[0] : [];
    }

    private static RoutingDecision ResolveModeratorStart(List<ConversationMember> active)
    {
        var mod = active.FirstOrDefault(m => m.IsModerator) ?? active[0];
        return new RoutingDecision([mod], Sequential: false);
    }

    private static RoutingDecision ResolveMentionMode(List<ConversationMember> active, MentionParseResult mentions)
    {
        if (mentions.Targets.Count > 0)
            return new RoutingDecision(mentions.Targets, Sequential: false);

        var fallback = active.FirstOrDefault(m => m.IsModerator) ?? active[0];
        return new RoutingDecision([fallback], Sequential: false);
    }
}

/// <summary>
/// Orchestrates multi-agent group chat waves, incremental context building, Git checkpoints,
/// file/image attachment injection, slash commands, summaries, usage tracking, and desktop notifications.
/// </summary>
public sealed partial class GroupChatOrchestrator
{
    private readonly AppDatabase _db;
    private readonly EventBus _bus;
    private readonly DelegationService _delegation;
    private readonly GitWorktreeService _git;
    private readonly WorkspaceToolService _workspaceTools;
    private readonly ApprovalService _approvals;
    private readonly AcpAgentDriver _acpDriver;
    private readonly IReadOnlyDictionary<AgentDriverType, IAgentDriver> _drivers;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRuns = new();
    private readonly ConcurrentDictionary<string, Task> _activeRunTasks = new();
    private readonly ConcurrentDictionary<string, List<QueuedMessageDto>> _queuedMessages = new();
    private readonly object _queueLock = new();
    private readonly ConcurrentDictionary<long, string> _promptExtensions = new();
    private Func<string, string, string?, Task>? _notifyAsync;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [GeneratedRegex(@"@file:([^\s""']+)", RegexOptions.IgnoreCase)]
    private static partial Regex FileTagRegex();

    public GroupChatOrchestrator(
        AppDatabase db,
        EventBus bus,
        DelegationService delegation,
        GitWorktreeService git,
        WorkspaceToolService workspaceTools,
        ApprovalService approvals,
        AcpAgentDriver acpDriver,
        IEnumerable<IAgentDriver> drivers)
    {
        _db = db;
        _bus = bus;
        _delegation = delegation;
        _git = git;
        _workspaceTools = workspaceTools;
        _approvals = approvals;
        _acpDriver = acpDriver;
        _drivers = drivers.ToDictionary(d => d.DriverType);
    }

    public void SetNotifier(Func<string, string, string?, Task>? notifyAsync)
    {
        _notifyAsync = notifyAsync;
        _delegation.SetNotifier(notifyAsync);
        _approvals.SetNotifier(notifyAsync);
    }

    public List<QueuedMessageDto> GetQueuedMessages(string conversationId)
    {
        lock (_queueLock)
        {
            return _queuedMessages.TryGetValue(conversationId, out var list)
                ? [.. list]
                : [];
        }
    }

    public QueuedMessageDto EnqueueUserMessage(
        string conversationId,
        string content,
        List<string>? filePaths = null,
        List<AttachmentRef>? attachments = null)
    {
        var conv = _db.GetConversation(conversationId)
            ?? throw new InvalidOperationException("会话不存在。");
        ValidateAndCollectAttachments(conv, content, filePaths, attachments);

        var item = new QueuedMessageDto(
            Id: $"q_{Guid.NewGuid():N}"[..14],
            ConversationId: conversationId,
            Content: content,
            FilePaths: filePaths?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList() ?? [],
            Attachments: attachments?.ToList() ?? [],
            CreatedAt: DateTimeOffset.UtcNow.ToString("O")
        );

        List<QueuedMessageDto> snapshot;
        lock (_queueLock)
        {
            if (!_queuedMessages.TryGetValue(conversationId, out var list))
            {
                list = [];
                _queuedMessages[conversationId] = list;
            }
            list.Add(item);
            snapshot = [.. list];
        }

        _bus.Publish(conversationId, "queue_updated", new { items = snapshot });
        return item;
    }

    public bool RemoveQueuedMessage(string conversationId, string queueId, out QueuedMessageDto? removed)
    {
        removed = null;
        List<QueuedMessageDto> snapshot;
        lock (_queueLock)
        {
            if (!_queuedMessages.TryGetValue(conversationId, out var list))
                return false;
            var idx = list.FindIndex(x => string.Equals(x.Id, queueId, StringComparison.Ordinal));
            if (idx < 0)
                return false;
            removed = list[idx];
            list.RemoveAt(idx);
            if (list.Count == 0)
                _queuedMessages.TryRemove(conversationId, out _);
            snapshot = [.. list];
        }

        _bus.Publish(conversationId, "queue_updated", new { items = snapshot });
        return true;
    }

    public void ClearQueuedMessages(string conversationId)
    {
        var hadItems = false;
        lock (_queueLock)
        {
            hadItems = _queuedMessages.TryRemove(conversationId, out var list) && list.Count > 0;
        }
        if (hadItems)
            _bus.Publish(conversationId, "queue_updated", new { items = Array.Empty<QueuedMessageDto>() });
    }

    private bool TryDequeueNext(string conversationId, out QueuedMessageDto? item)
    {
        item = null;
        List<QueuedMessageDto> snapshot;
        lock (_queueLock)
        {
            if (!_queuedMessages.TryGetValue(conversationId, out var list) || list.Count == 0)
                return false;
            item = list[0];
            list.RemoveAt(0);
            if (list.Count == 0)
                _queuedMessages.TryRemove(conversationId, out _);
            snapshot = [.. list];
        }

        _bus.Publish(conversationId, "queue_updated", new { items = snapshot });
        return true;
    }

    private void RequeueFront(QueuedMessageDto item)
    {
        List<QueuedMessageDto> snapshot;
        lock (_queueLock)
        {
            if (!_queuedMessages.TryGetValue(item.ConversationId, out var list))
            {
                list = [];
                _queuedMessages[item.ConversationId] = list;
            }
            list.Insert(0, item);
            snapshot = [.. list];
        }
        _bus.Publish(item.ConversationId, "queue_updated", new { items = snapshot });
    }

    public async Task<(ChatMessage? Message, QueuedMessageDto? Queued, List<QueuedMessageDto> Queue)> SubmitUserMessageAsync(
        string conversationId,
        string content,
        List<string>? filePaths = null,
        List<AttachmentRef>? attachments = null,
        string? mode = null)
    {
        var normalizedMode = (mode ?? "auto").Trim().ToLowerInvariant();
        if (normalizedMode == "interject")
        {
            var interjected = await InterjectUserMessageAsync(conversationId, content, filePaths, attachments);
            return (interjected, null, GetQueuedMessages(conversationId));
        }

        if (IsRunning(conversationId))
        {
            var queued = EnqueueUserMessage(conversationId, content, filePaths, attachments);
            return (null, queued, GetQueuedMessages(conversationId));
        }

        try
        {
            var msg = await HandleUserMessageAsync(conversationId, content, filePaths, attachments);
            return (msg, null, GetQueuedMessages(conversationId));
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("正在执行", StringComparison.Ordinal))
        {
            var queued = EnqueueUserMessage(conversationId, content, filePaths, attachments);
            return (null, queued, GetQueuedMessages(conversationId));
        }
    }

    public async Task<ChatMessage> InterjectUserMessageAsync(
        string conversationId,
        string content,
        List<string>? filePaths = null,
        List<AttachmentRef>? attachments = null)
    {
        var conv = _db.GetConversation(conversationId)
            ?? throw new InvalidOperationException("会话不存在。");
        ValidateAndCollectAttachments(conv, content, filePaths, attachments);

        if (IsRunning(conversationId))
        {
            _activeRunTasks.TryGetValue(conversationId, out var prevTask);
            StopConversation(conversationId);
            if (prevTask is not null)
                await Task.WhenAny(prevTask, Task.Delay(5000));

            var waited = 0;
            while (IsRunning(conversationId) && waited < 1500)
            {
                await Task.Delay(25);
                waited += 25;
            }
        }

        return await HandleUserMessageAsync(conversationId, content, filePaths, attachments);
    }

    public async Task<ChatMessage> PromoteQueuedMessageAsync(string conversationId, string queueId)
    {
        if (!RemoveQueuedMessage(conversationId, queueId, out var item) || item is null)
            throw new InvalidOperationException("排队消息不存在或已开始执行。");

        try
        {
            return await InterjectUserMessageAsync(conversationId, item.Content, item.FilePaths, item.Attachments);
        }
        catch
        {
            RequeueFront(item);
            throw;
        }
    }

    public async Task<ChatMessage> HandleUserMessageAsync(
        string conversationId,
        string content,
        List<string>? filePaths = null,
        List<AttachmentRef>? attachments = null)
    {
        var conv = _db.GetConversation(conversationId)
            ?? throw new InvalidOperationException("会话不存在。");

        var cts = StartRun(conversationId);
        try { return await StartUserTurnAsync(conv, content, filePaths, attachments, cts); }
        catch { EndRun(conv.Id, cts); throw; }
    }

    private (string WorkDir, List<AttachmentRef> AllAttachments, HashSet<string> FileSet) ValidateAndCollectAttachments(
        Conversation conv,
        string content,
        List<string>? filePaths,
        List<AttachmentRef>? attachments)
    {
        var workDir = WorkspacePath.Require(string.IsNullOrWhiteSpace(conv.WorktreePath) ? conv.WorkspacePath : conv.WorktreePath);
        var allAttachments = new List<AttachmentRef>();
        foreach (var attachment in attachments ?? [])
        {
            if (!Path.IsPathFullyQualified(attachment.LocalPath))
            {
                if (WorkspacePath.ResolveChild(workDir, attachment.LocalPath) is null)
                    throw new InvalidOperationException("附件路径无效，请重新选择。");
            }
            else
            {
                var stored = _workspaceTools.ResolveAttachmentPath(Path.GetFileName(attachment.LocalPath));
                if (!string.Equals(stored, Path.GetFullPath(attachment.LocalPath), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("上传的附件已失效，请重新选择。");
            }
            allAttachments.Add(attachment);
        }

        var fileSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (filePaths is { Count: > 0 })
        {
            foreach (var fp in filePaths)
            {
                if (!string.IsNullOrWhiteSpace(fp) && fileSet.Add(fp.Trim()))
                {
                    allAttachments.Add(new AttachmentRef(
                        Id: $"file_{Guid.NewGuid():N}"[..12],
                        FileName: fp.Trim(),
                        LocalPath: fp.Trim(),
                        Url: "",
                        Kind: "file"
                    ));
                }
            }
        }
        foreach (Match m in FileTagRegex().Matches(content))
        {
            var rel = m.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(rel)) fileSet.Add(rel);
        }

        return (workDir, allAttachments, fileSet);
    }

    private async Task<ChatMessage> PersistUserMessageWithCheckpointAsync(
        Conversation conv,
        string content,
        List<string>? filePaths,
        List<AttachmentRef>? attachments)
    {
        var conversationId = conv.Id;
        var (workDir, allAttachments, fileSet) = ValidateAndCollectAttachments(conv, content, filePaths, attachments);

        var userMsg = _db.InsertMessage(new ChatMessage
        {
            ConversationId = conversationId,
            SenderType = "user",
            SenderName = "你",
            SenderColor = "#3B82F6",
            Content = content,
            AttachmentsJson = JsonSerializer.Serialize(allAttachments, JsonOpts),
            Status = MessageStatuses.Completed,
            HopDepth = 0,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        });

        var extraPrompt = BuildAttachmentPromptContext(workDir, fileSet, allAttachments);
        if (!string.IsNullOrEmpty(extraPrompt))
        {
            _promptExtensions[userMsg.Id] = extraPrompt;
        }

        _db.TouchConversation(conversationId);
        _bus.Publish(conversationId, "message_completed", userMsg);

        // Capture non-destructive Git checkpoint before agent turns run
        if (!string.IsNullOrWhiteSpace(workDir) && Directory.Exists(workDir))
        {
            var cpId = $"cp_{Guid.NewGuid():N}"[..14];
            var (ok, snapSha, headSha, summary) = await _git.CreateCheckpointSnapshotAsync(workDir, cpId);
            if (ok)
            {
                var cp = new CheckpointRecord
                {
                    Id = cpId,
                    ConversationId = conversationId,
                    MessageId = userMsg.Id,
                    GitRef = snapSha,
                    HeadSha = headSha,
                    WorkingDirectory = workDir,
                    Summary = summary,
                    CreatedAt = DateTimeOffset.UtcNow.ToString("O")
                };
                _db.InsertCheckpoint(cp);
                _bus.Publish(conversationId, "checkpoint_created", cp);
            }
            else if (summary != "非 Git 仓库")
            {
                var warning = _db.InsertMessage(new ChatMessage {
                    ConversationId = conversationId, SenderType = "system", SenderName = "快照未保存",
                    Content = summary, Status = MessageStatuses.Completed, CreatedAt = DateTimeOffset.UtcNow.ToString("O") });
                _bus.Publish(conversationId, "message_completed", warning);
            }
        }

        return userMsg;
    }

    private async Task<ChatMessage> StartUserTurnAsync(Conversation conv, string content, List<string>? filePaths,
        List<AttachmentRef>? attachments, CancellationTokenSource cts)
    {
        var userMsg = await PersistUserMessageWithCheckpointAsync(conv, content, filePaths, attachments);
        var runTask = Task.Run(() => RunConversationPipelineAsync(conv, userMsg, cts), CancellationToken.None);
        _activeRunTasks[conv.Id] = runTask;
        return userMsg;
    }

    private string BuildAttachmentPromptContext(string workDir, HashSet<string> filePaths, List<AttachmentRef> attachments)
    {
        var sb = new StringBuilder();
        foreach (var rel in filePaths)
        {
            var snippet = _workspaceTools.ReadFileContextSnippet(workDir, rel);
            if (!string.IsNullOrEmpty(snippet))
            {
                sb.AppendLine(snippet);
                sb.AppendLine();
            }
        }
        var imgs = attachments.Where(a => a.Kind == "image" && File.Exists(a.LocalPath)).ToList();
        if (imgs.Count > 0)
        {
            sb.AppendLine("[附带本地截图/图片（如需查看请读取以下绝对路径）]");
            foreach (var img in imgs)
                sb.AppendLine($"- {img.FileName}: `{img.LocalPath}`");
        }

        var uploadedFiles = attachments.Where(a =>
            a.Kind == "file" &&
            !string.IsNullOrWhiteSpace(a.LocalPath) &&
            Path.IsPathRooted(a.LocalPath) &&
            File.Exists(a.LocalPath)).ToList();
        foreach (var fileAtt in uploadedFiles)
        {
            if (filePaths.Contains(fileAtt.FileName) || filePaths.Contains(fileAtt.LocalPath)) continue;
            try
            {
                var info = new FileInfo(fileAtt.LocalPath);
                if (info.Length <= 200 * 1024)
                {
                    var textContent = File.ReadAllText(fileAtt.LocalPath, Encoding.UTF8);
                    if (!textContent.Contains('\0'))
                    {
                        var snippetLines = textContent.Split('\n').Take(220);
                        var ext = Path.GetExtension(fileAtt.FileName).TrimStart('.');
                        sb.AppendLine($"### 附带文件 `{fileAtt.FileName}` (路径: `{fileAtt.LocalPath}`)");
                        sb.AppendLine($"```{ext}");
                        sb.AppendLine(string.Join("\n", snippetLines).TrimEnd());
                        sb.AppendLine("```");
                        sb.AppendLine();
                        continue;
                    }
                }
            }
            catch { }
            sb.AppendLine($"- 附带文件 {fileAtt.FileName}: `{fileAtt.LocalPath}`");
        }
        return sb.ToString().Trim();
    }

    public Task RetryAgentMessageAsync(string conversationId, long failedMessageId)
    {
        var conv = _db.GetConversation(conversationId)
            ?? throw new InvalidOperationException("会话不存在。");
        var failedMsg = _db.GetMessage(failedMessageId)
            ?? throw new InvalidOperationException("找不到指定的消息。");
        if (failedMsg.ConversationId != conversationId || failedMsg.SenderType != "agent")
            throw new InvalidOperationException("仅支持重试智能体回复消息。");

        var messages = _db.GetMessages(conversationId);
        var triggerMsg = (failedMsg.ParentMessageId > 0
                ? messages.FirstOrDefault(m => m.Id == failedMsg.ParentMessageId)
                : null)
            ?? messages.LastOrDefault(m => m.Id < failedMsg.Id && m.SenderType == "user")
            ?? throw new InvalidOperationException("找不到可重试的触发消息。");

        var members = _db.GetMembers(conversationId);
        if (members.Count == 0)
            throw new InvalidOperationException("当前会话没有可用成员。");

        var target = members.FirstOrDefault(m =>
                m.AgentId.Equals(failedMsg.SenderAgentId, StringComparison.OrdinalIgnoreCase) &&
                (failedMsg.SenderName == m.AgentName ||
                 (!string.IsNullOrWhiteSpace(m.DisplayName) && failedMsg.SenderName == $"{m.DisplayName} ({m.AgentName})")))
            ?? members.FirstOrDefault(m => m.AgentId.Equals(failedMsg.SenderAgentId, StringComparison.OrdinalIgnoreCase))
            ?? members[0];

        if (!_promptExtensions.ContainsKey(triggerMsg.Id) && !string.IsNullOrWhiteSpace(triggerMsg.AttachmentsJson))
        {
            try
            {
                var atts = JsonSerializer.Deserialize<List<AttachmentRef>>(triggerMsg.AttachmentsJson, JsonOpts);
                if (atts is { Count: > 0 })
                {
                    var wd = !string.IsNullOrWhiteSpace(conv.WorktreePath) ? conv.WorktreePath : conv.WorkspacePath;
                    var fset = atts.Where(a => a.Kind == "file" && !Path.IsPathRooted(a.LocalPath))
                        .Select(a => a.LocalPath)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var rebuilt = BuildAttachmentPromptContext(wd, fset, atts);
                    if (!string.IsNullOrEmpty(rebuilt))
                        _promptExtensions[triggerMsg.Id] = rebuilt;
                }
            }
            catch { }
        }

        if (failedMsg.Status is not (MessageStatuses.Error or MessageStatuses.Cancelled))
            throw new InvalidOperationException("只能重试已失败或取消的回复。");
        WorkspacePath.Require(string.IsNullOrEmpty(conv.WorktreePath) ? conv.WorkspacePath : conv.WorktreePath);
        var cts = StartRun(conversationId);
        try
        {
            _db.DeleteMessage(failedMsg.Id);
            _bus.Publish(conversationId, "message_deleted", new { messageId = failedMsg.Id });
            _db.UpdateMemberRuntime(target.Id, lastSeenMessageId: Math.Max(0, triggerMsg.Id - 1));
            var runTask = Task.Run(() => RetryAsync(conv, target.Id, failedMsg.HopDepth, triggerMsg.Id, cts), CancellationToken.None);
            _activeRunTasks[conv.Id] = runTask;
            return Task.CompletedTask;
        }
        catch { EndRun(conv.Id, cts); throw; }
    }

    private async Task RetryAsync(Conversation conv, string memberId, int hopDepth, long triggerId, CancellationTokenSource cts)
    {
        var completedNormally = false;
        try
        {
            var members = _db.GetMembers(conv.Id);
            var member = members.FirstOrDefault(m => m.Id == memberId);
            if (member is null) throw new InvalidOperationException("该成员已移除。");
            await RunMemberTurnAsync(conv, members, member, hopDepth, triggerId, cts.Token);
            completedNormally = !cts.IsCancellationRequested;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { InsertAndPublishSystem(conv.Id, "重试中断", ex.Message); }
        finally
        {
            EndRun(conv.Id, cts);
            var kickedNext = TryKickoffNextQueued(conv.Id, completedNormally);
            if (completedNormally && !kickedNext && _notifyAsync is not null)
                _ = _notifyAsync("ChorusCode · 重试完成", $"会话「{conv.Title}」已完成重试回复。", conv.Id);
        }
    }

    private bool TryKickoffNextQueued(string conversationId, bool completedNormally)
    {
        if (!completedNormally || IsRunning(conversationId))
            return false;
        if (!TryDequeueNext(conversationId, out var nextItem) || nextItem is null)
            return false;

        _ = Task.Run(async () =>
        {
            try
            {
                await HandleUserMessageAsync(conversationId, nextItem.Content, nextItem.FilePaths, nextItem.Attachments);
            }
            catch (Exception ex)
            {
                InsertAndPublishSystem(conversationId, "排队发送失败", ex.Message);
            }
        }, CancellationToken.None);
        return true;
    }

    private CancellationTokenSource StartRun(string id)
    {
        var cts = new CancellationTokenSource();
        if (!_delegation.IsChildRunning(id) && _activeRuns.TryAdd(id, cts))
        {
            _bus.Publish(id, "room_status", new { running = true });
            return cts;
        }
        cts.Dispose();
        throw new InvalidOperationException("当前会话正在执行，请等待或停止后重试。");
    }

    private void EndRun(string id, CancellationTokenSource cts)
    {
        if (_activeRuns.TryRemove(new KeyValuePair<string, CancellationTokenSource>(id, cts)))
        {
            _activeRunTasks.TryRemove(id, out _);
            _bus.Publish(id, "room_status", new { running = _activeRuns.ContainsKey(id) });
        }
        cts.Dispose();
    }

    public bool IsRunning(string id) => _activeRuns.ContainsKey(id) || _delegation.IsChildRunning(id);

    public bool StopConversation(string conversationId)
    {
        _approvals.CancelAllForConversation(conversationId);
        if (_activeRuns.TryGetValue(conversationId, out var cts))
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { return false; }
            return true;
        }
        return _delegation.CancelChild(conversationId);
    }

    public void StopAll()
    {
        foreach (var convId in _activeRuns.Keys.ToArray())
        {
            StopConversation(convId);
        }
    }

    public async Task<(bool Ok, string Message, ConversationDetailDto? Detail)> RestoreCheckpointAsync(
        string conversationId,
        string checkpointId,
        RestoreCheckpointRequest req)
    {
        var conv = _db.GetConversation(conversationId);
        var cp = _db.GetCheckpoint(checkpointId);
        if (conv is null || cp is null || cp.ConversationId != conversationId)
            return (false, "找不到指定的 Checkpoint 快照。", null);

        if (IsRunning(conversationId)) return (false, "请先停止运行中的任务。", null);
        var currentDirectory = string.IsNullOrEmpty(conv.WorktreePath) ? conv.WorkspacePath : conv.WorktreePath;
        if (req.RestoreFiles && !string.Equals(Path.GetFullPath(currentDirectory), Path.GetFullPath(cp.WorkingDirectory), StringComparison.OrdinalIgnoreCase))
            return (false, "会话工作区已改变。可仅恢复对话记录。", null);
        if (req.RestoreFiles)
        {
            var directory = cp.WorkingDirectory;
            if (_db.GetConversations().Any(c => c.Id != conversationId && IsRunning(c.Id) &&
                    WorkspacePath.Overlaps(directory, string.IsNullOrEmpty(c.WorktreePath) ? c.WorkspacePath : c.WorktreePath)))
                return (false, "另一会话正在重叠的工作目录中执行。可仅恢复对话记录。", null);
            if (_db.GetActiveTaskDirectories().Any(path => WorkspacePath.Overlaps(directory, path)))
                return (false, "活动任务正在使用此工作目录或其父子目录。可仅恢复对话记录。", null);
        }
        _acpDriver.CloseConversationSessions(conversationId);

        if (req.RestoreFiles && !string.IsNullOrEmpty(cp.GitRef))
        {
            var (ok, err) = await _git.RestoreCheckpointAsync(cp.WorkingDirectory, cp.GitRef, cp.HeadSha);
            if (!ok) return (false, err, null);
        }

        if (req.TruncateMessagesAfter)
        {
            foreach (var later in _db.GetCheckpoints(conversationId).Where(c => c.MessageId > cp.MessageId))
                await _git.DeleteCheckpointRefAsync(later, conv.WorkspacePath);
            _db.DeleteMessagesAfter(conversationId, cp.MessageId);
            foreach (var m in _db.GetMembers(conversationId))
            {
                _db.UpdateMemberRuntime(m.Id, clearSession: true, lastSeenMessageId: 0);
            }
        }

        var sys = _db.InsertMessage(new ChatMessage
        {
            ConversationId = conversationId,
            SenderType = "system",
            SenderName = "Checkpoint 已恢复",
            SenderColor = "#818CF8",
            Content = $"已回退到快照 `{cp.Id}`（{(req.RestoreFiles ? "已还原工作区文件" : "仅回退对话记录")}）。",
            Status = MessageStatuses.Completed,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        });
        _bus.Publish(conversationId, "message_completed", sys);

        var page = _db.GetMessagePage(conversationId);
        var detail = new ConversationDetailDto(
            conv,
            _db.GetMembers(conversationId),
            page.Messages,
            _db.GetTasks(conversationId),
            page.Checkpoints,
            _approvals.GetPending(conversationId), page.HasOlder
        );
        return (true, "已恢复快照。", detail);
    }

    public async Task<Conversation> ForkConversationAsync(string sourceConversationId, ForkConversationRequest req)
    {
        var source = _db.GetConversation(sourceConversationId)
            ?? throw new InvalidOperationException("源会话不存在。");
        if (IsRunning(sourceConversationId))
            throw new InvalidOperationException("请先停止源会话中正在执行的回复，再创建分叉。");

        var wtPath = string.Empty;
        var branch = string.Empty;
        WorkspacePath.Require(source.WorkspacePath);
        if (req.UseWorktree)
        {
            var (ok, createdWt, createdBranch, error) = await _git.CreateWorktreeAsync(source.WorkspacePath, $"fork-{source.Title}");
            if (!ok) throw new InvalidOperationException(error);
            wtPath = createdWt;
            branch = createdBranch;
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        var newId = $"conv_{Guid.NewGuid():N}"[..17];
        var forkTitle = string.IsNullOrWhiteSpace(req.Title) ? $"[分支] {source.Title}" : req.Title.Trim();
        var forked = new Conversation
        {
            Id = newId,
            Title = forkTitle,
            Kind = source.Kind,
            GroupMode = source.GroupMode,
            MaxAutoHops = source.MaxAutoHops,
            WorkspacePath = source.WorkspacePath,
            WorktreePath = wtPath,
            BranchName = branch,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.InsertConversation(forked);

        foreach (var m in _db.GetMembers(sourceConversationId))
        {
            _db.UpsertMember(new ConversationMember
            {
                Id = $"mem_{Guid.NewGuid():N}"[..16],
                ConversationId = newId,
                AgentId = m.AgentId,
                RolePrompt = m.RolePrompt,
                IsModerator = m.IsModerator,
                ModelOverride = m.ModelOverride,
                ReasoningEffortOverride = m.ReasoningEffortOverride,
                DisplayName = m.DisplayName,
                MemberHandle = m.MemberHandle,
                SortOrder = m.SortOrder,
                ProviderSessionId = "",
                LastSeenMessageId = 0
            });
        }

        var msgs = _db.GetMessages(sourceConversationId);
        if (req.UpToMessageId.HasValue)
            msgs = msgs.Where(m => m.Id <= req.UpToMessageId.Value).ToList();

        foreach (var m in msgs)
        {
            _db.InsertMessage(new ChatMessage
            {
                ConversationId = newId,
                SenderType = m.SenderType,
                SenderAgentId = m.SenderAgentId,
                SenderName = m.SenderName,
                SenderColor = m.SenderColor,
                Content = m.Content,
                Thinking = m.Thinking,
                ToolCallsJson = m.ToolCallsJson,
                AttachmentsJson = m.AttachmentsJson,
                Status = m.Status,
                HopDepth = m.HopDepth,
                CreatedAt = m.CreatedAt,
                ModelUsed = m.ModelUsed
            });
        }

        var sysMsg = _db.InsertMessage(new ChatMessage
        {
            ConversationId = newId,
            SenderType = "system",
            SenderName = "会话分支",
            SenderColor = "#818CF8",
            Content = $"已从「{source.Title}」分叉出独立会话，可以继续从此处尝试不同方案。",
            Status = MessageStatuses.Completed,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        });
        foreach (var mem in _db.GetMembers(newId))
        {
            // Keep existing copied history unread only once or mark up to sysMsg - 1 so next prompt summarizes cleanly
            _ = mem;
        }

        return forked;
    }

    public async Task<(bool Ok, string Message, ChatMessage? SystemMessage)> ExecuteSlashCommandAsync(
        string conversationId,
        string commandText)
    {
        var conv = _db.GetConversation(conversationId)
            ?? throw new InvalidOperationException("会话不存在。");

        var parts = commandText.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return (false, "空命令。", null);

        var cmd = parts[0].ToLowerInvariant();
        switch (cmd)
        {
            case "/clear":
            {
                var members = _db.GetMembers(conversationId);
                _acpDriver.CloseConversationSessions(conversationId);
                var sys = InsertAndPublishSystem(conversationId, "新会话上下文", "───── 已重置所有成员 CLI 会话记忆，上方历史仅作保留参考 ─────");
                foreach (var m in members)
                {
                    _db.UpdateMemberRuntime(m.Id, clearSession: true, lastSeenMessageId: sys.Id);
                }
                return (true, "已开启干净上下文。", sys);
            }
            case "/compact":
            {
                var members = _db.GetMembers(conversationId);
                var msgs = _db.GetMessages(conversationId);
                var latestId = msgs.LastOrDefault()?.Id ?? 0;
                _acpDriver.CloseConversationSessions(conversationId);
                foreach (var m in members)
                {
                    _db.UpdateMemberRuntime(m.Id, clearSession: true, lastSeenMessageId: latestId);
                }
                var recentLines = msgs.Where(m => m.SenderType != "system").TakeLast(6)
                    .Select(m => $"- **{m.SenderName}**: {(m.Content.Length > 160 ? m.Content[..160] + "..." : m.Content)}");
                var digest = recentLines.Any()
                    ? "**上下文已压缩摘要**（CLI Session 已重建，以下要点将延续到下一轮）：\n" + string.Join("\n", recentLines)
                    : "上下文已压缩。";
                var sys = InsertAndPublishSystem(conversationId, "上下文压缩 (/compact)", digest);
                return (true, "已完成上下文压缩。", sys);
            }
            case "/mode":
            {
                if (parts.Length < 2 || !GroupModes.IsValid(parts[1]))
                    return (false, "用法：/mode mention | broadcast | round-robin | moderator", null);
                conv.GroupMode = parts[1];
                conv.UpdatedAt = DateTimeOffset.UtcNow.ToString("O");
                _db.UpdateConversation(conv);
                var sys = InsertAndPublishSystem(conversationId, "协作模式切换", $"群聊协作模式已切换为 `{conv.GroupMode}`。");
                return (true, $"已切换模式为 {conv.GroupMode}", sys);
            }
            case "/model":
            {
                if (parts.Length < 2)
                    return (false, "用法：/model <模型名> 或 /model @handle <模型名>（填 default 恢复默认）", null);

                var members = _db.GetMembers(conversationId);
                if (parts.Length >= 3 && parts[1].StartsWith('@'))
                {
                    var handle = parts[1].TrimStart('@');
                    var target = members.FirstOrDefault(m => m.EffectiveHandle.Equals(handle, StringComparison.OrdinalIgnoreCase))
                        ?? members.FirstOrDefault(m => m.AgentHandle.Equals(handle, StringComparison.OrdinalIgnoreCase));
                    if (target is null) return (false, $"当前群聊未找到成员 @{handle}", null);
                    var oldModel = !string.IsNullOrWhiteSpace(target.ModelOverride)
                        ? target.ModelOverride
                        : (_db.GetAgent(target.AgentId)?.DefaultModel ?? string.Empty);
                    var modelVal = parts[2].Equals("default", StringComparison.OrdinalIgnoreCase) || parts[2].Equals("clear", StringComparison.OrdinalIgnoreCase)
                        ? string.Empty
                        : parts[2];
                    _db.UpdateMemberRuntime(target.Id, clearSession: true, modelOverride: modelVal);
                    _acpDriver.CloseMemberSession(conversationId, target.Id, target.AgentId);
                    var resolvedNew = string.IsNullOrEmpty(modelVal)
                        ? (_db.GetAgent(target.AgentId)?.DefaultModel ?? "默认模型")
                        : modelVal;
                    var sys = _db.GetMessages(conversationId, limit: 1).Count > 0
                        ? InsertAndPublishSystem(conversationId, "model_switch",
                            $"@{target.EffectiveHandle} ({target.EffectiveName}) 的模型已从 {(string.IsNullOrWhiteSpace(oldModel) ? "默认模型" : oldModel)} 更改为 {resolvedNew}。")
                        : InsertAndPublishSystem(conversationId, "会话模型切换",
                            string.IsNullOrEmpty(modelVal)
                                ? $"已将本会话中 `@{target.EffectiveHandle}` 的模型恢复为智能体默认设置。"
                                : $"已将本会话中 `@{target.EffectiveHandle}` 的模型切换为 `{modelVal}`（仅影响当前会话）。");
                    return (true, sys.Content, sys);
                }
                else
                {
                    var modelVal = parts[1].Equals("default", StringComparison.OrdinalIgnoreCase) || parts[1].Equals("clear", StringComparison.OrdinalIgnoreCase)
                        ? string.Empty
                        : parts[1];
                    var firstOld = members.Count > 0
                        ? (!string.IsNullOrWhiteSpace(members[0].ModelOverride) ? members[0].ModelOverride : (_db.GetAgent(members[0].AgentId)?.DefaultModel ?? "默认模型"))
                        : "默认模型";
                    foreach (var m in members)
                    {
                        _db.UpdateMemberRuntime(m.Id, clearSession: true, modelOverride: modelVal);
                        _acpDriver.CloseMemberSession(conversationId, m.Id, m.AgentId);
                    }
                    var sys = _db.GetMessages(conversationId, limit: 1).Count > 0
                        ? InsertAndPublishSystem(conversationId, "model_switch",
                            string.IsNullOrEmpty(modelVal)
                                ? $"模型已从 {(string.IsNullOrWhiteSpace(firstOld) ? "默认模型" : firstOld)} 恢复为默认设置。"
                                : $"模型已从 {(string.IsNullOrWhiteSpace(firstOld) ? "默认模型" : firstOld)} 更改为 {modelVal}。")
                        : InsertAndPublishSystem(conversationId, "会话模型切换",
                            string.IsNullOrEmpty(modelVal)
                                ? "已将当前会话所有成员模型恢复为各自默认设置。"
                                : $"已将当前会话所有成员模型切换为 `{modelVal}`（仅影响当前会话）。");
                    return (true, sys.Content, sys);
                }
            }
            default:
                return (false, $"未知命令：{cmd}", null);
        }
    }

    public async Task<string> GenerateSummaryAsync(string conversationId, SummarizeRequest req, CancellationToken ct = default)
    {
        var conv = _db.GetConversation(conversationId)
            ?? throw new InvalidOperationException("会话不存在。");
        var members = _db.GetMembers(conversationId);

        AgentConfig? agent = !string.IsNullOrWhiteSpace(req.AgentId)
            ? _db.GetAgent(req.AgentId)
            : members.Select(m => _db.GetAgent(m.AgentId))
                .FirstOrDefault(a => a is { Enabled: true, Installed: true });

        agent ??= _db.GetAgents().FirstOrDefault(a => a is { Enabled: true, Installed: true });
        if (agent is null || !_drivers.TryGetValue(agent.Driver, out var driver))
            throw new InvalidOperationException("没有可用的本地智能体来生成总结。");

        var msgs = _db.GetMessages(conversationId).Where(m => m.SenderType != "system").TakeLast(24).ToList();
        var workDir = !string.IsNullOrWhiteSpace(conv.WorktreePath) ? conv.WorktreePath : conv.WorkspacePath;
        var diff = await _git.GetDiffSummaryAsync(workDir, !string.IsNullOrWhiteSpace(conv.BranchName));

        var sb = new StringBuilder();
        sb.AppendLine(req.Format switch
        {
            "pr" => "请根据以下多智能体讨论记录和 Git 代码改动，生成一份规范的 GitHub Pull Request 标题与正文（中文 Markdown，包含：变更摘要、核心改动点、验证与测试情况、注意事项）：",
            "commit" => "请根据以下改动生成一条清晰的 Conventional Commit 提交信息（首行 type(scope): subject，空一行后附简洁要点列表，不要多余寒暄）：",
            _ => "请对本次多智能体协同对话和代码改动进行结构化复盘总结（中文 Markdown，包含：核心结论、完成事项、改动文件与后续建议）："
        });
        sb.AppendLine();
        sb.AppendLine("### 会话记录");
        foreach (var m in msgs)
        {
            var body = m.Content.Length > 800 ? m.Content[..800] + "..." : m.Content;
            sb.AppendLine($"- **{m.SenderName}**: {body}");
        }
        if (diff.IsGitRepo && !string.IsNullOrWhiteSpace(diff.StatusShort))
        {
            sb.AppendLine();
            sb.AppendLine("### Git 状态与 Diff");
            sb.AppendLine(diff.StatusShort);
            if (!string.IsNullOrWhiteSpace(diff.DiffText))
            {
                var shortDiff = diff.DiffText.Length > 6000 ? diff.DiffText[..6000] + "\n...(已截断)" : diff.DiffText;
                sb.AppendLine("```diff\n" + shortDiff + "\n```");
            }
        }

        var output = new StringBuilder();
        var runReq = new AgentRunRequest(
            ConversationId: $"{conversationId}:summary",
            Agent: agent,
            Prompt: sb.ToString(),
            WorkingDirectory: workDir,
            ProviderSessionId: null,
            CancellationToken: ct,
            PermissionPolicy: PermissionPolicies.Safe
        );

        var redaction = CredentialRedactor.For(agent);
        var carry = new StringBuilder();
        await foreach (var rawEvent in driver.RunTurnAsync(runReq))
        {
            var evt = CredentialRedactor.Redact(rawEvent, redaction);
            if (evt.Kind == AgentEventKind.TextDelta && !string.IsNullOrEmpty(evt.Text))
                output.Append(redaction.RedactDelta(evt.Text, carry));
            else if (evt.Kind == AgentEventKind.Error && !string.IsNullOrEmpty(evt.Text) && output.Length == 0)
                output.Append($"[生成失败] {evt.Text}");
        }

        output.Append(redaction.Flush(carry));
        return output.ToString().Trim();
    }

    private ChatMessage InsertAndPublishSystem(string conversationId, string title, string content)
    {
        var sys = _db.InsertMessage(new ChatMessage
        {
            ConversationId = conversationId,
            SenderType = "system",
            SenderName = title,
            SenderColor = "#818CF8",
            Content = content,
            Status = MessageStatuses.Completed,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        });
        _bus.Publish(conversationId, "message_completed", sys);
        return sys;
    }

    public async Task<Conversation> CreateHandoffAsync(string sourceConversationId, HandoffRequest req)
    {
        var source = _db.GetConversation(sourceConversationId)
            ?? throw new InvalidOperationException("源会话不存在。");
        var targetAgent = _db.GetAgent(req.TargetAgentId)
            ?? throw new InvalidOperationException("目标智能体不存在。");

        var wtPath = string.Empty;
        var branch = string.Empty;
        WorkspacePath.Require(source.WorkspacePath);
        if (req.UseWorktree)
        {
            var (ok, createdWt, createdBranch, error) = await _git.CreateWorktreeAsync(source.WorkspacePath, $"handoff-{targetAgent.Handle}");
            if (!ok) throw new InvalidOperationException(error);
            wtPath = createdWt;
            branch = createdBranch;
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        var newId = $"conv_{Guid.NewGuid():N}"[..17];
        var newConv = new Conversation
        {
            Id = newId,
            Title = string.IsNullOrWhiteSpace(req.Title) ? $"接力: {source.Title} → {targetAgent.Name}" : req.Title.Trim(),
            Kind = ConversationKinds.Direct,
            GroupMode = GroupModes.Mention,
            MaxAutoHops = 1,
            WorkspacePath = source.WorkspacePath,
            WorktreePath = wtPath,
            BranchName = branch,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.InsertConversation(newConv);

        _db.UpsertMember(new ConversationMember
        {
            Id = $"mem_{Guid.NewGuid():N}"[..16],
            ConversationId = newId,
            AgentId = targetAgent.Id,
            RolePrompt = $"你正在接手来自会话「{source.Title}」的上下文并继续执行。",
            SortOrder = 0
        });

        var recent = _db.GetMessages(sourceConversationId).TakeLast(20).ToList();
        var digest = new StringBuilder();
        digest.AppendLine($"### 上下文交接（来自：{source.Title}）");
        if (!string.IsNullOrWhiteSpace(req.Instructions))
        {
            digest.AppendLine($"**交接指令**：{req.Instructions}");
            digest.AppendLine();
        }
        digest.AppendLine("**历史对话摘要**：");
        foreach (var m in recent)
        {
            var body = m.Content.Length > 1000 ? m.Content[..1000] + "\n...(已截断)" : m.Content;
            digest.AppendLine($"- **[{m.SenderName}]**: {body}");
        }

        _db.InsertMessage(new ChatMessage
        {
            ConversationId = newId,
            SenderType = "system",
            SenderName = "上下文交接",
            SenderColor = "#8B95A7",
            Content = digest.ToString().TrimEnd(),
            Status = MessageStatuses.Completed,
            CreatedAt = now
        });

        if (!string.IsNullOrWhiteSpace(req.Instructions))
        {
            await HandleUserMessageAsync(newId, $"请基于以上交接上下文继续执行：\n{req.Instructions}");
        }

        return newConv;
    }

    private async Task RunConversationPipelineAsync(Conversation conv, ChatMessage triggerMsg, CancellationTokenSource cts)
    {
        _bus.Publish(conv.Id, "room_status", new { running = true });
        var completedNormally = false;
        try
        {
            var members = _db.GetMembers(conv.Id);
            if (members.Count == 0)
            {
                InsertAndPublishSystem(conv.Id, "系统提示", "当前会话还没有成员，请在右侧「成员」面板中添加至少一个智能体。");
                return;
            }

            if (conv.GroupMode == GroupModes.Moderator && conv.Kind == ConversationKinds.Group && members.Count > 1)
            {
                await RunModeratorLoopAsync(conv, members, triggerMsg, cts.Token);
            }
            else
            {
                await RunStandardWavesAsync(conv, members, triggerMsg, cts.Token);
            }
            completedNormally = !cts.IsCancellationRequested;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { InsertAndPublishSystem(conv.Id, "任务中断", ex.Message); }
        finally
        {
            EndRun(conv.Id, cts);
            var kickedNext = TryKickoffNextQueued(conv.Id, completedNormally);
            if (completedNormally && !kickedNext && _notifyAsync is not null)
            {
                _ = _notifyAsync("ChorusCode · 协同执行完成", $"群聊「{conv.Title}」已完成本轮回复。", conv.Id);
            }
        }
    }

    private void RefreshAutoHopLimit(Conversation conv)
    {
        if (_db.GetConversation(conv.Id) is { } current)
            conv.MaxAutoHops = current.MaxAutoHops;
    }

    private async Task RunModeratorLoopAsync(
        Conversation conv,
        List<ConversationMember> members,
        ChatMessage triggerMsg,
        CancellationToken ct)
    {
        var moderator = members.FirstOrDefault(m => m.IsModerator) ?? members[0];
        var hop = 0;
        var parentMsgId = triggerMsg.Id;
        var pendingStages = new Queue<List<ConversationMember>>();
        var currentWave = new List<ConversationMember> { moderator };

        while (currentWave.Count > 0 && AutoHopLimits.Allows(conv.MaxAutoHops, hop) && !ct.IsCancellationRequested)
        {
            var waveTasks = currentWave.Select(target =>
            {
                var fresh = _db.GetMember(target.Id) ?? target;
                return RunMemberTurnAsync(conv, members, fresh, hop, parentMsgId, ct);
            });
            var replies = await Task.WhenAll(waveTasks);
            if (ct.IsCancellationRequested) break;

            var nonNull = new List<(ConversationMember Speaker, ChatMessage Reply)>();
            for (var i = 0; i < currentWave.Count && i < replies.Length; i++)
            {
                if (replies[i] is { } r)
                {
                    nonNull.Add((currentWave[i], r));
                    await TriggerDelegationsFromReplyAsync(conv, r.SenderAgentId, r.Content, ct);
                }
            }
            if (nonNull.Count == 0) break;

            if (!ct.IsCancellationRequested && TryDequeueNext(conv.Id, out var queuedItem) && queuedItem is not null)
            {
                var injectedMsg = await PersistUserMessageWithCheckpointAsync(conv, queuedItem.Content, queuedItem.FilePaths, queuedItem.Attachments);
                members = _db.GetMembers(conv.Id);
                if (members.Count == 0) break;
                moderator = members.FirstOrDefault(m => m.IsModerator) ?? members[0];
                parentMsgId = injectedMsg.Id;
                hop = 0;
                pendingStages.Clear();
                var mentions = GroupChatRouter.ExtractMentions(injectedMsg.Content, members);
                currentWave = mentions.Targets.Count > 0 ? mentions.Targets : [moderator];
                continue;
            }

            parentMsgId = nonNull[^1].Reply.Id;
            hop++;
            RefreshAutoHopLimit(conv);
            if (!AutoHopLimits.Allows(conv.MaxAutoHops, hop)) break;

            var explicitlyDone = false;
            var nextStagesFromWave = new List<List<ConversationMember>>();
            foreach (var (speaker, reply) in nonNull)
            {
                var plan = GroupChatRouter.ResolveFollowUpPlan(conv, members, speaker.Id, reply.Content, hop);
                if (plan.ExplicitlyDone)
                    explicitlyDone = true;
                if (plan.Stages.Count > 0)
                {
                    foreach (var st in plan.Stages)
                        nextStagesFromWave.Add(st);
                }
            }

            if (explicitlyDone)
                break;

            if (nextStagesFromWave.Count > 0)
            {
                // Explicit follow-up targets take precedence; preserve queued pipeline tail if worker handed off normally
                currentWave = nextStagesFromWave[0];
                if (nextStagesFromWave.Count > 1)
                {
                    pendingStages.Clear();
                    for (var s = 1; s < nextStagesFromWave.Count; s++)
                        pendingStages.Enqueue(nextStagesFromWave[s]);
                }
            }
            else if (pendingStages.Count > 0)
            {
                currentWave = pendingStages.Dequeue();
            }
            else if (nonNull.All(x => x.Speaker.Id != moderator.Id))
            {
                // Worker finished without mentioning next target: return to moderator once to verify/summarize
                currentWave = [moderator];
            }
            else
            {
                break;
            }
        }
    }

    private async Task RunStandardWavesAsync(
        Conversation conv,
        List<ConversationMember> members,
        ChatMessage triggerMsg,
        CancellationToken ct)
    {
        var decision = GroupChatRouter.ResolveInitialTargets(conv, members, triggerMsg.Content);
        if (decision.Targets.Count == 0) return;

        var hop = 0;
        var currentTargets = decision.Targets;
        var sequential = decision.Sequential;
        var parentId = triggerMsg.Id;

        while (currentTargets.Count > 0 && !ct.IsCancellationRequested)
        {
            var replies = new List<(ConversationMember Member, ChatMessage Message)>();

            if (sequential)
            {
                foreach (var target in currentTargets)
                {
                    if (ct.IsCancellationRequested) break;
                    var fresh = _db.GetMember(target.Id) ?? target;
                    var reply = await RunMemberTurnAsync(conv, members, fresh, hop, parentId, ct);
                    if (reply is not null)
                    {
                        replies.Add((fresh, reply));
                        parentId = reply.Id;
                        await TriggerDelegationsFromReplyAsync(conv, fresh.AgentId, reply.Content, ct);
                    }
                }
            }
            else
            {
                var tasks = currentTargets.Select(async target =>
                {
                    var fresh = _db.GetMember(target.Id) ?? target;
                    var reply = await RunMemberTurnAsync(conv, members, fresh, hop, parentId, ct);
                    return (Member: fresh, Reply: reply);
                });
                var results = await Task.WhenAll(tasks);
                foreach (var item in results)
                {
                    if (item.Reply is not null)
                    {
                        replies.Add((item.Member, item.Reply));
                        await TriggerDelegationsFromReplyAsync(conv, item.Member.AgentId, item.Reply.Content, ct);
                    }
                }
            }

            if (ct.IsCancellationRequested) break;

            if (TryDequeueNext(conv.Id, out var queuedItem) && queuedItem is not null)
            {
                var injectedMsg = await PersistUserMessageWithCheckpointAsync(conv, queuedItem.Content, queuedItem.FilePaths, queuedItem.Attachments);
                members = _db.GetMembers(conv.Id);
                if (members.Count == 0) break;
                var nextDecision = GroupChatRouter.ResolveInitialTargets(conv, members, injectedMsg.Content);
                if (nextDecision.Targets.Count == 0) break;
                parentId = injectedMsg.Id;
                hop = 0;
                currentTargets = nextDecision.Targets;
                sequential = nextDecision.Sequential;
                continue;
            }

            if (conv.Kind != ConversationKinds.Group)
                break;
            RefreshAutoHopLimit(conv);

            var nextWave = new Dictionary<string, ConversationMember>(StringComparer.OrdinalIgnoreCase);
            foreach (var (speaker, msg) in replies)
            {
                var followUps = GroupChatRouter.ResolveFollowUpTargets(conv, members, speaker.Id, msg.Content, hop + 1);
                foreach (var target in followUps)
                {
                    nextWave.TryAdd(target.Id, target);
                }
                parentId = msg.Id;
            }

            currentTargets = [.. nextWave.Values];
            sequential = false;
            hop++;
        }
    }

    private async Task TriggerDelegationsFromReplyAsync(Conversation conv, string parentAgentId, string replyText, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var directives = DelegationService.ParseDirectives(replyText);
        foreach (var d in directives)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await _delegation.StartDelegationAsync(conv.Id, parentAgentId, d.AgentHandle, d.Title, d.Prompt, d.UseWorktree, ct);
            }
            catch (Exception ex)
            {
                var err = _db.InsertMessage(new ChatMessage
                {
                    ConversationId = conv.Id,
                    SenderType = "system",
                    SenderName = "委派失败",
                    SenderColor = "#EF4444",
                    Content = $"无法委派任务给 `@{d.AgentHandle}`：{ex.Message}",
                    Status = MessageStatuses.Error,
                    CreatedAt = DateTimeOffset.UtcNow.ToString("O")
                });
                _bus.Publish(conv.Id, "message_completed", err);
            }
        }
    }

    private async Task<ChatMessage?> RunMemberTurnAsync(
        Conversation conv,
        IReadOnlyList<ConversationMember> allMembers,
        ConversationMember member,
        int hopDepth,
        long parentMessageId,
        CancellationToken ct)
    {
        var agent = _db.GetAgent(member.AgentId);
        if (agent is null || !agent.Enabled || !agent.Installed || !_drivers.TryGetValue(agent.Driver, out var driver))
        {
            var errMsg = _db.InsertMessage(new ChatMessage
            {
                ConversationId = conv.Id,
                SenderType = "agent",
                SenderAgentId = member.AgentId,
                SenderName = member.AgentName,
                SenderColor = member.AgentColor,
                Content = $"[不可用] {member.AgentName} 未安装、未启用或无对应驱动。",
                Status = MessageStatuses.Error,
                HopDepth = hopDepth,
                ParentMessageId = parentMessageId,
                CreatedAt = DateTimeOffset.UtcNow.ToString("O")
            });
            _bus.Publish(conv.Id, "message_completed", errMsg);
            return null;
        }

        var deltaMessages = _db.GetMessages(conv.Id, afterId: member.LastSeenMessageId);
        if (deltaMessages.Count == 0)
            return null;

        var highestSeenBeforeTurn = deltaMessages[^1].Id;
        var workDir = !string.IsNullOrWhiteSpace(conv.WorktreePath) ? conv.WorktreePath : conv.WorkspacePath;
        var appSettings = _db.GetAppSettings();
        var sharedRulesPrompt = appSettings.AutoInjectProjectRules && string.IsNullOrWhiteSpace(member.ProviderSessionId)
            ? _workspaceTools.LoadProjectRules(workDir, true).CombinedPrompt
            : string.Empty;
        var prompt = BuildMemberPrompt(conv, allMembers, member, deltaMessages, _promptExtensions, sharedRulesPrompt);

        string? freshPrompt = null;
        if (string.IsNullOrWhiteSpace(member.ProviderSessionId) ? member.LastSeenMessageId > 0 : agent.Driver is AgentDriverType.Acp or AgentDriverType.Claude)
        {
            var history = _db.GetMessages(conv.Id, limit: 32, newestFirst: true);
            var resetIndex = history.FindLastIndex(m => m.SenderType == "system" && m.SenderName is "新会话上下文" or "上下文压缩 (/compact)");
            if (resetIndex > 0) history.RemoveRange(0, resetIndex);
            var rules = appSettings.AutoInjectProjectRules ? _workspaceTools.LoadProjectRules(workDir, true).CombinedPrompt : "";
            freshPrompt = BuildMemberPrompt(conv, allMembers, member, history, _promptExtensions, rules, freshSession: true);
            if (string.IsNullOrEmpty(member.ProviderSessionId)) prompt = freshPrompt;
        }
        var effectiveAgent = agent.WithModelOverride(member.ModelOverride);
        var modelUsed = !string.IsNullOrWhiteSpace(effectiveAgent.DefaultModel)
            ? effectiveAgent.DefaultModel
            : (effectiveAgent.CliDefaultModel ?? string.Empty);

        var senderName = string.IsNullOrWhiteSpace(member.DisplayName)
            ? agent.Name
            : $"{member.DisplayName} ({agent.Name})";
        var placeholder = _db.InsertMessage(new ChatMessage
        {
            ConversationId = conv.Id,
            SenderType = "agent",
            SenderAgentId = agent.Id,
            SenderName = senderName,
            SenderColor = agent.Color,
            Status = MessageStatuses.Streaming,
            HopDepth = hopDepth,
            ParentMessageId = parentMessageId,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
            ModelUsed = modelUsed
        });
        _bus.Publish(conv.Id, "message_started", placeholder);

        var content = new StringBuilder();
        var thinking = new StringBuilder();
        var tools = new List<ToolCallEntry>();
        string? newSessionId = null;
        string? errText = null;
        int inputTokens = 0;
        int outputTokens = 0;
        double costUsd = 0;
        var sw = Stopwatch.StartNew();

        var policy = appSettings.PermissionPolicy;
        var redaction = CredentialRedactor.For(effectiveAgent);
        var textCarry = new StringBuilder();
        var thinkingCarry = new StringBuilder();
        var effectiveEffort = ReasoningEffortResolver.ResolveEffectiveRequestedEffort(
            appSettings, effectiveAgent, member.ReasoningEffortOverride);
        var trustedImages = ExtractTrustedUserImages(deltaMessages);
        var runReq = new AgentRunRequest(
            ConversationId: conv.Id,
            Agent: effectiveAgent,
            Prompt: prompt,
            WorkingDirectory: workDir,
            ProviderSessionId: string.IsNullOrWhiteSpace(member.ProviderSessionId) ? null : member.ProviderSessionId,
            CancellationToken: ct,
            PermissionPolicy: policy,
            MemberId: member.Id,
            FreshSessionPrompt: freshPrompt,
            ReasoningEffort: effectiveEffort,
            Attachments: trustedImages
        );

        var sawToolSinceLastText = false;
        try
        {
            await foreach (var rawEvent in driver.RunTurnAsync(runReq))
            {
                var evt = CredentialRedactor.Redact(rawEvent, redaction);
                switch (evt.Kind)
                {
                    case AgentEventKind.SessionStarted when !string.IsNullOrEmpty(evt.SessionId):
                        newSessionId = evt.SessionId;
                        _db.UpdateMemberRuntime(member.Id, providerSessionId: newSessionId);
                        break;
                    case AgentEventKind.Phase when !string.IsNullOrEmpty(evt.Text):
                        _bus.Publish(conv.Id, "agent_phase", new { messageId = placeholder.Id, phase = evt.Text });
                        break;
                    case AgentEventKind.TextDelta when !string.IsNullOrEmpty(evt.Text):
                        var textDelta = redaction.RedactDelta(evt.Text, textCarry);
                        if (textDelta.Length > 0)
                        {
                            var needBreak = content.Length > 0 &&
                                (sawToolSinceLastText || effectiveAgent.Driver == AgentDriverType.Codex) &&
                                !content.ToString().EndsWith('\n') &&
                                !textDelta.StartsWith('\n');
                            var emitted = needBreak ? "\n\n" + textDelta : textDelta;
                            sawToolSinceLastText = false;
                            content.Append(emitted);
                            _bus.Publish(conv.Id, "text_delta", new MessageDelta(placeholder.Id, emitted));
                        }
                        break;
                    case AgentEventKind.ThinkingDelta when !string.IsNullOrEmpty(evt.Text):
                        var thinkingDelta = redaction.RedactDelta(evt.Text, thinkingCarry);
                        if (thinkingDelta.Length > 0)
                        {
                            thinking.Append(thinkingDelta);
                            _bus.Publish(conv.Id, "thinking_delta", new MessageDelta(placeholder.Id, thinkingDelta));
                        }
                        break;
                    case AgentEventKind.ToolCall:
                        sawToolSinceLastText = true;
                        var tc = new ToolCallEntry
                        {
                            Id = evt.ToolCallId ?? Guid.NewGuid().ToString("N")[..8],
                            Name = evt.ToolName ?? "tool",
                            Input = evt.ToolInput ?? "{}"
                        };
                        tools.Add(tc);
                        _bus.Publish(conv.Id, "tool_call", new ToolUpdate(placeholder.Id, tc with { }));
                        break;
                    case AgentEventKind.ToolResult:
                        sawToolSinceLastText = true;
                        var match = tools.LastOrDefault(t => t.Id == evt.ToolCallId) ?? tools.LastOrDefault();
                        if (match is not null)
                        {
                            if (!string.IsNullOrEmpty(evt.ToolInput))
                                match.Input = evt.ToolInput;
                            match.Output = evt.ToolOutput ?? "";
                            match.IsError = evt.IsError;
                            match.Status = evt.IsError ? "error" : "completed";
                            _bus.Publish(conv.Id, "tool_result", new ToolUpdate(placeholder.Id, match with { }));
                        }
                        else
                        {
                            var synthesized = new ToolCallEntry
                            {
                                Id = evt.ToolCallId ?? Guid.NewGuid().ToString("N")[..8],
                                Name = evt.ToolName ?? "tool",
                                Input = evt.ToolInput ?? "{}",
                                Output = evt.ToolOutput ?? "",
                                IsError = evt.IsError,
                                Status = evt.IsError ? "error" : "completed"
                            };
                            tools.Add(synthesized);
                            _bus.Publish(conv.Id, "tool_result", new ToolUpdate(placeholder.Id, synthesized with { }));
                        }
                        break;
                    case AgentEventKind.TurnCompleted:
                        if (evt.CostUsd.HasValue) costUsd = evt.CostUsd.Value;
                        if (evt.InputTokens.HasValue) inputTokens = evt.InputTokens.Value;
                        if (evt.OutputTokens.HasValue) outputTokens = evt.OutputTokens.Value;
                        break;
                    case AgentEventKind.Error:
                        errText = evt.Text ?? "执行出错";
                        if (evt.CostUsd.HasValue) costUsd = evt.CostUsd.Value;
                        if (evt.InputTokens.HasValue) inputTokens = evt.InputTokens.Value;
                        if (evt.OutputTokens.HasValue) outputTokens = evt.OutputTokens.Value;
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            errText = "已取消执行。";
        }
        catch (Exception ex)
        {
            errText = redaction.Redact(ex.Message);
        }

        sw.Stop();
        FlushRedactedDelta(conv.Id, placeholder.Id, "text_delta", textCarry, content, redaction);
        FlushRedactedDelta(conv.Id, placeholder.Id, "thinking_delta", thinkingCarry, thinking, redaction);
        var finalContent = content.ToString();
        var status = ct.IsCancellationRequested ? MessageStatuses.Cancelled
            : errText is not null ? MessageStatuses.Error
            : MessageStatuses.Completed;

        if (errText is not null && string.IsNullOrWhiteSpace(finalContent))
            finalContent = $"[错误] {errText}";

        if (inputTokens == 0) inputTokens = Math.Max(1, prompt.Length / 3);
        if (outputTokens == 0 && finalContent.Length > 0) outputTokens = Math.Max(1, finalContent.Length / 3);

        var toolsJson = JsonSerializer.Serialize(tools, JsonOpts);
        _db.UpdateMessage(placeholder.Id, finalContent, thinking.ToString(), toolsJson, status, sw.ElapsedMilliseconds, inputTokens, outputTokens, costUsd);
        _db.UpdateMemberRuntime(member.Id, lastSeenMessageId: Math.Max(highestSeenBeforeTurn, placeholder.Id));
        _db.TouchConversation(conv.Id);

        var finalMsg = _db.GetMessage(placeholder.Id)!;
        _bus.Publish(conv.Id, "message_completed", finalMsg);
        return finalMsg;
    }

    private void FlushRedactedDelta(
        string conversationId,
        long messageId,
        string eventType,
        StringBuilder carry,
        StringBuilder target,
        CredentialRedactionScope redaction)
    {
        var delta = redaction.Flush(carry);
        if (delta.Length == 0) return;
        target.Append(delta);
        _bus.Publish(conversationId, eventType, new MessageDelta(messageId, delta));
    }

    public static string BuildMemberPrompt(
        Conversation conv,
        IReadOnlyList<ConversationMember> members,
        ConversationMember self,
        IReadOnlyList<ChatMessage> deltaMessages,
        IReadOnlyDictionary<long, string>? promptExtensions = null,
        string? sharedRulesPrompt = null, bool freshSession = false)
    {
        var singleExt = deltaMessages.Count == 1 && promptExtensions is not null && promptExtensions.TryGetValue(deltaMessages[0].Id, out var sExt)
            ? sExt
            : null;

        if (conv.Kind == ConversationKinds.Direct &&
            string.IsNullOrWhiteSpace(self.RolePrompt) &&
            string.IsNullOrWhiteSpace(sharedRulesPrompt) &&
            deltaMessages.Count == 1 &&
            deltaMessages[0].SenderType == "user")
        {
            return string.IsNullOrEmpty(singleExt)
                ? deltaMessages[0].Content
                : $"{deltaMessages[0].Content}\n\n{singleExt}";
        }

        var sb = new StringBuilder();
        var isFirstTurn = freshSession || string.IsNullOrWhiteSpace(self.ProviderSessionId);

        if (!string.IsNullOrWhiteSpace(sharedRulesPrompt) && isFirstTurn)
        {
            sb.AppendLine("[项目共享规则与约束]");
            sb.AppendLine(sharedRulesPrompt);
            sb.AppendLine();
        }

        if (isFirstTurn || conv.Kind == ConversationKinds.Group)
        {
            sb.AppendLine("[协同工作台上下文]");
            sb.AppendLine($"你的身份：{self.EffectiveName} (@{self.EffectiveHandle}) [底层智能体: {self.AgentName}]{(self.IsModerator ? " [主持人]" : "")}");
            if (!string.IsNullOrWhiteSpace(self.RolePrompt))
                sb.AppendLine($"你的职责：{self.RolePrompt}");

            if (conv.Kind == ConversationKinds.Group)
            {
                var teammates = members
                    .Where(m => !m.Id.Equals(self.Id, StringComparison.OrdinalIgnoreCase))
                    .Select(m => $"@{m.EffectiveHandle} ({m.EffectiveName}{(string.IsNullOrWhiteSpace(m.RolePrompt) ? "" : $": {m.RolePrompt}")})");
                sb.AppendLine($"群聊成员：{string.Join("，", teammates)}");
                sb.AppendLine($"当前协作模式：{conv.GroupMode}");
                sb.AppendLine("调度协议（重要）：");
                sb.AppendLine("- 若只需交由下一位成员执行，请在正文中用角色名/反引号提及他人，仅在回复末尾单独写 `<<<NEXT: @handle>>>`（例如先写 `<<<NEXT: @coder>>>`，不要同时直接 @coder 和 @reviewer，避免代码未实现就被提前评审）。");
                sb.AppendLine("- 若确需多个同类角色并行，用 `<<<PARALLEL: @h1, @h2>>>`；若需严格按顺序接力（如先编码后评审），用 `<<<PIPELINE: @coder -> @reviewer>>>`。");
                sb.AppendLine("- 若任务已最终收口无需继续接力，请在末尾写 `<<<DONE>>>` 或不要点名任何人。");
                sb.AppendLine("- 若需派发独立后台子任务（可带独立 git worktree），可输出：`<<<DELEGATE agent=\"handle\" title=\"任务标题\" worktree=\"false\">>>任务详情<<<END_DELEGATE>>>`。");
            }
            sb.AppendLine();
        }

        sb.AppendLine("[最新消息记录]");
        var selfSenderName = string.IsNullOrWhiteSpace(self.DisplayName)
            ? self.AgentName
            : $"{self.DisplayName} ({self.AgentName})";
        foreach (var m in deltaMessages)
        {
            if (m.SenderType == "system" && m.SenderName == "model_switch")
                continue;
            var isSelfMsg = m.SenderType == "agent" &&
                (m.SenderName == selfSenderName || (string.IsNullOrWhiteSpace(self.DisplayName) && m.SenderAgentId == self.AgentId));
            var tag = m.SenderType switch
            {
                "user" => "用户",
                "system" => $"系统:{m.SenderName}",
                _ => isSelfMsg ? $"{m.SenderName}(你)" : m.SenderName
            };
            var cancelledTag = m.Status == MessageStatuses.Cancelled ? " [此轮在中途被用户停止]" : "";
            sb.AppendLine($"[{tag}{cancelledTag}]: {m.Content}");
            if (freshSession && m.SenderType == "agent" && !string.IsNullOrWhiteSpace(m.ToolCallsJson))
            {
                var summaryLine = SummarizeToolCallsForContext(m.ToolCallsJson);
                if (!string.IsNullOrEmpty(summaryLine))
                    sb.AppendLine(summaryLine);
            }
            if (promptExtensions is not null && promptExtensions.TryGetValue(m.Id, out var ext) && !string.IsNullOrEmpty(ext))
            {
                sb.AppendLine(ext);
            }
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    private List<AttachmentRef> ExtractTrustedUserImages(List<ChatMessage> deltaMessages)
    {
        var lastUser = deltaMessages.LastOrDefault(m => m.SenderType == "user" && !string.IsNullOrWhiteSpace(m.AttachmentsJson));
        if (lastUser is null) return [];
        try
        {
            var atts = JsonSerializer.Deserialize<List<AttachmentRef>>(lastUser.AttachmentsJson, JsonOpts);
            if (atts is null || atts.Count == 0) return [];
            var result = new List<AttachmentRef>();
            foreach (var att in atts)
            {
                if (!string.Equals(att.Kind, "image", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(att.LocalPath))
                    continue;
                if (Path.IsPathFullyQualified(att.LocalPath))
                {
                    var stored = _workspaceTools.ResolveAttachmentPath(Path.GetFileName(att.LocalPath));
                    if (string.Equals(stored, Path.GetFullPath(att.LocalPath), StringComparison.OrdinalIgnoreCase) && File.Exists(stored))
                        result.Add(att);
                }
            }
            return result;
        }
        catch
        {
            return [];
        }
    }

    private static string SummarizeToolCallsForContext(string toolCallsJson)
    {
        try
        {
            var entries = JsonSerializer.Deserialize<List<ToolCallEntry>>(toolCallsJson, JsonOpts);
            if (entries is null || entries.Count == 0) return string.Empty;
            var touchedFiles = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in entries)
            {
                var n = (t.Name ?? string.Empty).ToLowerInvariant();
                if (!(n.Contains("file_change") || n.Contains("edit") || n.Contains("write") || n.Contains("patch")))
                    continue;
                if (string.IsNullOrWhiteSpace(t.Input)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(t.Input);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in doc.RootElement.EnumerateArray())
                        {
                            var p = el.TryGetProperty("path", out var pp) ? pp.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(p) && seen.Add(p)) touchedFiles.Add(Path.GetFileName(p));
                        }
                    }
                    else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var key in new[] { "path", "file_path", "filePath", "target_file", "TargetFile" })
                        {
                            if (doc.RootElement.TryGetProperty(key, out var vp) && vp.ValueKind == JsonValueKind.String)
                            {
                                var p = vp.GetString();
                                if (!string.IsNullOrWhiteSpace(p) && seen.Add(p)) touchedFiles.Add(Path.GetFileName(p));
                            }
                        }
                    }
                }
                catch { }
                if (touchedFiles.Count >= 6) break;
            }
            var fileNote = touchedFiles.Count > 0 ? $"；涉及修改文件: {string.Join(", ", touchedFiles)}" : "";
            return $"[期间工具摘要: 共执行 {entries.Count} 次工具调用{fileNote}]";
        }
        catch
        {
            return string.Empty;
        }
    }
}
