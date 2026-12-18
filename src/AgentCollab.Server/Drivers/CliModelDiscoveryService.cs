using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Discovers each CLI's active default model and configured/available model list from
/// its local config files, native list-models CLI subcommands, and optional direct CustomBaseUrl /models endpoints.
/// </summary>
public static partial class CliModelDiscoveryService
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(4) };

    private static readonly HttpClient RelayHttp = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(12) };

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiRegex();

    [GeneratedRegex("""^model\s*=\s*["']([^"']+)["']""", RegexOptions.Multiline)]
    private static partial Regex CodexModelRegex();

    [GeneratedRegex("""^model_catalog_json\s*=\s*["']([^"']+)["']""", RegexOptions.Multiline)]
    private static partial Regex CodexCatalogRegex();

    [GeneratedRegex("""^default_model\s*=\s*["']([^"']+)["']""", RegexOptions.Multiline)]
    private static partial Regex KimiDefaultModelRegex();

    [GeneratedRegex("""^\[models\."([^"]+)"\]""", RegexOptions.Multiline)]
    private static partial Regex KimiModelSectionRegex();

    public static string StripAnsi(string text)
        => string.IsNullOrEmpty(text) ? string.Empty : AnsiRegex().Replace(text, string.Empty);

    public static async Task<(string CliDefaultModel, List<AgentModelOption> Models)> DiscoverModelsAsync(
        AgentConfig agent,
        CancellationToken ct = default,
        string? dataDirectory = null)
    {
        if (DeepSeekHarness.IsAgent(agent.Id))
            return agent.Installed
                ? await AcpAgentDriver.ProbeHarnessModelsAsync(agent, dataDirectory, ct)
                : (string.Empty, DeepSeekHarness.SuggestedModels());

        if (agent.Driver == AgentDriverType.OpenAiCompatible)
        {
            var (models, status, _) = await ProbeRelayModelsAsync(agent, ct);
            var def = string.IsNullOrWhiteSpace(agent.DefaultModel) ? models.FirstOrDefault()?.Id ?? "" : agent.DefaultModel.Trim();
            agent.ModelDiscoveryStatus = status;
            return (def, models.Select(m => m with { IsCliDefault = m.Id.Equals(def, StringComparison.OrdinalIgnoreCase) }).ToList());
        }

        var items = new List<AgentModelOption>();
        var cliDefault = string.Empty;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var id = agent.Id.ToLowerInvariant();

        // 1. If user configured a direct custom Base URL, probe its OpenAI-compatible /models endpoint first
        if (!string.IsNullOrWhiteSpace(agent.CustomBaseUrl))
        {
            var apiModels = await ProbeEndpointModelsAsync(agent.CustomBaseUrl, agent.CustomApiKey, ct);
            items.AddRange(apiModels);
        }

        // 2. Discover local CLI configs / native model commands (best-effort, never throw)
        try
        {
            if (id == "claude" || agent.Driver == AgentDriverType.Claude)
            {
                var p = Path.Combine(home, ".claude", "settings.json");
                if (File.Exists(p))
                {
                    var (def, list) = ParseClaudeSettingsJson(await File.ReadAllTextAsync(p, ct));
                    if (!string.IsNullOrWhiteSpace(def)) cliDefault = def;
                    items.AddRange(list);
                }
                AddClaudeModelIfMissing(items, "sonnet", "sonnet (Claude 别名)", "claude");
                AddClaudeModelIfMissing(items, "opus", "opus (Claude 别名)", "claude");
                AddClaudeModelIfMissing(items, "haiku", "haiku (Claude 别名)", "claude");
            }
            else if (id == "codex" || agent.Driver == AgentDriverType.Codex)
            {
                var codexDir = Path.Combine(home, ".codex");
                var tomlPath = Path.Combine(codexDir, "config.toml");
                string? catalogFile = null;
                if (File.Exists(tomlPath))
                {
                    var (def, cat, list) = ParseCodexConfigToml(await File.ReadAllTextAsync(tomlPath, ct));
                    if (!string.IsNullOrWhiteSpace(def)) cliDefault = def;
                    catalogFile = cat;
                    items.AddRange(list);
                }

                var candidates = new List<string>();
                if (!string.IsNullOrWhiteSpace(catalogFile))
                {
                    candidates.Add(Path.IsPathRooted(catalogFile) ? catalogFile : Path.Combine(codexDir, catalogFile));
                }
                candidates.Add(Path.Combine(codexDir, "models_cache.json"));

                foreach (var cPath in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!File.Exists(cPath)) continue;
                    items.AddRange(ParseCodexModelsJson(await File.ReadAllTextAsync(cPath, ct)));
                }
            }
            else if (id == "kimi")
            {
                foreach (var kPath in new[] { Path.Combine(home, ".kimi-code", "config.toml"), Path.Combine(home, ".kimi", "config.toml") })
                {
                    if (!File.Exists(kPath)) continue;
                    var (def, list) = ParseKimiConfigToml(await File.ReadAllTextAsync(kPath, ct));
                    if (!string.IsNullOrWhiteSpace(def)) cliDefault = def;
                    items.AddRange(list);
                }
            }
            else if (id == "opencode" || agent.Driver == AgentDriverType.OpenCode)
            {
                var ocJson = Path.Combine(home, ".config", "opencode", "opencode.json");
                if (File.Exists(ocJson))
                {
                    var (def, list) = ParseOpenCodeJson(await File.ReadAllTextAsync(ocJson, ct));
                    if (!string.IsNullOrWhiteSpace(def)) cliDefault = def;
                    items.AddRange(list);
                }
                if (agent.Installed)
                {
                    var (code, stdout, stderr) = await CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, ["models"], timeoutMs: 7000);
                    if (code == 0)
                        items.AddRange(ParseOpenCodeModelsOutput(stdout + "\n" + stderr));
                }
            }
            else if (id == "grok")
            {
                if (agent.Installed)
                {
                    var (code, stdout, stderr) = await CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, ["models"], timeoutMs: 7000);
                    if (code == 0)
                    {
                        var (def, list, _) = ParseGrokModelsOutput(stdout + "\n" + stderr);
                        if (!string.IsNullOrWhiteSpace(def)) cliDefault = def;
                        items.AddRange(list);
                    }
                }
            }
            else if (id is "qoder" or "qoder_cn")
            {
                if (agent.Installed)
                {
                    var (code, stdout, stderr) = await CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, ["--list-models"], timeoutMs: 7000);
                    if (code == 0)
                    {
                        items.AddRange(ParseQoderModelsOutput(stdout + "\n" + stderr));
                    }
                }
            }
            else if (id == "codebuddy")
            {
                var cbPath = Path.Combine(home, ".codebuddy", "settings.json");
                if (File.Exists(cbPath))
                {
                    var (def, list) = ParseCodeBuddySettingsJson(await File.ReadAllTextAsync(cbPath, ct));
                    if (!string.IsNullOrWhiteSpace(def)) cliDefault = def;
                    items.AddRange(list);
                }
            }
            else if (id == "codely")
            {
                var cPath = Path.Combine(home, ".codely", "settings.json");
                if (File.Exists(cPath))
                {
                    var (def, list) = ParseCodelySettingsJson(await File.ReadAllTextAsync(cPath, ct));
                    if (!string.IsNullOrWhiteSpace(def)) cliDefault = def;
                    items.AddRange(list);
                }
            }
            else if (id == "antigravity")
            {
                var agySettings = Path.Combine(home, ".gemini", "antigravity-cli", "settings.json");
                if (File.Exists(agySettings))
                {
                    var (def, list) = ParseAntigravitySettingsJson(await File.ReadAllTextAsync(agySettings, ct));
                    if (!string.IsNullOrWhiteSpace(def)) cliDefault = def;
                    items.AddRange(list);
                }
                if (agent.Installed)
                {
                    var (code, stdout, stderr) = await CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, ["models"], timeoutMs: 7000);
                    if (code == 0)
                    {
                        items.AddRange(ParseAntigravityModelsOutput(stdout + "\n" + stderr));
                    }
                }
            }
        }
        catch
        {
            // Keep partial discovered models
        }

        if (string.IsNullOrWhiteSpace(cliDefault) && items.Count > 0)
            cliDefault = items[0].Id;

        return (cliDefault, MergeModelOptions(cliDefault, items));
    }

    internal static List<AgentModelOption> MergeModelOptions(string cliDefault, List<AgentModelOption> items)
    {
        // Settings often supply the label before the CLI catalog supplies the model's effort levels.
        var models = new List<AgentModelOption>();
        foreach (var group in items.Where(m => !string.IsNullOrWhiteSpace(m.Id)).GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
        {
            var first = group.First();
            var levels = group.FirstOrDefault(m => m.SupportedEfforts is { Count: > 0 })?.SupportedEfforts;
            var isDefault = group.Key.Equals(cliDefault, StringComparison.OrdinalIgnoreCase);
            models.Add(first with { Id = isDefault ? cliDefault : first.Id, IsCliDefault = isDefault, SupportedEfforts = levels });
        }
        if (!string.IsNullOrWhiteSpace(cliDefault) && !models.Any(m => m.IsCliDefault))
            models.Add(new(cliDefault, cliDefault, "default", IsCliDefault: true));
        return models.OrderByDescending(m => m.IsCliDefault).Take(80).ToList();
    }

    private static List<string>? ReadEffortLevels(JsonElement model)
    {
        if (model.ValueKind != JsonValueKind.Object ||
            !(model.TryGetProperty("supported_reasoning_levels", out var levels) || model.TryGetProperty("supportedEfforts", out levels)) ||
            levels.ValueKind != JsonValueKind.Array) return null;

        var supported = new HashSet<string>();
        foreach (var item in levels.EnumerateArray())
        {
            var value = item;
            if (item.ValueKind == JsonValueKind.Object && !item.TryGetProperty("effort", out value)) continue;
            if (value.ValueKind != JsonValueKind.String) continue;
            var level = ReasoningEfforts.Normalize(value.GetString());
            if (level != ReasoningEfforts.Auto) supported.Add(level);
        }
        return supported.Count == 0 ? null : ReasoningEfforts.OrderedLevels.Where(supported.Contains).ToList();
    }

    public static (string DefaultModel, List<AgentModelOption> Models) ParseClaudeSettingsJson(string json)
    {
        var list = new List<AgentModelOption>();
        var def = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("model", out var mProp) && mProp.ValueKind == JsonValueKind.String)
            {
                def = mProp.GetString()?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(def))
                    AddClaudeModelIfMissing(list, def, def, "claude-settings");
            }

            if (root.TryGetProperty("modelPicker", out var mp) && mp.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in mp.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                    foreach (var item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var mid = item.TryGetProperty("model", out var im) ? im.GetString()?.Trim() : null;
                        if (!string.IsNullOrWhiteSpace(mid))
                        {
                            var label = item.TryGetProperty("label", out var il) && il.ValueKind == JsonValueKind.String
                                ? il.GetString()
                                : null;
                            AddClaudeModelIfMissing(list, mid, label, "modelPicker", ReadEffortLevels(item));
                        }
                    }
                }
            }

            if (root.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "ANTHROPIC_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL", "ANTHROPIC_DEFAULT_OPUS_MODEL", "ANTHROPIC_DEFAULT_HAIKU_MODEL" })
                {
                    if (env.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                    {
                        var mid = val.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(mid))
                        {
                            if (key == "ANTHROPIC_MODEL" && string.IsNullOrEmpty(def)) def = mid;
                            AddClaudeModelIfMissing(list, mid, mid, "claude-env");
                        }
                    }
                }

                // CLAUDE_CODE_MODEL_CAPABILITIES is metadata about configured models (for example context limits),
                // not a picker list. Some gateways also put internal routing keys there; never expose those as models.
            }
        }
        catch
        {
            // Ignore malformed JSON
        }
        return (def, list);
    }

    public static (string DefaultModel, string? CatalogFile, List<AgentModelOption> Models) ParseCodexConfigToml(string toml)
    {
        var def = string.Empty;
        string? catalog = null;
        var list = new List<AgentModelOption>();
        var m = CodexModelRegex().Match(toml);
        if (m.Success)
        {
            def = m.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(def))
                AddIfMissing(list, def, def, "codex-config");
        }
        var cm = CodexCatalogRegex().Match(toml);
        if (cm.Success)
            catalog = cm.Groups[1].Value.Trim();
        return (def, catalog, list);
    }

    public static List<AgentModelOption> ParseCodexModelsJson(string json)
    {
        var list = new List<AgentModelOption>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("models", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var item in arr.EnumerateArray())
            {
                var slug = item.TryGetProperty("slug", out var sp) ? sp.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(slug))
                    slug = item.TryGetProperty("id", out var ip) ? ip.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(slug)) continue;

                var disp = item.TryGetProperty("display_name", out var dp) ? dp.GetString()?.Trim() : null;
                var label = !string.IsNullOrWhiteSpace(disp) && !string.Equals(disp, slug, StringComparison.OrdinalIgnoreCase)
                    ? $"{slug} ({disp})"
                    : slug;
                AddIfMissing(list, slug, label, "codex-catalog", ReadEffortLevels(item));
                if (list.Count >= 60) break;
            }
        }
        catch { }
        return list;
    }

    public static (string DefaultModel, List<AgentModelOption> Models) ParseKimiConfigToml(string toml)
    {
        var def = string.Empty;
        var list = new List<AgentModelOption>();
        foreach (Match dm in KimiDefaultModelRegex().Matches(toml))
        {
            def = dm.Groups[1].Value.Trim();
        }
        if (!string.IsNullOrWhiteSpace(def))
            AddIfMissing(list, def, def, "kimi-config");

        foreach (Match sm in KimiModelSectionRegex().Matches(toml))
        {
            var id = sm.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(id))
                AddIfMissing(list, id, id, "kimi-config");
        }
        return (def, list);
    }

    public static (string DefaultModel, List<AgentModelOption> Models) ParseOpenCodeJson(string json)
    {
        var def = string.Empty;
        var list = new List<AgentModelOption>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("model", out var mp) && mp.ValueKind == JsonValueKind.String)
            {
                def = mp.GetString()?.Trim() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(def))
                    AddIfMissing(list, def, def, "opencode-config");
            }
        }
        catch { }
        return (def, list);
    }

    public static List<AgentModelOption> ParseAntigravityModelsOutput(string output)
    {
        var clean = StripAnsi(output);
        var list = new List<AgentModelOption>();
        foreach (var raw in clean.Split('\n'))
        {
            var line = raw.Trim();
            if (string.IsNullOrWhiteSpace(line) ||
                line.StartsWith("Fetching", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Available", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var tab = line.IndexOf('\t');
            if (tab > 0)
            {
                var id = line[..tab].Trim();
                var disp = line[(tab + 1)..].Trim();
                if (!string.IsNullOrWhiteSpace(id))
                    AddIfMissing(list, id, string.IsNullOrWhiteSpace(disp) ? id : $"{disp} ({id})", "agy-cli");
            }
            else if (!line.Contains(' '))
            {
                AddIfMissing(list, line, line, "agy-cli");
            }
        }

        // Annotate suffixed model variants (e.g. gemini-4-neon-low/medium/high/xhigh) with sibling efforts
        var byBase = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var opt in list)
        {
            var (baseName, tag) = ReasoningEffortResolver.SplitTrailingEffortTag(opt.Id);
            if (tag is null || string.IsNullOrEmpty(baseName)) continue;
            if (!byBase.TryGetValue(baseName, out var tags))
            {
                tags = [];
                byBase[baseName] = tags;
            }
            if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                tags.Add(tag);
        }
        for (var i = 0; i < list.Count; i++)
        {
            var (baseName, tag) = ReasoningEffortResolver.SplitTrailingEffortTag(list[i].Id);
            if (tag is not null && byBase.TryGetValue(baseName, out var tags) && tags.Count > 0)
            {
                var ordered = ReasoningEfforts.OrderedLevels
                    .Where(l => tags.Contains(l, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                list[i] = list[i] with { SupportedEfforts = ordered };
            }
        }
        return list;
    }

    public static List<AgentModelOption> ParseOpenCodeModelsOutput(string output)
    {
        var clean = StripAnsi(output);
        var list = new List<AgentModelOption>();
        foreach (var raw in clean.Split('\n'))
        {
            var line = raw.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.Contains(' ')) continue;
            AddIfMissing(list, line, line, "cli-models");
            if (list.Count >= 80) break;
        }
        return list;
    }

    public static (string DefaultModel, List<AgentModelOption> Models, bool NotAuthenticated) ParseGrokModelsOutput(string output)
    {
        var clean = StripAnsi(output);
        var def = string.Empty;
        var list = new List<AgentModelOption>();
        var notAuth = clean.Contains("not authenticated", StringComparison.OrdinalIgnoreCase);

        foreach (var raw in clean.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Default model:", StringComparison.OrdinalIgnoreCase))
            {
                def = line["Default model:".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(def))
                    AddIfMissing(list, def, def, "grok-cli");
            }
            else if (line.StartsWith("* ", StringComparison.Ordinal) || line.StartsWith("- ", StringComparison.Ordinal))
            {
                var val = line[2..].Trim();
                if (val.EndsWith("(default)", StringComparison.OrdinalIgnoreCase))
                {
                    val = val[..^"(default)".Length].Trim();
                    if (string.IsNullOrWhiteSpace(def)) def = val;
                }
                if (!string.IsNullOrWhiteSpace(val))
                    AddIfMissing(list, val, val, "grok-cli");
            }
        }
        return (def, list, notAuth);
    }

    public static List<AgentModelOption> ParseQoderModelsOutput(string output)
    {
        var clean = StripAnsi(output);
        var list = new List<AgentModelOption>();
        foreach (var raw in clean.Split('\n'))
        {
            var line = raw.Trim();
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.Equals("MODEL", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) || line.Contains(' ')) continue;
            AddIfMissing(list, line, line, "qoder-cli");
        }
        return list;
    }

    public static (string DefaultModel, List<AgentModelOption> Models) ParseCodeBuddySettingsJson(string json)
    {
        var def = string.Empty;
        var list = new List<AgentModelOption>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("model", out var mp) && mp.ValueKind == JsonValueKind.String)
            {
                def = mp.GetString()?.Trim() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(def))
                    AddIfMissing(list, def, def, "codebuddy-settings");
            }
            if (root.TryGetProperty("customModels", out var cm) && cm.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in cm.EnumerateArray())
                {
                    var mid = item.TryGetProperty("model", out var m) ? m.GetString()?.Trim()
                        : item.TryGetProperty("id", out var idp) ? idp.GetString()?.Trim() : null;
                    if (!string.IsNullOrWhiteSpace(mid))
                        AddIfMissing(list, mid, mid, "codebuddy-settings");
                }
            }
        }
        catch { }
        return (def, list);
    }

    public static (string DefaultModel, List<AgentModelOption> Models) ParseCodelySettingsJson(string json)
    {
        var def = string.Empty;
        var list = new List<AgentModelOption>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            foreach (var key in new[] { "model", "flashModel", "multimodalModel" })
            {
                if (root.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String)
                {
                    var val = p.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        if (key == "model" && string.IsNullOrEmpty(def)) def = val;
                        AddIfMissing(list, val, val, "codely-settings");
                    }
                }
            }
            if (root.TryGetProperty("customModels", out var cm) && cm.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in cm.EnumerateArray())
                {
                    var mid = item.TryGetProperty("model", out var m) ? m.GetString()?.Trim() : null;
                    if (!string.IsNullOrWhiteSpace(mid))
                    {
                        if (string.IsNullOrEmpty(def)) def = mid;
                        AddIfMissing(list, mid, mid, "codely-custom");
                    }
                }
            }
        }
        catch { }
        return (def, list);
    }

    public static (string DefaultModel, List<AgentModelOption> Models) ParseAntigravitySettingsJson(string json)
    {
        var def = string.Empty;
        var list = new List<AgentModelOption>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("model", out var mp) && mp.ValueKind == JsonValueKind.String)
            {
                def = mp.GetString()?.Trim() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(def))
                    AddIfMissing(list, def, def, "agy-settings");
            }
            if (root.TryGetProperty("customModelsConfig", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
            {
                if (cfg.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        var mid = item.ValueKind == JsonValueKind.String
                            ? item.GetString()?.Trim()
                            : (item.TryGetProperty("id", out var idp) ? idp.GetString()?.Trim()
                                : item.TryGetProperty("model", out var mp2) ? mp2.GetString()?.Trim() : null);
                        if (!string.IsNullOrWhiteSpace(mid))
                            AddIfMissing(list, mid, mid, "agy-custom");
                    }
                }
            }
        }
        catch { }
        return (def, list);
    }

    internal static async Task<(List<AgentModelOption> Models, string Status, string? SuggestedEndpoint)> ProbeRelayModelsAsync(AgentConfig agent, CancellationToken ct)
    {
        var models = new List<AgentModelOption>();
        var protocol = ModelProviderProtocols.Normalize(agent.Protocol);
        List<Uri> urls;
        if (protocol == ModelProviderProtocols.OpenAiCompletions)
        {
            if (!OpenAiCompatibleDriver.TryGetEndpoints(agent.CustomBaseUrl, out _, out urls))
                return (models, "API 端点地址无效。", null);
        }
        else if (!ModelProviderRouting.TryNormalizeEndpoints(agent.CustomBaseUrl, protocol, out _, out urls, out _))
        {
            return (models, "API 端点地址无效。", null);
        }

        var failures = new List<string>();
        string? suggestedRedirect = null;
        foreach (var url in urls)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(agent.CustomApiKey))
                {
                    if (protocol == ModelProviderProtocols.AnthropicMessages)
                    {
                        req.Headers.TryAddWithoutValidation("x-api-key", agent.CustomApiKey);
                        req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                    }
                    else if (protocol == ModelProviderProtocols.Gemini)
                    {
                        req.Headers.TryAddWithoutValidation("x-goog-api-key", agent.CustomApiKey);
                    }
                    else
                    {
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", agent.CustomApiKey);
                    }
                }
                else if (protocol == ModelProviderProtocols.AnthropicMessages)
                {
                    req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                }

                using var response = await RelayHttp.SendAsync(req, ct);
                if (!response.IsSuccessStatusCode)
                {
                    var code = (int)response.StatusCode;
                    if (code is 301 or 302 or 307 or 308 && response.Headers.Location is { } loc)
                    {
                        var resolvedLoc = loc.IsAbsoluteUri ? loc : new Uri(url, loc);
                        var safeLoc = CredentialRedactor.Redact(resolvedLoc.GetLeftPart(UriPartial.Path), agent);
                        suggestedRedirect ??= safeLoc;
                        failures.Add($"HTTP {code} 重定向，建议改用 {safeLoc}");
                    }
                    else
                    {
                        failures.Add($"HTTP {code}");
                    }
                    if (code is 401 or 403) break;
                    continue;
                }
                using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    (doc.RootElement.TryGetProperty("data", out var items) || doc.RootElement.TryGetProperty("models", out items)) &&
                    items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in items.EnumerateArray())
                    {
                        var value = item;
                        if (item.ValueKind == JsonValueKind.Object && !item.TryGetProperty("id", out value) &&
                            !item.TryGetProperty("name", out value)) continue;
                        if (value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } rawId)
                        {
                            var id = protocol == ModelProviderProtocols.Gemini && rawId.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                                ? rawId["models/".Length..]
                                : rawId;
                            if (id.Length > 0) AddIfMissing(models, id, id, "custom-endpoint", ReadEffortLevels(item));
                        }
                    }
                }
                if (models.Count > 0) return (models, $"API 返回 {models.Count} 个模型", null);
                failures.Add("目录为空或格式不兼容");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { failures.Add("请求超时"); }
            catch (HttpRequestException) { failures.Add("网络连接失败"); }
            catch (System.IO.IOException) { failures.Add("读取响应失败"); }
            catch (JsonException) { failures.Add("响应不是有效 JSON"); }
        }
        return (models, $"未获取模型目录（{string.Join("、", failures.Distinct())}）；可手动填写模型 ID。", suggestedRedirect);
    }

    private static async Task<List<AgentModelOption>> ProbeEndpointModelsAsync(string baseUrl, string apiKey, CancellationToken ct)
    {
        var list = new List<AgentModelOption>();
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return list;

        var urls = trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase)
            ? new List<string> { trimmed }
            : trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? new List<string> { trimmed + "/models" }
                : new List<string> { trimmed + "/models", trimmed + "/v1/models" };

        foreach (var url in urls)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
                    req.Headers.TryAddWithoutValidation("x-api-key", apiKey.Trim());
                }
                using var resp = await SharedHttp.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) continue;
                var body = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in dataArr.EnumerateArray())
                    {
                        var mid = item.TryGetProperty("id", out var idp) ? idp.GetString()?.Trim() : null;
                        if (!string.IsNullOrWhiteSpace(mid))
                            AddIfMissing(list, mid, mid, "custom-endpoint", ReadEffortLevels(item));
                    }
                }
                else if (doc.RootElement.TryGetProperty("models", out var mArr) && mArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in mArr.EnumerateArray())
                    {
                        var mid = item.TryGetProperty("id", out var idp) ? idp.GetString()?.Trim()
                            : item.TryGetProperty("name", out var np) ? np.GetString()?.Trim() : null;
                        if (!string.IsNullOrWhiteSpace(mid))
                            AddIfMissing(list, mid, mid, "custom-endpoint", ReadEffortLevels(item));
                    }
                }
                if (list.Count > 0) break;
            }
            catch
            {
                // Ignore unreachable custom endpoints
            }
        }
        return list;
    }

    private static void AddIfMissing(List<AgentModelOption> list, string id, string label, string source, List<string>? supportedEfforts = null)
    {
        var idx = list.FindIndex(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            if (list[idx].SupportedEfforts is null && supportedEfforts is { Count: > 0 })
                list[idx] = list[idx] with { SupportedEfforts = supportedEfforts };
            return;
        }
        list.Add(new AgentModelOption(id, label, source, SupportedEfforts: supportedEfforts));
    }

    // Claude Code accepts a "[1m]" suffix to opt into the larger context window. It is a context selector,
    // not a different model, so drop it only when comparing identities and keep the original id for selection.
    private static string ClaudeModelIdentity(string id)
    {
        var trimmed = id.Trim();
        const string contextSuffix = "[1m]";
        return trimmed.EndsWith(contextSuffix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^contextSuffix.Length].TrimEnd()
            : trimmed;
    }

    private static void AddClaudeModelIfMissing(List<AgentModelOption> list, string id, string? label, string source,
        List<string>? supportedEfforts = null)
    {
        var modelId = id.Trim();
        if (modelId.Length == 0) return;
        var identity = ClaudeModelIdentity(modelId);
        var idx = list.FindIndex(m => string.Equals(ClaudeModelIdentity(m.Id), identity, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            // Keep the first discovered id (root model precedes the picker) but upgrade its id-as-label
            // placeholder once a human-readable picker label arrives.
            var existing = list[idx];
            var display = label?.Trim();
            if (string.Equals(existing.Label, existing.Id, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(display))
            {
                existing = existing with { Label = display };
            }
            list[idx] = existing with { SupportedEfforts = existing.SupportedEfforts ?? supportedEfforts };
            return;
        }

        var displayLabel = string.IsNullOrWhiteSpace(label) ? modelId : label.Trim();
        list.Add(new AgentModelOption(modelId, displayLabel, source, SupportedEfforts: supportedEfforts));
    }
}
