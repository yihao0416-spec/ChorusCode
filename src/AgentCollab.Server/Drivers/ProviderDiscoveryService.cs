using System.Collections.Concurrent;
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

    public async Task<List<AgentConfig>> DiscoverAndSyncAsync(CancellationToken ct = default)
    {
        await _discovery.WaitAsync(ct);
        try
        {
            Error = null;
            return await DiscoverAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Error = ex.Message; throw; }
        finally { _pending.Clear(); _discovery.Release(); }
    }

    private async Task<List<AgentConfig>> DiscoverAsync(CancellationToken ct)
    {
        CliProcessHelper.RefreshProcessPathFromWindowsRegistry();
        var existing = _db.GetAgents().ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);

        var catalog = CliCatalog.All.ToDictionary(entry => entry.Id, StringComparer.OrdinalIgnoreCase);
        var ids = catalog.Keys.Concat(existing.Values.Where(a => a.IsCustom && !catalog.ContainsKey(a.Id))
            .Select(a => a.Id)).ToList();
        var localReads = new ModelConfigFiles(ct);
        var errors = new ConcurrentQueue<string>();
        foreach (var id in ids) _pending[id] = 0;
        await Task.WhenAll(ids.Select(async id =>
        {
            try
            {
                var entry = catalog.GetValueOrDefault(id);
                var original = existing.GetValueOrDefault(id);
                var agent = original?.Clone() ?? new AgentConfig
                {
                    Id = id, Name = entry!.Name, Handle = entry.Handle, Driver = entry.Driver,
                    PermissionMode = entry.PermissionMode, Color = entry.Color
                };
                if (entry is not null)
                {
                    agent.IsCustom = false;
                    if (agent.CommandArgs.Count == 0) agent.CommandArgs = [.. entry.DefaultArgs];
                    // Migrate the legacy Antigravity ACP preset to the native stream driver.
                    if (id == "antigravity" && agent.Driver == AgentDriverType.Acp &&
                        agent.CommandArgs is [var arg] && arg.Equals("acp", StringComparison.OrdinalIgnoreCase))
                    {
                        agent.Driver = AgentDriverType.StreamJson;
                        agent.CommandArgs = [];
                    }
                }
                await ProbeAndSaveAsync(agent, original, entry, localReads, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { errors.Enqueue($"{id}: {ex.Message}"); }
            finally { _pending.TryRemove(id, out _); }
        }));
        ct.ThrowIfCancellationRequested();
        if (!errors.IsEmpty) Error = string.Join("；", errors.Take(5));
        return _db.GetAgents();
    }

    public async Task<AgentConfig?> ProbeSingleAgentAsync(string agentId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var original = _db.GetAgent(agentId);
        if (original is null) return null;
        if (original.Driver != AgentDriverType.OpenAiCompatible)
            CliProcessHelper.RefreshProcessPathFromWindowsRegistry();
        var agent = original.Clone();
        return await ProbeAndSaveAsync(agent, original, CliCatalog.Find(agent.Id), new ModelConfigFiles(ct), ct) ? agent : _db.GetAgent(agentId);
    }

    private async Task<bool> ProbeAndSaveAsync(AgentConfig agent, AgentConfig? original, CliCatalogEntry? entry,
        ModelConfigFiles localReads, CancellationToken ct)
    {
        await ProbeAgentInstallAndAuthAsync(agent, entry, localReads, ct);
        ct.ThrowIfCancellationRequested();
        CliCatalog.Enrich(agent);
        return _db.SaveAgentProbe(agent, original);
    }

    private async Task ProbeAgentInstallAndAuthAsync(AgentConfig agent, CliCatalogEntry? entry,
        ModelConfigFiles localReads, CancellationToken ct)
    {
        if (agent.Driver == AgentDriverType.OpenAiCompatible)
        {
            agent.Installed = CliModelDiscoveryService.TryGetModelListUrls(agent.CustomBaseUrl, agent.Protocol, out _);
            agent.Version = "OpenAI-compatible API";
            agent.StatusMessage = agent.Installed ? "API 配置已就绪" : "请配置 Base URL";
            agent.AuthStatus = string.IsNullOrWhiteSpace(agent.CustomApiKey) ? "logged_out" : "custom_api";
            agent.AuthSummary = string.IsNullOrWhiteSpace(agent.CustomApiKey) ? "请配置 API Key" : "已配置 API Key";
            var (model, models) = await CliModelDiscoveryService.DiscoverModelsAsync(agent, ct);
            agent.CliDefaultModel = model;
            agent.AvailableModels = models;
            return;
        }
        var resolved = CliProcessHelper.FindOnPath(agent.CommandPath);
        if (resolved is null && entry is not null)
        {
            (string Command, string? Resolved) fallback = ResolveDefaultCommand(entry);
            agent.CommandPath = fallback.Command;
            resolved = fallback.Resolved;
        }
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
            var (cfgDef, cfgModels) = await CliModelDiscoveryService.DiscoverModelsCoreAsync(agent, ct, null, null, null, localReads);
            agent.CliDefaultModel = cfgDef;
            agent.AvailableModels = cfgModels;
            return;
        }

        agent.CommandPath = resolved;
        var (code, stdout, stderr) = await CliProcessHelper.RunQuickProbeAsync(resolved, ["--version"], timeoutMs: 8000, ct: ct);
        if (code == 0 && DeepSeekHarness.IsAgent(agent.Id))
        {
            var probeEnv = new Dictionary<string, string>
            {
                ["DSH_HOME"] = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_db.DbPath) ?? ".", "deepseek-probe"))
            };
            var (acpCode, help, _) = await CliProcessHelper.RunQuickProbeAsync(
                resolved, ["--profile", "acp", "--help"], timeoutMs: 8000, extraEnv: probeEnv, ct: ct);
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
            Lazy<Task<(int ExitCode, string Stdout, string Stderr)>>? grokModelsProbe = string.Equals(agent.Id, "grok", StringComparison.OrdinalIgnoreCase)
                ? new Lazy<Task<(int ExitCode, string Stdout, string Stderr)>>(
                    () => CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, ["models"], timeoutMs: 7000, ct: ct))
                : null;
            var authTask = ProbeAuthStatusCoreAsync(agent, grokModelsProbe, homeDirectory: null, ct, localReads);
            var modelTask = CliModelDiscoveryService.DiscoverModelsCoreAsync(
                agent, ct, Path.GetDirectoryName(_db.DbPath), homeDirectory: null, grokModelsProbe, localReads);
            await Task.WhenAll(authTask, modelTask);
            var (authStatus, authSummary) = await authTask;
            var (cliDef, availModels) = await modelTask;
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
        return agent.EnvVars.Any(kv => !string.IsNullOrWhiteSpace(kv.Value) &&
            (kv.Key.Contains("KEY", StringComparison.OrdinalIgnoreCase) ||
             kv.Key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) ||
             kv.Key.Contains("BASE_URL", StringComparison.OrdinalIgnoreCase)));
    }

    public static Task<(string Status, string Summary)> ProbeAuthStatusAsync(AgentConfig agent)
        => ProbeAuthStatusCoreAsync(agent, grokModelsProbe: null, homeDirectory: null);

    internal static async Task<(string Status, string Summary)> ProbeAuthStatusCoreAsync(
        AgentConfig agent,
        Lazy<Task<(int ExitCode, string Stdout, string Stderr)>>? grokModelsProbe,
        string? homeDirectory,
        CancellationToken ct = default,
        ModelConfigFiles? localReads = null)
    {
        ct.ThrowIfCancellationRequested();
        if (DeepSeekHarness.IsAgent(agent.Id))
            return DeepSeekHarness.DescribeCredentials(agent);

        if (HasDirectCustomCredentials(agent))
        {
            var modelNote = string.IsNullOrWhiteSpace(agent.DefaultModel) ? "" : $" · 模型 {agent.DefaultModel}";
            return ("custom_api", $"自定义模型直连（免登录{modelNote}）");
        }

        async Task<(string, string)> Probe(string[] args, Func<int, string, (string, string)> parse)
        {
            var (code, stdout, stderr) = await CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, args, timeoutMs: 8000, ct: ct);
            return parse(code, stdout + "\n" + stderr);
        }
        var id = agent.Id.ToLowerInvariant();
        switch (id)
        {
            case "claude": return await Probe(["auth", "status"], ParseClaudeAuthStatus);
            case "codex": return await Probe(["login", "status"], ParseCodexAuthStatus);
            case "opencode": return await Probe(["auth", "list"], ParseOpenCodeAuthList);
            case "qoder" or "qoder_cn": return await Probe(["status"], ParseQoderStatus);
            case "kimi": return await Probe(["provider", "list"], ParseKimiProviders);
        }

        // Check standard local credential hints on disk without running heavy interactive shells
        var home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (id == "antigravity")
        {
            var settingsFile = CliModelDiscoveryService.AntigravitySettingsPath(home);
            if (await (localReads ?? new ModelConfigFiles(ct)).ReadAsync(settingsFile) is { } txt &&
                txt.Contains("\"modelProvider\"", StringComparison.OrdinalIgnoreCase) &&
                txt.Contains("\"gemini\"", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY")))
            {
                return ("custom_api", "Gemini API Key 模式");
            }
            if (Directory.Exists(Path.Combine(home, ".gemini", "antigravity")))
                return ("logged_in", "与本机 Antigravity 共享认证凭据");
            return ("unknown", "已就绪（运行 agy 按需完成登录）");
        }
        if (id == "grok")
        {
            if (File.Exists(Path.Combine(home, ".grok", "auth.json")))
                return ("logged_in", "Grok 本地凭证已就绪");
            var probeTask = grokModelsProbe?.Value
                ?? CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, ["models"], timeoutMs: 6000, ct: ct);
            var (code, stdout, stderr) = await probeTask;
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
                        var method = root.TryGetProperty("authMethod", out var mp) && mp.ValueKind == JsonValueKind.String
                            ? mp.GetString()
                            : "logged_in";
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
        var firstTwo = new List<string>(2);
        var count = 0;
        var remaining = clean.AsSpan();
        while (remaining.Length > 0)
        {
            var newline = remaining.IndexOf('\n');
            var raw = newline >= 0 ? remaining[..newline] : remaining;
            remaining = newline >= 0 ? remaining[(newline + 1)..] : ReadOnlySpan<char>.Empty;

            var line = raw.Trim();
            if (line.IsEmpty || (line[0] != '•' && line[0] != '-')) continue;

            var rest = line;
            while (rest.Length > 0 && (rest[0] == '•' || rest[0] == '-' || rest[0] == ' '))
                rest = rest[1..];
            rest = rest.Trim();
            if (rest.IsEmpty || rest.Contains("credential", StringComparison.OrdinalIgnoreCase)) continue;

            count++;
            if (firstTwo.Count < 2) firstTwo.Add(rest.ToString());
        }

        if (count > 0)
            return ("logged_in", $"已配置 {count} 个供应商 ({string.Join(", ", firstTwo)})");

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
        if (exitCode == 0 && !output.Contains("No providers", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(output))
            return ("logged_in", "Kimi CLI 已配置凭证/供应商");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (File.Exists(CliModelDiscoveryService.KimiConfigPath(home, legacy: true)))
            return ("logged_in", "已检测到 ~/.kimi/config.toml");
        if (File.Exists(CliModelDiscoveryService.KimiConfigPath(home)))
            return ("logged_in", "已检测到 ~/.kimi-code/config.toml");
        return ("logged_out", "未登录 Kimi 账户");
    }

    private static (string Command, string? Resolved) ResolveDefaultCommand(CliCatalogEntry entry)
    {
        (string Command, string? Resolved) Find(string fallback, string[] names, string[] files)
        {
            foreach (var name in names)
            {
                if (CliProcessHelper.FindOnPath(name) is { } onPath) return (onPath, onPath);
            }
            var local = files.FirstOrDefault(File.Exists);
            return local is null ? (fallback, null) : (local, local);
        }

        if (entry.Id == DeepSeekHarness.Id)
        {
            var dsh = CliProcessHelper.FindOnPath(DeepSeekHarness.FindCommand());
            return (dsh ?? entry.DefaultCommand, dsh);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return entry.Id switch
        {
            "kimi" => Find("kimi", ["kimi"], [Path.Combine(home, ".kimi-code", "bin", OperatingSystem.IsWindows() ? "kimi.exe" : "kimi")]),
            "antigravity" => Find("agy", ["agy", "antigravity"], [
                Path.Combine(localApp, "agy", "bin", "agy.exe"),
                Path.Combine(home, ".local", "bin", "agy.exe"),
                Path.Combine(home, ".gemini", "antigravity-cli", "bin", "agy.exe"),
                Path.Combine(localApp, "Programs", "antigravity", "bin", "agy.exe"),
                Path.Combine(localApp, "Programs", "antigravity", "resources", "bin", "agy.exe")
            ]),
            "grok" => Find("grok", ["grok"], [Path.Combine(home, ".grok", "bin", "grok.exe")]),
            "qoder_cn" => Find("qoderclicn", ["qoderclicn"], [Path.Combine(home, ".qoder-cn", "bin", "qoderclicn", "qoderclicn.exe")]),
            "codely" => Find("codely", ["codely"], [Path.Combine(localApp, "Programs", "Tuanjie Cowork", "cli", "bin", "win32-x64", "codely.exe")]),
            _ => Find(entry.DefaultCommand, [entry.DefaultCommand], [])
        };
    }

    private static string? FirstNonEmptyLine(string text)
    {
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (!line.IsEmpty) return line.Length > 80 ? line[..80].ToString() : line.ToString();
        }
        return null;
    }
}
