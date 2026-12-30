using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

// Files are shared by all probes in one discovery pass, including model and auth checks.
internal sealed class ModelConfigFiles(CancellationToken cancellationToken)
{
    internal static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _files = new(PathComparer);

    public Task<string?> ReadAsync(string path)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _files.GetOrAdd(Path.GetFullPath(path), p => new(() => ReadFileAsync(p))).Value;
    }

    private async Task<string?> ReadFileAsync(string path)
    {
        try { return await File.ReadAllTextAsync(path, cancellationToken); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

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

    public static Task<(string CliDefaultModel, List<AgentModelOption> Models)> DiscoverModelsAsync(
        AgentConfig agent,
        CancellationToken ct = default,
        string? dataDirectory = null)
        => DiscoverModelsCoreAsync(agent, ct, dataDirectory, homeDirectory: null, grokModelsProbe: null);

    internal static async Task<(string CliDefaultModel, List<AgentModelOption> Models)> DiscoverModelsCoreAsync(
        AgentConfig agent,
        CancellationToken ct,
        string? dataDirectory,
        string? homeDirectory,
        Lazy<Task<(int ExitCode, string Stdout, string Stderr)>>? grokModelsProbe,
        ModelConfigFiles? localReads = null)
    {
        localReads ??= new(ct);
        ct.ThrowIfCancellationRequested();
        if (DeepSeekHarness.IsAgent(agent.Id))
            return agent.Installed
                ? await AcpAgentDriver.ProbeHarnessModelsAsync(agent, dataDirectory, ct)
                : (string.Empty, DeepSeekHarness.SuggestedModels());

        if (agent.Driver == AgentDriverType.OpenAiCompatible)
        {
            var (models, status, _) = await ProbeRelayModelsAsync(agent, ct);
            var def = string.IsNullOrWhiteSpace(agent.DefaultModel) ? models.FirstOrDefault()?.Id ?? "" : agent.DefaultModel.Trim();
            agent.ModelDiscoveryStatus = status;
            for (var i = 0; i < models.Count; i++)
            {
                var isDefault = models[i].Id.Equals(def, StringComparison.OrdinalIgnoreCase);
                if (models[i].IsCliDefault != isDefault)
                    models[i] = models[i] with { IsCliDefault = isDefault };
            }
            return (def, models);
        }

        var localItems = new List<AgentModelOption>();
        var cliDefault = string.Empty;
        var home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var id = agent.Id.ToLowerInvariant();
        var isClaude = id == "claude" || agent.Driver == AgentDriverType.Claude;
        string? codexCatalog = null;

        // Probe custom Base URL concurrently with local discovery; API models take precedence below.
        Task<List<AgentModelOption>>? endpointTask = !string.IsNullOrWhiteSpace(agent.CustomBaseUrl)
            ? ProbeEndpointModelsAsync(agent.CustomBaseUrl, agent.CustomApiKey, ct)
            : null;

        async Task ReadLocalConfigAsync(string path, Func<string, (string DefaultModel, List<AgentModelOption> Models)> parse)
        {
            try
            {
                if (await localReads.ReadAsync(path) is not { } text) return;
                var (def, list) = parse(text);
                if (string.IsNullOrWhiteSpace(cliDefault) && !string.IsNullOrWhiteSpace(def)) cliDefault = def;
                localItems.AddRange(list);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* Keep other sources when one config is unreadable or malformed. */ }
        }

        async Task AddCliModelsAsync(string[] args, Func<string, (string Default, List<AgentModelOption> Models)> parse,
            Lazy<Task<(int ExitCode, string Stdout, string Stderr)>>? sharedProbe = null)
        {
            if (!agent.Installed) return;
            try
            {
                var (code, stdout, stderr) = await (sharedProbe?.Value
                    ?? CliProcessHelper.RunQuickProbeAsync(agent.CommandPath, args, timeoutMs: 7000, ct: ct));
                if (code != 0) return;
                var (def, list) = parse(stdout + "\n" + stderr);
                if (string.IsNullOrWhiteSpace(cliDefault) && def.Length > 0) cliDefault = def;
                localItems.AddRange(list);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* Keep config results if the native probe fails. */ }
        }

        if (isClaude)
        {
            await ReadLocalConfigAsync(Path.Combine(home, ".claude", "settings.json"), ParseClaudeSettingsJson);
        }
        else if (id == "codex" || agent.Driver == AgentDriverType.Codex)
        {
            var codexDir = Path.Combine(home, ".codex");
            await ReadLocalConfigAsync(Path.Combine(codexDir, "config.toml"), s =>
            {
                var (def, catalog, list) = ParseCodexConfigToml(s);
                codexCatalog = catalog;
                return (def, list);
            });

            var seenPaths = new HashSet<string>(ModelConfigFiles.PathComparer);
            foreach (var candidate in new[] { codexCatalog, "models_cache.json" })
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                var path = Path.IsPathRooted(candidate) ? candidate : Path.Combine(codexDir, candidate);
                try
                {
                    var fullPath = Path.GetFullPath(path);
                    if (!seenPaths.Add(fullPath) || await localReads.ReadAsync(fullPath) is not { } json) continue;
                    localItems.AddRange(ParseCodexModelsJson(json));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { /* Try remaining catalog candidates. */ }
            }
        }
        else if (id == "kimi")
        {
            await ReadLocalConfigAsync(KimiConfigPath(home), ParseKimiConfigToml);
            await ReadLocalConfigAsync(KimiConfigPath(home, legacy: true), ParseKimiConfigToml);
        }
        else if (id == "opencode" || agent.Driver == AgentDriverType.OpenCode)
        {
            await ReadLocalConfigAsync(Path.Combine(home, ".config", "opencode", "opencode.json"), ParseOpenCodeJson);
            await AddCliModelsAsync(["models"], s => ("", ParseOpenCodeModelsOutput(s)));
        }
        else if (id == "grok")
        {
            await AddCliModelsAsync(["models"], s =>
            {
                var (d, l, _) = ParseGrokModelsOutput(s);
                return (d, l);
            }, grokModelsProbe);
        }
        else if (id is "qoder" or "qoder_cn")
        {
            await AddCliModelsAsync(["--list-models"], s => ("", ParseQoderModelsOutput(s)));
        }
        else if (id == "codebuddy")
        {
            await ReadLocalConfigAsync(Path.Combine(home, ".codebuddy", "settings.json"), ParseCodeBuddySettingsJson);
        }
        else if (id == "codely")
        {
            await ReadLocalConfigAsync(Path.Combine(home, ".codely", "settings.json"), ParseCodelySettingsJson);
        }
        else if (id == "antigravity")
        {
            await ReadLocalConfigAsync(AntigravitySettingsPath(home), ParseAntigravitySettingsJson);
            await AddCliModelsAsync(["models"], s => ("", ParseAntigravityModelsOutput(s)));
        }

        if (endpointTask is not null)
        {
            try
            {
                var apiModels = await endpointTask.WaitAsync(ct);
                if (apiModels.Count > 0) localItems.InsertRange(0, apiModels);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* Keep local models when the optional endpoint probe fails. */ }
        }

        if (isClaude)
        {
            AddClaudeModelIfMissing(localItems, "sonnet", "sonnet (Claude 别名)", "claude");
            AddClaudeModelIfMissing(localItems, "opus", "opus (Claude 别名)", "claude");
            AddClaudeModelIfMissing(localItems, "haiku", "haiku (Claude 别名)", "claude");
        }

        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(cliDefault) && localItems.Count > 0) cliDefault = localItems[0].Id;
        return (cliDefault, MergeModelOptions(cliDefault, localItems, isClaude));
    }

    internal static List<AgentModelOption> MergeModelOptions(string cliDefault, List<AgentModelOption> items, bool claude = false)
    {
        string Key(string id) => claude ? ClaudeModelIdentity(id).ToString() : id.Trim();
        var defaultKey = Key(cliDefault);
        var models = new List<AgentModelOption>();
        AgentModelOption? primary = null;
        foreach (var group in items.GroupBy(item => Key(item.Id), StringComparer.OrdinalIgnoreCase))
        {
            if (group.Key.Length == 0) continue;
            var isDefault = group.Key.Equals(defaultKey, StringComparison.OrdinalIgnoreCase);
            if (!isDefault && models.Count >= 80) continue;
            // Keep the first label and source. An endpoint declaration outranks local catalogs.
            var levels = group.FirstOrDefault(m => m.Source == "custom-endpoint" && m.SupportedEfforts is { Count: > 0 })
                ?.SupportedEfforts ?? group.SelectMany(m => m.SupportedEfforts ?? []);
            var first = group.First();
            var model = first with
            {
                Id = isDefault ? cliDefault : first.Id,
                IsCliDefault = isDefault,
                SupportedEfforts = CleanEfforts(levels)
            };
            if (isDefault) primary = model;
            else models.Add(model);
        }
        if (defaultKey.Length > 0)
        {
            if (models.Count == 80) models.RemoveAt(79);
            models.Insert(0, primary ?? new AgentModelOption(cliDefault, cliDefault, "default", IsCliDefault: true));
        }
        return models;
    }

    private static List<string>? CleanEfforts(IEnumerable<string> levels)
    {
        var unique = levels.Where(level => !string.IsNullOrWhiteSpace(level)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return unique.Count > 0 ? unique : null;
    }

    private static List<string>? MergeEfforts(List<string>? current, List<string>? additional) =>
        additional is { Count: > 0 } ? CleanEfforts((current ?? []).Concat(additional)) : current;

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
        using var doc = ParseJsonOrNull(json);
        if (doc is null) return (string.Empty, list);

        var root = doc.RootElement;
        var def = ReadString(root, "model");
        if (def.Length > 0)
            AddClaudeModelIfMissing(list, def, def, "claude-settings");

        if (root.TryGetProperty("modelPicker", out var mp) && mp.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in mp.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in prop.Value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var mid = ReadString(item, "model");
                    if (mid.Length == 0) continue;
                    AddClaudeModelIfMissing(list, mid, ReadString(item, "label"), "modelPicker", ReadEffortLevels(item));
                }
            }
        }

        if (root.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "ANTHROPIC_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL", "ANTHROPIC_DEFAULT_OPUS_MODEL", "ANTHROPIC_DEFAULT_HAIKU_MODEL" })
            {
                var mid = ReadString(env, key);
                if (mid.Length > 0)
                {
                    if (key == "ANTHROPIC_MODEL" && def.Length == 0) def = mid;
                    AddClaudeModelIfMissing(list, mid, mid, "claude-env");
                }
            }

            // CLAUDE_CODE_MODEL_CAPABILITIES is metadata about configured models (for example context limits),
            // not a picker list. Some gateways also put internal routing keys there; never expose those as models.
        }
        return (def, list);
    }

    private static JsonDocument? ParseJsonOrNull(string json)
    {
        try
        {
            var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;
            doc.Dispose();
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string ReadString(JsonElement obj, string key)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    internal static string KimiConfigPath(string home, bool legacy = false)
        => Path.Combine(home, legacy ? ".kimi" : ".kimi-code", "config.toml");

    internal static string AntigravitySettingsPath(string home)
        => Path.Combine(home, ".gemini", "antigravity-cli", "settings.json");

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
        using var doc = ParseJsonOrNull(json);
        if (doc is null || !doc.RootElement.TryGetProperty("models", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var item in arr.EnumerateArray())
        {
            var slug = ReadString(item, "slug");
            if (slug.Length == 0) slug = ReadString(item, "id");
            if (slug.Length == 0) continue;

            var disp = ReadString(item, "display_name");
            var label = disp.Length > 0 && !string.Equals(disp, slug, StringComparison.OrdinalIgnoreCase)
                ? $"{slug} ({disp})"
                : slug;
            AddIfMissing(list, slug, label, "codex-catalog", ReadEffortLevels(item));
            if (list.Count >= 60) break;
        }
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
        var list = new List<AgentModelOption>();
        using var doc = ParseJsonOrNull(json);
        var def = doc is null ? string.Empty : ReadString(doc.RootElement, "model");
        if (def.Length > 0)
            AddIfMissing(list, def, def, "opencode-config");
        return (def, list);
    }

    public static List<AgentModelOption> ParseAntigravityModelsOutput(string output)
    {
        var clean = StripAnsi(output);
        var list = new List<AgentModelOption>();
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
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
                    AddIfMissing(list, id, string.IsNullOrWhiteSpace(disp) ? id : $"{disp} ({id})", "agy-cli", indexById: indexById);
            }
            else if (!line.Contains(' '))
            {
                AddIfMissing(list, line, line, "agy-cli", indexById: indexById);
            }
        }

        // Annotate suffixed model variants (e.g. gemini-4-neon-low/medium/high/xhigh) with sibling efforts
        var tagsByBase = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in list)
        {
            var (baseName, tag) = ReasoningEffortResolver.SplitTrailingEffortTag(item.Id);
            if (tag is null || baseName.Length == 0) continue;
            if (!tagsByBase.TryGetValue(baseName, out var tags))
            {
                tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                tagsByBase[baseName] = tags;
            }
            tags.Add(tag);
        }

        for (var i = 0; i < list.Count; i++)
        {
            var (baseName, tag) = ReasoningEffortResolver.SplitTrailingEffortTag(list[i].Id);
            if (tag is null || !tagsByBase.TryGetValue(baseName, out var tags)) continue;

            var ordered = new List<string>();
            foreach (var level in ReasoningEfforts.OrderedLevels)
            {
                if (tags.Contains(level)) ordered.Add(level);
            }
            list[i] = list[i] with { SupportedEfforts = ordered };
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
        var list = new List<AgentModelOption>();
        using var doc = ParseJsonOrNull(json);
        if (doc is null) return (string.Empty, list);

        var root = doc.RootElement;
        var def = ReadString(root, "model");
        if (def.Length > 0)
            AddIfMissing(list, def, def, "codebuddy-settings");

        if (root.TryGetProperty("customModels", out var cm) && cm.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in cm.EnumerateArray())
            {
                var mid = ReadString(item, "model");
                if (mid.Length == 0) mid = ReadString(item, "id");
                if (mid.Length > 0)
                    AddIfMissing(list, mid, mid, "codebuddy-settings");
            }
        }
        return (def, list);
    }

    public static (string DefaultModel, List<AgentModelOption> Models) ParseCodelySettingsJson(string json)
    {
        var list = new List<AgentModelOption>();
        using var doc = ParseJsonOrNull(json);
        if (doc is null) return (string.Empty, list);

        var root = doc.RootElement;
        var def = string.Empty;
        foreach (var key in new[] { "model", "flashModel", "multimodalModel" })
        {
            var val = ReadString(root, key);
            if (val.Length == 0) continue;
            if (key == "model" && def.Length == 0) def = val;
            AddIfMissing(list, val, val, "codely-settings");
        }

        if (root.TryGetProperty("customModels", out var cm) && cm.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in cm.EnumerateArray())
            {
                var mid = ReadString(item, "model");
                if (mid.Length == 0) continue;
                if (def.Length == 0) def = mid;
                AddIfMissing(list, mid, mid, "codely-custom");
            }
        }
        return (def, list);
    }

    public static (string DefaultModel, List<AgentModelOption> Models) ParseAntigravitySettingsJson(string json)
    {
        var list = new List<AgentModelOption>();
        using var doc = ParseJsonOrNull(json);
        if (doc is null) return (string.Empty, list);

        var root = doc.RootElement;
        var def = ReadString(root, "model");
        if (def.Length > 0)
            AddIfMissing(list, def, def, "agy-settings");

        if (root.TryGetProperty("customModelsConfig", out var cfg) &&
            cfg.ValueKind == JsonValueKind.Object &&
            cfg.TryGetProperty("models", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var mid = item.ValueKind == JsonValueKind.String
                    ? item.GetString()?.Trim()
                    : ReadString(item, "id");
                if (string.IsNullOrEmpty(mid))
                    mid = ReadString(item, "model");
                if (!string.IsNullOrWhiteSpace(mid))
                    AddIfMissing(list, mid, mid, "agy-custom");
            }
        }
        return (def, list);
    }

    internal static async Task<(List<AgentModelOption> Models, string Status, string? SuggestedEndpoint)> ProbeRelayModelsAsync(AgentConfig agent, CancellationToken ct)
    {
        var models = new List<AgentModelOption>();
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var protocol = ModelProviderProtocols.Normalize(agent.Protocol);
        if (!TryGetModelListUrls(agent.CustomBaseUrl, protocol, out var urls))
            return (models, "API 端点地址无效。", null);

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
                        if (Uri.TryCreate(url, loc.ToString(), out var resolvedLoc))
                        {
                            var safeLoc = CredentialRedactor.Redact(resolvedLoc!.GetLeftPart(UriPartial.Path), agent);
                            suggestedRedirect ??= safeLoc;
                            failures.Add($"HTTP {code} 重定向，建议改用 {safeLoc}");
                        }
                        else failures.Add($"HTTP {code} 重定向地址无效");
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
                            if (id.Length > 0) AddIfMissing(models, id, id, "custom-endpoint", ReadEffortLevels(item), indexById);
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

    internal static bool TryGetModelListUrls(string? baseUrl, string? protocol, out List<Uri> urls)
    {
        var normalized = ModelProviderProtocols.Normalize(protocol);
        return normalized == ModelProviderProtocols.OpenAiCompletions
            ? OpenAiCompatibleDriver.TryGetEndpoints(baseUrl, out _, out urls)
            : ModelProviderRouting.TryNormalizeEndpoints(baseUrl, normalized, out _, out urls, out _);
    }

    private static async Task<List<AgentModelOption>> ProbeEndpointModelsAsync(string baseUrl, string apiKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var list = new List<AgentModelOption>();
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return list;

        string[] urls = trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase)
            ? [trimmed]
            : trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? [trimmed + "/models"]
                : [trimmed + "/models", trimmed + "/v1/models"];
        var hasKey = !string.IsNullOrWhiteSpace(apiKey);
        var key = hasKey ? apiKey.Trim() : string.Empty;

        foreach (var url in urls)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (hasKey)
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    req.Headers.TryAddWithoutValidation("x-api-key", key);
                }
                using var resp = await SharedHttp.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) continue;
                using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

                var root = doc.RootElement;
                JsonElement arr = default;
                var hasData = root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("data", out arr) && arr.ValueKind == JsonValueKind.Array;
                if (!hasData && (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("models", out arr) || arr.ValueKind != JsonValueKind.Array))
                    continue;

                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var mid = ReadString(item, "id");
                    if (!hasData && mid.Length == 0) mid = ReadString(item, "name");
                    if (mid.Length > 0)
                        AddIfMissing(list, mid, mid, "custom-endpoint", ReadEffortLevels(item), indexById);
                }
                if (list.Count > 0) break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Ignore unreachable custom endpoints
            }
        }
        return list;
    }

    private static void AddIfMissing(
        List<AgentModelOption> list,
        string id,
        string label,
        string source,
        List<string>? supportedEfforts = null,
        Dictionary<string, int>? indexById = null)
    {
        var idx = indexById is not null
            ? (indexById.TryGetValue(id, out var found) ? found : -1)
            : list.FindIndex(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            var levels = MergeEfforts(list[idx].SupportedEfforts, supportedEfforts);
            if (!ReferenceEquals(levels, list[idx].SupportedEfforts))
                list[idx] = list[idx] with { SupportedEfforts = levels };
            return;
        }
        indexById?[id] = list.Count;
        list.Add(new AgentModelOption(id, label, source, SupportedEfforts: supportedEfforts));
    }

    // Claude Code accepts a "[1m]" suffix to opt into the larger context window. It is a context selector,
    // not a different model, so drop it only when comparing identities and keep the original id for selection.
    private static ReadOnlySpan<char> ClaudeModelIdentity(ReadOnlySpan<char> id)
    {
        var trimmed = id.Trim();
        const string contextSuffix = "[1m]";
        return trimmed.EndsWith(contextSuffix.AsSpan(), StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^contextSuffix.Length].TrimEnd()
            : trimmed;
    }

    private static void AddClaudeModelIfMissing(List<AgentModelOption> list, string id, string? label, string source,
        List<string>? supportedEfforts = null)
    {
        var modelId = id.Trim();
        if (modelId.Length == 0) return;
        var identity = ClaudeModelIdentity(modelId.AsSpan());
        var idx = -1;
        for (var i = 0; i < list.Count; i++)
        {
            if (ClaudeModelIdentity(list[i].Id.AsSpan()).Equals(identity, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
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
            list[idx] = existing with { SupportedEfforts = MergeEfforts(existing.SupportedEfforts, supportedEfforts) };
            return;
        }

        var displayLabel = string.IsNullOrWhiteSpace(label) ? modelId : label.Trim();
        list.Add(new AgentModelOption(modelId, displayLabel, source, SupportedEfforts: supportedEfforts));
    }
}
