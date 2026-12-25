using System.Text.Json.Serialization;

namespace AgentCollab.Server.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentDriverType
{
    Claude,
    Codex,
    OpenCode,
    Acp,
    StreamJson,
    OpenAiCompatible
}

public sealed record AgentModelOption(
    string Id,
    string Label,
    string Source,
    bool IsCliDefault = false,
    List<string>? SupportedEfforts = null
);

public sealed record BorrowedModelProvider(
    string ProviderId,
    string ProviderName,
    string Protocol,
    string BaseUrl,
    string ApiKey,
    string ModelId
);

public sealed class AgentConfig
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
    public AgentDriverType Driver { get; set; }
    public string CommandPath { get; set; } = string.Empty;
    public List<string> CommandArgs { get; set; } = [];
    public string DefaultModel { get; set; } = string.Empty;
    public string PermissionMode { get; set; } = "default";
    public string Color { get; set; } = "#60A5FA";
    public bool Enabled { get; set; } = true;
    public bool Installed { get; set; }
    public string Version { get; set; } = string.Empty;
    public string StatusMessage { get; set; } = string.Empty;
    public bool IsCustom { get; set; }

    // Native auth status & direct (zero-proxy) model/credential overrides
    public string AuthStatus { get; set; } = "unknown"; // logged_in | custom_api | logged_out | unknown
    public string AuthSummary { get; set; } = string.Empty;
    public string CustomBaseUrl { get; set; } = string.Empty;
    public string Protocol { get; set; } = string.Empty;
    public bool HasCustomApiKey => !string.IsNullOrEmpty(CustomApiKey);
    public IEnumerable<string> EnvVarNames => EnvVars.Keys;
    [JsonIgnore]
    public string CustomApiKey { get; set; } = string.Empty;
    [JsonIgnore]
    public Dictionary<string, string> EnvVars { get; set; } = [];
    [JsonIgnore]
    public BorrowedModelProvider? BorrowedProvider { get; set; }
    public string CliDefaultModel { get; set; } = string.Empty;
    public List<AgentModelOption> AvailableModels { get; set; } = [];
    public string ModelDiscoveryStatus { get; set; } = string.Empty;

    // Catalog metadata populated dynamically on read/discover
    public string InstallCommand { get; set; } = string.Empty;
    public string DocsUrl { get; set; } = string.Empty;
    public bool SupportsNativeLogin { get; set; }
    public string BaseUrlEnvVar { get; set; } = string.Empty;
    public string ApiKeyEnvVar { get; set; } = string.Empty;
    public string LoginHint { get; set; } = string.Empty;

    public AgentConfig Clone() => new()
    {
        Id = Id,
        Name = Name,
        Handle = Handle,
        Driver = Driver,
        CommandPath = CommandPath,
        CommandArgs = [.. CommandArgs],
        DefaultModel = DefaultModel,
        PermissionMode = PermissionMode,
        Color = Color,
        Enabled = Enabled,
        Installed = Installed,
        Version = Version,
        StatusMessage = StatusMessage,
        IsCustom = IsCustom,
        AuthStatus = AuthStatus,
        AuthSummary = AuthSummary,
        CustomBaseUrl = CustomBaseUrl,
        Protocol = Protocol,
        CustomApiKey = CustomApiKey,
        EnvVars = new Dictionary<string, string>(EnvVars),
        BorrowedProvider = BorrowedProvider,
        CliDefaultModel = CliDefaultModel,
        AvailableModels = [.. AvailableModels],
        ModelDiscoveryStatus = ModelDiscoveryStatus,
        InstallCommand = InstallCommand,
        DocsUrl = DocsUrl,
        SupportsNativeLogin = SupportsNativeLogin,
        BaseUrlEnvVar = BaseUrlEnvVar,
        ApiKeyEnvVar = ApiKeyEnvVar,
        LoginHint = LoginHint
    };

    public AgentConfig WithModelOverride(string? modelOverride)
    {
        if (string.IsNullOrWhiteSpace(modelOverride)) return this;
        var copy = Clone();
        copy.DefaultModel = modelOverride.Trim();
        return copy;
    }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentEventKind
{
    SessionStarted,
    Phase,
    TextDelta,
    ThinkingDelta,
    ToolCall,
    ToolResult,
    TurnCompleted,
    Error
}

public sealed record AgentStreamEvent(
    AgentEventKind Kind,
    string? Text = null,
    string? SessionId = null,
    string? ToolName = null,
    string? ToolCallId = null,
    string? ToolInput = null,
    string? ToolOutput = null,
    bool IsError = false,
    double? CostUsd = null,
    int? InputTokens = null,
    int? OutputTokens = null,
    int? ExitCode = null
)
{
    internal bool UsageEstimated { get; init; }
    internal bool StartsThinkingBlock { get; init; }
}

public sealed record AgentRunRequest(
    string ConversationId,
    AgentConfig Agent,
    string Prompt,
    string WorkingDirectory,
    string? ProviderSessionId,
    CancellationToken CancellationToken,
    string? PermissionPolicy = null,
    string? MemberId = null,
    string? FreshSessionPrompt = null,
    string? ReasoningEffort = null,
    IReadOnlyList<AttachmentRef>? Attachments = null,
    bool IsTranslation = false
);

public sealed record ToolCallEntry
{
    // UTF-16 offset in the redacted thinking text. Older messages have no ordering metadata.
    public int? ThinkingOffset { get; init; }
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Input { get; set; } = string.Empty;
    public string Output { get; set; } = string.Empty;
    public string Status { get; set; } = "running";
    public bool IsError { get; set; }
    public int? ExitCode { get; set; }
}

public sealed record MessageBlock(string Kind, int Start = 0, int Length = 0, string? ToolId = null);
