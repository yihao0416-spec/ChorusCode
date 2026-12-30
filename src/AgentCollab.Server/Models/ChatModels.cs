namespace AgentCollab.Server.Models;

public static class ConversationKinds
{
    public const string Direct = "direct";
    public const string Group = "group";
}

public static class GroupModes
{
    public const string Mention = "mention";
    public const string Broadcast = "broadcast";
    public const string RoundRobin = "round-robin";
    public const string Moderator = "moderator";

    public static bool IsValid(string? mode) =>
        mode is Mention or Broadcast or RoundRobin or Moderator;
}

public static class AutoHopLimits
{
    public const int Unlimited = -1;
    public const int MaxFinite = int.MaxValue;

    // 0 is accepted as the user-facing "unlimited" input and stored as the legacy -1 sentinel.
    public static int Normalize(int limit) => limit <= 0 ? Unlimited : limit;

    public static bool Allows(int limit, int hop) => limit <= 0 || hop <= limit;
}

public static class MemoryBoundary
{
    public const string Clear = "新会话上下文";
    public const string Compact = "上下文压缩 (/compact)";
}

public static class MessageStatuses
{
    public const string Streaming = "streaming";
    public const string Completed = "completed";
    public const string Error = "error";
    public const string Cancelled = "cancelled";
}

public static class TaskStatuses
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

public sealed record AttachmentRef(
    string Id,
    string FileName,
    string LocalPath,
    string Url,
    string Kind // "image" | "file"
);

public sealed class Conversation
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Kind { get; set; } = ConversationKinds.Group;
    public string GroupMode { get; set; } = GroupModes.Mention;
    public int MaxAutoHops { get; set; } = 3;
    public bool RequireStageApproval { get; set; }
    public string WorkspacePath { get; set; } = string.Empty;
    public string WorktreePath { get; set; } = string.Empty;
    public string BranchName { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}

