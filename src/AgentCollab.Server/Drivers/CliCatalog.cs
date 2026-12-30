using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

public sealed record CliCatalogEntry(
    string Id,
    string Name,
    string Handle,
    AgentDriverType Driver,
    string DefaultCommand,
    string[] DefaultArgs,
    string PermissionMode,
    string Color,
    string InstallCommand,
    string UpgradeCommand,
    string DocsUrl,
    string[] LoginArgs,
    string LoginHint,
    string[] LogoutArgs,
    string BaseUrlEnvVar,
    string ApiKeyEnvVar,
    string ModelEnvVar,
    bool IsCore = true,
    bool SupportsNativeLogin = true
);

/// <summary>
/// Built-in registry of supported coding agent CLIs, their official install/upgrade commands,
/// direct vendor CLI login commands (no proxy), and native custom endpoint/API key environment variables.
/// </summary>
public static class CliCatalog
{
    public static IReadOnlyList<CliCatalogEntry> All { get; } =
    [
        Create(
            Id: "claude",
            Name: "Claude Code",
            Driver: AgentDriverType.Claude,
            PermissionMode: "acceptEdits",
            Color: "#E08A5E",
            InstallCommand: "npm install -g @anthropic-ai/claude-code",
            UpgradeCommand: "npm install -g @anthropic-ai/claude-code@latest",
            DocsUrl: "https://docs.anthropic.com/en/docs/claude-code/overview",
            LoginArgs: ["auth", "login"],
            LoginHint: "直接运行官方 `claude auth login` 进行 Anthropic OAuth 登录；或免登录配置自定义 ANTHROPIC_BASE_URL + Token。",
            LogoutArgs: ["auth", "logout"],
            BaseUrlEnvVar: "ANTHROPIC_BASE_URL",
            ApiKeyEnvVar: "ANTHROPIC_AUTH_TOKEN",
            ModelEnvVar: "ANTHROPIC_MODEL"),
        Create(
            Id: "codex",
            Name: "Codex CLI",
            Driver: AgentDriverType.Codex,
            PermissionMode: "workspace-write",
            Color: "#4ADE80",
            InstallCommand: "npm install -g @openai/codex",
            UpgradeCommand: "npm install -g @openai/codex@latest",
            DocsUrl: "https://github.com/openai/codex",
            LoginArgs: ["login"],
            LoginHint: "直接运行官方 `codex login` 登录 ChatGPT / OpenAI；或免登录配置 OPENAI_BASE_URL + OPENAI_API_KEY。",
            LogoutArgs: ["logout"]),
        Create(
            Id: "opencode",
            Name: "OpenCode",
            Driver: AgentDriverType.OpenCode,
            Color: "#60A5FA",
            InstallCommand: "npm install -g opencode-ai",
            UpgradeCommand: "npm install -g opencode-ai@latest",
            DocsUrl: "https://opencode.ai/docs",
            LoginArgs: ["auth", "login"],
            LoginHint: "直接运行 `opencode auth login` 绑定模型供应商凭证（DeepSeek / OpenRouter / OpenAI 等）。",
            LogoutArgs: ["auth", "logout"]),
        Create(
            Id: "kimi",
            Name: "Kimi Code",
            Driver: AgentDriverType.Acp,
            DefaultArgs: ["acp"],
            Color: "#C084FC",
            InstallCommand: "irm https://code.kimi.com/install.ps1 | iex",
            UpgradeCommand: "kimi upgrade",
            DocsUrl: "https://moonshotai.github.io/kimi-code/",
            LoginArgs: ["login"],
            LoginHint: "直接运行官方 `kimi login` 设备码认证；也可在免登录直连区配置 KIMI_BASE_URL / KIMI_API_KEY。",
            BaseUrlEnvVar: "KIMI_BASE_URL",
            ApiKeyEnvVar: "KIMI_API_KEY"),
        Create(
            Id: DeepSeekHarness.Id,
            Name: "DeepSeek Harness",
            Handle: "dsh",
            Driver: AgentDriverType.Acp,
            DefaultArgs: ["--profile", "acp"],
            PermissionMode: "workspace-write",
            Color: "#4F77F5",
            InstallCommand: "npm install -g @deepseek-ai/dsh",
            UpgradeCommand: "npm install -g @deepseek-ai/dsh@latest",
            DocsUrl: "https://github.com/deepseek-ai/deepseek-harness",
            LoginHint: "留空 API Key 和 Base URL 可使用 Harness ACP 已配置的供应商与凭据；若仅在 Desktop profile 配了第三方供应商，会自动继承合并。填写其中任一项将使用 ChorusCode 专用的 Harness 配置目录。自定义 Base URL 需兼容 DeepSeek Messages 接口。",
            BaseUrlEnvVar: DeepSeekHarness.BaseUrlEnvVar,
            ApiKeyEnvVar: DeepSeekHarness.ApiKeyEnvVar,
            SupportsNativeLogin: false),
        Create(
            Id: "codebuddy",
            Name: "CodeBuddy",
            Driver: AgentDriverType.Acp,
            DefaultArgs: ["--acp"],
            Color: "#2DD4BF",
            InstallCommand: "npm install -g @tencent-ai/codebuddy-code",
            UpgradeCommand: "npm install -g @tencent-ai/codebuddy-code@latest",
            DocsUrl: "https://cnb.cool/tencent/codebuddy",
            LoginHint: "将启动 CodeBuddy 原生终端，在其中输入 `/login` 即可完成官方登录（或配置 CODEBUDDY_API_KEY 免登录使用）。",
            BaseUrlEnvVar: "ANTHROPIC_BASE_URL",
            ApiKeyEnvVar: "CODEBUDDY_API_KEY"),
        Create(
            Id: "antigravity",
            Name: "Antigravity (AGY)",
            Handle: "agy",
            Driver: AgentDriverType.StreamJson,
            Color: "#38BDF8",
            InstallCommand: "irm https://antigravity.google/cli/install.ps1 | iex",
            UpgradeCommand: "irm https://antigravity.google/cli/install.ps1 | iex",
            DocsUrl: "https://antigravity.google/docs/getting-started",
            LoginHint: "直接运行官方原生 `agy` 完成 Google 账号登录（与 Antigravity 桌面版共享本机凭据）；若用自定义 Gemini API Key，请同时在 ~/.gemini/antigravity-cli/settings.json 中设置 modelProvider 为 gemini。",
            BaseUrlEnvVar: "GOOGLE_GEMINI_BASE_URL",
            ApiKeyEnvVar: "GEMINI_API_KEY"),
        Create(
            Id: "grok",
            Name: "Grok Build",
            Driver: AgentDriverType.StreamJson,
            Color: "#F59E0B",
            InstallCommand: "irm https://grok.com/install.ps1 | iex",
            UpgradeCommand: "grok update",
            DocsUrl: "https://docs.x.ai/",
            LoginArgs: ["login"],
            LoginHint: "直接运行官方 `grok login` 登录 xAI；或配置 XAI_BASE_URL / XAI_API_KEY。",
            LogoutArgs: ["logout"],
            BaseUrlEnvVar: "XAI_BASE_URL",
            ApiKeyEnvVar: "XAI_API_KEY"),
        Create(
            Id: "qoder",
            Name: "Qoder CLI",
            Driver: AgentDriverType.StreamJson,
            DefaultCommand: "qodercli",
            Color: "#34D399",
            InstallCommand: "npm install -g @qoder-ai/qodercli",
            UpgradeCommand: "npm install -g @qoder-ai/qodercli@latest",
            DocsUrl: "https://qoder.com",
            LoginArgs: ["login"],
            LoginHint: "直接运行官方 `qodercli login` 登录 Qoder 账户。"),
        Create(
            Id: "qoder_cn",
            Name: "Qoder CN",
            Handle: "qodercn",
            Driver: AgentDriverType.StreamJson,
            DefaultCommand: "qoderclicn",
            Color: "#10B981",
            InstallCommand: "npm install -g @qodercn-ai/qoderclicn",
            UpgradeCommand: "npm install -g @qodercn-ai/qoderclicn@latest",
            DocsUrl: "https://qoder.com",
            LoginArgs: ["login"],
            LoginHint: "直接运行官方 `qoderclicn login` 登录 Qoder 国内版账户。"),
        Create(
            Id: "codely",
            Name: "Codely CLI",
            Driver: AgentDriverType.Acp,
            DefaultArgs: ["--experimental-acp"],
            Color: "#F472B6",
            InstallCommand: "",
            UpgradeCommand: "codely update",
            DocsUrl: "https://unity.cn",
            LoginHint: "将启动原生 Codely CLI 进行交互式登录或模型选择。"),
        Create(
            Id: "gemini",
            Name: "Gemini CLI",
            Driver: AgentDriverType.StreamJson,
            Color: "#60A5FA",
            InstallCommand: "npm install -g @google/gemini-cli",
            UpgradeCommand: "npm install -g @google/gemini-cli@latest",
            DocsUrl: "https://github.com/google-gemini/gemini-cli",
            LoginHint: "将启动 Gemini CLI（选择 Google 账户 OAuth 登录），或配置 GOOGLE_GEMINI_BASE_URL + GEMINI_API_KEY。",
            BaseUrlEnvVar: "GOOGLE_GEMINI_BASE_URL",
            ApiKeyEnvVar: "GEMINI_API_KEY",
            IsCore: false),
        Create(
            Id: "qwen",
            Name: "Qwen Code",
            Driver: AgentDriverType.StreamJson,
            Color: "#A78BFA",
            InstallCommand: "npm install -g @qwen-code/qwen-code",
            UpgradeCommand: "npm install -g @qwen-code/qwen-code@latest",
            DocsUrl: "https://github.com/QwenLM/qwen-code",
            LoginHint: "将启动 Qwen Code 原生向导（Qwen OAuth 登录或直接填写 OpenAI 兼容模型/API Key）。",
            IsCore: false),
        Create(
            Id: "copilot",
            Name: "GitHub Copilot CLI",
            Driver: AgentDriverType.StreamJson,
            Color: "#94A3B8",
            InstallCommand: "npm install -g @github/copilot",
            UpgradeCommand: "npm install -g @github/copilot@latest",
            DocsUrl: "https://docs.github.com/en/copilot",
            LoginHint: "将打开 Copilot CLI，可执行 `/login` 进行 GitHub 授权或配置 GH_TOKEN。",
            BaseUrlEnvVar: "",
            ApiKeyEnvVar: "GH_TOKEN",
            IsCore: false),
        Create(
            Id: "cursor",
            Name: "Cursor Agent",
            Driver: AgentDriverType.Acp,
            DefaultCommand: "cursor-agent",
            DefaultArgs: ["acp"],
            Color: "#22D3EE",
            InstallCommand: "irm https://cursor.com/install -useb | iex",
            UpgradeCommand: "irm https://cursor.com/install -useb | iex",
            DocsUrl: "https://cursor.com/docs/cli/overview",
            LoginArgs: ["login"],
            LoginHint: "直接运行官方 `cursor-agent login` 登录 Cursor 账户或设置 CURSOR_API_KEY。",
            BaseUrlEnvVar: "",
            ApiKeyEnvVar: "CURSOR_API_KEY",
            IsCore: false)
    ];

