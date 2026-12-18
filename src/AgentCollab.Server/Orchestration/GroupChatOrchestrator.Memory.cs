using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentCollab.Server.Models;
using AgentCollab.Server.Storage;

[assembly: InternalsVisibleTo("AgentCollab.Tests")]

namespace AgentCollab.Server.Orchestration;

/// <summary>
/// 会话长期记忆与交接上下文。
/// Summary 为不依赖旧模型的独立可读摘要（UI 预览 / 提示词注入）；Recent 为可再附加给
/// BuildMemberPrompt 的消息副本：近期原文 + 固定记忆 + 按 query 检索到的相关历史，
/// 已剔除 thinking 与冗长工具调用，并严格受字符预算约束。
/// MessageCount 为本次记忆覆盖的历史消息数（最近一次 /clear 之后且不超过 throughId，不含边界标记）；
/// AttachmentCount 为覆盖范围内的附件引用总数；FileCount 为去重后的文件引用数
/// （附件文件名、工具调用涉及路径、Git 变更/新文件路径）。
/// </summary>
public sealed record TransferMemory(
    string Summary,
    int MessageCount,
    int FileCount,
    int AttachmentCount,
    List<ChatMessage> Recent
)
{
    public List<ChatMessage> Matches { get; init; } = [];
    public ChatMessage? LatestUser { get; init; }
}

public sealed partial class GroupChatOrchestrator
{
    private const string MemoryClearBoundary = "新会话上下文";
    private const string MemoryCompactBoundary = "上下文压缩 (/compact)";

    private sealed record MemoryBudget(
        bool Compact,
        int SummaryChars,
        int RecentChars,
        int MaxRecentMessages,
        int MaxVerbatimMessages,
        int PerMessageChars,
        int MaxToolEntries,
        int ToolInputChars,
        int MaxAttachmentRefs,
        int HeaderChars,
        int PinnedChars,
        int RequirementsChars,
        int DecisionsChars,
        int ProgressChars,
        int UncertaintyChars,
        int ToolsChars,
        int GitChars,
        int QueryChars,
        int MaxPins,
        int MaxRequirements,
        int MaxDecisions,
        int MaxTasks,
        int MaxUncertainties,
        int MaxToolNotes,
        int MaxQueryHits,
        int SummaryLineChars,
        int MaxChangedFiles,
        int MaxNewFiles);

    private static readonly MemoryBudget NormalMemoryBudget = new(
        Compact: false,
        SummaryChars: 4800, RecentChars: 6000, MaxRecentMessages: 16, MaxVerbatimMessages: 10,
        PerMessageChars: 1000, MaxToolEntries: 4, ToolInputChars: 60, MaxAttachmentRefs: 4,
        HeaderChars: 380, PinnedChars: 620, RequirementsChars: 600, DecisionsChars: 340,
        ProgressChars: 520, UncertaintyChars: 300, ToolsChars: 480, GitChars: 1160, QueryChars: 300,
        MaxPins: 5, MaxRequirements: 5, MaxDecisions: 3, MaxTasks: 4, MaxUncertainties: 3,
        MaxToolNotes: 2, MaxQueryHits: 3, SummaryLineChars: 130,
        MaxChangedFiles: 6, MaxNewFiles: 4);

    private static readonly MemoryBudget CompactMemoryBudget = new(
        Compact: true,
        SummaryChars: 1500, RecentChars: 1800, MaxRecentMessages: 5, MaxVerbatimMessages: 3,
        PerMessageChars: 260, MaxToolEntries: 1, ToolInputChars: 24, MaxAttachmentRefs: 1,
        HeaderChars: 200, PinnedChars: 190, RequirementsChars: 190, DecisionsChars: 90,
        ProgressChars: 180, UncertaintyChars: 90, ToolsChars: 190, GitChars: 240, QueryChars: 100,
        MaxPins: 2, MaxRequirements: 2, MaxDecisions: 1, MaxTasks: 2, MaxUncertainties: 1,
        MaxToolNotes: 1, MaxQueryHits: 2, SummaryLineChars: 72,
        MaxChangedFiles: 4, MaxNewFiles: 2);

    private static readonly string[] RequirementKeywords =
    [
        "必须", "不要", "不能", "禁止", "务必", "要求", "需要", "采用", "使用", "改用", "保留", "删除", "只能", "确保",
        "修复", "实现", "支持", "should", "must", "never", "don't", "do not", "require", "need", "keep", "only", "fix",
        "implement", "ensure"
    ];

    private static readonly string[] DecisionKeywords =
    [
        "决定", "确认", "确定", "采用", "选定", "结论", "最终", "方案", "拍板", "按这个", "就这么", "同意",
        "decided", "confirmed", "agreed", "final", "chosen", "conclusion"
    ];

    private static readonly string[] UncertaintyKeywords =
    [
        "不确定", "待确认", "未确认", "待定", "待验证", "未验证", "尚未", "待办", "暂未", "未完成", "待补", "待处理",
        "tbd", "todo", "fixme", "unclear", "uncertain", "need to confirm", "not sure", "pending"
    ];

