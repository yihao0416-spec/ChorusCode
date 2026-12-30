namespace AgentCollab.Server.Models;

public static class CloseActions
{
    public const string Ask = "ask";
    public const string Minimize = "minimize";
    public const string Exit = "exit";

    public static bool IsValid(string? value) =>
        value is Ask or Minimize or Exit;

    public static string Normalize(string? value) =>
        IsValid(value) ? value! : Ask;
}

public static class PermissionPolicies
{
    public const string Auto = "auto";
    public const string Safe = "safe";

    public static bool IsValid(string? value) =>
        value is Auto or Safe;

    public static string Normalize(string? value) =>
        IsValid(value) ? value! : Auto;
}

public static class ThinkingTranslationProviders
{
    public const string Bing = "bing";
    public const string Google = "google";
    public const string Agent = "agent";

    public static bool IsValid(string? value) =>
        value is Bing or Google or Agent;

    public static string Normalize(string? value, string? agentId = null)
    {
        var v = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (IsValid(v)) return v;
        return string.IsNullOrWhiteSpace(agentId) ? Bing : Agent;
    }
}

public static class StartupViews
{
    public const string New = "new";
    public const string Last = "last";

    public static bool IsValid(string? value) =>
        value is New or Last;

    public static string Normalize(string? value) =>
        IsValid(value) ? value! : New;
}

public static class ReasoningEfforts
{
    internal static string MemberOverride(string? value)
    {
        var normalized = Normalize(value);
        return normalized == Auto ? string.Empty : normalized;
    }

    public const string Auto = "auto";
    public const string Minimal = "minimal";
    public const string Low = "low";
    public const string Medium = "medium";
    public const string High = "high";
    public const string XHigh = "xhigh";
    public const string Max = "max";
    public const string Ultra = "ultra";

    public static readonly string[] OrderedLevels =
    [
        Minimal, Low, Medium, High, XHigh, Max, Ultra
    ];

    public static string Normalize(string? value)
    {
        var v = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(v) || v == Auto) return Auto;
        if (v is "none" or "off") return Minimal;
        if (v is "extra_high" or "extra-high" or "very_high") return XHigh;
        return OrderedLevels.Contains(v, StringComparer.OrdinalIgnoreCase) ? v : Auto;
    }

    public static int RankOf(string? level)
    {
        var norm = Normalize(level);
        if (norm == Auto) return -1;
        return Array.IndexOf(OrderedLevels, norm);
    }

    /// <summary>
    /// Adapts a desired reasoning effort level to the target model's supported set.
    /// If requested is absent from supported levels, degrades conservatively to the highest
    /// supported level at or below requested (or falls back to the lowest supported level).
    /// </summary>
    public static (string? ResolvedLevel, bool Degraded, bool Unsupported) ResolveForSupported(
        string? requested,
        IReadOnlyList<string>? supported)
    {
        var normReq = Normalize(requested);
        if (normReq == Auto) return (null, false, false);

        if (supported is null || supported.Count == 0)
            return (null, false, true);

        var normalizedSupported = supported
            .Select(Normalize)
            .Where(s => s != Auto)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(RankOf)
            .ToList();

        if (normalizedSupported.Count == 0)
            return (null, false, true);

        if (normalizedSupported.Contains(normReq, StringComparer.OrdinalIgnoreCase))
            return (normReq, false, false);

        var reqRank = RankOf(normReq);
        string? candidate = null;
        foreach (var level in normalizedSupported)
        {
            if (RankOf(level) <= reqRank)
                candidate = level;
        }

        if (candidate is not null)
            return (candidate, true, false);

        // Below model's minimum supported level -> clamp up to lowest available
        return (normalizedSupported[0], true, false);
    }
}

public sealed class WorkspaceCategory
{
    public const string DefaultId = "default_projects";
    public const string DefaultName = "项目";

    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
    public bool Collapsed { get; set; }
    public List<string> WorkspacePaths { get; set; } = [];
}

public sealed class AppSettings
{
    public string CloseAction { get; set; } = CloseActions.Ask;
    public string DefaultWorkspace { get; set; } = string.Empty;
    public List<string> RecentWorkspaces { get; set; } = [];
    public string StartupView { get; set; } = StartupViews.New;
    public string DefaultGroupMode { get; set; } = GroupModes.Mention;
    public int DefaultMaxAutoHops { get; set; } = 3;
    public int MaxReworkLoops { get; set; } = 2;
    public bool DefaultRequireStageApproval { get; set; }
    public bool DefaultUseWorktree { get; set; }
    public bool AccentGlow { get; set; } = true;
    public bool CompactMessages { get; set; }
    public bool AutoTranslateThinking { get; set; } = true;
    public string ThinkingTranslationProvider { get; set; } = ThinkingTranslationProviders.Bing;
    public string ThinkingTranslationAgentId { get; set; } = string.Empty;
    public string ThinkingTranslationModel { get; set; } = string.Empty;
    public bool SendOnEnter { get; set; } = true;
    public bool ShowTrayNotifications { get; set; } = true;
    public string PermissionPolicy { get; set; } = PermissionPolicies.Auto;
    public string ReasoningEffort { get; set; } = ReasoningEfforts.Auto;
    public Dictionary<string, string> ModelDefaultEfforts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool NotifyOnTurnComplete { get; set; } = true;
    public bool AutoInjectProjectRules { get; set; } = true;
    public int UpdateCheckIntervalSeconds { get; set; } = 3600;
    public List<string> QuickChatAgentIds { get; set; } = [];
    public List<WorkspaceCategory> WorkspaceCategories { get; set; } = [];
    public AgentFailoverSettings AgentFailover { get; set; } = new();