    private static readonly Dictionary<string, CliCatalogEntry> ById =
        All.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);

    public static CliCatalogEntry? Find(string? id)
        => string.IsNullOrWhiteSpace(id) ? null : ById.GetValueOrDefault(id.Trim());

    public static void Enrich(AgentConfig agent)
    {
        var entry = Find(agent.Id);
        if (entry is null)
        {
            agent.SupportsNativeLogin = agent.Installed;
            if (string.IsNullOrWhiteSpace(agent.LoginHint))
                agent.LoginHint = "将启动该 CLI 原生交互窗口完成登录或认证，无任何反代。";
            return;
        }

        agent.InstallCommand = entry.InstallCommand;
        agent.DocsUrl = entry.DocsUrl;
        agent.SupportsNativeLogin = entry.SupportsNativeLogin;
        agent.BaseUrlEnvVar = entry.BaseUrlEnvVar;
        agent.ApiKeyEnvVar = entry.ApiKeyEnvVar;
        agent.LoginHint = entry.LoginHint;
    }

    // Omitted arguments use these shared defaults; Handle falls back to Id and DefaultCommand to Handle.
    private static CliCatalogEntry Create(
        string Id,
        string Name,
        AgentDriverType Driver,
        string Color,
        string InstallCommand,
        string UpgradeCommand,
        string DocsUrl,
        string LoginHint,
        string? Handle = null,
        string? DefaultCommand = null,
        string[]? DefaultArgs = null,
        string PermissionMode = "default",
        string[]? LoginArgs = null,
        string[]? LogoutArgs = null,
        string BaseUrlEnvVar = "OPENAI_BASE_URL",
        string ApiKeyEnvVar = "OPENAI_API_KEY",
        string ModelEnvVar = "",
        bool IsCore = true,
        bool SupportsNativeLogin = true)
        => new(
            Id: Id,
            Name: Name,
            Handle: Handle ?? Id,
            Driver: Driver,
            DefaultCommand: DefaultCommand ?? Handle ?? Id,
            DefaultArgs: DefaultArgs ?? [],
            PermissionMode: PermissionMode,
            Color: Color,
            InstallCommand: InstallCommand,
            UpgradeCommand: UpgradeCommand,
            DocsUrl: DocsUrl,
            LoginArgs: LoginArgs ?? [],
            LoginHint: LoginHint,
            LogoutArgs: LogoutArgs ?? [],
            BaseUrlEnvVar: BaseUrlEnvVar,
            ApiKeyEnvVar: ApiKeyEnvVar,
            ModelEnvVar: ModelEnvVar,
            IsCore: IsCore,
            SupportsNativeLogin: SupportsNativeLogin);
}