    private static readonly Regex TestCommandRegex = new(
        @"(?:^|[\s;&|\(（])(?:(?:dotnet|npm|pnpm|yarn|bun|cargo|go|mvn|mvnw|gradle|gradlew|pytest|jest|vitest|node|python|python3|deno)\b[^\r\n]{0,100}?(?:\btest\b|\btests\b|\bspec\b|\bbuild\b|测试|验证))|\b(?:pytest|jest|vitest|xunit|nunit|unittest)\b|测试",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QueryTokenSplitRegex = new(
        @"[\s,.;:!?，。；：！？、（）()\[\]【】{}<>《》""'“”‘’/\\|~`@#$%^&*+=_-]+",
        RegexOptions.Compiled);

    /// <summary>
    /// 从已有持久化库（及工作目录只读 Git 状态）重建会话长期记忆与交接上下文。
    /// 不调用任何模型/驱动；每次调用都重新读取，query 变化时自动得到新的检索结果；
    /// 不修改数据库中的任何消息或状态。git 失败仅降级为文字说明，不抛出。
    /// </summary>
    internal async Task<TransferMemory> BuildTransferMemoryAsync(
        Conversation conv,
        ConversationMember member,
        long throughId,
        string? query = null,
        bool compact = false)
    {
        ArgumentNullException.ThrowIfNull(conv);
        ArgumentNullException.ThrowIfNull(member);
        var budget = compact ? CompactMemoryBudget : NormalMemoryBudget;
        var upper = throughId > 0 ? throughId : long.MaxValue;

        // 只读取 <= throughId 的历史（messages.id 为全局自增，beforeId 为开区间）。
        var beforeId = throughId > 0 && throughId < long.MaxValue ? throughId + 1 : long.MaxValue;
        var messages = _db.GetMessages(conv.Id, beforeId: beforeId);
        if (throughId > 0)
            messages = messages.Where(m => m.Id <= throughId).ToList();

        var clearId = messages
            .Where(m => m.SenderType == "system" && m.SenderName == MemoryClearBoundary)
            .Select(m => m.Id)
            .DefaultIfEmpty(0L)
            .Max();
        var compactId = messages
            .Where(m => m.SenderType == "system" && m.SenderName == MemoryCompactBoundary)
            .Select(m => m.Id)
            .DefaultIfEmpty(0L)
            .Max();
        var lastBoundary = messages.LastOrDefault(IsMemoryBoundary);
        var softFloorId = Math.Max(clearId, compactId);

        // /clear 之前的历史完全隔离；/compact 之前的消息不逐条重放，但固定记忆与 query 检索仍可引用。
        var scope = messages.Where(m => m.Id > clearId && m.Id <= upper && !IsMemoryBoundary(m)).ToList();
        var conversational = scope.Where(m => m.SenderType != "system").ToList();
        // Keep failure counts and tool history, but never treat a provider error as a decision or a search result.
        var work = conversational.Where(m => m.Status != MessageStatuses.Error).ToList();
        var preBoundaryCount = lastBoundary is null ? 0 : messages.Count(m => m.Id < lastBoundary.Id);

        HashSet<long> pinIds;
        try { pinIds = _db.GetPins(conv.Id); }
        catch { pinIds = []; }
        if (lastBoundary != null && NeedsDigestRefresh(lastBoundary))
            lastBoundary.Content = BuildCompactDigest(messages.Where(m => m.Id < lastBoundary.Id).ToList(), pinIds);
        HashSet<long> requirementIds;
        try { requirementIds = _db.GetProjectRequirementIds(conv.Id); }
        catch { requirementIds = []; }
        var pinnedMessages = work.Where(m => pinIds.Contains(m.Id))
            .OrderBy(m => requirementIds.Contains(m.Id)).ToList();

        // 附件、工具调用与文件引用（覆盖整个有效历史，用于统计与摘要）。
        var attachmentRefs = new List<(ChatMessage Message, AttachmentRef Ref)>();
        var fileKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var toolCalls = new List<(ChatMessage Message, ToolCallEntry Entry)>();
        foreach (var message in scope)
        {
            foreach (var attachment in ParseMemoryAttachments(message.AttachmentsJson))
            {
                attachmentRefs.Add((message, attachment));
                var key = FirstNonEmptyText(attachment.FileName, attachment.LocalPath, attachment.Url);
                if (key.Length > 0) fileKeys.Add(NormalizeMemoryFileKey(key));
            }
            foreach (var entry in ParseMemoryToolCalls(message.ToolCallsJson))
            {
                toolCalls.Add((message, entry));
                foreach (var path in ExtractTouchedFiles(entry))
                    fileKeys.Add(NormalizeMemoryFileKey(path));
            }
        }
        var attachmentCount = attachmentRefs.Count;

        // 相关工作目录与只读 Git 状态。
        var gitInfo = await BuildGitMemorySectionAsync(conv, member, budget);
        foreach (var path in gitInfo.Files)
            fileKeys.Add(NormalizeMemoryFileKey(path));
        var fileCount = fileKeys.Count;

        // 上下文窗口：/clear 与 /compact 之后最近的原文。
        var recentAttempts = conversational.Where(m => m.Id > softFloorId).ToList();
        var recentWindow = recentAttempts.Where(m => m.Status != MessageStatuses.Error).ToList();
        var recentWindowIds = recentWindow.TakeLast(budget.MaxVerbatimMessages).Select(m => m.Id).ToHashSet();
        var recentTools = toolCalls.Where(t => t.Message.Id > softFloorId).ToList();

        // 旧消息按 query 检索（不依赖旧模型，纯关键词匹配；不跨 /clear 边界）。
        var normalizedQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        var queryHits = normalizedQuery is null
            ? new List<(ChatMessage Message, int Score)>()
            : SearchMemoryByQuery(work, normalizedQuery);
        var prioritizedHits = queryHits
            .Where(hit => !recentWindowIds.Contains(hit.Message.Id) && !pinIds.Contains(hit.Message.Id))
            .ToList();
        if (prioritizedHits.Count == 0) prioritizedHits = queryHits.ToList();

        var selectedRecent = SelectRecentMemoryMessages(budget, recentWindow, pinnedMessages, prioritizedHits);

        List<DelegationTask> tasks;
        try { tasks = _db.GetTasks(conv.Id); }
        catch { tasks = []; }
        RunProgress? runProgress;
        try { runProgress = _db.GetRunProgress(conv.Id); }
        catch { runProgress = null; }
        if (clearId > 0)
        {
            var reset = messages.First(m => m.Id == clearId);
            tasks = DateTimeOffset.TryParse(reset.CreatedAt, out var clearedAt)
                ? tasks.Where(t => DateTimeOffset.TryParse(t.CreatedAt, out var created) && created > clearedAt).ToList()
                : [];
        }
        if (runProgress != null && (runProgress.TriggerId <= clearId || runProgress.TriggerId > upper))
            runProgress = null;

        var activeUser = recentWindow.LastOrDefault(m => m.SenderType == "user");
        if (activeUser == null && runProgress is { Stages.Count: > 0 })
            activeUser = work.FirstOrDefault(m => m.Id == runProgress.TriggerId && m.SenderType == "user");
        var sections = new List<string?>
        {
            BuildMemoryHeaderSection(conv, member, budget, scope.Count, conversational, attachmentCount, fileCount,
                throughId, lastBoundary, preBoundaryCount),
            BuildMemoryPinnedSection(budget, pinnedMessages, requirementIds),
            BuildMemoryRequirementSection(budget, recentWindow, pinIds),
            BuildMemoryProgressSection(budget, scope, conversational, recentAttempts, tasks, runProgress),
            BuildMemoryUncertaintySection(budget, recentWindow),
            BuildMemoryToolsSection(budget, recentTools),
            gitInfo.Section,
            BuildMemoryQuerySection(budget, normalizedQuery, prioritizedHits)
        };

        var summary = new StringBuilder();
        foreach (var section in sections)
        {
            if (string.IsNullOrWhiteSpace(section)) continue;
            if (summary.Length > 0) summary.Append("\n\n");
            summary.Append(section);
        }
        var summaryText = ClampMemoryText(summary.ToString(), budget.SummaryChars);

        return new TransferMemory(summaryText, scope.Count, fileCount, attachmentCount, selectedRecent)
        {
            LatestUser = activeUser,
            Matches = queryHits.Take(10).Select(h => CloneForTransfer(h.Message, budget)).ToList()
        };
    }

    private static bool IsMemoryBoundary(ChatMessage message) =>
        message.SenderType == "system" &&
        message.SenderName is MemoryClearBoundary or MemoryCompactBoundary;

    private static string BuildCompactDigest(List<ChatMessage> messages, HashSet<long> pins)
    {
        var lastReset = messages.FindLastIndex(m => m.SenderType == "system" && m.SenderName == MemoryClearBoundary);
        var relevant = messages.Skip(lastReset + 1).Where(m => m.SenderType != "system")
            .Select(m => (m.Id, m.SenderName, Text: ContentForContext(m)))
            .Where(m => !string.IsNullOrWhiteSpace(m.Text)).ToList();
        var lines = relevant.Where(m => pins.Contains(m.Id)).TakeLast(NormalMemoryBudget.MaxPins)
            .Select(m => $"- 固定 · **{m.SenderName}**: {ClampMemoryText(m.Text, 600)}")
            .Concat(relevant.Where(m => !pins.Contains(m.Id)).TakeLast(6)
                .Select(m => $"- **{m.SenderName}**: {ClampMemoryText(m.Text, 160)}"));
        var digest = JoinMemoryLines(lines, NormalMemoryBudget.SummaryChars);
        return digest.Length == 0 ? "上下文已压缩。" : "**上下文已压缩**（下一轮将用以下摘要启动新会话）\n" + digest;
    }

    private static bool NeedsDigestRefresh(ChatMessage boundary) =>
        boundary is { SenderName: MemoryCompactBoundary } &&
        boundary.Content.StartsWith("**上下文已压缩摘要**", StringComparison.Ordinal) &&
        (boundary.Content.Contains("API Error:", StringComparison.OrdinalIgnoreCase) ||
         boundary.Content.Contains("[错误]") || boundary.Content.Contains("内容太长"));

    private void RestoreCompactContext(List<ChatMessage> messages, RunProgress? progress, long parentId)
    {
        if (messages.FirstOrDefault(IsMemoryBoundary) is not { SenderName: MemoryCompactBoundary } boundary) return;
        var triggerId = progress is { Stages.Count: > 0 } ? progress.TriggerId : 0;
        var resuming = triggerId > 0 && triggerId < boundary.Id;
        var refresh = NeedsDigestRefresh(boundary);
        if (!refresh && !resuming) return;

        // Rebuild legacy summaries on detached rows only. Explicitly resumed work can predate /compact but never /clear.
        var prior = _db.GetMessages(boundary.ConversationId, beforeId: boundary.Id);
        if (refresh) boundary.Content = BuildCompactDigest(prior, _db.GetPins(boundary.ConversationId));
        if (!resuming) return;
        var reset = prior.FindLastIndex(m => m.SenderType == "system" && m.SenderName == MemoryClearBoundary);
        var task = prior.Skip(reset + 1).FirstOrDefault(m => m.Id == triggerId && m.SenderType == "user");
        if (task == null) return;
        messages.Add(task);
        var parent = prior.FirstOrDefault(m => m.Id == parentId && m.Id > task.Id && m.SenderType == "agent");
        if (parent != null) messages.Add(parent);
        messages.Sort((a, b) => a.Id.CompareTo(b.Id));
    }

    private static string StripDiagnosticEcho(string text, string error)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var diagnostic = error.Trim();
        if (!diagnostic.StartsWith("API Error:", StringComparison.OrdinalIgnoreCase) &&
            AgentFailover.Classify(diagnostic) != AgentFailover.Context) return text;
        var output = text.TrimEnd();
        if (!output.EndsWith(diagnostic, StringComparison.Ordinal)) return text;
        return output[..^diagnostic.Length].TrimEnd();
    }

