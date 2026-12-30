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
    bool UsedStructuredDirective = false,
    List<string>? UnresolvedTokens = null,
    List<string>? FuzzyRecoveredNotes = null
);

/// <summary>
/// Pure routing helpers for group chat `@mention` parsing and collaboration mode dispatch.
/// </summary>
public static partial class GroupChatRouter
{
    [GeneratedRegex(@"(?<![\p{L}\p{N}._-])@([\p{L}\p{N}_-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MentionRegex();

    [GeneratedRegex(@"\A\[[^\]\r\n]*\]\([^)\s]*(?:\s+(?:""[^""\r\n]*""|'[^'\r\n]*'))?\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"<<<\s*DONE\s*>>>", RegexOptions.IgnoreCase)]
    private static partial Regex DoneDirectiveRegex();

    [GeneratedRegex(@"<<<\s*(NEXT|PARALLEL|PIPELINE)\s*:\s*((?:(?!>>>)[^\r\n])+?)\s*>>>", RegexOptions.IgnoreCase)]
    private static partial Regex RouteDirectiveRegex();

    [GeneratedRegex(@"(完成后|实现后|写完后|开发完(?:成)?后|修改完(?:成)?后|构建完(?:成)?后|改完后|待[^。；\n]{0,18}?完成|之后再|然后再|随后交由|并交由|再交由|最后交由|完成后交由|交由|然后交给|再交给|之后交给|after\b[^.!?\n]{0,24}|then\s+|once\b[^.!?\n]{0,24}done)", RegexOptions.IgnoreCase)]
    private static partial Regex DeferredContextRegex();

    private static string MaskLiterals(string text)
    {
        if (!text.Contains('`') && !text.Contains("](")) return text;
        return string.Create(text.Length, text, static (remaining, original) =>
        {
            original.CopyTo(remaining);
            // Nested '[' characters share the first possible closing bracket. After a
            // failed label, scan that label for code spans only, without retrying its suffixes.
            var nextLabel = original.Contains("](") ? remaining.Length : 0;
            while (!remaining.IsEmpty)
            {
                var start = nextLabel == 0 ? remaining.IndexOf('`') : remaining.IndexOfAny('`', '[');
                if (start < 0) break;
                remaining = remaining[start..];
                var length = 0;
                if (remaining[0] == '[')
                {
                    if (remaining.Length > nextLabel) { remaining = remaining[1..]; continue; }
                    var link = MarkdownLinkRegex().EnumerateMatches(remaining);
                    if (link.MoveNext()) length = link.Current.Length;
                    else
                    {
                        var end = remaining.IndexOfAny(']', '\r', '\n');
                        nextLabel = end < 0 ? 0 : remaining.Length - end;
                    }
                }
                else if (remaining.StartsWith("```"))
                {
                    var close = remaining[3..].IndexOf("```");
                    length = close < 0 ? remaining.Length : close + 6;
                }
                else
                {
                    var end = remaining[1..].IndexOfAny('`', '\n', '\r') + 1;
                    if (end > 0 && remaining[end] == '`') length = end + 1;
                }
                remaining[..length].Fill(' ');
                remaining = remaining[Math.Max(1, length)..];
            }
        });
    }

    private static IEnumerable<Match> MentionsInProse(string text)
    {
        foreach (Match match in MentionRegex().Matches(text))
        {
            var end = match.Index + match.Length;
            if (end < text.Length && text[end] is '/' or '\\') continue;
            if (end + 1 < text.Length && text[end] == '.' &&
                (char.IsLetterOrDigit(text[end + 1]) || text[end + 1] is '_' or '-')) continue;
            yield return match;
        }
    }

    private static ConversationMember? FindMember(string token, IReadOnlyList<ConversationMember> members) =>
        members.FirstOrDefault(mem => mem.MemberHandle.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                mem.DisplayName.Replace(" ", "").Equals(token, StringComparison.OrdinalIgnoreCase))
        ?? members.FirstOrDefault(mem => mem.AgentHandle.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                mem.AgentId.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                mem.AgentName.Replace(" ", "").Equals(token, StringComparison.OrdinalIgnoreCase));

    public static MentionParseResult ExtractMentions(string text, IReadOnlyList<ConversationMember> members)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('@') || members.Count == 0)
            return new MentionParseResult(false, []);
        return ParseMentions(MaskLiterals(text), members);
    }

    private static MentionParseResult ParseMentions(string text, IReadOnlyList<ConversationMember> members)
    {
        var matched = new List<ConversationMember>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in MentionsInProse(text))
        {
            var token = m.Groups[1].Value.Trim();
            if (token.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("everyone", StringComparison.OrdinalIgnoreCase) ||
                token == "所有人" ||
                token == "全体")
            {
                return new MentionParseResult(true, [.. members]);
            }

            var member = FindMember(token, members);
            if (member is not null && seenIds.Add(member.Id))
                matched.Add(member);
        }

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

    public static int ResolveMemberStage(ConversationMember m) =>
        TeamRoleCatalog.ResolveStage(m.RoleKey, m.EffectiveHandle, m.DisplayName, m.AgentHandle, m.IsModerator);

    private static ConversationMember? MatchMemberToken(string token, IReadOnlyList<ConversationMember> active, string speakerId, bool hasMemberIdMatch)
    {
        var clean = token.Trim().TrimStart('@');
        if (string.IsNullOrEmpty(clean)) return null;
        var member = FindMember(clean, active);
        if (member is null) return null;
        var isSelf = hasMemberIdMatch
            ? member.Id.Equals(speakerId, StringComparison.OrdinalIgnoreCase)
            : member.AgentId.Equals(speakerId, StringComparison.OrdinalIgnoreCase);
        return isSelf ? null : member;
    }

    private static List<ConversationMember> MatchMemberTokenWithRecovery(
        string token,
        IReadOnlyList<ConversationMember> active,
        string speakerId,
        bool hasMemberIdMatch,
        List<string> unresolvedTokens,
        List<string> fuzzyNotes)
    {
        var exact = MatchMemberToken(token, active, speakerId, hasMemberIdMatch);
        if (exact is not null)
            return [exact];

        var clean = token.Trim().TrimStart('@');
        if (string.IsNullOrEmpty(clean))
            return [];

        bool IsSelf(ConversationMember mem) => hasMemberIdMatch
            ? mem.Id.Equals(speakerId, StringComparison.OrdinalIgnoreCase)
            : mem.AgentId.Equals(speakerId, StringComparison.OrdinalIgnoreCase);

        var nonSelf = active.Where(m => !IsSelf(m)).ToList();
        var targetRole = TeamRoleCatalog.Resolve(null, clean, clean);
        if (targetRole is not null && nonSelf.Count > 0)
        {
            var matchedByKey = nonSelf
                .Where(m => string.Equals(
                    TeamRoleCatalog.Resolve(m.RoleKey, m.EffectiveHandle, m.DisplayName)?.Key,
                    targetRole.Key,
                    StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matchedByKey.Count == 0 && targetRole.Key == "coder")
                matchedByKey = nonSelf.Where(m => ResolveMemberStage(m) == 2).ToList();
            else if (matchedByKey.Count == 0 && targetRole.Key is "reviewer" or "qa")
                matchedByKey = nonSelf.Where(m => ResolveMemberStage(m) == 3).ToList();

            if (matchedByKey.Count > 0)
            {
                fuzzyNotes.Add($"@{clean} → {string.Join(", ", matchedByKey.Select(m => "@" + m.EffectiveHandle))}");
                return matchedByKey;
            }
        }

        if (!unresolvedTokens.Contains(clean, StringComparer.OrdinalIgnoreCase))
            unresolvedTokens.Add(clean);
        return [];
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
        var sanitized = MaskLiterals(replyText);
        var routeMatches = RouteDirectiveRegex().Matches(sanitized);
        if (routeMatches.Count > 0)
        {
            var last = routeMatches[^1];
            var kind = last.Groups[1].Value.ToUpperInvariant();
            var body = last.Groups[2].Value;
            var unresolved = new List<string>();
            var fuzzyNotes = new List<string>();
            var segments = kind == "PIPELINE"
                ? body.Split(["->", "=>", "→"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : [body];
            var stages = new List<List<ConversationMember>>();
            foreach (var segment in segments)
            {
                var stage = segment.Split([',', '，', '+', '&', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .SelectMany(token => MatchMemberTokenWithRecovery(token, active, speakerId, hasMemberIdMatch, unresolved, fuzzyNotes))
                    .DistinctBy(member => member.Id, StringComparer.OrdinalIgnoreCase).ToList();
                if (stage.Count > 0) stages.Add(stage);
            }
            return new FollowUpDispatchPlan(stages, UsedStructuredDirective: true,
                UnresolvedTokens: unresolved.Count > 0 ? unresolved : null,
                FuzzyRecoveredNotes: fuzzyNotes.Count > 0 ? fuzzyNotes : null);
        }

        if (DoneDirectiveRegex().IsMatch(sanitized))
            return new FollowUpDispatchPlan([], ExplicitlyDone: true, UsedStructuredDirective: true);

        // 2. Fallback: natural-language @mentions with deferred-context filtering + stage gate
        var mentions = ParseMentions(sanitized, active);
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
        var immediateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in MentionsInProse(sanitized))
        {
            var member = FindMember(m.Groups[1].Value, eligible);
            var prefix = sanitized.AsSpan(Math.Max(0, m.Index - 38), Math.Min(38, m.Index));
            if (member != null && !DeferredContextRegex().IsMatch(prefix)) immediateIds.Add(member.Id);
        }
        if (immediateIds.Count > 0) eligible.RemoveAll(m => !immediateIds.Contains(m.Id));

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
    private sealed record ActiveRun(CancellationTokenSource Cancellation, TaskCompletionSource Finished)
    {
        public ConcurrentDictionary<(long TaskId, string Directory), string> Attachments { get; } = new();
    }
    private readonly ConcurrentDictionary<string, ActiveRun> _activeRuns = new();
    // Bound the lock count even when rooms are deleted. Nested queue operations use the same room key.
    private readonly Lock[] _queueLocks = Enumerable.Range(0, 64).Select(_ => new Lock()).ToArray();
    private Lock QueueGate(string id) => _queueLocks[(uint)id.GetHashCode() % _queueLocks.Length];
    private Func<string, string, string?, Task>? _notifyAsync;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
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
        _notifyAsync = Notifications.BestEffort(notifyAsync);
        _delegation.SetNotifier(notifyAsync);
        _approvals.SetNotifier(notifyAsync);
    }

    internal Conversation? PatchConversation(string id, UpdateConversationRequest patch, ChatMessage? notice = null)
    {
        lock (QueueGate(id))
        {
            var (room, moved) = _db.PatchConversation(id, patch, IsRunning(id) || _reservations.ContainsKey(id), notice);
            if (moved) ResetRoomState(id);
            if (room != null) _bus.Publish(id, "conversation_changed", new { conversation = room });
            return room;
        }
    }

    internal ConversationDetailDto? GetDetail(string id) =>
        _db.ReadRoom(id, _approvals.GetPending(id), IsRunning(id));

    public List<QueuedMessageDto> GetQueuedMessages(string conversationId)
        => _db.GetPendingMessages(conversationId);

    private void PublishQueue(string room) => _bus.Publish(room, "queue_updated", new { items = GetQueuedMessages(room) });

    public QueuedMessageDto EnqueueUserMessage(
        string conversationId,
        string content,
        List<string>? filePaths = null,
        List<AttachmentRef>? attachments = null, string? recipientMemberId = null)
    {
        var conv = _db.GetConversation(conversationId)
            ?? throw new InvalidOperationException("会话不存在。");
        ValidateAndCollectAttachments(conv, content, filePaths, attachments);
        ValidateRecipient(conversationId, recipientMemberId);

        var item = new QueuedMessageDto(
            Id: $"q_{Guid.NewGuid():N}"[..14],
            ConversationId: conversationId,
            Content: content,
            FilePaths: filePaths?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList() ?? [],
            Attachments: attachments?.ToList() ?? [],
            CreatedAt: DateTimeOffset.UtcNow.ToString("O"), RecipientMemberId: recipientMemberId
        );

        lock (QueueGate(conversationId))
        {
            _db.AddPendingMessage(item);
            PublishQueue(conversationId);
        }
        return item;
    }

    public bool RemoveQueuedMessage(string conversationId, string queueId, out QueuedMessageDto? removed)
    {
        lock (QueueGate(conversationId))
        {
            removed = _db.TakePendingMessage(conversationId, queueId, discard: true);
            if (removed is null) return false;
            PublishQueue(conversationId);
            return true;
        }
    }

    public void ClearQueuedMessages(string conversationId)
    {
        lock (QueueGate(conversationId))
        {
            _db.ReleasePendingMessage(conversationId, null);
            PublishQueue(conversationId);
        }
    }

    private bool TryDequeueNext(string conversationId, out QueuedMessageDto? item, string? queueId = null)
    {
        lock (QueueGate(conversationId))
        {
            item = null;
            if (_reservations.ContainsKey(conversationId)) return false;
            item = _db.TakePendingMessage(conversationId, queueId);
            if (item is null) return false;
            PublishQueue(conversationId);
            return true;
        }
    }

    private void RequeueFront(QueuedMessageDto item)
    {
        lock (QueueGate(item.ConversationId))
        {
            _db.ReleasePendingMessage(item.ConversationId, item.Id);
            PublishQueue(item.ConversationId);
        }
    }

    public async Task<(ChatMessage? Message, QueuedMessageDto? Queued, List<QueuedMessageDto> Queue)> SubmitUserMessageAsync(
        string conversationId,
        string content,
        List<string>? filePaths = null,
        List<AttachmentRef>? attachments = null,
        string? mode = null, string? recipientMemberId = null)
    {
        var normalizedMode = (mode ?? "auto").Trim().ToLowerInvariant();
        if (normalizedMode == "interject")
        {
            var interjected = await InterjectUserMessageAsync(conversationId, content, filePaths, attachments, recipientMemberId: recipientMemberId);
            return (interjected, null, GetQueuedMessages(conversationId));
        }

        Task<ChatMessage> turn;
        lock (QueueGate(conversationId))
        {
            // Reserve or enqueue atomically with the previous run's final dequeue.
            if (IsRunning(conversationId) || _reservations.ContainsKey(conversationId))
            {
                var queued = EnqueueUserMessage(conversationId, content, filePaths, attachments, recipientMemberId);
                return (null, queued, GetQueuedMessages(conversationId));
            }
            turn = HandleUserMessageAsync(conversationId, content, filePaths, attachments, recipientMemberId: recipientMemberId);
        }
        return (await turn, null, GetQueuedMessages(conversationId));
    }

    public async Task<ChatMessage> InterjectUserMessageAsync(
        string conversationId,
        string content,
        List<string>? filePaths = null,
        List<AttachmentRef>? attachments = null,
        string? queuedId = null, string? recipientMemberId = null)
    {
        var conv = _db.GetConversation(conversationId)
            ?? throw new InvalidOperationException("会话不存在。");
        ValidateAndCollectAttachments(conv, content, filePaths, attachments);
        ValidateRecipient(conversationId, recipientMemberId);

        if (IsRunning(conversationId))
        {
            _activeRuns.TryGetValue(conversationId, out var previous);
            StopConversation(conversationId);
            if (previous is not null)
                await Task.WhenAny(previous.Finished.Task, Task.Delay(5000));

            var waited = 0;
            while (IsRunning(conversationId) && waited < 1500)
            {
                await Task.Delay(25);
                waited += 25;
            }
        }

        return await HandleUserMessageAsync(conversationId, content, filePaths, attachments, queuedId, recipientMemberId);
    }

    public async Task<ChatMessage> PromoteQueuedMessageAsync(string conversationId, string queueId)
    {
        if (!TryDequeueNext(conversationId, out var item, queueId) || item is null)
            throw new InvalidOperationException("排队消息不存在或已开始执行。");

        try
        {
            return await InterjectUserMessageAsync(conversationId, item.Content, item.FilePaths, item.Attachments, item.Id, item.RecipientMemberId);
        }
        catch
        {
            RequeueFront(item);
            throw;
        }
    }

    private void ValidateRecipient(string room, string? memberId)
    {
        if (memberId == null) return;
        var member = _db.GetMember(memberId);
        if (member?.ConversationId != room || !member.AgentEnabled || !member.AgentInstalled)
            throw new InvalidOperationException("审查接收人已移除或不可用，请重新选择。");
    }

    public async Task<ChatMessage> HandleUserMessageAsync(
        string conversationId,
        string content,
        List<string>? filePaths = null,
        List<AttachmentRef>? attachments = null,
        string? queuedId = null, string? recipientMemberId = null)
    {
        Conversation conv;
        CancellationTokenSource cts;
        lock (QueueGate(conversationId))
        {
            conv = _db.GetConversation(conversationId) ?? throw new InvalidOperationException("会话不存在。");
            ValidateRecipient(conversationId, recipientMemberId);
            cts = StartRun(conversationId);
        }
        try { return await StartUserTurnAsync(conv, content, filePaths, attachments, cts, queuedId, recipientMemberId); }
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

        var fileSet = allAttachments.Where(a => a.Kind == "file" && !Path.IsPathRooted(a.LocalPath))
            .Select(a => a.LocalPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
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
        AddFileTags(content, fileSet);
        return (workDir, allAttachments, fileSet);
    }

    private static void AddFileTags(string content, HashSet<string> fileSet, int limit = int.MaxValue)
    {
        foreach (Match m in FileTagRegex().Matches(content))
        {
            if (fileSet.Count >= limit) break;
            var rel = m.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(rel)) fileSet.Add(rel);
        }
    }

    private async Task<ChatMessage> PersistUserMessageWithCheckpointAsync(
        Conversation conv,
        string content,
        List<string>? filePaths,
        List<AttachmentRef>? attachments, string? queuedId = null)
    {
        var conversationId = conv.Id;
        // A handoff without an instruction stores its selected files as the first user message.
        // Carry them into the first actual request, including when the app has restarted.
        var recent = _db.ReadHistory(conversationId, latest: 2).ToList();
        if (recent is [{ SenderType: "user", Content: "交接附件" } handoff, { SenderType: "system", SenderName: "上下文交接" }])
        {
            var selected = ReadHistoryItems<AttachmentRef>(handoff.AttachmentsJson);
            attachments = selected.Concat(attachments ?? []).DistinctBy(a => a.Id).ToList();
        }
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
        }, queuedId);

        if (_activeRuns.TryGetValue(conversationId, out var run))
        {
            run.Attachments.Clear();
            if (fileSet.Count != 0 || allAttachments.Count != 0)
                run.Attachments[(userMsg.Id, workDir)] = BuildAttachmentPromptContext(workDir, fileSet, allAttachments);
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
                InsertAndPublishSystem(conversationId, "快照未保存", summary, "#3B82F6");
            }
        }

        return userMsg;
    }

    private async Task<ChatMessage> StartUserTurnAsync(Conversation conv, string content, List<string>? filePaths,
        List<AttachmentRef>? attachments, CancellationTokenSource cts, string? queuedId, string? recipientMemberId)
    {
        var userMsg = await PersistUserMessageWithCheckpointAsync(conv, content, filePaths, attachments, queuedId);
        var directed = recipientMemberId == null ? null : new RunProgress(userMsg.Id, userMsg.Id, 0, "running", [], [[recipientMemberId]]);
        _ = Task.Run(() => RunConversationPipelineAsync(conv, userMsg, cts, directed), CancellationToken.None);
        return userMsg;
    }

    private const int AttachmentPromptChars = 8000;

    private string BuildAttachmentPromptContext(string workDir, HashSet<string> filePaths, IReadOnlyList<AttachmentRef> attachments,
        int maxChars = AttachmentPromptChars)
    {
        var sb = new StringBuilder();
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
            File.Exists(a.LocalPath) && !filePaths.Contains(a.FileName) && !filePaths.Contains(a.LocalPath)).ToList();

        // List every path before previews so one long line cannot hide the other files.
        foreach (var rel in filePaths)
            sb.AppendLine($"- 工作区文件或目录: `{rel}`");
        foreach (var fileAtt in uploadedFiles)
            sb.AppendLine($"- 附带文件 {fileAtt.FileName}: `{fileAtt.LocalPath}`");

        var count = filePaths.Count + uploadedFiles.Count;
        var previewChars = count == 0 ? 0 : (maxChars - sb.Length) / count;
        if (previewChars < 100) return ClampMemoryText(sb.ToString().Trim(), maxChars);
        foreach (var rel in filePaths)
        {
            var snippet = _workspaceTools.ReadFileContextSnippet(workDir, rel, maxChars: previewChars);
            if (!string.IsNullOrEmpty(snippet))
                sb.AppendLine(ClampMemoryText(snippet, previewChars - Environment.NewLine.Length));
        }
        foreach (var fileAtt in uploadedFiles)
        {
            try
            {
                var info = new FileInfo(fileAtt.LocalPath);
                if (info.Length <= 200 * 1024)
                {
                    var textContent = File.ReadAllText(fileAtt.LocalPath, Encoding.UTF8);
                    if (!textContent.Contains('\0'))
                    {
                        var ext = Path.GetExtension(fileAtt.FileName).TrimStart('.');
                        var header = $"### 附带文件 `{fileAtt.FileName}`\n```{ext}\n";
                        const string footer = "\n```\n";
                        var remaining = previewChars - header.Length - footer.Length;
                        if (remaining <= 0) continue;
                        var snippet = ClampMemoryText(textContent, remaining);
                        sb.Append(header).Append(string.Join("\n", snippet.Split('\n').Take(220)).TrimEnd()).Append(footer);
                    }
                }
            }
            catch { }
        }
        return ClampMemoryText(sb.ToString().Trim(), maxChars);
    }

    public Task RetryAgentMessageAsync(string conversationId, long failedMessageId, string? agentId = null, string? model = null)
    {
        var useAlternate = !string.IsNullOrWhiteSpace(agentId) || model != null;
        Conversation conv;
        ConversationMember target;
        RunProgress plan;
        CancellationTokenSource cts;
        lock (QueueGate(conversationId))
        {
            conv = _db.GetConversation(conversationId)
                ?? throw new InvalidOperationException("会话不存在。");
            var failedMsg = _db.GetMessage(failedMessageId)
                ?? throw new InvalidOperationException("找不到指定的消息。");
            if (failedMsg.ConversationId != conversationId || failedMsg.SenderType != "agent")
                throw new InvalidOperationException("仅支持重试智能体回复消息。");

            var members = _db.GetMembers(conversationId);
            if (members.Count == 0)
                throw new InvalidOperationException("当前会话没有可用成员。");

            target = ResolveRetryMember(members, failedMsg);
            if (failedMsg.Status is not (MessageStatuses.Error or MessageStatuses.Cancelled))
                throw new InvalidOperationException("只能重试已失败或取消的回复。");
            plan = ResolveContinuation(conv, target, failedMsg, _db.GetRunProgress(conversationId));

            if (useAlternate)
            {
                var selected = _db.GetAgent(string.IsNullOrWhiteSpace(agentId) ? target.AgentId : agentId);
                if (selected is not { Enabled: true, Installed: true } ||
                    selected.Driver == AgentDriverType.OpenAiCompatible ||
                    !_drivers.ContainsKey(selected.Driver))
                    throw new InvalidOperationException("所选智能体不可用或仅作模型提供方，请选择本地 CLI 智能体。");
                // This member is a detached DB projection. Keep the role and isolate the temporary provider session.
                if (string.IsNullOrEmpty(target.DisplayName) && selected.Id != target.AgentId) target.DisplayName = target.AgentName;
                target.AgentId = selected.Id;
                target.AgentName = selected.Name;
                target.AgentColor = selected.Color;
                target.ModelOverride = model?.Trim() ?? "";
                target.ProviderSessionId = "";
            }

            WorkspacePath.Require(ExecutionDirectory(conv, target));
            cts = StartRun(conversationId);
        }

        try
        {
            target.LastSeenMessageId = plan.ParentId - 1;
            _ = Task.Run(() => RetryAsync(conv, target, plan, cts, useAlternate), CancellationToken.None);
            return Task.CompletedTask;
        }
        catch { EndRun(conv.Id, cts); throw; }
    }

    private async Task RetryAsync(Conversation conv, ConversationMember member, RunProgress plan,
        CancellationTokenSource cts, bool useAlternate, string? temporarySummary = null)
    {
        var completedNormally = false;
        try
        {
            var members = _db.GetMembers(conv.Id);
            if (!members.Any(m => m.Id == member.Id)) throw new InvalidOperationException("该成员已移除。");
            StageCommit? advance = null;
            if (plan.Stages.Count > 0)
            {
                RefreshConversationRelaySettings(conv);
                advance = TrackStage(conv, members, plan, returnToModerator: conv.GroupMode == GroupModes.Moderator);
            }
            var reply = await RunMemberTurnAsync(conv, members, member, plan.Hop, plan.ParentId, cts.Token,
                useAlternate, advance, progressSnapshot: plan, temporarySummary: temporarySummary);
            completedNormally = reply?.Status == MessageStatuses.Completed && !cts.IsCancellationRequested;
            if (completedNormally && reply is not null)
                await TriggerDelegationsFromReplyAsync(conv, reply.SenderAgentId, reply.Content, cts.Token);
            if (advance != null && _db.GetRunProgress(conv.Id) is { } updated)
            {
                if (completedNormally && updated.Stages.Count > 0)
                {
                    var rootTrigger = _db.GetRunTrigger(conv.Id, updated.TriggerId, updated.ParentId);
                    if (rootTrigger is not null)
                    {
                        completedNormally = await RunWavesAsync(conv, members, rootTrigger, cts.Token, resume: updated);
                    }
                    else
                    {
                        SaveProgress(conv.Id, updated with { Reason = "paused" });
                        completedNormally = false;
                    }
                }
                else
                {
                    var reason = cts.IsCancellationRequested ? "cancelled" : !completedNormally ? "failed"
                        : updated.Reason == "done" ? "done" : "completed";
                    SaveProgress(conv.Id, updated with { Reason = reason });
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { InsertAndPublishSystem(conv.Id, "重试中断", ex.Message); }
        finally
        {
            if (FinishTurn(conv.Id, cts, completedNormally) && _notifyAsync is not null)
                _ = _notifyAsync("ChorusCode · 重试完成", $"会话「{conv.Title}」已完成重试回复。", conv.Id);
        }
    }

    private bool FinishTurn(string id, CancellationTokenSource cts, bool completedNormally)
    {
        try
        {
            if (!completedNormally && _db.GetRunProgress(id) is { Reason: "running" } progress)
                SaveProgress(id, progress with { Reason = cts.IsCancellationRequested ? "cancelled" : "failed" });
        }
        finally
        {
            lock (QueueGate(id))
            {
                EndRun(id, cts);
                if (completedNormally && TryKickoffNextQueued(id)) completedNormally = false;
            }
        }
        return completedNormally;
    }

    private bool TryKickoffNextQueued(string conversationId)
    {
        lock (QueueGate(conversationId))
        {
            if (IsRunning(conversationId) || !TryDequeueNext(conversationId, out var nextItem) || nextItem is null)
                return false;
            // Reserve the next turn before releasing the queue lock. Otherwise a switch or
            // a second sender can slip in after dequeue and leave the message stranded.
            var cts = StartRun(conversationId);
            _ = Task.Run(async () =>
            {
                try
                {
                    var conv = _db.GetConversation(conversationId) ?? throw new InvalidOperationException("会话不存在。");
                    ValidateRecipient(conversationId, nextItem.RecipientMemberId);
                    await StartUserTurnAsync(conv, nextItem.Content, nextItem.FilePaths, nextItem.Attachments,
                        cts, nextItem.Id, nextItem.RecipientMemberId);
                }
                catch (Exception ex)
                {
                    EndRun(conversationId, cts);
                    RequeueFront(nextItem);
                    InsertAndPublishSystem(conversationId, "排队发送失败", ex.Message);
                }
            }, CancellationToken.None);
            return true;
        }
    }


    private CancellationTokenSource StartRun(string id, bool forSwitch = false)
    {
        lock (QueueGate(id))
        {
            if ((!forSwitch && _reservations.ContainsKey(id)) || IsRunning(id))
                throw new InvalidOperationException("当前会话正在执行，请等待或停止后重试。");
            var cts = new CancellationTokenSource();
            _activeRuns[id] = new ActiveRun(cts, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            _bus.Publish(id, "room_status", new { running = true });
            return cts;
        }
    }

    private void EndRun(string id, CancellationTokenSource cts)
    {
        lock (QueueGate(id))
        {
            if (_activeRuns.TryGetValue(id, out var active) && active.Cancellation == cts)
            {
                _activeRuns.TryRemove(id, out _);
                active.Finished.TrySetResult();
                _bus.Publish(id, "room_status", new { running = false });
            }
            cts.Dispose();
        }
    }

    public bool IsRunning(string id) => _activeRuns.ContainsKey(id) || _delegation.IsChildRunning(id);

    public bool StopConversation(string conversationId)
    {
        lock (QueueGate(conversationId))
        {
            var waiting = _reservations.TryGetValue(conversationId, out var reservation);
            reservation?.Cancel();
            return StopActiveRun(conversationId) || waiting;
        }
    }

    private bool StopActiveRun(string conversationId)
    {
        _approvals.CancelAllForConversation(conversationId);
        if (_activeRuns.TryGetValue(conversationId, out var active))
        {
            try { active.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { return false; }
            return true;
        }
        return _delegation.CancelChild(conversationId);
    }

    private void ResetRoomState(string id)
    {
        ref var slot = ref _historyScans[(uint)id.GetHashCode() % _historyScans.Length];
        if (Volatile.Read(ref slot)?.Room == id) Volatile.Write(ref slot, null);
        if (_lastSearch?.Room == id) _lastSearch = null;
        _acpDriver.CloseConversationSessions(id);
    }

    internal async Task<bool?> DeleteHistoryAsync(string id, string? checkpointId)
    {
        Conversation room;
        List<CheckpointRecord> checkpoints;
        lock (QueueGate(id))
        {
            if (_db.GetConversation(id) is not { } current) return null;
            room = current;
            if (_reservations.ContainsKey(id)) throw new InvalidOperationException("请等待当前操作完成。");
            if (checkpointId != null)
            {
                var cp = _db.GetCheckpoint(checkpointId);
                if (cp?.ConversationId != id || !_db.DeleteCheckpoint(checkpointId, id)) return null;
                checkpoints = [cp];
            }
            else
            {
                if (IsRunning(id)) throw new InvalidOperationException("请先停止运行中的任务，再删除会话。");
                checkpoints = _db.GetCheckpoints(id);
                if (!_db.DeleteIdleConversation(id)) throw new InvalidOperationException("请先停止运行中的任务，再删除会话。");
                ResetRoomState(id);
            }
        }
        return await CleanupCheckpointsAsync(checkpoints, room.WorkspacePath);
    }

    private async Task<bool> CleanupCheckpointsAsync(List<CheckpointRecord> checkpoints, string workspace)
    {
        var complete = true;
        foreach (var cp in checkpoints)
        {
            if (cp.GitRef.Length == 0) continue;
            try { await _git.DeleteCheckpointRefAsync(cp, workspace); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException) { complete = false; }
        }
        return complete;
    }

    public void StopAll()
    {
        foreach (var convId in _activeRuns.Keys.Union(_reservations.Keys).ToArray())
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

        if (!req.RestoreFiles && !req.TruncateMessagesAfter)
            return (false, "请选择要恢复的工作区文件或对话记录。", null);
        if (req.RestoreFiles && string.IsNullOrWhiteSpace(cp.GitRef))
            return (false, "快照缺少文件记录。可仅恢复对话记录。", null);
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
        var latest = _db.LatestMessageId(conversationId);
        using var reservation = new CancellationTokenSource();
        lock (QueueGate(conversationId))
        {
            if (IsRunning(conversationId) || !_reservations.TryAdd(conversationId, reservation))
                return (false, "请在当前操作结束后恢复快照。", null);
        }

        var result = "已恢复快照。";
        var restored = false;
        try
        {
            var later = req.TruncateMessagesAfter ? _db.GetCheckpoints(conversationId, first: cp.MessageId + 1) : [];
            var note = $"已回退到快照 `{cp.Id}`（{(req.RestoreFiles ? "已还原工作区文件" : "仅回退对话记录")}）。";
            ChatMessage? sys = null;
            void Commit() => sys = _db.CommitHistoryChange(conversationId, latest, "Checkpoint 已恢复", note, cp, req.TruncateMessagesAfter);
            if (req.RestoreFiles)
            {
                var (ok, err) = await _git.RestoreCheckpointAsync(cp.WorkingDirectory, cp.GitRef, cp.HeadSha, Commit);
                if (!ok) return (false, err, null);
            }
            else Commit();

            restored = true;
            ResetRoomState(conversationId);
            _bus.Publish(conversationId, "message_completed", sys!);
            if (req.TruncateMessagesAfter)
            {
                PublishQueue(conversationId);
                _bus.Publish(conversationId, "history_restored", new { messageId = cp.MessageId });
            }

            if (!await CleanupCheckpointsAsync(later, conv.WorkspacePath))
                result = "已恢复快照，部分旧快照的 Git 引用未能清理。";
        }
        finally
        {
            lock (QueueGate(conversationId))
            {
                _reservations.TryRemove(conversationId, out _);
                if (restored && !reservation.IsCancellationRequested &&
                    _db.GetRunProgress(conversationId)?.Reason is null or "completed" or "done")
                    TryKickoffNextQueued(conversationId);
            }
        }
        return (true, result, GetDetail(conversationId));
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
            RequireStageApproval = source.RequireStageApproval,
            WorkspacePath = source.WorkspacePath,
            WorktreePath = wtPath,
            BranchName = branch,
            CreatedAt = now,
            UpdatedAt = now
        };
        try
        {
            lock (QueueGate(sourceConversationId))
            {
                if (IsRunning(sourceConversationId) || _reservations.ContainsKey(sourceConversationId))
                    throw new InvalidOperationException("请先停止源会话中正在执行的回复，再创建分叉。");
                _db.ForkConversation(source, forked, req.UpToMessageId);
            }
            return forked;
        }
        catch
        {
            if (wtPath.Length > 0) await _git.RemoveWorktreeAsync(source.WorkspacePath, wtPath);
            throw;
        }
    }

    public async Task<(bool Ok, string Message, ChatMessage? SystemMessage)> ExecuteSlashCommandAsync(
        string conversationId,
        string commandText)
    {
        var conv = _db.GetConversation(conversationId)
            ?? throw new InvalidOperationException("会话不存在。");

        var parts = (commandText ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return (false, "空命令。", null);

        var cmd = parts[0].ToLowerInvariant();
        const string busy = "请在本轮执行结束后更新上下文。";
        bool IsBusy() => IsRunning(conversationId) || _reservations.ContainsKey(conversationId);
        switch (cmd)
        {
            case "/clear":
            case "/compact":
            {
                if (IsBusy()) return (false, busy, null);
                var clear = cmd == "/clear";
                var latest = _db.LatestMessageId(conversationId);
                var content = clear ? "───── 已重置所有成员 CLI 会话记忆，上方历史仅作保留参考 ─────"
                    : BuildCompactDigest(conversationId, latest == long.MaxValue ? latest : latest + 1);
                lock (QueueGate(conversationId))
                {
                    if (IsBusy()) return (false, busy, null);
                    var title = clear ? MemoryBoundary.Clear : MemoryBoundary.Compact;
                    var sys = _db.CommitHistoryChange(conversationId, latest, title, content);
                    ResetRoomState(conversationId);
                    if (clear)
                    {
                        PublishQueue(conversationId);
                        _bus.Publish(conversationId, "run_progress", new { stages = Array.Empty<string>() });
                    }
                    _bus.Publish(conversationId, "message_completed", sys);
                    return (true, clear ? "已开启干净上下文。" : "已完成上下文压缩。", sys);
                }
            }
            case "/mode":
            {
                if (parts.Length != 2 || !GroupModes.IsValid(parts[1]))
                    return (false, "用法：/mode mention | broadcast | round-robin | moderator", null);
                var sys = ChatMessage.Notice(conversationId, "协作模式切换", $"群聊协作模式已切换为 `{parts[1]}`。");
                lock (QueueGate(conversationId))
                {
                    if (PatchConversation(conversationId, new(null, parts[1], null, null), sys) == null)
                        return (false, "会话不存在。", null);
                    _bus.Publish(conversationId, "message_completed", sys);
                }
                return (true, $"已切换模式为 {parts[1]}", sys);
            }
            case "/model":
            {
                var directed = parts.Length >= 2 && parts[1].StartsWith('@');
                if (parts.Length != (directed ? 3 : 2) || parts[^1].StartsWith('@'))
                    return (false, "用法：/model <模型名> 或 /model @handle <模型名>（填 default 恢复默认）", null);
                lock (QueueGate(conversationId))
                {
                    if (IsBusy()) return (false, busy, null);
                    var members = _db.GetMembers(conversationId);
                    if (members.Count == 0) return (false, "当前会话还没有成员。", null);
                    ConversationMember? target = null;
                    if (directed)
                    {
                        var handle = parts[1][1..];
                        var matches = members.FindAll(m => m.EffectiveHandle.Equals(handle, StringComparison.OrdinalIgnoreCase));
                        if (matches.Count == 0)
                            matches = members.FindAll(m => m.AgentHandle.Equals(handle, StringComparison.OrdinalIgnoreCase));
                        if (matches.Count == 0) return (false, $"当前群聊未找到成员 @{handle}", null);
                        if (matches.Count > 1) return (false, $"多位成员使用 @{handle}，请指定角色名。", null);
                        target = matches[0];
                    }
                    var model = parts[^1].ToLowerInvariant() is "default" or "clear" ? "" : parts[^1];
                    var sys = ModelNotice(target ?? members[0], directed, model);
                    _db.ChangeModel(target?.Id, model, directed ? 1 : members.Count, sys);
                    if (target != null) _acpDriver.CloseMemberSession(conversationId, target.Id, target.AgentId);
                    else _acpDriver.CloseConversationSessions(conversationId);
                    _bus.Publish(conversationId, "message_completed", sys);
                    PublishMembers(conversationId);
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
                .FirstOrDefault(a => a is { Enabled: true, Installed: true } && a.Driver != AgentDriverType.OpenAiCompatible);

        agent ??= _db.GetAgents().FirstOrDefault(a => a is { Enabled: true, Installed: true } && a.Driver != AgentDriverType.OpenAiCompatible);
        if (agent is not null && agent.Driver == AgentDriverType.OpenAiCompatible)
            throw new InvalidOperationException("模型提供方不能直接生成总结，请选择本地 CLI 智能体。");
        if (agent is null || !_drivers.TryGetValue(agent.Driver, out var driver))
            throw new InvalidOperationException("没有可用的本地智能体来生成总结。");

        var resolvedAgent = ModelProviderRouting.ResolveEffectiveAgent(agent, null, _db.GetAgent, out var sumProvErr, out _)
            ?? throw new InvalidOperationException(sumProvErr ?? "模型提供方配置异常。");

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
        var excerpts = _db.ReadHistorySnapshot(conversationId,
            history => SummaryExcerpts(history, long.MaxValue, null, 24).ToArray());
        foreach (var (sender, text) in excerpts)
        {
            var body = text.Length > 800 ? text[..800] + "..." : text;
            sb.AppendLine($"- **{sender}**: {body}");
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
            Agent: resolvedAgent,
            Prompt: sb.ToString(),
            WorkingDirectory: workDir,
            ProviderSessionId: null,
            CancellationToken: ct,
            PermissionPolicy: PermissionPolicies.Safe
        );

        var redaction = CredentialRedactor.For(resolvedAgent);
        var carry = new StringBuilder();
        await foreach (var rawEvent in driver.RunWithReasoningRetryAsync(runReq))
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

    private ChatMessage ModelNotice(ConversationMember member, bool directed, string model)
    {
        var room = member.ConversationId;
        if (_db.LatestMessageId(room) == 0)
        {
            var who = directed ? $"本会话中 `@{member.EffectiveHandle}` 的" : "当前会话所有成员";
            var change = model.Length == 0 ? "恢复为默认设置。" : $"切换为 `{model}`（仅影响当前会话）。";
            return ChatMessage.Notice(room, "会话模型切换", $"已将{who}模型{change}");
        }
        var text = directed
            ? ModelProviderRouting.ModelChangeText(ConversationKinds.Group, member, member.ModelOverride, model, _db.GetAgent)
            : (model.Length == 0 ? "当前会话所有成员的模型已恢复为各自默认设置。" : $"当前会话所有成员的模型已更改为 {model}。");
        return ChatMessage.Notice(room, "model_switch", text);
    }

    private void InsertAndPublishSystem(string conversationId, string title, string content, string color = "#818CF8")
    {
        var message = _db.InsertMessage(ChatMessage.Notice(conversationId, title, content, color));
        _bus.Publish(conversationId, "message_completed", message);
    }

    private List<AttachmentRef> SelectHandoffAttachments(Conversation source, List<string>? ids, long clearId)
    {
        if (ids is not { Count: > 0 }) return [];
        var pending = ids.ToHashSet(StringComparer.Ordinal);
        var selected = new List<AttachmentRef>();
        foreach (var payload in _db.UserAttachmentPayloads(source.Id, clearId))
        {
            foreach (var file in ReadHistoryItems<AttachmentRef>(payload))
                if (pending.Remove(file.Id)) selected.Add(file);
            if (pending.Count == 0) break;
        }
        if (pending.Count > 0) throw new InvalidOperationException("所选附件不在源会话中，请刷新后重试。");
        ValidateAndCollectAttachments(source, "", null, selected);
        return selected;
    }

    public async Task<Conversation> CreateHandoffAsync(string sourceConversationId, HandoffRequest req)
    {
        var source = _db.GetConversation(sourceConversationId)
            ?? throw new InvalidOperationException("源会话不存在。");
        var targetAgent = _db.GetAgent(req.TargetAgentId)
            ?? throw new InvalidOperationException("目标智能体不存在。");
        if (targetAgent.Driver == AgentDriverType.OpenAiCompatible)
            throw new InvalidOperationException("模型提供方不能作为接力目标智能体，请选择本地 CLI 智能体。");
        if (!targetAgent.Installed || !targetAgent.Enabled || !_drivers.ContainsKey(targetAgent.Driver))
            throw new InvalidOperationException("目标智能体不可用，请重新选择。");
        var clearId = req.ClearId ?? _db.LatestBoundaryId(source.Id, clearOnly: true);
        var attachments = SelectHandoffAttachments(source, req.AttachmentIds, clearId);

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
        try
        {
            var (root, _, _) = ValidateAndCollectAttachments(newConv, "", null, attachments);
            foreach (var file in attachments)
            {
                var path = Path.IsPathFullyQualified(file.LocalPath) ? file.LocalPath : WorkspacePath.ResolveChild(root, file.LocalPath);
                if (!File.Exists(path)) throw new InvalidOperationException($"目标工作区缺少附件 {file.FileName}，请重新选择。");
            }
            if (clearId != _db.LatestBoundaryId(source.Id, clearOnly: true))
                throw new InvalidOperationException("源会话已清空，请重新打开接力窗口。");
            _db.InsertConversation(newConv);
            _db.CopyRoomPermission(sourceConversationId, newId);
            await PopulateHandoffAsync(source, newConv, req, attachments);
            return newConv;
        }
        catch
        {
            if (!IsRunning(newId))
            {
                _db.DeleteConversation(newId);
                if (wtPath.Length > 0) await _git.RemoveWorktreeAsync(source.WorkspacePath, wtPath);
            }
            throw;
        }
    }

    private async Task PopulateHandoffAsync(Conversation source, Conversation newConv, HandoffRequest req, List<AttachmentRef> attachments)
    {
        var newId = newConv.Id;
        _db.UpsertMember(new ConversationMember
        {
            Id = $"mem_{Guid.NewGuid():N}"[..16],
            ConversationId = newId,
            AgentId = req.TargetAgentId,
            ModelOverride = req.Model?.Trim() ?? "",
            RolePrompt = $"你正在接手来自会话「{source.Title}」的上下文并继续执行。",
            SortOrder = 0
        });

        var digest = new StringBuilder();
        digest.AppendLine($"### 上下文交接（来自：{source.Title}）");
        if (req.Summary is not null)
        {
            digest.AppendLine(req.Summary);
        }
        else
        {
            digest.AppendLine("**历史对话摘要**：");
            var pins = _db.GetPins(source.Id);
            var history = _db.GetFreshContext(source.Id, 20, trace: false);
            RestoreCompactContext(history, null, 0);
            foreach (var m in history)
            {
                var body = ContentForContext(m);
                if (string.IsNullOrWhiteSpace(body)) continue;
                if (!pins.Contains(m.Id)) body = ClampMemoryText(body, 1000);
                digest.AppendLine($"- **[{m.SenderName}]**: {body}");
            }
        }

        _db.InsertMessage(new ChatMessage
        {
            ConversationId = newId,
            SenderType = "system",
            SenderName = "上下文交接",
            SenderColor = "#8B95A7",
            Content = digest.ToString().TrimEnd(),
            Status = MessageStatuses.Completed,
            CreatedAt = newConv.CreatedAt
        });

        if (!string.IsNullOrWhiteSpace(req.Instructions))
        {
            await HandleUserMessageAsync(newId, $"请基于以上交接上下文继续执行：\n{req.Instructions}", attachments: attachments);
        }
        else if (attachments.Count > 0)
            await PersistUserMessageWithCheckpointAsync(newConv, "交接附件", null, attachments);
    }

    public void ResumeRun(string id, long triggerId, string? mode = null, int extraHops = 3)
    {
        var conv = _db.GetConversation(id) ?? throw new InvalidOperationException("会话不存在。");
        var cts = StartRun(id);
        try
        {
            var plan = _db.GetRunProgress(id);
            if (plan == null || plan.TriggerId != triggerId || plan.Stages.Count == 0 || plan.Reason == "running")
                throw new InvalidOperationException("待执行步骤已变化，请刷新后重试。");
            var trigger = _db.GetRunTrigger(id, triggerId, plan.ParentId)
                ?? throw new InvalidOperationException("原始任务或上一步回复已失效，请从当前会话重新发起。");
            var members = _db.GetMembers(id);
            if (plan.Stages.SelectMany(s => s).Any(target => !members.Any(m => m.Id == target && m.AgentEnabled && m.AgentInstalled)))
                throw new InvalidOperationException("待执行成员不可用，请检查成员配置。");

            var normalizedMode = (mode ?? "continue").Trim().ToLowerInvariant();
            int? maxWavesOverride = null;
            string? extraDirective = null;
            if (normalizedMode == "add_hops")
            {
                if (conv.MaxAutoHops > 0)
                {
                    conv.MaxAutoHops = (int)Math.Min(int.MaxValue, (long)conv.MaxAutoHops + Math.Clamp(extraHops, 1, 20));
                    PatchConversation(id, new(null, null, conv.MaxAutoHops, null));
                }
                plan = plan with { StageGateApproved = plan.StageGateApproved || plan.Reason == "stage_approval", Detail = null };
            }
            else if (normalizedMode == "step")
            {
                maxWavesOverride = 1;
                plan = plan with { StageGateApproved = true, Detail = null };
            }
            else if (normalizedMode == "summarize")
            {
                var mod = members.FirstOrDefault(m => m.IsModerator && m.AgentEnabled && m.AgentInstalled)
                    ?? members.First(m => m.AgentEnabled && m.AgentInstalled);
                plan = plan with { Stages = [[mod.Id]], Sequential = false, StageGateApproved = true, Detail = null };
                maxWavesOverride = 1;
                extraDirective = "- 用户已选择跳过剩余接力步骤并由你直接汇总收口。请总结目前已完成工作、明确列出待处理/未验证事项，并在末尾写 <<<DONE>>>。";
            }
            else
            {
                plan = plan with { StageGateApproved = plan.StageGateApproved || plan.Reason == "stage_approval", Detail = null };
            }

            _ = Task.Run(() => RunConversationPipelineAsync(conv, trigger, cts, plan, maxWavesOverride, extraDirective));
        }
        catch { EndRun(id, cts); throw; }
    }

    private void SaveProgress(string id, RunProgress progress)
    {
        _db.SaveRunProgress(id, progress);
        _bus.Publish(id, "run_progress", progress);
    }

    private async Task RunConversationPipelineAsync(Conversation conv, ChatMessage triggerMsg, CancellationTokenSource cts, RunProgress? resume = null, int? maxWavesOverride = null, string? extraDirective = null)
    {
        var completedNormally = false;
        try
        {
            var members = _db.GetMembers(conv.Id);
            if (members.Count == 0)
            {
                InsertAndPublishSystem(conv.Id, "系统提示", "当前会话还没有成员，请在右侧「成员」面板中添加至少一个智能体。");
                return;
            }

            completedNormally = await RunWavesAsync(conv, members, triggerMsg, cts.Token, resume, maxWavesOverride, extraDirective);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { InsertAndPublishSystem(conv.Id, "任务中断", ex.Message); }
        finally
        {
            if (FinishTurn(conv.Id, cts, completedNormally) && _notifyAsync is not null)
            {
                _ = _notifyAsync("ChorusCode · 协同执行完成", $"群聊「{conv.Title}」已完成本轮回复。", conv.Id);
            }
        }
    }

    private void RefreshConversationRelaySettings(Conversation conv)
    {
        if (_db.GetConversation(conv.Id) is { } current)
        {
            conv.MaxAutoHops = current.MaxAutoHops;
            conv.RequireStageApproval = current.RequireStageApproval;
        }
    }

    private delegate void StageCommit(string memberId, long messageId, string text, Action<RunProgress> persist);

    private static StageCommit TrackStage(Conversation conv,
        List<ConversationMember> members, RunProgress start, bool returnToModerator)
    {
        var current = start.Stages[0];
        var finished = new Dictionary<string, (long MessageId, FollowUpDispatchPlan Plan)>();
        var moderated = conv.Kind == ConversationKinds.Group && conv.GroupMode == GroupModes.Moderator && members.Count > 1;
        var moderator = members.FirstOrDefault(m => m.IsModerator) ?? members[0];
        var membersById = members.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);

        int StageOfIds(IEnumerable<string> ids, bool takeMax)
        {
            var nonModStages = ids
                .Select(id => membersById.GetValueOrDefault(id))
                .Where(m => m is not null)
                .Select(m => GroupChatRouter.ResolveMemberStage(m!))
                .Where(s => s > 0)
                .ToList();
            if (nonModStages.Count == 0) return 0;
            return takeMax ? nonModStages.Max() : nonModStages.Min();
        }

        // Only committed replies can advance a parallel stage. Parsing happens outside both locks.
        return (id, messageId, text, persist) =>
        {
            var plan = GroupChatRouter.ResolveFollowUpPlan(conv, members, id, text, 0);
            lock (finished)
            {
                finished[id] = (messageId, plan);
                try { persist(NextProgress()); }
                catch { finished.Remove(id); throw; }
            }
        };

        RunProgress NextProgress()
        {
            var remaining = current.Where(member => !finished.ContainsKey(member)).ToList();
            var completed = current.Where(finished.ContainsKey).ToList();
            var currentHasModerator = current.Contains(moderator.Id, StringComparer.OrdinalIgnoreCase);
            var moderatorParticipated = currentHasModerator || start.Replied.Contains(moderator.Id, StringComparer.OrdinalIgnoreCase);
            var rawExplicitlyDone = completed.Any(member => finished[member].Plan.ExplicitlyDone);
            var explicitlyDone = rawExplicitlyDone && (!moderated || currentHasModerator || !moderatorParticipated);
            var next = completed.SelectMany(member => finished[member].Plan.Stages)
                .Select(stage => stage.Select(m => m.Id).Distinct().ToList()).ToList();
            if (!moderated && next.Count > 1 && next.All(stage => stage.Count == 1) && completed.Count > 1)
                next = [next.SelectMany(stage => stage).Distinct().ToList()];
            var pendingModeratorSummary = start.PendingModeratorSummary && !currentHasModerator;
            if (remaining.Count == 0 && !explicitlyDone && next.Count == 0 && start.Stages.Count == 1 &&
                moderated && returnToModerator && moderatorParticipated && !currentHasModerator)
            {
                next.Add([moderator.Id]);
                pendingModeratorSummary = true;
            }
            if (!explicitlyDone || next.Count > 0) next.AddRange(start.Stages.Skip(1));
            if (remaining.Count > 0) next.Insert(0, remaining);

            var reworkCount = start.ReworkCount;
            var lastWorkStage = start.LastWorkStage;
            if (remaining.Count == 0)
            {
                var currentWorkStage = StageOfIds(current, takeMax: true);
                var priorWorkStage = currentWorkStage > 0 ? currentWorkStage : start.LastWorkStage;
                var nextWorkStage = next.Count > 0 ? StageOfIds(next[0], takeMax: false) : 0;
                var isStageRegression = priorWorkStage > 0 && nextWorkStage > 0 && nextWorkStage < priorWorkStage;
                var isSameStagePingPong = currentWorkStage > 0 && nextWorkStage == currentWorkStage &&
                    next.Count > 0 && next[0].Any(targetId => start.Replied.Contains(targetId, StringComparer.OrdinalIgnoreCase));
                if (isStageRegression || isSameStagePingPong)
                    reworkCount++;
                if (currentWorkStage > 0)
                    lastWorkStage = currentWorkStage;
            }

            return start with
            {
                Stages = next,
                Reason = explicitlyDone && next.Count == 0 ? "done" : "running",
                Replied = start.Replied.Union(completed).ToList(),
                ParentId = remaining.Count == 0 || start.Sequential ? finished[completed[^1]].MessageId : start.ParentId,
                Sequential = remaining.Count > 0 && start.Sequential,
                Hop = start.Hop + (remaining.Count == 0 ? 1 : 0),
                ReworkCount = reworkCount,
                LastWorkStage = lastWorkStage,
                PendingModeratorSummary = pendingModeratorSummary
            };
        }
    }

    private async Task<bool> RunWavesAsync(
        Conversation conv,
        List<ConversationMember> members,
        ChatMessage triggerMsg,
        CancellationToken ct,
        RunProgress? resume,
        int? maxWavesOverride = null,
        string? extraDirective = null)
    {
        var moderated = conv.GroupMode == GroupModes.Moderator && conv.Kind == ConversationKinds.Group && members.Count > 1;
        var moderator = members.FirstOrDefault(m => m.IsModerator) ?? members[0];
        var decision = GroupChatRouter.ResolveInitialTargets(conv, members, triggerMsg.Content);
        var progress = resume ?? new RunProgress(triggerMsg.Id, triggerMsg.Id, 0, "running", [],
            [moderated ? [moderator.Id] : decision.Targets.Select(m => m.Id).ToList()], !moderated && decision.Sequential);
        var initialHop = progress.Hop;
        var initialRework = progress.ReworkCount;
        var wavesExecuted = 0;
        var membersById = members.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);

        while (progress.Stages.Count > 0)
        {
            if (progress.Stages[0].Count == 0)
            {
                SaveProgress(conv.Id, progress with { Stages = [], Reason = "failed" });
                InsertAndPublishSystem(conv.Id, "无法派发", "当前会话没有已启用的成员，请检查成员设置。");
                return false;
            }
            if (maxWavesOverride is > 0 && wavesExecuted >= maxWavesOverride.Value)
            {
                SaveProgress(conv.Id, progress with { Reason = "limit", Detail = "已完成单步放行，剩余步骤暂停等待确认。" });
                return false;
            }
            RefreshConversationRelaySettings(conv);
            var isModeratorFinalSummary = moderated && progress.PendingModeratorSummary &&
                progress.Stages[0].Count == 1 &&
                progress.Stages[0][0].Equals(moderator.Id, StringComparison.OrdinalIgnoreCase) &&
                AutoHopLimits.Allows(conv.MaxAutoHops, progress.Hop - initialHop - 1);
            if (!AutoHopLimits.Allows(conv.MaxAutoHops, progress.Hop - initialHop) && !isModeratorFinalSummary)
            {
                SaveProgress(conv.Id, progress with { Reason = "limit", Detail = null });
                return false;
            }
            var maxRework = _db.GetAppSettings().MaxReworkLoops;
            if (maxRework > 0 && progress.ReworkCount - initialRework > maxRework)
            {
                SaveProgress(conv.Id, progress with
                {
                    Reason = "rework_limit",
                    Detail = $"检测到连续返工打回已超上限（{maxRework} 次），建议人工确认后再继续。"
                });
                return false;
            }

            var current = progress.Stages[0];
            if (conv.Kind == ConversationKinds.Group && conv.RequireStageApproval && !progress.StageGateApproved && progress.Replied.Count > 0)
            {
                var nextNonModStage = current
                    .Select(id => membersById.GetValueOrDefault(id))
                    .Where(m => m is not null)
                    .Select(m => GroupChatRouter.ResolveMemberStage(m!))
                    .Where(s => s > 0)
                    .DefaultIfEmpty(0)
                    .Min();
                if (nextNonModStage == 2)
                {
                    SaveProgress(conv.Id, progress with
                    {
                        Reason = "stage_approval",
                        Detail = "前置规划/设计阶段已完成，等待你确认后再进入开发实现阶段。"
                    });
                    return false;
                }
            }

            progress = progress with { Reason = "running", Detail = null };
            SaveProgress(conv.Id, progress);
            var advance = TrackStage(conv, members, progress, returnToModerator: moderated);
            var parent = progress.ParentId;
            var results = new List<(string MemberId, ChatMessage? Reply)>();
            var activeProgressSnapshot = progress;
            var waveDirective = wavesExecuted == 0 && !string.IsNullOrWhiteSpace(extraDirective)
                ? extraDirective
                : (activeProgressSnapshot.PendingModeratorSummary && current.Contains(moderator.Id, StringComparer.OrdinalIgnoreCase)
                    ? "- 各阶段成员已完成本轮执行与审查验证。请你作为主持人向用户做清晰简洁的最终总结交付（概括主要改动、审查/验证结论与任何注意事项），并在回复末尾写 `<<<DONE>>>` 结束本轮协作。"
                    : null);

            async Task<(string MemberId, ChatMessage? Reply)> Turn(string id, long parentId)
            {
                var member = _db.GetMember(id) ?? throw new InvalidOperationException("待执行成员已移除。");
                if (resume != null && member.LastSeenMessageId >= parentId) member.LastSeenMessageId = parentId - 1;
                var msg = await RunMemberTurnAsync(conv, members, member, activeProgressSnapshot.Hop, parentId, ct, advance: advance,
                    progressSnapshot: activeProgressSnapshot, extraSystemDirective: waveDirective);
                return (id, msg);
            }
            if (progress.Sequential)
            {
                foreach (var memberId in current)
                {
                    if (ct.IsCancellationRequested) break;
                    var turnRes = await Turn(memberId, parent);
                    results.Add(turnRes);
                    if (turnRes.Reply?.Status != MessageStatuses.Completed) break;
                    parent = turnRes.Reply.Id;
                }
            }
            else if (!ct.IsCancellationRequested)
                results.AddRange(await Task.WhenAll(current.Select(id => Turn(id, parent))));

            wavesExecuted++;

            foreach (var (memberId, reply) in results)
            {
                if (reply?.Status != MessageStatuses.Completed) continue;
                if (!ct.IsCancellationRequested) await TriggerDelegationsFromReplyAsync(conv, reply.SenderAgentId, reply.Content, ct);
                var inspectPlan = GroupChatRouter.ResolveFollowUpPlan(conv, members, memberId, reply.Content, 0);
                if (inspectPlan.FuzzyRecoveredNotes is { Count: > 0 } fuzzyNotes)
                {
                    InsertAndPublishSystem(conv.Id, "自动纠偏", $"已将未匹配点名自动映射到当前团队成员：{string.Join("；", fuzzyNotes)}");
                }
                if (inspectPlan.UsedStructuredDirective && inspectPlan.Stages.Count == 0 && inspectPlan.UnresolvedTokens is { Count: > 0 } unknownTokens)
                {
                    var availableHandles = string.Join("、", members
                        .Where(m => m.AgentEnabled && !m.Id.Equals(memberId, StringComparison.OrdinalIgnoreCase))
                        .Select(m => $"`@{m.EffectiveHandle}`"));
                    var hint = string.IsNullOrEmpty(availableHandles) ? "" : $" 当前可用成员：{availableHandles}";
                    InsertAndPublishSystem(conv.Id, "调度提醒", $"点名 {string.Join("、", unknownTokens.Select(t => $"`@{t}`"))} 未匹配到当前团队成员。{hint}");
                }
            }
            progress = _db.GetRunProgress(conv.Id) ?? throw new InvalidOperationException("执行计划已清除。");
            if (ct.IsCancellationRequested || results.Count != current.Count || results.Any(r => r.Reply?.Status != MessageStatuses.Completed))
            {
                SaveProgress(conv.Id, progress with { Reason = ct.IsCancellationRequested ? "cancelled" : "failed" });
                return false;
            }
            if (TryDequeueNext(conv.Id, out var queuedItem) && queuedItem is not null)
            {
                ChatMessage injected;
                try
                {
                    ValidateRecipient(conv.Id, queuedItem.RecipientMemberId);
                    injected = await PersistUserMessageWithCheckpointAsync(conv, queuedItem.Content, queuedItem.FilePaths, queuedItem.Attachments, queuedItem.Id);
                }
                catch { RequeueFront(queuedItem); throw; }
                members = _db.GetMembers(conv.Id);
                var targets = GroupChatRouter.ResolveInitialTargets(conv, members, injected.Content);
                var mentions = GroupChatRouter.ExtractMentions(injected.Content, members);
                var ids = moderated ? (mentions.Targets.Count > 0 ? mentions.Targets : [moderator]) : targets.Targets;
                resume = queuedItem.RecipientMemberId is { } target ? new RunProgress(injected.Id, injected.Id, 0, "running", [], [[target]]) : null;
                progress = resume ?? new RunProgress(injected.Id, injected.Id, 0, "running", [], [ids.Select(m => m.Id).ToList()], !moderated && targets.Sequential);
                initialHop = 0;
                continue;
            }
        }
        SaveProgress(conv.Id, progress with { Reason = progress.Reason == "done" ? "done" : "completed" });
        return true;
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
                var err = ChatMessage.Notice(conv.Id, "委派失败", $"无法委派任务给 `@{d.AgentHandle}`：{ex.Message}", "#EF4444");
                err.Status = MessageStatuses.Error;
                _bus.Publish(conv.Id, "message_completed", _db.InsertMessage(err));
            }
        }
    }

    private sealed record MemberAttempt(ChatMessage Reply, bool CanReplay, int? FreshPromptLength, string Diagnostic);

    private async Task<MemberAttempt?> RunMemberAttemptAsync(
        Conversation conv,
        IReadOnlyList<ConversationMember> allMembers,
        ConversationMember member,
        int hopDepth,
        long parentMessageId,
        CancellationToken ct,
        bool temporaryProvider,
        StageCommit? advance,
        RunProgress? progressSnapshot,
        string? extraSystemDirective,
        string? temporarySummary,
        MemberAttempt? compactAfter, bool rebuildSession)
    {
        var agent = _db.GetAgent(member.AgentId);
        var reply = new ChatMessage
        {
            ConversationId = conv.Id,
            SenderMemberId = member.Id,
            SenderType = "agent",
            SenderAgentId = member.AgentId,
            SenderName = member.AgentName,
            SenderColor = member.AgentColor,
            HopDepth = hopDepth,
            ParentMessageId = parentMessageId
        };

        MemberAttempt? Unavailable(string reason)
        {
            reply.Content = reason;
            reply.Status = MessageStatuses.Error;
            reply.CreatedAt = DateTimeOffset.UtcNow.ToString("O");
            _bus.Publish(conv.Id, "message_completed", _db.InsertMessage(reply));
            return null;
        }

        if (agent?.Driver == AgentDriverType.OpenAiCompatible)
            return Unavailable($"[不可用] 「{agent.Name}」是模型提供方，不能直接作为执行智能体；请将该角色切换为本地 CLI 智能体（如 Codex CLI、Claude Code、DeepSeek Harness 等），并在模型列表中选用此提供方的模型。");
        if (agent is null || !agent.Enabled || !agent.Installed || !_drivers.TryGetValue(agent.Driver, out var driver))
            return Unavailable($"[不可用] {member.AgentName} 未安装、未启用或无对应驱动。");

        var pending = temporaryProvider ? null : _db.GetPendingTransfer(member.Id);
        var transfer = pending != null || temporaryProvider || rebuildSession;
        var hasSession = !string.IsNullOrWhiteSpace(member.ProviderSessionId);
        const int historyLimit = 32;
        List<ChatMessage> deltaMessages = [];
        if (!transfer)
        {
            deltaMessages = hasSession
                ? _db.ReadHistory(conv.Id, member.LastSeenMessageId, latest: historyLimit).Reverse().ToList()
                : _db.GetFreshContext(conv.Id, historyLimit, trace: false);
            if (deltaMessages.Count == 0 || deltaMessages[^1].Id <= member.LastSeenMessageId) return null;
        }
        var highestSeenBeforeTurn = transfer ? _db.LatestMessageId(conv.Id) : deltaMessages[^1].Id;
        if (highestSeenBeforeTurn == 0) return null;
        var workDir = ExecutionDirectory(conv, member);
        var appSettings = _db.GetEffectiveSettings(conv.Id);
        var reworkCount = progressSnapshot?.ReworkCount ?? 0;
        string prompt;
        string? freshPrompt = null;
        if (transfer)
        {
            (prompt, deltaMessages) = await BuildSwitchPromptAsync(conv, allMembers, member, parentMessageId,
                highestSeenBeforeTurn, temporarySummary ?? pending?.Summary, compactAfter != null, appSettings, hopDepth, reworkCount, extraSystemDirective);
            // A native session can shed its own history. A fresh request must actually shrink.
            if (compactAfter?.FreshPromptLength is int previousLength && prompt.Length >= previousLength)
                return compactAfter;
            freshPrompt = prompt;
            ct.ThrowIfCancellationRequested();
        }
        else
        {
            var triggerId = progressSnapshot?.TriggerId ?? parentMessageId;
            string Render(List<ChatMessage> messages, bool fresh)
            {
                if (fresh) RestoreCompactContext(messages, progressSnapshot, parentMessageId);
                // Long group relays can push the active instruction outside the recent window.
                if ((fresh || triggerId > member.LastSeenMessageId) && messages.Count >= historyLimit &&
                    messages.All(m => m.Id != triggerId) && !messages.Any(m => IsMemoryBoundary(m) && m.Id > triggerId) &&
                    _db.GetRunTrigger(conv.Id, triggerId, parentMessageId) is { } task)
                {
                    messages.Insert(messages.FindLastIndex(m => m.Id < triggerId) + 1, task);
                }
                var rules = fresh && appSettings.AutoInjectProjectRules ? _workspaceTools.LoadProjectRules(workDir, true).CombinedPrompt : "";
                var pins = messages.Count > 1 ? _db.GetPins(conv.Id) : null;
                // A relative file can have different contents in each member's worktree.
                Dictionary<long, string>? extensions = null;
                if (messages.Find(m => m.Id == triggerId && m.SenderType == "user") is { } source &&
                    (source.AttachmentsJson != "[]" || FileTagRegex().IsMatch(source.Content)) &&
                    _activeRuns.TryGetValue(conv.Id, out var run))
                {
                    var text = run.Attachments.GetOrAdd((triggerId, workDir), _ => RestoreTaskAttachments(workDir, source));
                    if (text.Length != 0) extensions = new() { [triggerId] = text };
                }
                return BuildMemberPrompt(conv, allMembers, member, messages, extensions, rules, freshSession: fresh,
                    currentHop: hopDepth, maxAutoHops: conv.MaxAutoHops, reworkCount: reworkCount,
                    maxReworkLoops: appSettings.MaxReworkLoops, extraSystemDirective: extraSystemDirective,
                    pinnedIds: pins, activeUserId: triggerId);
            }

            prompt = Render(deltaMessages, fresh: !hasSession);
            if (!hasSession && member.LastSeenMessageId > 0) freshPrompt = prompt;
            else if (hasSession && agent.Driver is AgentDriverType.Acp or AgentDriverType.Claude)
                freshPrompt = Render(_db.GetFreshContext(conv.Id, historyLimit, trace: false), fresh: true);
        }
        var effectiveAgent = ModelProviderRouting.ResolveEffectiveAgent(agent, member.ModelOverride, _db.GetAgent, out var providerError, out var modelUsed);
        reply.SenderAgentId = agent.Id;
        reply.SenderName = string.IsNullOrWhiteSpace(member.DisplayName) ? agent.Name : $"{member.DisplayName} ({agent.Name})";
        reply.SenderColor = agent.Color;
        if (effectiveAgent is null || !string.IsNullOrEmpty(providerError))
            return Unavailable($"[模型提供方配置异常] {providerError}");

        var effectiveEffort = ReasoningEffortResolver.ResolveEffectiveRequestedEffort(
            appSettings, effectiveAgent, member.ReasoningEffortOverride);
        reply.Status = MessageStatuses.Streaming;
        reply.CreatedAt = DateTimeOffset.UtcNow.ToString("O");
        reply.ModelUsed = modelUsed;
        reply.ModelRoute = TranslationModelRoute(effectiveAgent, effectiveEffort);
        var placeholder = _db.InsertMessage(reply);
        _bus.Publish(conv.Id, "message_started", placeholder);

        var runtimeId = temporaryProvider ? $"retry_{placeholder.Id}" : member.Id;
        string? errText;
        var sw = Stopwatch.StartNew();

        var policy = appSettings.PermissionPolicy;
        var redaction = CredentialRedactor.For(effectiveAgent);
        var trace = new MessageTrace(_bus, conv.Id, redaction);
        var trustedImages = ExtractTrustedUserImages(deltaMessages);
        var runReq = new AgentRunRequest(
            ConversationId: conv.Id,
            Agent: effectiveAgent,
            Prompt: prompt,
            WorkingDirectory: workDir,
            ProviderSessionId: string.IsNullOrWhiteSpace(member.ProviderSessionId) ? null : member.ProviderSessionId,
            CancellationToken: ct,
            PermissionPolicy: policy,
            MemberId: runtimeId,
            FreshSessionPrompt: freshPrompt,
            ReasoningEffort: effectiveEffort,
            Attachments: trustedImages
        );

        try
        {
            errText = await trace.CollectAsync(placeholder.Id, driver, runReq, sw,
                temporaryProvider ? null : session => _db.UpdateMemberRuntime(member.Id, providerSessionId: session),
                () => _reservations.ContainsKey(conv.Id));
        }
        catch (OperationCanceledException)
        {
            errText = "已取消执行。";
        }
        catch (Exception ex)
        {
            errText = redaction.Redact(ex.Message);
        }

        var finalContent = trace.Content;
        var status = ct.IsCancellationRequested ? MessageStatuses.Cancelled
            : errText is not null ? MessageStatuses.Error
            : MessageStatuses.Completed;

        // Claude can stream its API diagnostic as assistant text before reporting the same terminal error.
        if (effectiveAgent.Driver == AgentDriverType.Claude && errText != null && status == MessageStatuses.Error)
            finalContent = StripDiagnosticEcho(finalContent, errText);
        var canReplay = string.IsNullOrWhiteSpace(finalContent) && trace.Tools.Count == 0;
        if (errText is not null && status == MessageStatuses.Error)
            finalContent = (finalContent.Length > 0 ? finalContent + "\n\n" : "") + $"[错误] {errText}";
        else if (errText is not null && string.IsNullOrWhiteSpace(finalContent)) finalContent = $"[错误] {errText}";

        var toolsJson = JsonSerializer.Serialize(trace.Tools, JsonOpts);
        var thinking = trace.Thinking;
        void Persist(RunProgress? progress) => _db.UpdateMessage(placeholder.Id, finalContent, thinking, toolsJson,
            status, sw.ElapsedMilliseconds, trace.InputTokens, trace.OutputTokens, trace.CostUsd,
            progress == null ? null : () => progress, trace.SerializeBlocks(finalContent, JsonOpts));

        try
        {
            if (status == MessageStatuses.Completed && advance != null)
                advance(member.Id, placeholder.Id, finalContent, Persist);
            else Persist(null);
        }
        catch (Exception ex) when (status == MessageStatuses.Completed && advance != null &&
            ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            // The message and progress transaction rolled back. Preserve the output without replaying work.
            status = MessageStatuses.Error;
            errText = "保存执行进度失败，已保留本次输出。";
            finalContent += $"\n\n[错误] {errText}";
            Persist(null);
            var partial = _db.GetMessage(placeholder.Id)!;
            _bus.Publish(conv.Id, "message_completed", partial);
            _db.RecordUsage(partial, agent, trace.FirstTokenMs, trace.Estimated, trace.CostKnown, errText);
            throw;
        }
        finally
        {
            if (temporaryProvider) _acpDriver.CloseMemberSession(conv.Id, runtimeId, agent.Id);
        }
        var finalMsg = _db.GetMessage(placeholder.Id)!;
        try
        {
            _db.RecordUsage(finalMsg, agent, trace.FirstTokenMs, trace.Estimated, trace.CostKnown, errText);
            if (!temporaryProvider) _db.UpdateMemberRuntime(member.Id, lastSeenMessageId: Math.Max(highestSeenBeforeTurn, placeholder.Id));
            if (pending != null && status == MessageStatuses.Completed) _db.CompleteTransfer(member.Id);
            _db.TouchConversation(conv.Id);
        }
        finally
        {
            // End the live trace even when a later bookkeeping write fails.
            _bus.Publish(conv.Id, "message_completed", finalMsg);
        }
        return new MemberAttempt(finalMsg, canReplay, hasSession ? null : prompt.Length, errText ?? "");
    }

    public static string BuildMemberPrompt(
        Conversation conv,
        IReadOnlyList<ConversationMember> members,
        ConversationMember self,
        IReadOnlyList<ChatMessage> deltaMessages,
        IReadOnlyDictionary<long, string>? promptExtensions = null,
        string? sharedRulesPrompt = null, bool freshSession = false,
        int currentHop = 0, int maxAutoHops = 0, int reworkCount = 0, int maxReworkLoops = 0, string? extraSystemDirective = null,
        IReadOnlySet<long>? pinnedIds = null, long? activeUserId = null)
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
                var teammateList = members
                    .Where(m => !m.Id.Equals(self.Id, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var teammates = teammateList.Select(m =>
                {
                    var stageLabel = TeamRoleCatalog.StageLabelFor(GroupChatRouter.ResolveMemberStage(m));
                    var desc = string.IsNullOrWhiteSpace(m.RolePrompt) ? "" : $": {m.RolePrompt}";
                    return $"@{m.EffectiveHandle} ({m.EffectiveName} · {stageLabel}{desc})";
                });
                sb.AppendLine($"群聊成员：{string.Join("，", teammates)}");
                sb.AppendLine($"当前协作模式：{conv.GroupMode}");

                var earlyTarget = teammateList.FirstOrDefault(m => GroupChatRouter.ResolveMemberStage(m) == 2)
                    ?? teammateList.FirstOrDefault(m => GroupChatRouter.ResolveMemberStage(m) == 1)
                    ?? teammateList.FirstOrDefault();
                var verifyTarget = teammateList.FirstOrDefault(m => GroupChatRouter.ResolveMemberStage(m) == 3 && !ReferenceEquals(m, earlyTarget))
                    ?? teammateList.FirstOrDefault(m => !ReferenceEquals(m, earlyTarget));

                var nextHandle = earlyTarget is not null ? $"@{earlyTarget.EffectiveHandle}" : "@handle";
                var sameStagePeers = earlyTarget is null
                    ? []
                    : teammateList.Where(m => GroupChatRouter.ResolveMemberStage(m) == GroupChatRouter.ResolveMemberStage(earlyTarget)).Take(2).ToList();
                var parallelExample = sameStagePeers.Count >= 2
                    ? string.Join(", ", sameStagePeers.Select(m => $"@{m.EffectiveHandle}"))
                    : (earlyTarget is not null && verifyTarget is not null
                        ? $"@{earlyTarget.EffectiveHandle}, @{verifyTarget.EffectiveHandle}"
                        : "@h1, @h2");
                var pipelineExample = earlyTarget is not null && verifyTarget is not null
                    ? $"@{earlyTarget.EffectiveHandle} -> @{verifyTarget.EffectiveHandle}"
                    : "@h1 -> @h2";
                var prematureReviewHint = earlyTarget is not null && verifyTarget is not null &&
                    GroupChatRouter.ResolveMemberStage(earlyTarget) < 3 && GroupChatRouter.ResolveMemberStage(verifyTarget) == 3
                    ? $"，不要在实现完成前同时点名 @{verifyTarget.EffectiveHandle}，避免未实现就被提前审查/验收"
                    : "";

                sb.AppendLine("调度协议（重要）：");
                if (self.IsModerator && teammateList.Count > 0)
                {
                    var stageFlow = teammateList
                        .GroupBy(GroupChatRouter.ResolveMemberStage)
                        .OrderBy(g => g.Key)
                        .Select(g => $"{TeamRoleCatalog.StageLabelFor(g.Key)}({string.Join(", ", g.Select(x => $"@{x.EffectiveHandle}"))})");
                    sb.AppendLine($"- 当前可调度阶段：{string.Join(" → ", stageFlow)}");
                }
                sb.AppendLine($"- 若需交由下一位成员执行，请在正文中用角色名/反引号提及他人，仅在回复末尾单独写 `<<<NEXT: @handle>>>`（例如先写 `<<<NEXT: {nextHandle}>>>`{prematureReviewHint}）。");
                sb.AppendLine($"- 若确需多个同类角色并行，用 `<<<PARALLEL: {parallelExample}>>>`；若需严格按顺序接力（如先开发后验证），用 `<<<PIPELINE: {pipelineExample}>>>`。");
                if (conv.GroupMode == GroupModes.Moderator && !self.IsModerator)
                {
                    var modHandle = (members.FirstOrDefault(m => m.IsModerator) ?? members[0]).EffectiveHandle;
                    sb.AppendLine($"- 主持人调度模式下仅由主持人统一汇总收口；当你完成本阶段职责且无需转交其他成员时，请在末尾写 `<<<NEXT: @{modHandle}>>>` 向主持人汇报（请勿直接写 `<<<DONE>>>`）。");
                }
                else
                {
                    sb.AppendLine("- 若任务已最终收口无需继续接力，请在末尾写 `<<<DONE>>>` 或不要点名任何人。");
                }
                sb.AppendLine("- 若需派发独立后台子任务（可带独立 git worktree），可输出：`<<<DELEGATE agent=\"handle\" title=\"任务标题\" worktree=\"false\">>>任务详情<<<END_DELEGATE>>>`。");
                if (maxAutoHops > 0)
                {
                    var remainingHops = Math.Max(0, maxAutoHops - currentHop);
                    sb.AppendLine($"- 当前自动接力进度：第 {currentHop} / {maxAutoHops} 轮（剩余 {remainingHops} 轮自动接力）。");
                    if (remainingHops <= 1)
                    {
                        sb.AppendLine("- ⚠ 已接近本轮自动接力上限：若无阻塞性缺陷，请直接汇总成果并在末尾写 `<<<DONE>>>`（或交由主持收口）；若确有未完成事项，请简洁列出供用户确认的下一步。");
                    }
                }
                else if (currentHop > 0)
                {
                    sb.AppendLine($"- 当前自动接力进度：第 {currentHop} 轮（接力无限制）。");
                }
                if (maxReworkLoops > 0 && reworkCount > 0)
                {
                    sb.AppendLine($"- 当前已发生 {reworkCount} / {maxReworkLoops} 次返工打回，请聚焦核心阻塞问题，避免反复拉锯。");
                }
                if (!string.IsNullOrWhiteSpace(extraSystemDirective))
                {
                    sb.AppendLine(extraSystemDirective);
                }
            }
            sb.AppendLine();
        }

        sb.AppendLine("[最新消息记录]");
        var selfSenderName = string.IsNullOrWhiteSpace(self.DisplayName)
            ? self.AgentName
            : $"{self.DisplayName} ({self.AgentName})";
        var activeUser = deltaMessages.LastOrDefault(m => m.SenderType == "user" && (activeUserId == null || m.Id == activeUserId));
        // Spend the history allowance on the latest reply, pinned decisions and then recent messages.
        // Keep the current instruction intact and restore chronological order after selection.
        var historyLeft = 12000;
        var lines = new string?[deltaMessages.Count];
        var order = Enumerable.Range(0, deltaMessages.Count).Reverse()
            .OrderByDescending(i => i == deltaMessages.Count - 1 || pinnedIds?.Contains(deltaMessages[i].Id) == true || IsMemoryBoundary(deltaMessages[i]));
        foreach (var index in order)
        {
            var m = deltaMessages[index];
            if (m.SenderType == "system" && m.SenderName == "model_switch")
                continue;
            var current = ReferenceEquals(m, activeUser);
            if (!current && historyLeft < 64) continue;
            var isSelfMsg = m.SenderType == "agent" &&
                (m.SenderName == selfSenderName || (string.IsNullOrWhiteSpace(self.DisplayName) && m.SenderAgentId == self.AgentId));
            var tag = m.SenderType switch
            {
                "user" => "用户",
                "system" => $"系统:{m.SenderName}",
                _ => isSelfMsg ? $"{m.SenderName}(你)" : m.SenderName
            };
            var cancelledTag = m.Status == MessageStatuses.Cancelled ? " [此轮在中途被用户停止]" : "";
            var prefix = $"[{tag}{cancelledTag}]: ";
            if (current)
            {
                var line = prefix + m.Content;
                if (promptExtensions != null && promptExtensions.TryGetValue(m.Id, out var ext) && !string.IsNullOrEmpty(ext))
                    line += Environment.NewLine + ext;
                lines[index] = line;
                continue;
            }

            var suffix = m.SenderType == "user" ? MemoryAttachmentSuffix(m, NormalMemoryBudget, 4) : "";
            if (freshSession && m.SenderType == "agent" && !string.IsNullOrWhiteSpace(m.ToolCallsJson))
            {
                var summaryLine = SummarizeToolCallsForContext(m.ToolCallsJson);
                if (!string.IsNullOrEmpty(summaryLine))
                    suffix = Environment.NewLine + ClampMemoryText(summaryLine, 300);
            }
            var available = historyLeft - 2 * Environment.NewLine.Length - prefix.Length - suffix.Length;
            if (available < 24) continue;
            var body = ContentForContext(m);
            if (body.Length == 0 && suffix.Length == 0) continue;
            var excerpt = ClampMemoryText(body, Math.Min(available, 6000));
            lines[index] = prefix + excerpt + suffix;
            historyLeft -= lines[index]!.Length + 2 * Environment.NewLine.Length;
        }
        foreach (var line in lines)
            if (line != null) sb.AppendLine(line).AppendLine();

        return sb.ToString().TrimEnd();
    }

    private List<AttachmentRef> ExtractTrustedUserImages(List<ChatMessage> deltaMessages)
    {
        var lastUser = deltaMessages.LastOrDefault(m => m.SenderType == "user" && !string.IsNullOrWhiteSpace(m.AttachmentsJson));
        if (lastUser is null) return [];
        try
        {
            var atts = ReadHistoryItems<AttachmentRef>(lastUser.AttachmentsJson);
            if (atts.Count == 0) return [];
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
        var entries = ReadHistoryItems<ToolCallEntry>(toolCallsJson);
        if (entries.Count == 0) return string.Empty;
        var files = entries.Where(entry =>
            {
                var name = MemoryToolName(entry).ToLowerInvariant();
                return name.Contains("file_change") || name.Contains("edit") || name.Contains("write") || name.Contains("patch");
            })
            .SelectMany(entry => ExtractInputPaths(entry.Input))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .Select(path => Path.GetFileName(path))
            .ToList();
        var note = files.Count > 0 ? $"；涉及修改文件: {string.Join(", ", files)}" : "";
        return $"[期间工具摘要: 共执行 {entries.Count} 次工具调用{note}]";
    }
}
