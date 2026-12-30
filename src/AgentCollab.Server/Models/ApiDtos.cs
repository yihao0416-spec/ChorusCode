namespace AgentCollab.Server.Models;

public sealed record UpsertAgentRequest(
    string? Id,
    string Name,
    string Handle,
    AgentDriverType Driver,
    string CommandPath,
    List<string>? CommandArgs,
    string? DefaultModel,
    string? PermissionMode,
    string? Color,
    bool Enabled = true,
    string? CustomBaseUrl = null,
    string? CustomApiKey = null,
    Dictionary<string, string>? EnvVars = null,
    string? Protocol = null
);

public sealed record CreateConversationRequest(
    string? Title,
    string Kind,
    string? GroupMode,
    int? MaxAutoHops,
    string WorkspacePath,
    bool UseWorktree = false,
    List<CreateMemberInput>? Members = null,
    string? TeamId = null,
    bool? RequireStageApproval = null
);

public sealed record CreateMemberInput(
    string AgentId,
    string? RolePrompt = null,
    bool IsModerator = false,
    string? ModelOverride = null,
    string? DisplayName = null,
    string? MemberHandle = null,
    string? ReasoningEffortOverride = null,
    string? RoleKey = null
);

public sealed record UpdateConversationRequest(
    string? Title,
    string? GroupMode,
    int? MaxAutoHops,
    string? WorkspacePath,
    bool? RequireStageApproval = null
);

public sealed record AddMemberRequest(
    string AgentId,
    string? RolePrompt,
    bool IsModerator = false,
    string? ModelOverride = null,
    string? DisplayName = null,
    string? MemberHandle = null,
    string? ReasoningEffortOverride = null,
    string? RoleKey = null
);

public sealed record UpdateMemberRequest(
    string? RolePrompt,
    bool? IsModerator,
    bool? ResetSession,
    string? ModelOverride = null,
    string? DisplayName = null,
    string? MemberHandle = null,
    string? AgentId = null,
    string? ReasoningEffortOverride = null,
    string? RoleKey = null
);

public sealed record SendMessageRequest(
    string Content,
    List<string>? FilePaths = null,
    List<AttachmentRef>? Attachments = null,
    string? Mode = null, // null|"auto" | "queue" | "interject"
    string? RecipientMemberId = null
);

public sealed record QueuedMessageDto(
    string Id,
    string ConversationId,
    string Content,
    List<string> FilePaths,
    List<AttachmentRef> Attachments,
    string CreatedAt,
    bool Recovered = false,
    string? RecipientMemberId = null,
    bool Unreadable = false
);

public sealed record RunProgress(
    long TriggerId,
    long ParentId,
    int Hop,
    string Reason,
    List<string> Replied,
    List<List<string>> Stages,
    bool Sequential = false,
    int ReworkCount = 0,
    string? Detail = null,
    int LastWorkStage = -1,
    bool StageGateApproved = false,
    bool PendingModeratorSummary = false);

public sealed record UploadImageRequest(
    string DataUrl,
    string? FileName = null
);

public sealed record UploadFileRequest(
    string Base64Content,
    string FileName
);

public sealed record HandoffRequest(
    string TargetAgentId,
    string? Title,
    string? Instructions,
    bool UseWorktree = false,
    string? Summary = null,
    List<string>? AttachmentIds = null,
    string? Model = null,
    long? ClearId = null
);

public sealed record DelegateTaskRequest(
    string TargetAgentId,
    string Title,
    string Prompt,
    bool UseWorktree = false,
    List<string>? Dependencies = null
);

public sealed record RestoreCheckpointRequest(
    bool RestoreFiles = true,
    bool TruncateMessagesAfter = true
);

public sealed record ForkConversationRequest(
    long? UpToMessageId = null,
    string? Title = null,
    bool UseWorktree = false
);

public sealed record SlashCommandRequest(
    string Command
);

public sealed record StartArenaRequest(
    string? ConversationId,
    string? Title,
    string Prompt,
    string? WorkspacePath,
    string AgentAId,
    string AgentBId,
    string? ModelA = null,
    string? ModelB = null
);