    public AppSettings Normalized() => new()
    {
        CloseAction = CloseActions.Normalize(CloseAction),
        DefaultWorkspace = (DefaultWorkspace ?? string.Empty).Trim(),
        RecentWorkspaces = (RecentWorkspaces ?? [])
            .Select(x => (x ?? string.Empty).Trim())
            .Where(x => !string.IsNullOrEmpty(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToList(),
        StartupView = StartupViews.Normalize(StartupView),
        DefaultGroupMode = GroupModes.IsValid(DefaultGroupMode) ? DefaultGroupMode : GroupModes.Mention,
        DefaultMaxAutoHops = AutoHopLimits.Normalize(DefaultMaxAutoHops),
        MaxReworkLoops = MaxReworkLoops <= 0 ? 0 : Math.Clamp(MaxReworkLoops, 1, 10),
        DefaultRequireStageApproval = DefaultRequireStageApproval,
        DefaultUseWorktree = DefaultUseWorktree,
        AccentGlow = AccentGlow,
        CompactMessages = CompactMessages,
        AutoTranslateThinking = AutoTranslateThinking,
        ThinkingTranslationProvider = ThinkingTranslationProviders.Normalize(ThinkingTranslationProvider, ThinkingTranslationAgentId),
        ThinkingTranslationAgentId = (ThinkingTranslationAgentId ?? string.Empty).Trim(),
        ThinkingTranslationModel = string.IsNullOrWhiteSpace(ThinkingTranslationAgentId) ? string.Empty : (ThinkingTranslationModel ?? string.Empty).Trim(),
        SendOnEnter = SendOnEnter,
        ShowTrayNotifications = ShowTrayNotifications,
        PermissionPolicy = PermissionPolicies.Normalize(PermissionPolicy),
        ReasoningEffort = ReasoningEfforts.Normalize(ReasoningEffort),
        ModelDefaultEfforts = NormalizeModelDefaultEfforts(ModelDefaultEfforts),
        NotifyOnTurnComplete = NotifyOnTurnComplete,
        AutoInjectProjectRules = AutoInjectProjectRules,
        UpdateCheckIntervalSeconds = UpdateCheckIntervalSeconds <= 0 ? 0 : Math.Clamp(UpdateCheckIntervalSeconds, 5, 604800),
        QuickChatAgentIds = (QuickChatAgentIds ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        WorkspaceCategories = NormalizeWorkspaceCategories(WorkspaceCategories),
        AgentFailover = (AgentFailover ?? new AgentFailoverSettings()).Normalized()
    };

    public AppSettings WithRecordedWorkspace(string? path)
    {
        var clean = (path ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean)) return Normalized();
        var next = new List<string> { clean };
        foreach (var existing in RecentWorkspaces ?? [])
        {
            var trimmed = (existing ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(trimmed) && !string.Equals(trimmed, clean, StringComparison.OrdinalIgnoreCase))
                next.Add(trimmed);
        }
        var copy = Normalized();
        copy.RecentWorkspaces = next.Take(12).ToList();
        var alreadyCategorized = copy.WorkspaceCategories.Any(c =>
            c.WorkspacePaths.Any(p => string.Equals(p, clean, StringComparison.OrdinalIgnoreCase)));
        if (!alreadyCategorized)
        {
            var defCat = copy.WorkspaceCategories.FirstOrDefault(c => c.IsDefault)
                ?? copy.WorkspaceCategories.FirstOrDefault();
            defCat?.WorkspacePaths.Add(clean);
        }
        return copy;
    }

    private static List<WorkspaceCategory> NormalizeWorkspaceCategories(List<WorkspaceCategory>? raw)
    {
        var result = new List<WorkspaceCategory>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasDefault = false;

        if (raw is not null)
        {
            foreach (var item in raw)
            {
                if (item is null) continue;
                var isDefault = item.IsDefault || string.Equals(item.Id?.Trim(), WorkspaceCategory.DefaultId, StringComparison.OrdinalIgnoreCase);
                var id = isDefault
                    ? WorkspaceCategory.DefaultId
                    : (string.IsNullOrWhiteSpace(item.Id) ? $"cat_{Guid.NewGuid():N}"[..12] : item.Id.Trim());
                var name = isDefault ? WorkspaceCategory.DefaultName : (item.Name ?? string.Empty).Trim();
                if (!isDefault && string.IsNullOrEmpty(name)) continue;
                if (!seenIds.Add(id)) continue;
                if (isDefault) hasDefault = true;

                var paths = new List<string>();
                foreach (var p in item.WorkspacePaths ?? [])
                {
                    var cleanPath = (p ?? string.Empty).Trim();
                    if (cleanPath.Length > 0 && seenPaths.Add(cleanPath))
                        paths.Add(cleanPath);
                }

                result.Add(new WorkspaceCategory
                {
                    Id = id,
                    Name = name,
                    IsDefault = isDefault,
                    Collapsed = item.Collapsed,
                    WorkspacePaths = paths
                });
            }
        }

        if (!hasDefault)
        {
            result.Add(new WorkspaceCategory
            {
                Id = WorkspaceCategory.DefaultId,
                Name = WorkspaceCategory.DefaultName,
                IsDefault = true,
                Collapsed = false,
                WorkspacePaths = []
            });
        }

        return result;
    }

    private static Dictionary<string, string> NormalizeModelDefaultEfforts(Dictionary<string, string>? raw)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (raw is null) return map;
        foreach (var (k, v) in raw)
        {
            var key = (k ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(key)) continue;
            var norm = ReasoningEfforts.Normalize(v);
            if (norm != ReasoningEfforts.Auto)
                map[key] = norm;
        }
        return map;
    }
}

public sealed record CloseDecisionRequest(bool Remember = false);

public sealed record OpenFolderRequest(string? Path = null);