    private static string ContentForContext(ChatMessage message)
    {
        if (message.SenderType != "agent" || message.Status != MessageStatuses.Error) return message.Content;
        // Older messages may contain both assistant text and the appended diagnostic.
        const string marker = "[错误] ";
        var position = message.Content.LastIndexOf(marker, StringComparison.Ordinal);
        if (position <= 0) return string.Empty;
        var partial = StripDiagnosticEcho(message.Content[..position].TrimEnd(), message.Content[(position + marker.Length)..]);
        return partial.Length == 0 ? string.Empty : $"[此轮未完成] {partial}";
    }

    // ---- 消息选择（近期原文 + 固定记忆 + query 相关历史） ----

    private static List<ChatMessage> SelectRecentMemoryMessages(
        MemoryBudget budget,
        List<ChatMessage> recentWindow,
        List<ChatMessage> pinnedMessages,
        List<(ChatMessage Message, int Score)> prioritizedHits)
    {
        var chosen = new SortedDictionary<long, ChatMessage>();
        var usedChars = 0;

        int Footprint(ChatMessage m) =>
            m.Content.Length + m.AttachmentsJson.Length + m.ToolCallsJson.Length + m.SenderName.Length + 24;

        bool TryAdmit(ChatMessage source)
        {
            if (chosen.ContainsKey(source.Id)) return true;
            if (chosen.Count >= budget.MaxRecentMessages) return false;
            var clone = CloneForTransfer(source, budget);
            var fixedCost = clone.AttachmentsJson.Length + clone.ToolCallsJson.Length + clone.SenderName.Length + 24;
            var remainingForContent = budget.RecentChars - usedChars - fixedCost;
            if (remainingForContent < 24) return false;
            if (clone.Content.Length > remainingForContent)
                clone.Content = ClampMemoryText(clone.Content, remainingForContent);
            var cost = Footprint(clone);
            if (usedChars + cost > budget.RecentChars) return false;
            chosen[source.Id] = clone;
            usedChars += cost;
            return true;
        }

        // 1) 最近原文（newest -> oldest），保持连续的最新上下文。
        var verbatim = recentWindow.TakeLast(budget.MaxVerbatimMessages).ToList();
        for (var i = verbatim.Count - 1; i >= 0; i--)
        {
            if (!TryAdmit(verbatim[i])) break;
        }

        // 2) 固定记忆（/clear 之后、含 /compact 之前的固定项）。
        for (var i = pinnedMessages.Count - 1; i >= 0; i--)
        {
            if (chosen.Count >= budget.MaxRecentMessages) break;
            TryAdmit(pinnedMessages[i]);
        }

        // 3) 按 query 检索到的相关历史。
        var admittedHits = 0;
        foreach (var (message, _) in prioritizedHits)
        {
            if (admittedHits >= budget.MaxQueryHits || chosen.Count >= budget.MaxRecentMessages) break;
            if (chosen.ContainsKey(message.Id)) continue;
            if (TryAdmit(message)) admittedHits++;
        }

        return chosen.Values.OrderBy(m => m.Id).ToList();
    }