public sealed record AdoptArenaRequest(
    string Side, // "A" | "B"
    bool MergeToMain = true,
    bool CleanupWorktrees = true,
    string? TargetBranch = null
);

public sealed record ArenaCheckRequest(List<string> Commands);
public sealed record ArenaCheckResult(string Command, int ExitCode, long DurationMs, string Output);

public sealed record MergeWorktreeRequest(
    bool RemoveAfter = false,
    string? CommitMessage = null,
    string? TargetBranch = null
);

public sealed record RevertFileRequest(
    string FilePath,
    string? Version = null
);

public sealed record CreatePrRequest(
    string Title,
    string Body
);

public sealed record OpenIdeRequest(
    string? Path,
    string Tool // "vscode" | "cursor" | "wt" | "explorer"
);

public sealed record OpenExternalRequest(
    string Path,
    string? WorkspacePath = null,
    string Mode = "default", // "default" | "reveal" | "ide" | "url"
    string? Tool = null,     // "vscode" | "cursor" (when Mode == "ide")
    int? Line = null
);

public sealed record OpenExternalResponse(
    bool Opened,
    string ResolvedPath,
    string ModeUsed,
    bool DowngradedToReveal = false,
    string? Message = null
);

public sealed record PathBreadcrumbSegment(
    string Label,
    string FullPath
);

public sealed record LocalDirectoryEntry(
    string Name,
    string FullPath,
    bool IsDirectory,
    long SizeBytes,
    string Extension,
    string LastModifiedIso
);

public sealed record LocalPathInspectResponse(
    bool Exists,
    string Kind,             // "file" | "directory" | "missing"
    string FullPath,
    string Name,
    string Extension,
    string ViewerType,       // "html" | "markdown" | "svg" | "image" | "code" | "video" | "audio" | "pdf" | "binary" | "directory" | "missing"
    string MimeType,
    long SizeBytes,
    string LastModifiedIso,
    string? ParentPath,
    List<PathBreadcrumbSegment> Breadcrumbs,
    int? StartLine = null,
    int? EndLine = null,
    string? TextContent = null,
    bool Truncated = false,
    int TotalLines = 0,
    string? PreviewUrl = null,
    List<LocalDirectoryEntry>? Entries = null,
    bool EntriesTruncated = false,
    int TotalEntries = 0,
    string? Error = null,
    IReadOnlyList<string>? CandidatePaths = null
);

public sealed record TerminalExecRequest(
    string? WorkingDirectory,
    string? ConversationId,
    string Command,
    string? RunId = null
);

public sealed record ResolveApprovalRequest(
    bool Approved
);

public sealed record SummarizeRequest(
    string Format = "summary", // "summary" | "pr" | "commit"
    string? AgentId = null
);

public sealed record SystemMessageRequest(
    string? Title,
    string Content
);

public sealed record ConversationDetailDto(
    Conversation Conversation,
    List<ConversationMember> Members,
    List<ChatMessage> Messages,
    List<DelegationTask> Tasks,
    List<CheckpointRecord>? Checkpoints = null,
    List<ApprovalRequestDto>? PendingApprovals = null,
    bool HasOlder = false,
    bool Running = false,
    List<QueuedMessageDto>? QueuedMessages = null,
    HashSet<long>? Pins = null,
    RunProgress? Progress = null,
    string? RoomPermission = null,
    HashSet<long>? ProjectRequirements = null
);

public sealed record MessagePage(List<ChatMessage> Messages, List<CheckpointRecord> Checkpoints, bool HasOlder, bool HasNewer);

public sealed record GitFileDiff(
    string Path,
    string Status,
    int Additions,
    int Deletions,
    string Diff,
    bool CanRevert = true,
    string? Staging = null
);

public sealed record GitDiffResponse(
    bool IsGitRepo,
    string WorkingDirectory,
    string Branch,
    string StatusShort,
    string DiffText,
    string? Error = null,
    List<GitFileDiff>? Files = null,
    bool CanMergeToMain = false,
    int Total = 0,
    string? Version = null,
    string? TargetBranch = null,
    string? RecoveryToken = null
)
{
    internal string? ShortHead { get; init; }
}