public sealed class ConversationMember
{
    public string Id { get; set; } = string.Empty;
    public string ConversationId { get; set; } = string.Empty;
    public string AgentId { get; set; } = string.Empty;
    public string RolePrompt { get; set; } = string.Empty;
    public bool IsModerator { get; set; }
    public int SortOrder { get; set; }
    public string ProviderSessionId { get; set; } = string.Empty;
    public long LastSeenMessageId { get; set; }
    public string WorktreePath { get; set; } = string.Empty;
    public string ModelOverride { get; set; } = string.Empty;
    public string ReasoningEffortOverride { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string MemberHandle { get; set; } = string.Empty;
    public string RoleKey { get; set; } = string.Empty;

    // Joined display fields from AgentConfig
    public string AgentName { get; set; } = string.Empty;
    public string AgentHandle { get; set; } = string.Empty;
    public string AgentColor { get; set; } = "#60A5FA";
    public AgentDriverType Driver { get; set; }
    public bool AgentInstalled { get; set; }
    public bool AgentEnabled { get; set; }
    public string AgentDefaultModel { get; set; } = string.Empty;
    public string AgentCliDefaultModel { get; set; } = string.Empty;
    public string AgentAuthStatus { get; set; } = "unknown";

    public string EffectiveName => string.IsNullOrWhiteSpace(DisplayName) ? AgentName : DisplayName;
    public string EffectiveHandle => string.IsNullOrWhiteSpace(MemberHandle) ? AgentHandle : MemberHandle;

    internal static string UniqueHandle(HashSet<string> used, string? desired, string fallback)
    {
        static string Clean(string? value) =>
            new((value ?? "").Where(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-').ToArray());
        var handle = Clean(desired);
        if (handle.Length == 0) handle = Clean(fallback);
        if (handle.Length == 0) handle = "agent";
        var candidate = handle;
        for (var suffix = 2; !used.Add(candidate); suffix++) candidate = $"{handle}-{suffix}";
        return candidate;
    }
}

public sealed class ChatMessage
{
    // All message fields are scalars or immutable strings.
    internal ChatMessage Copy() => (ChatMessage)MemberwiseClone();

    internal static ChatMessage Notice(string room, string title, string content, string color = "#818CF8") => new()
    {
        ConversationId = room, SenderType = "system", SenderName = title, SenderColor = color,
        Content = content, CreatedAt = DateTimeOffset.UtcNow.ToString("O")
    };

    public long Id { get; set; }
    public string ConversationId { get; set; } = string.Empty;
    public string SenderType { get; set; } = "user"; // user | agent | system
    public string SenderAgentId { get; set; } = string.Empty;
    public string SenderMemberId { get; set; } = string.Empty;
    public string SenderName { get; set; } = string.Empty;
    public string SenderColor { get; set; } = "#3B82F6";
    public string Content { get; set; } = string.Empty;
    public string Thinking { get; set; } = string.Empty;
    public string ToolCallsJson { get; set; } = "[]";
    public string BlocksJson { get; set; } = "[]";
    public string AttachmentsJson { get; set; } = "[]";
    public string Status { get; set; } = MessageStatuses.Completed;
    public string FailureKind { get; set; } = string.Empty;
    public int HopDepth { get; set; }
    public long? ParentMessageId { get; set; }
    public long DurationMs { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public double CostUsd { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
    public string ModelUsed { get; set; } = string.Empty;
    public string ModelRoute { get; set; } = string.Empty;
}

public sealed class DelegationTask
{
    public List<string> Dependencies { get; set; } = [];
    public bool Accepted { get; set; }
    public string PreviousResult { get; set; } = "";
    public string Id { get; set; } = string.Empty;
    public string ConversationId { get; set; } = string.Empty;
    public string ParentAgentId { get; set; } = string.Empty;
    public string TargetAgentId { get; set; } = string.Empty;
    public string TargetAgentName { get; set; } = string.Empty;
    public string TargetAgentColor { get; set; } = "#60A5FA";
    public string Title { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public bool UseWorktree { get; set; }
    public string WorkingDirectory { get; set; } = string.Empty;
    public string BranchName { get; set; } = string.Empty;
    public string Status { get; set; } = TaskStatuses.Queued;
    public string ResultSummary { get; set; } = string.Empty;
    public string ChildConversationId { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string CompletedAt { get; set; } = string.Empty;
}

public sealed class CheckpointRecord
{
    public string Id { get; set; } = string.Empty;
    public string ConversationId { get; set; } = string.Empty;
    public long MessageId { get; set; }
    public string GitRef { get; set; } = string.Empty;
    public string HeadSha { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed class ArenaRun
{
    public string Id { get; set; } = string.Empty;
    public string ConversationId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public string WorkspacePath { get; set; } = string.Empty;
    public string TaskAId { get; set; } = string.Empty;
    public string TaskBId { get; set; } = string.Empty;
    public string AgentAId { get; set; } = string.Empty;
    public string AgentBId { get; set; } = string.Empty;
    public string AgentAName { get; set; } = string.Empty;
    public string AgentBName { get; set; } = string.Empty;
    public string BranchA { get; set; } = string.Empty;
    public string BranchB { get; set; } = string.Empty;
    public string WorktreeA { get; set; } = string.Empty;
    public string WorktreeB { get; set; } = string.Empty;
    public string Status { get; set; } = "running"; // running | ready | adopted | closed
    public string WinnerBranch { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed record ApprovalRequestDto(
    string Id,
    string ConversationId,
    string AgentId,
    string AgentName,
    string ActionTitle,
    string Detail,
    string CreatedAt,
    string Status
);

public sealed record PresetRoleTemplate(
    string RoleTitle,
    string RolePrompt,
    bool IsModerator,
    string? AgentId = null,
    string? ModelOverride = null,
    string? Handle = null,
    string? RoleKey = null
);

public sealed record TeamPreset(
    string Id,
    string Name,
    string Description,
    string GroupMode,
    bool UseWorktree,
    List<PresetRoleTemplate> Roles,
    bool IsCustom = false,
    int MaxAutoHops = 3,
    bool IsBuiltIn = false,
    bool IsOverridden = false,
    bool RequireStageApproval = false
);

public sealed class PromptRecipe
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Category { get; set; } = "通用";
    public string Content { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
}