    private static ChatMessage CloneForTransfer(ChatMessage source, MemoryBudget budget) => new()
    {
        Id = source.Id,
        ConversationId = source.ConversationId,
        SenderType = source.SenderType,
        SenderAgentId = source.SenderAgentId,
        SenderMemberId = source.SenderMemberId,
        SenderName = ClampMemoryText(source.SenderName, 48),
        SenderColor = source.SenderColor,
        Content = ClampMemoryText(source.Content, budget.PerMessageChars),
        Thinking = string.Empty,
        ToolCallsJson = CondenseMemoryToolCalls(source.ToolCallsJson, budget.MaxToolEntries, budget.ToolInputChars),
        AttachmentsJson = CondenseMemoryAttachments(source.AttachmentsJson, budget.MaxAttachmentRefs),
        Status = source.Status,
        FailureKind = source.FailureKind,
        HopDepth = source.HopDepth,
        ParentMessageId = source.ParentMessageId,
        DurationMs = source.DurationMs,
        InputTokens = source.InputTokens,
        OutputTokens = source.OutputTokens,
        CostUsd = source.CostUsd,
        CreatedAt = source.CreatedAt,
        ModelUsed = source.ModelUsed
    };

    private static string CondenseMemoryToolCalls(string? json, int maxEntries, int inputChars)
    {
        if (maxEntries <= 0) return "[]";
        var entries = ParseMemoryToolCalls(json);
        if (entries.Count == 0) return "[]";
        var kept = entries.TakeLast(maxEntries).Select(entry => new ToolCallEntry
        {
            Id = ClampMemoryText(entry.Id ?? string.Empty, 32),
            Name = ClampMemoryText(entry.Name ?? string.Empty, 48),
            Input = OneLineMemoryText(entry.Input, inputChars),
            Output = string.Empty,
            Status = ClampMemoryText(entry.Status ?? string.Empty, 16),
            IsError = entry.IsError
        }).ToList();
        return JsonSerializer.Serialize(kept, JsonOpts);
    }

    private static string CondenseMemoryAttachments(string? json, int maxRefs)
    {
        var refs = ParseMemoryAttachments(json);
        if (refs.Count == 0 || maxRefs <= 0) return "[]";
        var kept = refs.Take(maxRefs).Select(item => new AttachmentRef(
            ClampMemoryText(item.Id ?? string.Empty, 32),
            ClampMemoryText(item.FileName ?? string.Empty, 80),
            ClampMemoryText(item.LocalPath ?? string.Empty, 140),
            ClampMemoryText(item.Url ?? string.Empty, 100),
            ClampMemoryText(item.Kind ?? "file", 12)
        )).ToList();
        return JsonSerializer.Serialize(kept, JsonOpts);
    }

    // ---- 摘要各节 ----

    private static string BuildMemoryHeaderSection(
        Conversation conv,
        ConversationMember member,
        MemoryBudget budget,
        int scopeCount,
        List<ChatMessage> conversational,
        int attachmentCount,
        int fileCount,
        long throughId,
        ChatMessage? lastBoundary,
        int preBoundaryCount)
    {
        var userCount = conversational.Count(m => m.SenderType == "user");
        var agentCount = conversational.Count(m => m.SenderType == "agent");
        var lines = new List<string>
        {
            $"## 交接记忆 · {OneLineMemoryText(conv.Title, budget.Compact ? 22 : 48)}",
            $"- 覆盖 {scopeCount} 条历史消息（用户 {userCount} / 智能体 {agentCount}），附件 {attachmentCount} 个，涉及文件 {fileCount} 个" +
                (throughId > 0 ? $"；交接至 #{throughId}" : string.Empty)
        };

        var memberName = member.EffectiveName;
        var memberHandle = member.EffectiveHandle;
        var memberLabel = string.IsNullOrWhiteSpace(memberName)
            ? (string.IsNullOrWhiteSpace(memberHandle) ? "当前成员" : "@" + memberHandle)
            : string.IsNullOrWhiteSpace(memberHandle) ? memberName : $"{memberName} (@{memberHandle})";
        lines.Add($"- 目标成员：{OneLineMemoryText(memberLabel, 48)}");

        if (lastBoundary is null)
        {
            lines.Add("- 上下文边界：完整历史（无 /clear 或 /compact 重置）");
        }
        else if (lastBoundary.SenderName == MemoryClearBoundary)
        {
            lines.Add($"- 上下文边界：最近一次 /clear（#{lastBoundary.Id}），之前 {preBoundaryCount} 条历史已隔离，不重放也不参与检索");
        }
        else
        {
            lines.Add($"- 上下文边界：沿用最近一次 /compact（#{lastBoundary.Id}），之前 {preBoundaryCount} 条旧消息不逐条重放（固定记忆与 query 检索仍可引用）");
            var digest = OneLineMemoryText(lastBoundary.Content, Math.Max(36, budget.HeaderChars / 4));
            if (digest.Length > 0) lines.Add($"- 压缩摘要延续：{digest}");
        }
        return JoinMemoryLines(lines, budget.HeaderChars);
    }

