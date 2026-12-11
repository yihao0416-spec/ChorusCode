using System.Text.Json;
using AgentCollab.Server.Models;
using AgentCollab.Server.Storage;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Discovers all built-in and custom coding CLIs on the machine, refreshes PATH from Windows Registry,
/// and probes each CLI's native authentication state (or direct custom-API override).
/// </summary>
public sealed class ProviderDiscoveryService
{
    private readonly AppDatabase _db;

    public ProviderDiscoveryService(AppDatabase db)
    {
        _db = db;
    }

    private readonly SemaphoreSlim _discovery = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _pending = new();
    public string[] Pending => _pending.Keys.Order().ToArray();
    public string? Error { get; private set; }

    public async Task<List<AgentConfig>> DiscoverAndSyncAsync()
    {
        await _discovery.WaitAsync();
        try
        {
            Error = null;
            return await DiscoverAsync();
        }
        catch (Exception ex) { Error = ex.Message; throw; }
        finally { _pending.Clear(); _discovery.Release(); }
    }

    private async Task<List<AgentConfig>> DiscoverAsync()
    {
        CliProcessHelper.RefreshProcessPathFromWindowsRegistry();
        var existing = _db.GetAgents().ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);

        var catalogIds = CliCatalog.All.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var id in catalogIds.Concat(existing.Keys)) _pending[id] = 0;
        var catalogTasks = CliCatalog.All.Select(async entry =>
        {
            var agent = new AgentConfig
            {
                Id = entry.Id,
                Name = entry.Name,
                Handle = entry.Handle,
                Driver = entry.Driver,
                CommandPath = ResolveDefaultCommand(entry),
                CommandArgs = [.. entry.DefaultArgs],
                PermissionMode = entry.PermissionMode,
                Color = entry.Color,
                Enabled = true,
                IsCustom = false
            };

            if (existing.TryGetValue(agent.Id, out var saved))
            {
                agent.Name = saved.Name;
                agent.Handle = saved.Handle;
                agent.Driver = saved.Driver;
                agent.DefaultModel = saved.DefaultModel;
                agent.PermissionMode = saved.PermissionMode;
                agent.Color = saved.Color;
                agent.Enabled = saved.Enabled;
                agent.CustomBaseUrl = saved.CustomBaseUrl;
                agent.CustomApiKey = saved.CustomApiKey;
                agent.EnvVars = saved.EnvVars;

                if (!string.IsNullOrWhiteSpace(saved.CommandPath) &&
                    CliProcessHelper.FindOnPath(saved.CommandPath) is not null)
                {
                    agent.CommandPath = saved.CommandPath;
                }
                if (saved.CommandArgs.Count > 0)
                    agent.CommandArgs = saved.CommandArgs;

                // Auto-migrate legacy Antigravity ACP preset to official `agy` StreamJson headless driver
                if (agent.Id.Equals("antigravity", StringComparison.OrdinalIgnoreCase) &&
                    saved.Driver == AgentDriverType.Acp &&
                    saved.CommandArgs.Count == 1 &&
                    string.Equals(saved.CommandArgs[0], "acp", StringComparison.OrdinalIgnoreCase))
                {
                    agent.Driver = AgentDriverType.StreamJson;
                    agent.CommandArgs = [];
                }
            }

            await ProbeAgentInstallAndAuthAsync(agent, entry);
            CliCatalog.Enrich(agent);
            _db.SaveAgentProbe(agent, saved);
            _pending.TryRemove(agent.Id, out _);
        });

        await Task.WhenAll(catalogTasks);

        // Re-probe any user-added custom agents
        var customTasks = existing.Values
            .Where(a => a.IsCustom && !catalogIds.Contains(a.Id))
            .Select(async custom =>
            {
                await ProbeAgentInstallAndAuthAsync(custom, CliCatalog.Find(custom.Id));
                CliCatalog.Enrich(custom);
                _db.SaveAgentProbe(custom, custom);
                _pending.TryRemove(custom.Id, out _);
            });

        await Task.WhenAll(customTasks);

        return _db.GetAgents();
    }

    public async Task<AgentConfig?> ProbeSingleAgentAsync(string agentId)
    {
        CliProcessHelper.RefreshProcessPathFromWindowsRegistry();
        var existing = _db.GetAgent(agentId);
        if (existing is null) return null;

        var original = _db.GetAgent(agentId);
        var entry = CliCatalog.Find(agentId);
        if (entry is not null && CliProcessHelper.FindOnPath(existing.CommandPath) is null)
            existing.CommandPath = ResolveDefaultCommand(entry);

        await ProbeAgentInstallAndAuthAsync(existing, entry);
        CliCatalog.Enrich(existing);
        _db.SaveAgentProbe(existing, original);
        return _db.GetAgent(agentId);
    }

    private async Task ProbeAgentInstallAndAuthAsync(AgentConfig agent, CliCatalogEntry? entry)
    {
        if (agent.Driver == AgentDriverType.OpenAiCompatible)
        {
            agent.Installed = OpenAiCompatibleDriver.TryGetEndpoints(agent.CustomBaseUrl, out _, out _);
            agent.Version = "OpenAI-compatible API";
            agent.StatusMessage = agent.Installed ? "API 配置已就绪" : "请配置 Base URL";
            agent.AuthStatus = string.IsNullOrWhiteSpace(agent.CustomApiKey) ? "logged_out" : "custom_api";
            agent.AuthSummary = string.IsNullOrWhiteSpace(agent.CustomApiKey) ? "请配置 API Key" : "已配置 API Key";
            var (model, models) = await CliModelDiscoveryService.DiscoverModelsAsync(agent);
            agent.CliDefaultModel = model;
            agent.AvailableModels = models;
            return;
        }
        var resolved = CliProcessHelper.FindOnPath(agent.CommandPath);
        if (resolved is null)
        {
            agent.Installed = false;
            agent.Version = string.Empty;
            agent.StatusMessage = entry?.Id == "antigravity"
                ? "未安装独立 agy CLI（仅检测到或未安装；安装后点刷新即可启用）"
                : $"未在 PATH 中找到 `{agent.CommandPath}`（可点击一键安装）";

            if (HasDirectCustomCredentials(agent))
            {
                agent.AuthStatus = "custom_api";
                agent.AuthSummary = "已配置自定义模型/Key（安装 CLI 后即可使用）";
            }
            else
            {
                agent.AuthStatus = "unknown";
                agent.AuthSummary = "尚未安装 CLI";
            }
            var (cfgDef, cfgModels) = await CliModelDiscoveryService.DiscoverModelsAsync(agent);
            agent.CliDefaultModel = cfgDef;
            agent.AvailableModels = cfgModels;
            return;
        }

        agent.CommandPath = resolved;
        var (code, stdout, stderr) = await CliProcessHelper.RunQuickProbeAsync(resolved, ["--version"], timeoutMs: 8000);
        if (code == 0 && DeepSeekHarness.IsAgent(agent.Id))
        {
            var probeEnv = new Dictionary<string, string>
            {
                ["DSH_HOME"] = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_db.DbPath) ?? ".", "deepseek-probe"))
            };
            var (acpCode, help, _) = await CliProcessHelper.RunQuickProbeAsync(
                resolved, ["--profile", "acp", "--help"], timeoutMs: 8000, extraEnv: probeEnv);
            if (acpCode != 0 || !help.Contains("Agent Client Protocol", StringComparison.OrdinalIgnoreCase))
            {
                code = -1;
                stderr = "当前 dsh 不支持 ACP，请更新 DeepSeek Harness。";
            }
        }
        if (code == 0)
        {
            agent.Installed = true;
            agent.Version = FirstNonEmptyLine(stdout) ?? FirstNonEmptyLine(stderr) ?? "ready";
            agent.StatusMessage = "已就绪";
            var authTask = ProbeAuthStatusAsync(agent);
            var modelTask = CliModelDiscoveryService.DiscoverModelsAsync(agent, dataDirectory: Path.GetDirectoryName(_db.DbPath));
            await Task.WhenAll(authTask, modelTask);
            var (authStatus, authSummary) = authTask.Result;
            var (cliDef, availModels) = modelTask.Result;
            agent.AuthStatus = authStatus;
            agent.AuthSummary = authSummary;
            agent.CliDefaultModel = cliDef;
            agent.AvailableModels = availModels;
        }
        else
        {
            agent.Installed = false;
            agent.Version = string.Empty;
            agent.StatusMessage = FirstNonEmptyLine(stderr) ?? $"探测失败 (code={code})";
            agent.AuthStatus = "unknown";
            agent.AuthSummary = agent.StatusMessage;
            agent.CliDefaultModel = string.Empty;
            agent.AvailableModels = [];
        }
    }

    public static bool HasDirectCustomCredentials(AgentConfig agent)
    {
        if (!string.IsNullOrWhiteSpace(agent.CustomApiKey) || !string.IsNullOrWhiteSpace(agent.CustomBaseUrl))
            return true;
        if (agent.EnvVars is { Count: > 0 })
        {
            foreach (var (k, v) in agent.EnvVars)
            {
                if (string.IsNullOrWhiteSpace(v)) continue;
                var up = k.ToUpperInvariant();
                if (up.Contains("KEY", StringComparison.Ordinal) ||
                    up.Contains("TOKEN", StringComparison.Ordinal) ||
                    up.Contains("BASE_URL", StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    public static async Task<(string Status, string Summary)> ProbeAuthStatusAsync(AgentConfig agent)
    {
        if (DeepSeekHarness.IsAgent(agent.Id))
            return DeepSeekHarness.DescribeCredentials(agent);

        if (HasDirectCustomCredentials(agent))
        {
            var modelNote = string.IsNullOrWhiteSpace(agent.DefaultModel) ? "" : $" · 模型 {agent.DefaultModel}";
            return ("custom_api", $"自定义模型直连（免登录{modelNote}）");
        }

        var id = agent.Id.ToLowerInvariant();
        if (id == "claude")
        {
            var (code, stdout, stderr) = await CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, ["auth", "status"], timeoutMs: 8000);
            return ParseClaudeAuthStatus(code, stdout + "\n" + stderr);
        }
        if (id == "codex")
        {
            var (code, stdout, stderr) = await CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, ["login", "status"], timeoutMs: 8000);
            return ParseCodexAuthStatus(code, stdout + "\n" + stderr);
        }
        if (id == "opencode")
        {
            var (code, stdout, stderr) = await CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, ["auth", "list"], timeoutMs: 8000);
            return ParseOpenCodeAuthList(code, stdout + "\n" + stderr);
        }
        if (id is "qoder" or "qoder_cn")
        {
            var (code, stdout, stderr) = await CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, ["status"], timeoutMs: 8000);
            return ParseQoderStatus(code, stdout + "\n" + stderr);
        }
        if (id == "kimi")
        {
            var (code, stdout, stderr) = await CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, ["provider", "list"], timeoutMs: 8000);
            return ParseKimiProviders(code, stdout + "\n" + stderr);
        }

        // Check standard local credential hints on disk without running heavy interactive shells
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (id == "antigravity")
        {
            var settingsFile = Path.Combine(home, ".gemini", "antigravity-cli", "settings.json");
            if (File.Exists(settingsFile))
            {
                try
                {
                    var txt = await File.ReadAllTextAsync(settingsFile);
                    if (txt.Contains("\"modelProvider\"", StringComparison.OrdinalIgnoreCase) &&
                        txt.Contains("\"gemini\"", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY")))
                    {
                        return ("custom_api", "Gemini API Key 模式");
                    }
                }
                catch { }
            }
            if (Directory.Exists(Path.Combine(home, ".gemini", "antigravity")))
                return ("logged_in", "与本机 Antigravity 共享认证凭据");
            return ("unknown", "已就绪（运行 agy 按需完成登录）");
        }
        if (id == "grok")
        {
            if (File.Exists(Path.Combine(home, ".grok", "auth.json")))
                return ("logged_in", "Grok 本地凭证已就绪");
            var (code, stdout, stderr) = await CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, ["models"], timeoutMs: 6000);
            if (code == 0)
            {
                var (_, _, notAuth) = CliModelDiscoveryService.ParseGrokModelsOutput(stdout + "\n" + stderr);
                return notAuth ? ("logged_out", "未登录 Grok 账户") : ("logged_in", "Grok CLI 已登录");
            }
            return ("unknown", "已就绪（按需原生登录）");
        }

        return ("unknown", "已就绪（按需原生登录或配自定义模型）");
    }

    public static (string Status, string Summary) ParseClaudeAuthStatus(int exitCode, string output)
    {
        try
        {
            var start = output.IndexOf('{');
            var end = output.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                using var doc = JsonDocument.Parse(output[start..(end + 1)]);
                var root = doc.RootElement;
                if (root.TryGetProperty("loggedIn", out var loggedProp) && loggedProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    if (loggedProp.GetBoolean())
                    {
                        var method = root.TryGetProperty("authMethod", out var mp) ? mp.GetString() : "logged_in";
                        return ("logged_in", $"已登录 Claude ({method})");
                    }
                    return ("logged_out", "未登录 Anthropic 账户");
                }
            }
        }
        catch
        {
            // fall through
        }
        if (output.Contains("loggedIn", StringComparison.OrdinalIgnoreCase) && output.Contains("true", StringComparison.OrdinalIgnoreCase))
            return ("logged_in", "已登录 Claude");
        return exitCode == 0 ? ("unknown", "按需登录") : ("logged_out", "未登录 Anthropic 账户");
    }

    public static (string Status, string Summary) ParseCodexAuthStatus(int exitCode, string output)
    {
        var line = FirstNonEmptyLine(output) ?? string.Empty;
        if (output.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) || exitCode != 0)
            return ("logged_out", string.IsNullOrEmpty(line) ? "未登录 OpenAI / ChatGPT" : line);
        if (output.Contains("Logged in", StringComparison.OrdinalIgnoreCase))
            return ("logged_in", line);
        return ("unknown", string.IsNullOrEmpty(line) ? "按需登录" : line);
    }

    public static (string Status, string Summary) ParseOpenCodeAuthList(int exitCode, string output)
    {
        if (exitCode != 0)
            return ("unknown", "按需登录 OpenCode");

        var clean = CliModelDiscoveryService.StripAnsi(output);
        var lines = clean.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("•", StringComparison.Ordinal) || l.StartsWith("-", StringComparison.Ordinal))
            .Select(l => l.TrimStart('•', '-', ' ').Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l) && !l.Contains("credential", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (lines.Count > 0)
            return ("logged_in", $"已配置 {lines.Count} 个供应商 ({string.Join(", ", lines.Take(2))})");

        if (clean.Contains("0 credentials", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("no credentials", StringComparison.OrdinalIgnoreCase))
            return ("logged_out", "未绑定 OpenCode 供应商凭证");

        return ("unknown", "已就绪（可在下方绑定或直连）");
    }

    public static (string Status, string Summary) ParseQoderStatus(int exitCode, string output)
    {
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("Account:", StringComparison.OrdinalIgnoreCase)) continue;
            var val = line["Account:".Length..].Trim();
            if (val.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(val))
                return ("logged_out", "未登录 Qoder 账户");
            return ("logged_in", $"已登录 Qoder ({val})");
        }
        return exitCode == 0 ? ("unknown", "已就绪（按需登录）") : ("logged_out", "未登录 Qoder");
    }

    public static (string Status, string Summary) ParseKimiProviders(int exitCode, string output)
    {
        var kimiToml = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kimi", "config.toml");
        if (exitCode == 0 && !output.Contains("No providers", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(output))
            return ("logged_in", "Kimi CLI 已配置凭证/供应商");
        if (File.Exists(kimiToml))
            return ("logged_in", "已检测到 ~/.kimi/config.toml");
        return ("logged_out", "未登录 Kimi 账户");
    }

    private static string ResolveDefaultCommand(CliCatalogEntry entry) => entry.Id switch
    {
        DeepSeekHarness.Id => DeepSeekHarness.FindCommand(),
        "kimi" => FindKimiBinary(),
        "antigravity" => FindAntigravityBinary(),
        "grok" => FindGrokBinary(),
        "qoder_cn" => FindQoderCnBinary(),
        "codely" => FindCodelyBinary(),
        _ => CliProcessHelper.FindOnPath(entry.DefaultCommand) ?? entry.DefaultCommand
    };

    private static string FindKimiBinary()
    {
        var onPath = CliProcessHelper.FindOnPath("kimi");
        if (onPath is not null) return onPath;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var defaultPath = Path.Combine(home, ".kimi-code", "bin", OperatingSystem.IsWindows() ? "kimi.exe" : "kimi");
        return File.Exists(defaultPath) ? defaultPath : "kimi";
    }

    private static string FindAntigravityBinary()
    {
        var onPath = CliProcessHelper.FindOnPath("agy") ?? CliProcessHelper.FindOnPath("antigravity");
        if (onPath is not null) return onPath;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            Path.Combine(localApp, "agy", "bin", "agy.exe"),
            Path.Combine(home, ".local", "bin", "agy.exe"),
            Path.Combine(home, ".gemini", "antigravity-cli", "bin", "agy.exe"),
            Path.Combine(localApp, "Programs", "antigravity", "bin", "agy.exe"),
            Path.Combine(localApp, "Programs", "antigravity", "resources", "bin", "agy.exe")
        };
        return candidates.FirstOrDefault(File.Exists) ?? "agy";
    }

    private static string FindGrokBinary()
    {
        var onPath = CliProcessHelper.FindOnPath("grok");
        if (onPath is not null) return onPath;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var def = Path.Combine(home, ".grok", "bin", "grok.exe");
        return File.Exists(def) ? def : "grok";
    }

    private static string FindQoderCnBinary()
    {
        var onPath = CliProcessHelper.FindOnPath("qoderclicn");
        if (onPath is not null) return onPath;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var def = Path.Combine(home, ".qoder-cn", "bin", "qoderclicn", "qoderclicn.exe");
        return File.Exists(def) ? def : "qoderclicn";
    }

    private static string FindCodelyBinary()
    {
        var onPath = CliProcessHelper.FindOnPath("codely");
        if (onPath is not null) return onPath;

        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            Path.Combine(localApp, "Programs", "Tuanjie Cowork", "cli", "bin", "win32-x64", "codely.exe"),
            @"D:\Users\12133\AppData\Local\Programs\Tuanjie Cowork\cli\bin\win32-x64\codely.exe"
        };
        return candidates.FirstOrDefault(File.Exists) ?? "codely";
    }

    private static string? FirstNonEmptyLine(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!string.IsNullOrWhiteSpace(line))
                return line.Length > 80 ? line[..80] : line;
        }
        return null;
    }
}
