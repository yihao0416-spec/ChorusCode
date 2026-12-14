using AgentCollab.Server.Models;
using Microsoft.Win32;
using System.Runtime.Versioning;
using System.Text.Json;

namespace AgentCollab.Server.Drivers;

public static class DeepSeekHarness
{
    public const string Id = "deepseek-harness";
    public const string ApiKeyEnvVar = "DEEPSEEK_API_KEY";
    public const string BaseUrlEnvVar = "DEEPSEEK_BASE_URL";
    private const string OfficialProvider = "deepseek-official";

    private static readonly Dictionary<string, string> OfficialModelAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["deepseek-v4-flash"] = "deepseek-flash"
    };

    public static bool IsAgent(string? id) => string.Equals(id, Id, StringComparison.OrdinalIgnoreCase);

    public static string FindCommand()
    {
        var onPath = CliProcessHelper.FindOnPath("dsh");
        if (onPath is not null || !OperatingSystem.IsWindows()) return onPath ?? "dsh";

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return new[] { Path.Combine(local, "Programs", "DeepSeek Harness"), Path.Combine(programFiles, "DeepSeek Harness") }
            .Concat(GetRegisteredInstallDirectories())
            .Select(dir => Path.Combine(dir, "resources", "runtime", "cli", "bin", "dsh.cmd"))
            .FirstOrDefault(File.Exists) ?? "dsh";
    }

    [SupportedOSPlatform("windows")]
    private static List<string> GetRegisteredInstallDirectories()
    {
        var directories = new List<string>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var registry = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = registry.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                    if (uninstall is null) continue;
                    foreach (var name in uninstall.GetSubKeyNames())
                    {
                        using var entry = uninstall.OpenSubKey(name);
                        if (string.Equals(entry?.GetValue("DisplayName") as string, "DeepSeek Harness", StringComparison.OrdinalIgnoreCase) &&
                            entry?.GetValue("InstallLocation") is string path && Path.IsPathFullyQualified(path))
                            directories.Add(path);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    // Some registry views are inaccessible to a non-administrator.
                }
            }
        }
        return directories;
    }

    public static List<AgentModelOption> SuggestedModels() =>
    [
        new("deepseek-flash", "DeepSeek Flash", Id),
        new("deepseek-v4-pro", "DeepSeek V4 Pro", Id),
        new("deepseek-v4-flash", "DeepSeek V4 Flash", Id)
    ];

    public static JsonElement FindModelOption(JsonElement result)
    {
        return FindModelOptionRecursive(result, 0);
    }

    private static JsonElement FindModelOptionRecursive(JsonElement element, int depth)
    {
        if (depth > 12) return default;
        if (element.ValueKind == JsonValueKind.Object)
        {
            var category = GetString(element, "category");
            var id = GetString(element, "id");
            if (category.Equals("model", StringComparison.OrdinalIgnoreCase) ||
                (id.Equals("model", StringComparison.OrdinalIgnoreCase) &&
                 (TryGetPropertyIgnoreCase(element, "options", out _) || TryGetPropertyIgnoreCase(element, "currentValue", out _))))
                return element;
            foreach (var property in element.EnumerateObject())
            {
                var found = FindModelOptionRecursive(property.Value, depth + 1);
                if (found.ValueKind == JsonValueKind.Object) return found;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var found = FindModelOptionRecursive(item, depth + 1);
                if (found.ValueKind == JsonValueKind.Object) return found;
            }
        }
        return default;
    }

    public static (string DefaultModel, List<AgentModelOption> Models) ReadModels(
        JsonElement modelOption,
        IReadOnlyList<string>? supportedReasoningValues = null)
    {
        var normalizedEfforts = NormalizeSupportedEfforts(supportedReasoningValues);
        var current = GetString(modelOption, "currentValue");
        var defaultId = ToSelectableId(current);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var models = new List<AgentModelOption>();
        foreach (var (id, label) in ModelChoices(modelOption))
        {
            var selectable = ToSelectableId(id);
            if (seen.Add(selectable))
                models.Add(new(selectable, label, "deepseek-harness-acp", IsCliDefault: selectable == defaultId, SupportedEfforts: normalizedEfforts));
        }
        if (defaultId.Length > 0 && !seen.Contains(defaultId))
        {
            if (TryReadRoute(current, out var currentProvider, out var currentModel) &&
                currentProvider == OfficialProvider &&
                OfficialModelAliases.TryGetValue(currentModel, out var canonical) &&
                seen.Contains(canonical))
            {
                defaultId = canonical;
                var canonicalIdx = models.FindIndex(m => m.Id == canonical);
                if (canonicalIdx >= 0)
                    models[canonicalIdx] = models[canonicalIdx] with { IsCliDefault = true };
            }
            else if (seen.Add(defaultId))
            {
                var label = TryReadRoute(current, out var provider, out var model) && provider != OfficialProvider
                    ? $"{model} · {provider}"
                    : defaultId;
                models.Insert(0, new(defaultId, label, "deepseek-harness-acp", IsCliDefault: true, SupportedEfforts: normalizedEfforts));
            }
        }

        // An unconfigured Harness can advertise just a placeholder for the current
        // official model. Keep the official presets selectable during first-time setup.
        if (models is [{ IsCliDefault: true } only] && only.Label == defaultId &&
            TryReadRoute(current, out var defaultProvider, out _) && defaultProvider == OfficialProvider)
        {
            var presets = SuggestedModels()
                .Select(preset => preset with { SupportedEfforts = normalizedEfforts })
                .ToList();
            var index = presets.FindIndex(preset => preset.Id == defaultId);
            if (index >= 0)
            {
                presets[index] = presets[index] with { IsCliDefault = true };
                return (defaultId, presets);
            }
        }
        return (defaultId, models);
    }

    private static List<string>? NormalizeSupportedEfforts(IReadOnlyList<string>? rawValues)
    {
        if (rawValues is null || rawValues.Count == 0) return null;
        var list = rawValues
            .Select(ReasoningEfforts.Normalize)
            .Where(level => level != ReasoningEfforts.Auto)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(ReasoningEfforts.RankOf)
            .ToList();
        return list.Count > 0 ? list : null;
    }

    public static string DisplayModel(string id, List<AgentModelOption> models)
    {
        var option = models.FirstOrDefault(model => model.Id == id);
        if (!string.IsNullOrWhiteSpace(option?.Label)) return option.Label;
        return TryReadRoute(id, out var provider, out var model) ? $"{model} · {provider}" : id;
    }

    private static IEnumerable<(string Value, string Label)> ModelChoices(JsonElement modelOption)
    {
        if (!TryGetPropertyIgnoreCase(modelOption, "options", out var options) || options.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var model in FlattenChoices(options, string.Empty)) yield return model;
    }

    private static IEnumerable<(string Value, string Label)> FlattenChoices(JsonElement options, string groupName)
    {
        foreach (var choice in options.EnumerateArray())
        {
            if (TryGetPropertyIgnoreCase(choice, "options", out var nested) && nested.ValueKind == JsonValueKind.Array)
            {
                var name = GetString(choice, "name");
                if (name.Length == 0) name = GetString(choice, "group");
                if (name.Length == 0) name = groupName;
                else if (groupName.Length > 0) name = $"{groupName} / {name}";
                foreach (var model in FlattenChoices(nested, name)) yield return model;
                continue;
            }
            if (ReadChoice(choice, groupName) is { } parsed) yield return parsed;
        }
    }

    private static (string Value, string Label)? ReadChoice(JsonElement choice, string group)
    {
        var value = choice.ValueKind == JsonValueKind.String ? choice.GetString() ?? "" : GetString(choice, "value");
        if (string.IsNullOrWhiteSpace(value)) return null;
        var label = GetString(choice, "name");
        if (TryReadRoute(value, out var provider, out var model))
        {
            if (label.Length == 0) label = model;
            if (provider != OfficialProvider) label += $" · {(group.Length == 0 ? provider : group)}";
        }
        return (value, label.Length > 0 ? label : value);
    }

    private static string GetString(JsonElement element, string name) =>
        TryGetPropertyIgnoreCase(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static string ToSelectableId(string value) =>
        TryReadRoute(value, out var provider, out var model) && provider == OfficialProvider ? model : value;

    private static bool TryReadRoute(string value, out string provider, out string model)
    {
        provider = model = string.Empty;
        if (!value.StartsWith('[')) return false;
        try
        {
            var route = JsonSerializer.Deserialize<string[]>(value);
            if (route is not { Length: 2 } || string.IsNullOrWhiteSpace(route[0]) || string.IsNullOrWhiteSpace(route[1]))
                return false;
            provider = route[0];
            model = route[1];
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string GetModelConfigValue(string model, JsonElement option)
    {
        var current = GetString(option, "currentValue");
        if (ToSelectableId(current) == model) return current;
        if (model.StartsWith('[')) return model;

        string? matchingRoute = null;
        var ambiguous = false;
        foreach (var (value, _) in ModelChoices(option))
        {
            if (ToSelectableId(value) == model) return value;
            if (TryReadRoute(value, out _, out var id) && id == model)
            {
                ambiguous |= matchingRoute is not null && matchingRoute != value;
                matchingRoute = value;
            }
        }
        if (ambiguous)
            throw new InvalidOperationException($"多个 Harness 供应商提供模型 {model}，请从模型列表选择对应的供应商。");
        if (matchingRoute is not null) return matchingRoute;
        if (!TryReadRoute(current, out _, out _))
            return model;

        // Existing ChorusCode chats may store a bare ID for the official provider.
        return JsonSerializer.Serialize(new[] { OfficialProvider, model });
    }

    private static bool HasOverride(Dictionary<string, string> env, string name) =>
        env.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value);

    public static (string Status, string Summary) DescribeCredentials(AgentConfig agent)
    {
        var env = CliProcessHelper.BuildAgentEnvironment(agent);
        if (env.TryGetValue(ApiKeyEnvVar, out var key))
        {
            if (!string.IsNullOrWhiteSpace(key))
                return ("custom_api", "已配置 DeepSeek API Key");
        }
        else if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ApiKeyEnvVar)))
            return ("custom_api", "使用环境变量 DEEPSEEK_API_KEY");

        if (!HasOverride(env, BaseUrlEnvVar))
        {
            var home = ResolveDshHome(env);
            if (File.Exists(Path.Combine(home, ".credentials.yaml")) ||
                File.Exists(Path.Combine(home, ".env")) ||
                HasLocalProfileProviders(home))
                return ("unknown", "检测到 Harness 本地配置，可配置 API Key 覆盖");
        }

        return ("logged_out", "请配置 DeepSeek API Key");
    }

    public static void ConfigureEnvironment(Dictionary<string, string> env, string dataDirectory)
    {
        // Harness stores take precedence over environment credentials. Keep app-supplied
        // endpoints and keys separate from the user's native credential and session store.
        if (HasOverride(env, ApiKeyEnvVar) || HasOverride(env, BaseUrlEnvVar))
            env["DSH_HOME"] = Path.GetFullPath(Path.Combine(dataDirectory, Id));
    }

    internal static string ResolveDshHome(Dictionary<string, string> env)
    {
        var home = env.GetValueOrDefault("DSH_HOME") ?? Environment.GetEnvironmentVariable("DSH_HOME");
        return string.IsNullOrWhiteSpace(home)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh")
            : home.Trim();
    }

    internal static bool IsAcpProfileArgs(IReadOnlyList<string>? args)
    {
        if (args is null || args.Count == 0) return true;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--profile", StringComparison.OrdinalIgnoreCase))
            {
                return i + 1 < args.Count && string.Equals(args[i + 1], "acp", StringComparison.OrdinalIgnoreCase);
            }
            if (arg.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(arg["--profile=".Length..], "acp", StringComparison.OrdinalIgnoreCase);
            }
        }
        return string.Equals(args[0], "acp", StringComparison.OrdinalIgnoreCase);
    }

    public static string? TryCreateBorrowedProviderOverlayPatch(BorrowedModelProvider bp)
    {
        var api = ModelProviderProtocols.Normalize(bp.Protocol) switch
        {
            ModelProviderProtocols.OpenAiResponses => "openai-responses",
            ModelProviderProtocols.AnthropicMessages => "anthropic-messages",
            _ => "openai-completions"
        };
        var display = JsonSerializer.Serialize(string.IsNullOrWhiteSpace(bp.ProviderName) ? "Chorus Provider" : bp.ProviderName);
        var baseUrl = JsonSerializer.Serialize(bp.BaseUrl);
        var modelId = JsonSerializer.Serialize(bp.ModelId);
        var apiKeyBlock = string.IsNullOrWhiteSpace(bp.ApiKey)
            ? string.Empty
            : "        apiKeyEnv: \"CHORUS_PROVIDER_API_KEY\"\n";

        var yaml =
            $"- id: llm-pi-ai\n" +
            $"  name: \"@deepseek-ai/dsh-llm-pi-ai\"\n" +
            $"  config:\n" +
            $"    providers:\n" +
            $"      chorus-provider:\n" +
            $"        displayName: {display}\n" +
            apiKeyBlock +
            $"        api: \"{api}\"\n" +
            $"        baseURL: {baseUrl}\n" +
            $"        models:\n" +
            $"          - id: {modelId}\n" +
            $"            name: {modelId}\n" +
            $"            input: [text, image]\n";

        var patchPath = Path.Combine(Path.GetTempPath(), $"chorus-dsh-provider-{Guid.NewGuid():N}.yml");
        try
        {
            File.WriteAllText(patchPath, yaml);
            return patchPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? TryCreateDesktopLlmOverlayPatch(AgentConfig agent, Dictionary<string, string> env)
    {
        if (!IsAgent(agent.Id) || !IsAcpProfileArgs(agent.CommandArgs) ||
            HasOverride(env, ApiKeyEnvVar) || HasOverride(env, BaseUrlEnvVar))
            return null;

        var dshHome = ResolveDshHome(env);
        var desktopPath = Path.Combine(dshHome, "profiles", "desktop", "cordis.patch.yml");
        if (!File.Exists(desktopPath)) return null;

        string desktopYaml;
        try { desktopYaml = File.ReadAllText(desktopPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        string? acpYaml = null;
        var acpPath = Path.Combine(dshHome, "profiles", "acp", "cordis.patch.yml");
        if (File.Exists(acpPath))
        {
            try { acpYaml = File.ReadAllText(acpPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var overlayYaml = BuildDesktopLlmOverlayYaml(desktopYaml, acpYaml);
        if (string.IsNullOrWhiteSpace(overlayYaml)) return null;

        var patchPath = Path.Combine(Path.GetTempPath(), $"chorus-dsh-desktop-{Guid.NewGuid():N}.yml");
        try
        {
            File.WriteAllText(patchPath, overlayYaml);
            return patchPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string? BuildDesktopLlmOverlayYaml(string desktopPatchYaml, string? acpPatchYaml)
    {
        var acpConfiguredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(acpPatchYaml))
        {
            foreach (var entry in ParseTopLevelPatchEntries(acpPatchYaml))
            {
                var id = ExtractPatchEntryId(entry);
                if (!string.IsNullOrEmpty(id)) acpConfiguredIds.Add(id);
            }
        }

        var selected = new List<string>();
        var selectedLlmCount = 0;
        string? desktopDefaultModelEntry = null;
        foreach (var entry in ParseTopLevelPatchEntries(desktopPatchYaml))
        {
            var id = ExtractPatchEntryId(entry);
            if (string.IsNullOrEmpty(id)) continue;

            if (id.StartsWith("llm-", StringComparison.OrdinalIgnoreCase) &&
                !id.Equals("llm-retry", StringComparison.OrdinalIgnoreCase))
            {
                if (!acpConfiguredIds.Contains(id))
                {
                    selected.Add(entry);
                    selectedLlmCount++;
                }
            }
            else if (id.Equals("agent-default-model", StringComparison.OrdinalIgnoreCase))
            {
                desktopDefaultModelEntry = entry;
            }
        }

        if (desktopDefaultModelEntry is not null &&
            !acpConfiguredIds.Contains("agent-default-model") &&
            !acpConfiguredIds.Contains("llm-pi-ai") &&
            (selectedLlmCount > 0 || acpConfiguredIds.Count == 0))
        {
            selected.Insert(0, desktopDefaultModelEntry);
        }

        return selected.Count == 0 ? null : string.Join("\n", selected).TrimEnd() + "\n";
    }

    private static bool HasLocalProfileProviders(string dshHome)
    {
        foreach (var profile in new[] { "acp", "desktop" })
        {
            var patchPath = Path.Combine(dshHome, "profiles", profile, "cordis.patch.yml");
            if (!File.Exists(patchPath)) continue;
            try
            {
                var yaml = File.ReadAllText(patchPath);
                foreach (var entry in ParseTopLevelPatchEntries(yaml))
                {
                    var id = ExtractPatchEntryId(entry);
                    if (!string.IsNullOrEmpty(id) &&
                        id.StartsWith("llm-", StringComparison.OrdinalIgnoreCase) &&
                        !id.Equals("llm-retry", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    private static List<string> ParseTopLevelPatchEntries(string yaml)
    {
        var entries = new List<string>();
        if (string.IsNullOrWhiteSpace(yaml)) return entries;

        var normalized = yaml.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        List<string>? current = null;
        foreach (var line in lines)
        {
            if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                if (current is not null) entries.Add(string.Join("\n", current).TrimEnd());
                current = [line];
                continue;
            }
            if (current is not null)
            {
                current.Add(line);
                continue;
            }
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            // Top-level non-sequence document (e.g. "{}" or "[]") has no patch entries.
            return entries;
        }
        if (current is not null) entries.Add(string.Join("\n", current).TrimEnd());
        return entries;
    }

    private static string? ExtractPatchEntryId(string entry)
    {
        var lines = entry.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (i == 0 && line.StartsWith("- id:", StringComparison.Ordinal))
                return CleanYamlScalar(line["- id:".Length..]);
            if (i > 0 && line.StartsWith("  id:", StringComparison.Ordinal))
                return CleanYamlScalar(line["  id:".Length..]);
        }
        return null;
    }

    private static string CleanYamlScalar(string raw)
    {
        var s = raw.Trim();
        if (s.Length == 0) return string.Empty;
        if (s[0] is '"' or '\'')
        {
            var quote = s[0];
            var end = s.IndexOf(quote, 1);
            return end > 1 ? s[1..end].Trim() : s.Trim(quote).Trim();
        }
        var hash = s.IndexOf('#');
        if (hash >= 0) s = s[..hash];
        return s.Trim();
    }
}