    private static string BuildMemoryPinnedSection(
        MemoryBudget budget,
        List<ChatMessage> pinnedMessages,
        HashSet<long> requirementIds)
    {
        var lines = new List<string> { "### 固定记忆与项目要求" };
        if (pinnedMessages.Count == 0)
        {
            lines.Add("- 暂无固定记忆或项目要求。");
            return JoinMemoryLines(lines, budget.PinnedChars);
        }
        if (pinnedMessages.Count > budget.MaxPins)
            lines.Add($"- 共 {pinnedMessages.Count} 条固定记忆，优先列出项目要求，最多 {budget.MaxPins} 条：");
        foreach (var message in pinnedMessages.AsEnumerable().Reverse().Take(budget.MaxPins))
        {
            var label = requirementIds.Contains(message.Id) ? "项目要求" : "固定记忆";
            lines.Add($"- [{label}] #{message.Id} {MemorySenderLabel(message)}：{OneLineMemoryText(message.Content, budget.SummaryLineChars)}{MemoryAttachmentSuffix(message, budget, 2)}");
        }
        return JoinMemoryLines(lines, budget.PinnedChars);
    }

    private static string BuildMemoryRequirementSection(
        MemoryBudget budget,
        List<ChatMessage> recentWindow,
        HashSet<long> pinIds)
    {
        var lines = new List<string> { "### 关键用户要求与决策" };
        var latestUser = recentWindow.LastOrDefault(m => m.SenderType == "user");
        var userMessages = recentWindow
            .Where(m => m.SenderType == "user" && !pinIds.Contains(m.Id))
            .ToList();
        var requirements = userMessages
            .Select(m => (Message: m, Score: ScoreMemoryRequirement(m, latestUser?.Id ?? -1)))
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Message.Id)
            .Take(budget.MaxRequirements)
            .OrderBy(x => x.Message.Id)
            .Select(x => x.Message)
            .ToList();
        var requirementIdSet = requirements.Select(m => m.Id).ToHashSet();
        var decisions = recentWindow
            .Where(m => m.SenderType == "agent" && !pinIds.Contains(m.Id) && !requirementIdSet.Contains(m.Id))
            .Select(m => (Message: m, Hits: CountKeywordHits(m.Content, DecisionKeywords)))
            .Where(x => x.Hits > 0)
            .OrderByDescending(x => x.Hits)
            .ThenByDescending(x => x.Message.Id)
            .Take(budget.MaxDecisions)
            .OrderBy(x => x.Message.Id)
            .Select(x => x.Message)
            .ToList();

