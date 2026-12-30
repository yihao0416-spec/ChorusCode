using System.Buffers;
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

    private sealed class Keywords(params string[] words)
    {
        private readonly SearchValues<string> _all = SearchValues.Create(words, StringComparison.OrdinalIgnoreCase);
        private readonly SearchValues<string> _ascii = SearchValues.Create(
            words.Where(w => Ascii.IsValid(w)).ToArray(), StringComparison.OrdinalIgnoreCase);

        public int Find(string text) => text.AsSpan().IndexOfAny(Ascii.IsValid(text) ? _ascii : _all);

        public int Count(string text)
        {
            if (Find(text) < 0) return 0;
            var hits = 0;
            foreach (var word in words)
                if (text.Contains(word, StringComparison.OrdinalIgnoreCase)) hits++;
            return hits;
        }
    }

    private static readonly Keywords RequirementKeywords = new(
        "必须", "不要", "不能", "禁止", "务必", "要求", "需要", "采用", "使用", "改用", "保留", "删除", "只能", "确保",
        "修复", "实现", "支持", "should", "must", "never", "don't", "do not", "require", "need", "keep", "only", "fix",
        "implement", "ensure");

    private static readonly Keywords DecisionKeywords = new(
        "决定", "确认", "确定", "采用", "选定", "结论", "最终", "方案", "拍板", "按这个", "就这么", "同意",
        "decided", "confirmed", "agreed", "final", "chosen", "conclusion");

    private static readonly Keywords Uncertainties = new(
        "不确定", "待确认", "未确认", "待定", "待验证", "未验证", "尚未", "待办", "暂未", "未完成", "待补", "待处理",
        "tbd", "todo", "fixme", "unclear", "uncertain", "need to confirm", "not sure", "pending");

    private static readonly Regex TestCommandRegex = new(
        @"(?:^|[\s;&|\(（])(?:(?:dotnet|npm|pnpm|yarn|bun|cargo|go|mvn|mvnw|gradle|gradlew|pytest|jest|vitest|node|python|python3|deno)\b[^\r\n]{0,100}?(?:\btest\b|\btests\b|\bspec\b|\bbuild\b|测试|验证))|\b(?:pytest|jest|vitest|xunit|nunit|unittest)\b|测试",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QueryTokenSplitRegex = new(
        @"[\s,.;:!?，。；：！？、（）()\[\]【】{}<>《》""'“”‘’/\\|~`@#$%^&*+=_-]+",
        RegexOptions.Compiled);

    /// <summary>
    /// 从已有持久化库（及工作目录只读 Git 状态）重建会话长期记忆与交接上下文。
    /// 不调用任何模型/驱动。无检索词时仅复用版本一致的历史扫描结果。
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

        var beforeId = upper == long.MaxValue ? upper : upper + 1;
        var gitStatus = BuildGitMemorySectionAsync(conv, member, budget);
        var normalizedQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        var (scan, selectedRecent, matches, hits) = ReadMemory(conv.Id, beforeId, budget, normalizedQuery);
        var clearId = scan.Reset?.Id ?? 0;

        var gitInfo = await gitStatus;
        var fileCount = scan.Files.Count + gitInfo.Files.Select(NormalizeMemoryFileKey)
            .Except(scan.Files, StringComparer.OrdinalIgnoreCase).Count();

        List<DelegationTask> tasks;
        try { tasks = _db.GetTasks(conv.Id); }
        catch { tasks = []; }
        RunProgress? runProgress;
        try { runProgress = _db.GetRunProgress(conv.Id); }
        catch { runProgress = null; }
        if (scan.Reset != null) tasks.RemoveAll(t => !AppDatabase.TaskAfterClear(scan.Reset.CreatedAt, t.CreatedAt));
        if (runProgress != null && (runProgress.TriggerId <= clearId || runProgress.TriggerId > upper))
            runProgress = null;

        var activeUser = scan.LastRecentUser;
        if (activeUser == null && runProgress is { Stages.Count: > 0 } &&
            _db.GetMessage(runProgress.TriggerId) is { SenderType: "user", Status: not MessageStatuses.Error } trigger &&
            trigger.ConversationId == conv.Id)
        {
            trigger.Thinking = "";
            trigger.BlocksJson = "[]";
            activeUser = trigger;
        }
        var sections = new List<string?>
        {
            BuildMemoryHeaderSection(conv, member, budget, scan, fileCount, throughId),
            BuildMemoryPinnedSection(budget, scan.Pinned, scan.RequirementIds),
            BuildMemoryRequirementSection(budget, scan),
            BuildMemoryProgressSection(budget, scan, tasks, runProgress),
            BuildMemoryUncertaintySection(budget, scan),
            BuildMemoryToolsSection(budget, scan),
            gitInfo.Section,
            BuildMemoryQuerySection(budget, normalizedQuery, hits)
        };

        var summaryText = ClampMemoryText(string.Join("\n\n", sections.Where(s => !string.IsNullOrWhiteSpace(s))), budget.SummaryChars);

        return new TransferMemory(summaryText, scan.ScopeCount, fileCount, scan.AttachmentCount, selectedRecent)
        {
            LatestUser = activeUser,
            Matches = matches
        };
    }

    // Keep counters and a bounded tail of tools instead of retaining every decoded output.
    private sealed class MemoryScan
    {
        public ChatMessage? Reset;
        public ChatMessage? Boundary;
        public int PreBoundaryCount;
        public required HashSet<long> RequirementIds;
        public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(ChatMessage Message, int Score)> Requirements { get; } = [];
        public List<(ChatMessage Message, int Score)> Decisions { get; } = [];
        public List<string> Unresolved { get; } = [];
        public int ScopeCount;
        public int UserCount;
        public int AgentCount;
        public int AttachmentCount;
        public ChatMessage? LastScope;
        public ChatMessage? LastRecentUser;
        public int CancelledCount;
        public int ErrorCount;
        public int StreamingCount;
        public ChatMessage? LastCancelled;
        public ChatMessage? LastError;
        public ChatMessage? LastStreaming;
        public List<ChatMessage> RecentWindow { get; } = [];
        public List<ChatMessage> Pinned { get; } = [];
        public int ToolCount;
        public Dictionary<string, int> ToolNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int TestToolCount;
        public long LastTestMessageId;
        public ToolCallEntry? LastTestTool;
        public List<(long MessageId, ToolCallEntry Entry)> LastTools { get; } = [];

        public long RetainedChars =>
            Files.Sum(path => (long)path.Length) + ToolNames.Keys.Sum(name => (long)name.Length) +
            LastTools.Sum(t => ToolSize(t.Entry)) + ToolSize(LastTestTool) +
            RecentWindow.Concat(Pinned).Concat(Requirements.Select(t => t.Message)).Concat(Decisions.Select(t => t.Message))
                .Concat([Reset, Boundary, LastScope, LastRecentUser, LastCancelled, LastError, LastStreaming])
                .Sum(m => m == null ? 0L : (long)m.Content.Length + m.AttachmentsJson.Length + m.ToolCallsJson.Length);

        private static long ToolSize(ToolCallEntry? entry) =>
            (long)(entry?.Input?.Length ?? 0) + (entry?.Output?.Length ?? 0);

        public void IncludeOlder(MemoryScan older, MemoryBudget budget)
        {
            ScopeCount += older.ScopeCount;
            UserCount += older.UserCount;
            AgentCount += older.AgentCount;
            AttachmentCount += older.AttachmentCount;
            LastScope ??= older.LastScope;
            Reset ??= older.Reset;
            Files.UnionWith(older.Files);
            Pinned.AddRange(older.Pinned);
            // A newer compact boundary still allows pins and file counts, but stops ordinary replay.
            if (Boundary != null) return;
            Boundary = older.Boundary;
            LastRecentUser ??= older.LastRecentUser;
            CancelledCount += older.CancelledCount;
            LastCancelled ??= older.LastCancelled;
            ErrorCount += older.ErrorCount;
            LastError ??= older.LastError;
            StreamingCount += older.StreamingCount;
            LastStreaming ??= older.LastStreaming;
            if (RecentWindow.Count < budget.MaxVerbatimMessages)
                RecentWindow.AddRange(older.RecentWindow.Take(budget.MaxVerbatimMessages - RecentWindow.Count));
            if (Unresolved.Count < budget.MaxUncertainties)
                Unresolved.AddRange(older.Unresolved.Take(budget.MaxUncertainties - Unresolved.Count));
            foreach (var (message, score) in older.Requirements)
                KeepTop(Requirements, message, score, budget.MaxRequirements);
            foreach (var (message, score) in older.Decisions)
                KeepTop(Decisions, message, score, budget.MaxDecisions);
            ToolCount += older.ToolCount;
            TestToolCount += older.TestToolCount;
            if (LastTestTool == null) (LastTestMessageId, LastTestTool) = (older.LastTestMessageId, older.LastTestTool);
            if (LastTools.Count < budget.MaxToolNotes)
                LastTools.InsertRange(0, older.LastTools.TakeLast(budget.MaxToolNotes - LastTools.Count));
            foreach (var (name, count) in older.ToolNames)
                ToolNames[name] = ToolNames.GetValueOrDefault(name) + count;
        }

        public void AddFiles(string? input)
        {
            foreach (var path in ExtractInputPaths(input)) Files.Add(NormalizeMemoryFileKey(path));
        }

        public void AddRecentTool(int maxNotes, long messageId, ToolCallEntry entry)
        {
            ToolCount++;
            var name = MemoryToolName(entry);
            ToolNames.TryGetValue(name, out var count);
            ToolNames[name] = count + 1;
            if (IsMemoryTestCall(entry))
            {
                TestToolCount++;
                if (LastTestTool == null) (LastTestMessageId, LastTestTool) = (messageId, entry);
            }
            if (LastTools.Count < maxNotes) LastTools.Insert(0, (messageId, entry));
        }
    }

    // Used when tool Output strings are not needed (pre-boundary file extraction and condensed clones).
    private sealed class ToolDigestEntry
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Input { get; set; }
        public string? Status { get; set; }
        public bool IsError { get; set; }
    }

    private sealed record HistoryBlock(long Version, long Before, bool HasNewerUser, MemoryScan Result, long Chars);
    private sealed record HistoryScan(string Room, bool Compact, HashSet<long> Pins,
        Dictionary<long, HistoryBlock> Blocks);
    private readonly HistoryScan?[] _historyScans = new HistoryScan?[4];

    // Never mutate a published block. Readers may merge the same immutable parts concurrently.
    private MemoryScan ReadBlocks(AppDatabase.HistorySnapshot history, string room, long before, MemoryBudget budget,
        HashSet<long> pins, HashSet<long> requirements, long first, long[] versions, SearchBuffer? search)
    {
        ref var slot = ref _historyScans[(uint)room.GetHashCode() % _historyScans.Length];
        var previous = Volatile.Read(ref slot);
        if (previous?.Room != room || previous.Compact != budget.Compact || !previous.Pins.SetEquals(pins))
            previous = null;
        if (versions.Length <= 1 || pins.Count > 32)
        {
            if (previous != null) Volatile.Write(ref slot, null);
            return ScanTransferHistory(budget, history.Range(0, before), pins, requirements, search);
        }

        // A cold preview already reads every row. If any blocks can be reused, read the
        // lightweight search projection separately to avoid publishing a partial corpus.
        if (previous != null && search != null)
        {
            search.NeedsText = true;
            search = null;
        }
        var scan = new MemoryScan { RequirementIds = requirements };
        var blocks = new Dictionary<long, HistoryBlock>(versions.Length);
        long remaining = 2_000_000;
        for (int i = versions.Length - 1; i >= 0 && scan.Reset == null; i--)
        {
            var bucket = first + i;
            var lower = bucket << 7;
            var upper = BlockEnd(lower, before);
            var hasUser = scan.LastRecentUser != null;
            var block = previous?.Blocks.GetValueOrDefault(bucket);
            if (block == null || block.Version != versions[i] || block.Before != upper || block.HasNewerUser != hasUser)
            {
                var messages = history.Range(Math.Max(0, lower - 1), upper);
                var part = ScanTransferHistory(budget, messages, pins, requirements, search, hasUser);
                block = new(versions[i], upper, hasUser, part, part.RetainedChars);
            }
            if (block.Chars <= remaining && block.Result.Files.Count <= 256 && block.Result.ToolNames.Count <= 128)
            {
                blocks[bucket] = block;
                remaining -= block.Chars;
            }
            scan.IncludeOlder(block.Result, budget);
        }
        Volatile.Write(ref slot, new HistoryScan(room, budget.Compact, pins, blocks));
        return scan;
    }

    private sealed record SelectedMemory(MemoryScan Scan, List<ChatMessage> Recent,
        List<ChatMessage> Matches, List<ChatMessage> Hits);

    private SelectedMemory ReadMemory(string room, long before, MemoryBudget budget, string? query) =>
        _db.ReadHistorySnapshot(room, history =>
        {
            var (pins, requirements) = history.Pins();
            var (first, versions) = history.Blocks(before);
            var search = query == null ? null : new SearchBuffer(query, first, versions);
            var scan = ReadBlocks(history, room, before, budget, pins, requirements, first, versions, search);
            var ids = search == null ? null : RankHistory(history, room, scan.Reset?.Id ?? 0, before, first, versions, query!, search);
            if (scan.Boundary is { } boundary)
            {
                scan.PreBoundaryCount = history.CountBefore(boundary.Id);
                if (NeedsDigestRefresh(boundary))
                {
                    scan.Boundary = boundary.Copy();
                    scan.Boundary.Content = BuildCompactDigest(history, boundary.Id);
                }
            }
            scan.RecentWindow.Reverse();
            scan.Pinned.Sort((a, b) => requirements.Contains(a.Id) == requirements.Contains(b.Id)
                ? a.Id.CompareTo(b.Id) : requirements.Contains(a.Id) ? 1 : -1);
            scan.Requirements.Sort(static (a, b) => a.Message.Id.CompareTo(b.Message.Id));
            scan.Decisions.Sort(static (a, b) => a.Message.Id.CompareTo(b.Message.Id));
            var selected = SelectRecentMemoryMessages(budget, scan, history, ids);
            scan.LastRecentUser = scan.LastRecentUser?.Copy();
            history.LoadDetails(selected.Recent, scan.LastRecentUser);
            return selected;
        });

    private static MemoryScan ScanTransferHistory(MemoryBudget budget, IEnumerable<ChatMessage> messages,
        HashSet<long> pins, HashSet<long> requirements, SearchBuffer? search, bool hasNewerUser = false)
    {
        var scan = new MemoryScan { RequirementIds = requirements };
        foreach (var message in messages)
        {
            if (IsMemoryBoundary(message))
            {
                scan.Boundary ??= message;
                if (message.SenderName == MemoryBoundary.Clear) scan.Reset = message;
                continue;
            }

            scan.ScopeCount++;
            scan.LastScope ??= message;
            foreach (var attachment in ReadHistoryItems<AttachmentRef>(message.AttachmentsJson))
            {
                scan.AttachmentCount++;
                var key = FirstNonEmptyText(attachment.FileName, attachment.LocalPath, attachment.Url);
                if (key.Length > 0) scan.Files.Add(NormalizeMemoryFileKey(key));
            }

            if (message.ToolCallsJson != "[]")
            {
                if (scan.Boundary == null)
                {
                    var tools = ReadHistoryItems<ToolCallEntry>(message.ToolCallsJson);
                    for (int i = tools.Count - 1; i >= 0; i--)
                    {
                        scan.AddFiles(tools[i].Input);
                        scan.AddRecentTool(budget.MaxToolNotes, message.Id, tools[i]);
                    }
                }
                else
                    foreach (var tool in ReadHistoryItems<ToolDigestEntry>(message.ToolCallsJson)) scan.AddFiles(tool.Input);
            }

            if (message.SenderType == "user") scan.UserCount++;
            else if (message.SenderType == "agent") scan.AgentCount++;
            else if (message.SenderType == "system") continue;

            if (message.Status == MessageStatuses.Error)
            {
                if (scan.Boundary == null) { scan.ErrorCount++; scan.LastError ??= message; }
                continue;
            }
            search?.Capture(message.Id, message.Content);
            var pinned = pins.Contains(message.Id);
            if (pinned) scan.Pinned.Add(message);
            if (scan.Boundary != null) continue;
            if (message.Status == MessageStatuses.Cancelled) { scan.CancelledCount++; scan.LastCancelled ??= message; }
            if (message.Status == MessageStatuses.Streaming) { scan.StreamingCount++; scan.LastStreaming ??= message; }
            if (scan.RecentWindow.Count < budget.MaxVerbatimMessages) scan.RecentWindow.Add(message);
            if (message.SenderType == "user") scan.LastRecentUser ??= message;
            if (scan.Unresolved.Count < budget.MaxUncertainties &&
                ExtractUncertaintyMemoryExcerpt(message.Content, budget.Compact ? 44 : 96) is { } excerpt)
                scan.Unresolved.Add($"- #{message.Id} {ClampMemoryText(MemorySenderLabel(message), 16)}：{excerpt}");
            if (pinned) continue;
            if (message.SenderType == "user")
                KeepTop(scan.Requirements, message, ScoreMemoryRequirement(message, hasNewerUser ? 0 : scan.LastRecentUser!.Id), budget.MaxRequirements);
            else if (message.SenderType == "agent" && DecisionKeywords.Count(message.Content) is > 0 and var score)
                KeepTop(scan.Decisions, message, score, budget.MaxDecisions);
        }
        return scan;
    }

    private static bool IsMemoryBoundary(ChatMessage message) =>
        message.SenderType == "system" &&
        message.SenderName is MemoryBoundary.Clear or MemoryBoundary.Compact;

    private string BuildCompactDigest(string room, long beforeId) =>
        _db.ReadHistorySnapshot(room, history => BuildCompactDigest(history, beforeId));

    private static IEnumerable<(string SenderName, string Text)> SummaryExcerpts(
        AppDatabase.HistorySnapshot history, long beforeId, bool? pinned, int count) =>
        history.DigestCandidates(beforeId, pinned)
            .Select(m => (m.SenderName, Text: ContentForContext(m)))
            .Where(m => !string.IsNullOrWhiteSpace(m.Text))
            .Take(count).Reverse();

    private static string BuildCompactDigest(AppDatabase.HistorySnapshot history, long beforeId)
    {
        IEnumerable<string> Excerpts(bool pinned, int count, int chars) =>
            SummaryExcerpts(history, beforeId, pinned, count)
                .Select(m => $"- {(pinned ? "固定 · " : "")}**{m.SenderName}**: {ClampMemoryText(m.Text, chars)}");
        var lines = Excerpts(true, NormalMemoryBudget.MaxPins, 600).Concat(Excerpts(false, 6, 160));
        var digest = JoinMemoryLines(lines, NormalMemoryBudget.SummaryChars);
        return digest.Length == 0 ? "上下文已压缩。" : "**上下文已压缩**（下一轮将用以下摘要启动新会话）\n" + digest;
    }

    private static bool NeedsDigestRefresh(ChatMessage boundary) =>
        boundary is { SenderName: MemoryBoundary.Compact } &&
        boundary.Content.StartsWith("**上下文已压缩摘要**", StringComparison.Ordinal) &&
        (boundary.Content.Contains("API Error:", StringComparison.OrdinalIgnoreCase) ||
         boundary.Content.Contains("[错误]") || boundary.Content.Contains("内容太长"));

    private void RestoreCompactContext(List<ChatMessage> messages, RunProgress? progress, long parentId)
    {
        if (messages.FirstOrDefault(IsMemoryBoundary) is not { SenderName: MemoryBoundary.Compact } boundary) return;
        var triggerId = progress is { Stages.Count: > 0 } ? progress.TriggerId : 0;
        var resuming = triggerId > 0 && triggerId < boundary.Id;
        var refresh = NeedsDigestRefresh(boundary);
        if (!refresh && !resuming) return;

        // Rebuild legacy summaries on detached rows only. Explicitly resumed work can predate /compact but never /clear.
        var room = boundary.ConversationId;
        if (refresh) boundary.Content = BuildCompactDigest(room, boundary.Id);
        if (!resuming || _db.GetRunTrigger(room, triggerId, parentId) is not { } task) return;
        messages.Add(task);
        if (parentId > task.Id && parentId < boundary.Id &&
            _db.GetMessage(parentId) is { SenderType: "agent" } parent && parent.ConversationId == room)
            messages.Add(parent);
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

    private static SelectedMemory SelectRecentMemoryMessages(MemoryBudget budget, MemoryScan scan,
        AppDatabase.HistorySnapshot history, IEnumerable<long>? ids)
    {
        var result = new SelectedMemory(scan, [], [], []);
        var chosen = result.Recent;
        var verbatim = scan.RecentWindow;
        var pinnedMessages = scan.Pinned;
        var usedChars = 0;

        bool TryAdmit(ChatMessage source)
        {
            if (ContainsMessageId(chosen, source.Id)) return true;
            // Condensed attachments + tool JSON alone take at least 4 chars plus the 24-char envelope.
            if (chosen.Count >= budget.MaxRecentMessages || budget.RecentChars - usedChars < 52) return false;
            var clone = CloneForTransfer(source, budget);
            var fixedCost = clone.AttachmentsJson.Length + clone.ToolCallsJson.Length + clone.SenderName.Length + 24;
            var remainingForContent = budget.RecentChars - usedChars - fixedCost;
            if (remainingForContent < 24) return false;
            if (clone.Content.Length > remainingForContent)
                clone.Content = ClampMemoryText(clone.Content, remainingForContent);
            var cost = clone.Content.Length + fixedCost;
            if (usedChars + cost > budget.RecentChars) return false;
            chosen.Add(clone);
            usedChars += cost;
            return true;
        }

        // 1) 最近原文（newest -> oldest），保持连续的最新上下文。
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

        // Search results include pins and recent messages. The handoff prioritizes evidence outside both.
        if (ids != null)
        {
            var known = verbatim.Concat(pinnedMessages).Select(m => m.Id).ToHashSet();
            var hasAdditional = ids.Any(id => !known.Contains(id));
            var admitted = 0;
            foreach (var message in history.RankedMessages(ids))
            {
                if (result.Matches.Count < 10) result.Matches.Add(CloneForTransfer(message, budget));
                if (!hasAdditional || !known.Contains(message.Id))
                {
                    if (result.Hits.Count < budget.MaxQueryHits) result.Hits.Add(message);
                    if (admitted < budget.MaxQueryHits && !ContainsMessageId(chosen, message.Id) && TryAdmit(message))
                        admitted++;
                }
                if (result.Matches.Count == 10 && result.Hits.Count == budget.MaxQueryHits &&
                    (admitted == budget.MaxQueryHits || chosen.Count == budget.MaxRecentMessages ||
                     budget.RecentChars - usedChars < 52)) break;
            }
        }

        chosen.Sort((a, b) => a.Id.CompareTo(b.Id));
        return result;
    }

    private static bool ContainsMessageId(List<ChatMessage> messages, long id)
    {
        for (var i = 0; i < messages.Count; i++)
            if (messages[i].Id == id) return true;
        return false;
    }

    private static ChatMessage CloneForTransfer(ChatMessage source, MemoryBudget budget)
    {
        var clone = source.Copy();
        clone.SenderName = ClampMemoryText(source.SenderName, 48);
        clone.Content = ClampMemoryText(source.Content, budget.PerMessageChars);
        clone.Thinking = clone.ModelRoute = string.Empty;
        clone.BlocksJson = "[]";
        clone.ToolCallsJson = CondenseMemoryToolCalls(source.ToolCallsJson, budget.MaxToolEntries, budget.ToolInputChars);
        clone.AttachmentsJson = CondenseMemoryAttachments(source.AttachmentsJson, budget.MaxAttachmentRefs);
        return clone;
    }

    private static string CondenseMemoryToolCalls(string? json, int maxEntries, int inputChars)
    {
        var entries = ReadHistoryItems<ToolDigestEntry>(json);
        if (entries.Count == 0 || maxEntries <= 0) return "[]";
        return JsonSerializer.Serialize(entries.TakeLast(maxEntries).Select(entry => new ToolCallEntry
        {
            Id = ClampMemoryText(entry.Id, 32),
            Name = ClampMemoryText(entry.Name, 48),
            Input = OneLineMemoryText(entry.Input, inputChars),
            Output = string.Empty,
            Status = ClampMemoryText(entry.Status, 16),
            IsError = entry.IsError
        }), JsonOpts);
    }

    private static string CondenseMemoryAttachments(string? json, int maxRefs)
    {
        var refs = ReadHistoryItems<AttachmentRef>(json);
        if (refs.Count == 0 || maxRefs <= 0) return "[]";
        return JsonSerializer.Serialize(refs.Take(maxRefs).Select(item => new AttachmentRef(
            ClampMemoryText(item.Id, 32), ClampMemoryText(item.FileName, 80),
            ClampMemoryText(item.LocalPath, 140), ClampMemoryText(item.Url, 100),
            ClampMemoryText(item.Kind ?? "file", 12))), JsonOpts);
    }

    // ---- 摘要各节 ----

    private static string BuildMemoryHeaderSection(
        Conversation conv,
        ConversationMember member,
        MemoryBudget budget,
        MemoryScan scan,
        int fileCount,
        long throughId)
    {
        var lastBoundary = scan.Boundary;
        var preBoundaryCount = scan.PreBoundaryCount;
        var lines = new List<string>
        {
            $"## 交接记忆 · {OneLineMemoryText(conv.Title, budget.Compact ? 22 : 48)}",
            $"- 覆盖 {scan.ScopeCount} 条历史消息（用户 {scan.UserCount} / 智能体 {scan.AgentCount}），附件 {scan.AttachmentCount} 个，涉及文件 {fileCount} 个" +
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
        else if (lastBoundary.SenderName == MemoryBoundary.Clear)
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

    private static string BuildMemoryRequirementSection(MemoryBudget budget, MemoryScan scan)
    {
        var lines = new List<string> { "### 关键用户要求与决策" };
        var requirements = scan.Requirements;
        var decisions = scan.Decisions;

        foreach (var (message, _) in requirements)
            lines.Add($"- 用户要求 #{message.Id}：{OneLineMemoryText(message.Content, budget.SummaryLineChars)}{MemoryAttachmentSuffix(message, budget, 1)}");
        foreach (var (message, _) in decisions)
            lines.Add($"- 决策 #{message.Id}（{ClampMemoryText(MemorySenderLabel(message), 20)}）：{OneLineMemoryText(message.Content, budget.SummaryLineChars)}");
        if (requirements.Count == 0 && decisions.Count == 0)
            lines.Add("- 暂无额外要求或决策（固定项见上节）。");
        return JoinMemoryLines(lines, budget.RequirementsChars + budget.DecisionsChars);
    }

    private static string BuildMemoryProgressSection(
        MemoryBudget budget,
        MemoryScan scan,
        List<DelegationTask> tasks,
        RunProgress? progress)
    {
        var lines = new List<string> { "### 任务进度与中断" };
        var last = scan.LastScope;
        if (last is not null)
            lines.Add($"- 进度：已覆盖 {scan.ScopeCount} 条消息（用户 {scan.UserCount}、智能体 {scan.AgentCount}）；最后一条 #{last.Id} 来自{MemorySenderLabel(last)}（{FormatMemoryTime(last.CreatedAt)}）。");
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

        var interruptionParts = new List<string>();
        if (scan.CancelledCount > 0 && scan.LastCancelled is { } cancelled)
            interruptionParts.Add($"用户中断 {scan.CancelledCount} 条（最新 #{cancelled.Id}：{OneLineMemoryText(cancelled.Content, budget.Compact ? 24 : 52)}）");
        if (scan.ErrorCount > 0 && scan.LastError is { } error)
        {
            var partial = OneLineMemoryText(ContentForContext(error), budget.Compact ? 24 : 52);
            interruptionParts.Add($"失败 {scan.ErrorCount} 条（最新 #{error.Id}）{partial}");
        }
        if (scan.StreamingCount > 0 && scan.LastStreaming is { } streaming)
            interruptionParts.Add($"未完成输出 {scan.StreamingCount} 条（最新 #{streaming.Id}）");
        if (interruptionParts.Count > 0)
            lines.Add($"- 中断与失败：{string.Join("；", interruptionParts)}");
        return JoinMemoryLines(lines, budget.ProgressChars);
    }

    private static string BuildMemoryUncertaintySection(MemoryBudget budget, MemoryScan scan) =>
        scan.Unresolved.Count == 0 ? string.Empty : JoinMemoryLines(
            scan.Unresolved.AsEnumerable().Reverse().Prepend("### 未确定与待确认"), budget.UncertaintyChars);

    private static string BuildMemoryToolsSection(MemoryBudget budget, MemoryScan scan)
    {
        if (scan.ToolCount == 0)
            return JoinMemoryLines(["### 最近工具调用与测试", "- 历史中没有工具调用记录。"], budget.ToolsChars);

        var lines = new List<string> { "### 最近工具调用与测试" };
        var counts = scan.ToolNames
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(kv => $"{ClampMemoryText(kv.Key, 24)}×{kv.Value}");
        lines.Add($"- 工具调用共 {scan.ToolCount} 次：{string.Join("，", counts)}");

        if (scan.TestToolCount > 0 && scan.LastTestTool is { } latestTest)
        {
            lines.Add($"- 最近测试：{ClampMemoryText(MemoryToolName(latestTest), 24)}（#{scan.LastTestMessageId}）`{OneLineMemoryText(latestTest.Input, budget.Compact ? 42 : 72)}` → {MemoryToolOutcome(latestTest, test: true)}（共 {scan.TestToolCount} 次）");
        }
        else
        {
            lines.Add("- 最近测试：历史中未检测到测试命令。");
        }

        foreach (var (messageId, entry) in scan.LastTools)
            lines.Add($"- 最近调用：{ClampMemoryText(MemoryToolName(entry), 24)}（#{messageId}）`{OneLineMemoryText(entry.Input, budget.ToolInputChars)}` → {MemoryToolOutcome(entry, test: false)}");
        return JoinMemoryLines(lines, budget.ToolsChars);
    }

    private static string BuildMemoryQuerySection(
        MemoryBudget budget,
        string? query,
        List<ChatMessage> hits)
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
            for (var i = 0; i < hits.Count && i < budget.MaxQueryHits; i++)
            {
                var message = hits[i];
                lines.Add($"- #{message.Id} {ClampMemoryText(MemorySenderLabel(message), 16)}（{FormatMemoryTime(message.CreatedAt)}）：{OneLineMemoryText(message.Content, budget.SummaryLineChars)}");
            }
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

        var head = diff.ShortHead;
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

    // ---- 检索与解析辅助 ----

    private static IReadOnlyList<T> ReadHistoryItems<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json) || json == "[]" || json.AsSpan().Trim().SequenceEqual("[]")) return [];
        try
        {
            var items = JsonSerializer.Deserialize<List<T>>(json, JsonOpts);
            if (items == null) return [];
            items.RemoveAll(static item => item is null);
            return items;
        }
        catch (JsonException) { return []; }
    }

    private static IReadOnlyList<string> ExtractInputPaths(string? input)
    {
        if (string.IsNullOrEmpty(input)) return [];
        var start = input.AsSpan().TrimStart();
        if (start.Length == 0 || start[0] is not ('{' or '[')) return [];
        var paths = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(input);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray())
                {
                    AddPaths(item, paths);
                    if (paths.Count == 8) break;
                }
            }
            else AddPaths(root, paths);
        }
        catch (JsonException) { }
        return paths;

        static void AddPaths(JsonElement item, List<string> output)
        {
            if (item.ValueKind != JsonValueKind.Object) return;
            foreach (var key in ToolPathKeys)
            {
                if (item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
                    value.GetString() is { } path && !string.IsNullOrWhiteSpace(path)) output.Add(path);
                if (output.Count == 8) break;
            }
        }
    }

    private static readonly string[] ToolPathKeys = ["path", "file_path", "filePath", "target_file", "TargetFile", "file", "filename"];

    // Each search page follows the same 128-ID revision as the memory summary. Only the
    // last query is retained. A new search never mutates pages in use by another reader.
    private static long BlockEnd(long lower, long before) =>
        lower > long.MaxValue - 128 ? before : Math.Min(lower + 128, before);

    private sealed class SearchBuffer(string query, long first, long[] versions)
    {
        private sealed record Page(int Scores)
        {
            public readonly List<long>?[] Matches = new List<long>?[Scores];
            public List<(long Id, string Text)>? Text;
            public long Size;
        }

        private readonly List<string>? _terms = CompoundTerms(query);
        private int MaxScore => (_terms?.Count ?? 1) * 3 + 5;
        private readonly Page?[] _pages = new Page?[Math.Max(versions.Length, 1)];
        private SearchValues<string>? _filter;
        private long _remaining = versions.Length == 0 ? 0 : 5_000_000;
        public bool NeedsText { get; set; }

        private static List<string>? CompoundTerms(string query)
        {
            var terms = ExtractQueryTerms(query);
            return terms.Count == 1 && string.Equals(terms[0], query, StringComparison.OrdinalIgnoreCase) ? null : terms;
        }

        private int Score(string text)
        {
            if (_terms == null)
            {
                var count = CountHits(text, query);
                return count == 0 ? 0 : count + 5;
            }
            _filter ??= SearchValues.Create([.. _terms, query], StringComparison.OrdinalIgnoreCase);
            if (!text.AsSpan().ContainsAny(_filter)) return 0;
            var score = text.Contains(query, StringComparison.OrdinalIgnoreCase) ? 5 : 0;
            foreach (var term in _terms) score += CountHits(text, term);
            return score;
        }

        private void Rank(Page page, long id, string text)
        {
            var score = Score(text);
            if (score > 0) (page.Matches[score] ??= new List<long>(16)).Add(id);
        }

        public void Capture(long id, string text)
        {
            var index = versions.Length == 0 ? 0 : (id >> 7) - first;
            var page = _pages[index] ??= new Page(MaxScore + 1) { Text = _remaining > 0 ? new(128) : null };
            Rank(page, id, text);
            if (page.Text == null) return;
            _remaining -= text.Length + 24;
            if (_remaining < 0) page.Text = null;
            else
            {
                page.Size += text.Length + 24;
                page.Text.Add((id, text));
            }
        }

        public IEnumerable<long> RankedIds()
        {
            for (int score = MaxScore; score > 0; score--)
                for (int i = _pages.Length - 1; i >= 0; i--)
                    if (_pages[i]?.Matches[score] is { } matches)
                        foreach (var id in matches) yield return id;
        }

        public void Complete(AppDatabase.HistorySnapshot history, long after, long before, SearchCorpus? previous)
        {
            if (!NeedsText) return;
            if (previous == null)
            {
                foreach (var (id, text) in history.SearchableText(after, before)) Capture(id, text);
                return;
            }

            for (int i = _pages.Length - 1; i >= 0; i--)
            {
                // Appending or changing the preview cutoff only invalidates a partial tail block.
                var lower = (first + i) << 7;
                var upper = BlockEnd(lower, before);
                var present = i < previous.Versions.Length;
                var old = present ? previous.Index._pages[i] : null;
                if (!present || versions[i] != previous.Versions[i] || upper != BlockEnd(lower, previous.Before) ||
                    (previous.Query != query && old is { Text: null }))
                {
                    foreach (var (id, text) in history.SearchableText(Math.Max(after, lower - 1), upper))
                        Capture(id, text);
                    continue;
                }
                if (old == null) continue;
                var page = old;
                if (previous.Query != query)
                {
                    page = new Page(MaxScore + 1) { Text = old.Text, Size = old.Size };
                    foreach (var (id, text) in old.Text!) Rank(page, id, text);
                }
                if (page.Text != null && (_remaining -= page.Size) < 0) page = page with { Text = null };
                _pages[i] = page;
            }
        }
    }

    private sealed record SearchCorpus(string Room, long First, long After, long Before, long[] Versions,
        string Query, SearchBuffer Index);
    private volatile SearchCorpus? _lastSearch;

    private IEnumerable<long> RankHistory(AppDatabase.HistorySnapshot history, string room, long after, long before,
        long first, long[] versions, string exact, SearchBuffer search)
    {
        var cached = _lastSearch;
        if (cached?.Room != room || cached.First != first || cached.After != after || versions.Length == 0)
            cached = null;
        if (cached?.Query == exact && cached.Before == before && versions.AsSpan().SequenceEqual(cached.Versions))
            return cached.Index.RankedIds();
        search.Complete(history, after, before, cached);
        _lastSearch = versions.Length == 0 ? null : new(room, first, after, before, versions, exact, search);
        return search.RankedIds();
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

    private static int CountHits(ReadOnlySpan<char> text, string term)
    {
        for (var count = 0; count < 3; count++)
        {
            var at = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return count;
            text = text[(at + term.Length)..];
        }
        return 3;
    }

    private static int ScoreMemoryRequirement(ChatMessage message, long latestUserId)
    {
        var content = message.Content ?? string.Empty;
        if (content.Length == 0) return 0;
        var score = 1 + Math.Min(RequirementKeywords.Count(content), 6) * 2;
        if (message.Id == latestUserId) score += 50;
        if (!string.IsNullOrWhiteSpace(message.AttachmentsJson) &&
            !message.AttachmentsJson.AsSpan().Trim().SequenceEqual("[]")) score += 2;
        return score;
    }

    private static void KeepTop(List<(ChatMessage Message, int Score)> items, ChatMessage message, int score, int limit)
    {
        // History is newest first. Keep the newer message on ties.
        var index = items.Count;
        while (index > 0 && items[index - 1].Score < score) index--;
        if (index >= limit) return;
        if (items.Count == limit) items.RemoveAt(limit - 1);
        items.Insert(index, (message, score));
    }

    private static string? ExtractUncertaintyMemoryExcerpt(string content, int maxChars)
    {
        var at = Uncertainties.Find(content);
        if (at < 0) return null;
        var start = content.AsSpan(0, at).LastIndexOfAny('\r', '\n') + 1;
        var line = content.AsSpan(start);
        var end = line.IndexOfAny('\r', '\n');
        return OneLineMemoryText((end < 0 ? line : line[..end]).Trim().ToString(), maxChars);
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
        var refs = ReadHistoryItems<AttachmentRef>(message.AttachmentsJson);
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

    private static string FirstNonEmptyText(string? first, string? second, string? third = null)
    {
        if (!string.IsNullOrWhiteSpace(first)) return first.Trim();
        if (!string.IsNullOrWhiteSpace(second)) return second.Trim();
        return string.IsNullOrWhiteSpace(third) ? string.Empty : third.Trim();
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
        return string.Concat(text.AsSpan(0, end).TrimEnd(), "…");
    }

    private static string OneLineMemoryText(string? text, int maxChars)
    {
        if (maxChars <= 0 || text is null || string.IsNullOrWhiteSpace(text)) return string.Empty;
        var limit = Math.Min(text.Length, maxChars * 8);
        var sb = new StringBuilder(Math.Min(limit, maxChars + 16));
        var lastWasSpace = false;
        for (var i = 0; i < limit; i++)
        {
            var normalized = char.IsWhiteSpace(text[i]) ? ' ' : text[i];
            if (normalized == ' ' && (lastWasSpace || sb.Length == 0)) continue;
            sb.Append(normalized);
            lastWasSpace = normalized == ' ';
        }
        while (sb.Length > 0 && sb[sb.Length - 1] == ' ') sb.Length--;
        return ClampMemoryText(sb.ToString(), maxChars);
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
