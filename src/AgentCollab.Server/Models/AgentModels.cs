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
    public bool HasCustomApiKey => !string.IsNullOrEmpty(CustomApiKey);
    public IEnumerable<string> EnvVarNames => EnvVars.Keys;
    [JsonIgnore]
    public string CustomApiKey { get; set; } = string.Empty;
    [JsonIgnore]
    public Dictionary<string, string> EnvVars { get; set; } = [];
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

    public AgentConfig WithModelOverride(string? modelOverride)
    {
        if (string.IsNullOrWhiteSpace(modelOverride)) return this;
        return new AgentConfig
        {
            Id = Id,
            Name = Name,
            Handle = Handle,
            Driver = Driver,
            CommandPath = CommandPath,
            CommandArgs = [.. CommandArgs],
            DefaultModel = modelOverride.Trim(),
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
            CustomApiKey = CustomApiKey,
            EnvVars = new Dictionary<string, string>(EnvVars),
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
    int? OutputTokens = null
);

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
    IReadOnlyList<AttachmentRef>? Attachments = null
);

public sealed record ToolCallEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Input { get; set; } = string.Empty;
    public string Output { get; set; } = string.Empty;
    public string Status { get; set; } = "running";
    public bool IsError { get; set; }
}