public sealed record WorktreeInfo(
    string Path,
    string Branch,
    string Head
);

public sealed record WorkspaceFileEntry(
    string RelativePath,
    string Name,
    bool IsDirectory,
    long SizeBytes
);

public sealed record AgentUsageStat(
    string AgentId,
    string AgentName,
    string AgentColor,
    int Turns,
    long TotalDurationMs,
    long TotalInputTokens,
    long TotalOutputTokens,
    double TotalCostUsd
);

public sealed record UsageStatsResponse(
    int TotalTurns,
    long TotalDurationMs,
    long TotalInputTokens,
    long TotalOutputTokens,
    double TotalCostUsd,
    List<AgentUsageStat> ByAgent
);

public sealed record ArenaDetailDto(
    ArenaRun Run,
    DelegationTask? TaskA,
    DelegationTask? TaskB,
    GitDiffResponse? DiffA,
    GitDiffResponse? DiffB,
    string? ReplyA,
    string? ReplyB,
    string TargetBranch = "",
    ChatMessage? UsageA = null,
    ChatMessage? UsageB = null
);

public sealed record ProjectRuleFileInfo(
    string FileName,
    string FullPath,
    int SizeBytes,
    string Preview
);

public sealed record ProjectRulesResponse(
    string WorkspacePath,
    bool AutoInjectProjectRules,
    List<ProjectRuleFileInfo> DetectedFiles,
    string ChorusMdContent,
    string AgentsMdContent
);

public sealed record SaveProjectRuleRequest(
    string? WorkspacePath,
    string FileName, // "CHORUS.md" | "AGENTS.md"
    string Content
);

public sealed record UpsertPromptRecipeRequest(
    string? Id,
    string Title,
    string? Category,
    string Content
);

public sealed record CreatePresetRequest(
    string Name,
    string? Description,
    string GroupMode,
    bool UseWorktree,
    List<PresetRoleTemplate> Roles,
    int MaxAutoHops = 3,
    bool? RequireStageApproval = null
);

public sealed record LaunchTeamRequest(
    string? WorkspacePath = null,
    string? Title = null,
    bool? UseWorktree = null
);

public sealed record LibraryExportBundle(
    List<PromptRecipe> Prompts,
    List<TeamPreset> Presets
);

public sealed record WorktreeAuditItem(
    string Path,
    string Branch,
    string Head,
    bool IsMain,
    string? ConversationId,
    string? ConversationTitle,
    List<string> ChangedFiles,
    bool IsMerged,
    bool IsOrphan,
    double SizeMb,
    bool CanCleanup = false
);

public sealed record WorktreeConflictInfo(
    string FilePath,
    List<string> Branches
);

public sealed record WorktreeAuditResponse(
    bool IsGitRepo,
    string WorkspacePath,
    List<WorktreeAuditItem> Worktrees,
    List<WorktreeConflictInfo> Conflicts
);

public sealed record CleanupWorktreeRequest(
    string? WorkspacePath,
    string WorktreePath,
    string? BranchName,
    bool DeleteBranch = true
);

public sealed record PruneWorktreesRequest(
    string? WorkspacePath,
    bool DeleteMergedBranches = true,
    List<string>? Candidates = null
);

public sealed record GlobalSearchHit(
    long MessageId,
    string ConversationId,
    string ConversationTitle,
    string SenderName,
    string SenderType,
    string Snippet,
    string CreatedAt
);

public sealed record ListeningPortInfo(
    int Port,
    string ProcessName,
    int Pid,
    string Url
);

public sealed record SseEvent(
    string Type,
    object Payload
);

public sealed record ProbeRelayModelsRequest(
    string CustomBaseUrl,
    string? CustomApiKey = null,
    string? AgentId = null,
    string? Protocol = null
);

public sealed record TestRelayConnectionRequest(
    string CustomBaseUrl,
    string? CustomApiKey = null,
    string? Model = null,
    string? AgentId = null,
    string? Protocol = null
);