        foreach (var message in requirements)
            lines.Add($"- 用户要求 #{message.Id}：{OneLineMemoryText(message.Content, budget.SummaryLineChars)}{MemoryAttachmentSuffix(message, budget, 1)}");
        foreach (var message in decisions)
            lines.Add($"- 决策 #{message.Id}（{ClampMemoryText(MemorySenderLabel(message), 20)}）：{OneLineMemoryText(message.Content, budget.SummaryLineChars)}");
        if (requirements.Count == 0 && decisions.Count == 0)
            lines.Add("- 暂无额外要求或决策（固定项见上节）。");
        return JoinMemoryLines(lines, budget.RequirementsChars + budget.DecisionsChars);
    }

    private static string BuildMemoryProgressSection(
        MemoryBudget budget,
        List<ChatMessage> scope,
        List<ChatMessage> conversational,
        List<ChatMessage> recentWindow,
        List<DelegationTask> tasks,
        RunProgress? progress)
    {
        var lines = new List<string> { "### 任务进度与中断" };
        var userCount = conversational.Count(m => m.SenderType == "user");
        var agentCount = conversational.Count(m => m.SenderType == "agent");
        var last = scope.LastOrDefault();
        if (last is not null)
            lines.Add($"- 进度：已覆盖 {scope.Count} 条消息（用户 {userCount}、智能体 {agentCount}）；最后一条 #{last.Id} 来自{MemorySenderLabel(last)}（{FormatMemoryTime(last.CreatedAt)}）。");
        else
            lines.Add("- 进度：当前范围内没有可用的历史消息。");

        if (tasks.Count > 0)
        {
            var statusSummary = string.Join("，", tasks.GroupBy(t => t.Status).OrderBy(g => g.Key).Select(g => $"{g.Key}×{g.Count()}"));
            lines.Add($"- 委派任务 {tasks.Count} 个（{statusSummary}）：");
            foreach (var task in tasks.Take(budget.MaxTasks))
            {
                var detail = FirstNonEmptyText(task.ResultSummary, task.Prompt);
                lines.Add($"  - [{task.Status}] {OneLineMemoryText(task.Title, budget.Compact ? 28 : 44)} → @{OneLineMemoryText(task.TargetAgentName, 20)}：{OneLineMemoryText(detail, budget.Compact ? 36 : 64)}");
            }
        }

        if (progress is not null)
        {
            var reason = (progress.Reason ?? string.Empty).Trim();
            var remainingStages = progress.Stages?.Count ?? 0;
            var replied = progress.Replied?.Count ?? 0;
            if (reason == "interrupted")
                lines.Add($"- 运行状态：上一轮接力被中断（第 {progress.Hop} 轮，已回复 {replied} 人，待执行阶段 {remainingStages} 个）。");
            else if (reason is "running" or "paused")
                lines.Add($"- 运行状态：接力尚未收口（{reason}，第 {progress.Hop} 轮，待执行阶段 {remainingStages} 个）。");
            else if (reason is "cancelled" or "failed")
                lines.Add($"- 运行状态：上一轮接力未正常完成（{reason}，第 {progress.Hop} 轮，待执行阶段 {remainingStages} 个）。");
            else if (reason is "stage_approval" or "limit" or "rework_limit")
                lines.Add($"- 运行状态：等待用户确认后继续（{reason}，第 {progress.Hop} 轮）{(string.IsNullOrWhiteSpace(progress.Detail) ? string.Empty : "：" + OneLineMemoryText(progress.Detail, budget.Compact ? 28 : 56))}。");
        }

        var cancelled = recentWindow.Where(m => m.Status == MessageStatuses.Cancelled).ToList();
        var errors = recentWindow.Where(m => m.Status == MessageStatuses.Error).ToList();
        var streaming = recentWindow.Where(m => m.Status == MessageStatuses.Streaming).ToList();
        var interruptionParts = new List<string>();
        if (cancelled.Count > 0)
            interruptionParts.Add($"用户中断 {cancelled.Count} 条（最新 #{cancelled[^1].Id}：{OneLineMemoryText(cancelled[^1].Content, budget.Compact ? 24 : 52)}）");
        if (errors.Count > 0)
        {
            var partial = OneLineMemoryText(ContentForContext(errors[^1]), budget.Compact ? 24 : 52);
            interruptionParts.Add($"失败 {errors.Count} 条（最新 #{errors[^1].Id}）{partial}");
        }
        if (streaming.Count > 0)
            interruptionParts.Add($"未完成输出 {streaming.Count} 条（最新 #{streaming[^1].Id}）");
        if (interruptionParts.Count > 0)
            lines.Add($"- 中断与失败：{string.Join("；", interruptionParts)}");
        return JoinMemoryLines(lines, budget.ProgressChars);
    }

    private static string BuildMemoryUncertaintySection(MemoryBudget budget, List<ChatMessage> recentWindow)
    {
        var found = new List<(ChatMessage Message, string Excerpt)>();
        foreach (var message in recentWindow)
        {
            if (string.IsNullOrWhiteSpace(message.Content)) continue;
            var excerpt = ExtractUncertaintyMemoryExcerpt(message.Content, budget.Compact ? 44 : 96);
            if (excerpt is not null) found.Add((message, excerpt));
        }
        if (found.Count == 0) return string.Empty;
        var lines = new List<string> { "### 未确定与待确认" };
        foreach (var (message, excerpt) in found.TakeLast(budget.MaxUncertainties))
            lines.Add($"- #{message.Id} {ClampMemoryText(MemorySenderLabel(message), 16)}：{excerpt}");
        return JoinMemoryLines(lines, budget.UncertaintyChars);
    }

    private static string BuildMemoryToolsSection(MemoryBudget budget, List<(ChatMessage Message, ToolCallEntry Entry)> toolCalls)
    {
        if (toolCalls.Count == 0)
            return JoinMemoryLines(["### 最近工具调用与测试", "- 历史中没有工具调用记录。"], budget.ToolsChars);

        var lines = new List<string> { "### 最近工具调用与测试" };
        var counts = toolCalls
            .GroupBy(t => MemoryToolName(t.Entry), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(g => $"{ClampMemoryText(g.Key, 24)}×{g.Count()}");
        lines.Add($"- 工具调用共 {toolCalls.Count} 次：{string.Join("，", counts)}");

        var testCalls = toolCalls.Where(t => IsMemoryTestCall(t.Entry)).ToList();
        if (testCalls.Count > 0)
        {
            var latest = testCalls[^1];
            lines.Add($"- 最近测试：{ClampMemoryText(MemoryToolName(latest.Entry), 24)}（#{latest.Message.Id}）`{OneLineMemoryText(latest.Entry.Input, budget.Compact ? 42 : 72)}` → {MemoryToolOutcome(latest.Entry, test: true)}（共 {testCalls.Count} 次）");
        }
        else
        {
            lines.Add("- 最近测试：历史中未检测到测试命令。");
        }

        foreach (var (message, entry) in toolCalls.TakeLast(budget.MaxToolNotes))
            lines.Add($"- 最近调用：{ClampMemoryText(MemoryToolName(entry), 24)}（#{message.Id}）`{OneLineMemoryText(entry.Input, budget.ToolInputChars)}` → {MemoryToolOutcome(entry, test: false)}");
        return JoinMemoryLines(lines, budget.ToolsChars);
    }

    private static string BuildMemoryQuerySection(
        MemoryBudget budget,
        string? query,
        List<(ChatMessage Message, int Score)> hits)
    {
        if (string.IsNullOrWhiteSpace(query)) return string.Empty;
        var lines = new List<string>
        {
            $"### 旧消息检索（query: {OneLineMemoryText(query, budget.Compact ? 18 : 34)}）"
        };
        if (hits.Count == 0)
        {
            lines.Add("- 未检索到匹配的历史消息。");
        }
        else
        {
            foreach (var (message, _) in hits.Take(budget.MaxQueryHits))
                lines.Add($"- #{message.Id} {ClampMemoryText(MemorySenderLabel(message), 16)}（{FormatMemoryTime(message.CreatedAt)}）：{OneLineMemoryText(message.Content, budget.SummaryLineChars)}");
        }
        return JoinMemoryLines(lines, budget.QueryChars);
    }

    // ---- 工作目录与只读 Git 状态 ----

    private sealed record GitMemoryInfo(string Section, List<string> Files);

    private async Task<GitMemoryInfo> BuildGitMemorySectionAsync(Conversation conv, ConversationMember member, MemoryBudget budget)
    {
        var lines = new List<string> { "### 工作目录与 Git 状态" };
        var workDir = new[] { member.WorktreePath, conv.WorktreePath, conv.WorkspacePath }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .FirstOrDefault();
        if (workDir is null)
        {
            lines.Add("- 会话未配置相关工作目录。");
            return new GitMemoryInfo(JoinMemoryLines(lines, budget.GitChars), []);
        }
        if (!Directory.Exists(workDir))
        {
            lines.Add($"- 工作目录不存在：{OneLineMemoryText(workDir, budget.Compact ? 48 : 140)}");
            return new GitMemoryInfo(JoinMemoryLines(lines, budget.GitChars), []);
        }
        lines.Add($"- 工作目录：{OneLineMemoryText(workDir, budget.Compact ? 52 : 150)}");

        GitDiffResponse? diff = null;
        try { diff = await _git.GetDiffSummaryAsync(workDir, listOnly: true); }
        catch { diff = null; }
        if (diff is null || !diff.IsGitRepo)
        {
            lines.Add("- Git：未检测到 Git 仓库或无法读取状态（按普通目录处理）。");
            return new GitMemoryInfo(JoinMemoryLines(lines, budget.GitChars), []);
        }

        var head = await RunGitReadOnlyAsync(workDir, ["rev-parse", "--short", "HEAD"]);
        var branch = string.IsNullOrWhiteSpace(diff.Branch)
            ? (string.IsNullOrWhiteSpace(head) ? "未知" : "游离 HEAD")
            : diff.Branch.Trim();
        lines.Add($"- 分支：{OneLineMemoryText(branch, budget.Compact ? 24 : 60)} ｜ HEAD：{(string.IsNullOrWhiteSpace(head) ? "尚无提交" : head)}");

        var files = diff.Files ?? [];
        var changedPaths = files.Select(f => f.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (files.Count == 0)
        {
            lines.Add("- 工作区干净（无未提交变更）。");
            return new GitMemoryInfo(JoinMemoryLines(lines, budget.GitChars), changedPaths);
        }

        var changedParts = files.Take(budget.MaxChangedFiles).Select(f =>
        {
            var stat = f.Additions + f.Deletions > 0 ? $" (+{f.Additions}/-{f.Deletions})" : string.Empty;
            return $"{f.Status} {OneLineMemoryText(f.Path, budget.Compact ? 28 : 44)}{stat}";
        }).ToList();
        var totalFiles = diff.Total > 0 ? diff.Total : files.Count;
        if (totalFiles > changedParts.Count) changedParts.Add($"…另 {totalFiles - changedParts.Count} 个");
        lines.Add($"- 变更文件（共 {totalFiles} 个）：{string.Join("；", changedParts)}");

        var newFiles = files.Where(IsNewGitFile).Select(f => f.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (newFiles.Count > 0)
        {
            var shown = newFiles.Take(budget.MaxNewFiles).Select(p => OneLineMemoryText(p, budget.Compact ? 28 : 44));
            var suffix = newFiles.Count > budget.MaxNewFiles ? $"…另 {newFiles.Count - budget.MaxNewFiles} 个" : string.Empty;
            lines.Add($"- 新文件（{newFiles.Count}）：{string.Join("、", shown)}{suffix}");
        }
        else
        {
            lines.Add("- 新文件：无");
        }

        return new GitMemoryInfo(JoinMemoryLines(lines, budget.GitChars), changedPaths);
    }

    private static bool IsNewGitFile(GitFileDiff file) =>
        file.Status is "??" or "A" or "AM" or "AD" ||
        string.Equals(file.Staging, "new", StringComparison.OrdinalIgnoreCase);


    private static async Task<string?> RunGitReadOnlyAsync(string cwd, IReadOnlyList<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = cwd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("--no-optional-locks");
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            if (process is null) return null;
            using var cts = new CancellationTokenSource(5_000);
            var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = process.StandardError.ReadToEndAsync(cts.Token);
            try { await process.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            if (process.ExitCode != 0) return null;
            var text = (await stdout).Trim();
            return text.Length == 0 ? null : text;
        }
        catch
        {
            return null;
        }
    }

    // ---- 检索与解析辅助 ----

    private static List<AttachmentRef> ParseMemoryAttachments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        var trimmed = json.Trim();
        if (trimmed == "[]") return [];
        try { return JsonSerializer.Deserialize<List<AttachmentRef>>(trimmed, JsonOpts) ?? []; }
        catch { return []; }
    }

    private static List<ToolCallEntry> ParseMemoryToolCalls(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        var trimmed = json.Trim();
        if (trimmed == "[]") return [];
        try { return JsonSerializer.Deserialize<List<ToolCallEntry>>(trimmed, JsonOpts) ?? []; }
        catch { return []; }
    }

    private static List<string> ExtractTouchedFiles(ToolCallEntry entry)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(entry.Input)) return result;
        var input = entry.Input.Trim();
        if (input.Length == 0 || (input[0] != '{' && input[0] != '[')) return result;
        try
        {
            using var doc = JsonDocument.Parse(input);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in doc.RootElement.EnumerateArray())
                    AddPathProperty(element, result);
            }
            else
            {
                AddPathProperty(doc.RootElement, result);
            }
        }
        catch { }
        return result.Take(8).ToList();

        static void AddPathProperty(JsonElement element, List<string> output)
        {
            if (element.ValueKind != JsonValueKind.Object) return;
            foreach (var key in new[] { "path", "file_path", "filePath", "target_file", "TargetFile", "file", "filename" })
            {
                if (element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    var path = value.GetString();
                    if (!string.IsNullOrWhiteSpace(path)) output.Add(path);
                }
            }
        }
    }

    private static List<(ChatMessage Message, int Score)> SearchMemoryByQuery(List<ChatMessage> messages, string query)
    {
        var terms = ExtractQueryTerms(query);
        var exact = query.Trim().ToLowerInvariant();
        if (terms.Count == 0 && exact.Length == 0) return [];
        var hits = new List<(ChatMessage Message, int Score)>();
        foreach (var message in messages)
        {
            if (string.IsNullOrWhiteSpace(message.Content)) continue;
            var text = message.Content.ToLowerInvariant();
            var score = 0;
            foreach (var term in terms)
                score += CountTextOccurrences(text, term, 3);
            if (exact.Length > 0 && text.Contains(exact, StringComparison.Ordinal))
                score += 5;
            if (score > 0) hits.Add((message, score));
        }
        return hits
            .OrderByDescending(hit => hit.Score)
            .ThenByDescending(hit => hit.Message.Id)
            .ToList();
    }

    private static List<string> ExtractQueryTerms(string query)
    {
        var terms = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = query.Trim().ToLowerInvariant();
        var tokens = QueryTokenSplitRegex.Split(normalized)
            .Where(token => token.Length >= 2)
            .Take(24)
            .ToList();
        foreach (var token in tokens)
        {
            if (seen.Add(token)) terms.Add(token);
            if (terms.Count >= 32) break;
            if (token.Length >= 3 && token.Any(IsCjkChar))
            {
                for (var i = 0; i + 2 <= token.Length; i++)
                {
                    var bigram = token.Substring(i, 2);
                    if (!bigram.Any(IsCjkChar)) continue;
                    if (seen.Add(bigram)) terms.Add(bigram);
                    if (terms.Count >= 32) break;
                }
            }
        }
        return terms;
    }

    private static bool IsCjkChar(char ch) => ch is >= '\u3400' and <= '\u9FFF';

    private static int CountTextOccurrences(string text, string term, int cap)
    {
        if (term.Length == 0) return 0;
        var count = 0;
        var index = 0;
        while (count < cap)
        {
            var at = text.IndexOf(term, index, StringComparison.Ordinal);
            if (at < 0) break;
            count++;
            index = at + term.Length;
        }
        return count;
    }

    private static int ScoreMemoryRequirement(ChatMessage message, long latestUserId)
    {
        var content = message.Content ?? string.Empty;
        if (content.Length == 0) return 0;
        var score = 1;
        var hits = CountKeywordHits(content, RequirementKeywords);
        score += Math.Min(hits, 6) * 2;
        if (message.Id == latestUserId) score += 50;
        if (!string.IsNullOrWhiteSpace(message.AttachmentsJson) && message.AttachmentsJson.Trim() != "[]") score += 2;
        return score;
    }

    private static int CountKeywordHits(string? text, string[] keywords)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var lower = text.ToLowerInvariant();
        var hits = 0;
        foreach (var keyword in keywords)
        {
            if (lower.Contains(keyword, StringComparison.Ordinal)) hits++;
        }
        return hits;
    }

    private static string? ExtractUncertaintyMemoryExcerpt(string content, int maxChars)
    {
        foreach (var raw in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (CountKeywordHits(line, UncertaintyKeywords) > 0)
                return OneLineMemoryText(line, maxChars);
        }
        return null;
    }

    private static string MemoryToolName(ToolCallEntry entry) =>
        string.IsNullOrWhiteSpace(entry.Name) ? "tool" : entry.Name.Trim();

    private static bool IsMemoryTestCall(ToolCallEntry entry)
    {
        var input = entry.Input ?? string.Empty;
        if (input.Length > 0 && TestCommandRegex.IsMatch(input)) return true;
        var name = (entry.Name ?? string.Empty).ToLowerInvariant();
        return name.Contains("test", StringComparison.Ordinal) && !name.Contains("latest", StringComparison.Ordinal);
    }

    private static string MemoryToolOutcome(ToolCallEntry entry, bool test)
    {
        if (entry.IsError) return "失败";
        var status = (entry.Status ?? string.Empty).ToLowerInvariant();
        if (status.Contains("fail", StringComparison.Ordinal) || status.Contains("error", StringComparison.Ordinal)) return "失败";
        if (status.Contains("run", StringComparison.Ordinal)) return "执行中";
        if (status.Contains("cancel", StringComparison.Ordinal)) return "已取消";
        if (test && !string.IsNullOrEmpty(entry.Output))
        {
            var output = entry.Output;
            if (output.Contains("Failed!", StringComparison.OrdinalIgnoreCase) || output.Contains("FAILED", StringComparison.Ordinal) || output.Contains("失败", StringComparison.Ordinal))
                return "失败";
            if (output.Contains("Passed!", StringComparison.OrdinalIgnoreCase) || output.Contains("passed", StringComparison.OrdinalIgnoreCase) || output.Contains("通过", StringComparison.Ordinal))
                return "通过";
        }
        return "完成";
    }

    // ---- 文本辅助 ----

    private static string MemorySenderLabel(ChatMessage message) => message.SenderType switch
    {
        "user" => "用户",
        "agent" => string.IsNullOrWhiteSpace(message.SenderName) ? "智能体" : message.SenderName.Trim(),
        _ => string.IsNullOrWhiteSpace(message.SenderName) ? "系统" : message.SenderName.Trim()
    };

    private static string MemoryAttachmentSuffix(ChatMessage message, MemoryBudget budget, int maxNames)
    {
        var refs = ParseMemoryAttachments(message.AttachmentsJson);
        if (refs.Count == 0) return string.Empty;
        var names = refs.Take(maxNames)
            .Select(item => ClampMemoryText(string.IsNullOrWhiteSpace(item.FileName) ? Path.GetFileName(item.LocalPath ?? string.Empty) : item.FileName, budget.Compact ? 18 : 32))
            .Where(name => name.Length > 0)
            .ToList();
        if (names.Count == 0) return string.Empty;
        var more = refs.Count > names.Count ? $"…共{refs.Count}个" : string.Empty;
        return $"（附件：{string.Join("、", names)}{more}）";
    }

    private static string FormatMemoryTime(string? createdAt)
    {
        if (string.IsNullOrWhiteSpace(createdAt)) return "时间未知";
        var value = createdAt.Trim();
        return value.Length >= 16 ? value[..16].Replace('T', ' ') : value;
    }

    private static string FirstNonEmptyText(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return string.Empty;
    }

    private static string NormalizeMemoryFileKey(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        return normalized.ToLowerInvariant();
    }

    private static string ClampMemoryText(string? text, int maxChars)
    {
        if (maxChars <= 0 || string.IsNullOrEmpty(text)) return string.Empty;
        if (text.Length <= maxChars) return text;
        if (maxChars == 1) return "…";
        var end = maxChars - 1;
        if (char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end].TrimEnd() + "…";
    }

    private static string OneLineMemoryText(string? text, int maxChars)
    {
        if (maxChars <= 0 || text is null || string.IsNullOrWhiteSpace(text)) return string.Empty;
        var input = text.Length > maxChars * 8 ? text[..(maxChars * 8)] : text;
        var sb = new StringBuilder(Math.Min(input.Length, maxChars + 16));
        var lastWasSpace = false;
        foreach (var ch in input)
        {
            var normalized = char.IsWhiteSpace(ch) ? ' ' : ch;
            if (normalized == ' ' && lastWasSpace) continue;
            sb.Append(normalized);
            lastWasSpace = normalized == ' ';
        }
        return ClampMemoryText(sb.ToString().Trim(), maxChars);
    }

    private static string JoinMemoryLines(IEnumerable<string> lines, int maxChars)
    {
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (sb.Length > 0)
            {
                if (sb.Length + 1 >= maxChars) break;
                sb.Append('\n');
            }
            var remaining = maxChars - sb.Length;
            if (remaining <= 2) break;
            if (line.Length <= remaining) sb.Append(line);
            else
            {
                sb.Append(ClampMemoryText(line, remaining));
                break;
            }
        }
        return sb.ToString();
    }
}
