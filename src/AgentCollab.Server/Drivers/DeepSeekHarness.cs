using AgentCollab.Server.Models;
using Microsoft.Win32;
using System.Runtime.Versioning;
using System.Text.Json;

namespace AgentCollab.Server.Drivers;

internal static class DeepSeekHarness
{
    public const string Id = "deepseek-harness";
    public const string ApiKeyEnvVar = "DEEPSEEK_API_KEY";
    public const string BaseUrlEnvVar = "DEEPSEEK_BASE_URL";
    private const string OfficialProvider = "deepseek-official";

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

    public static (string DefaultModel, List<AgentModelOption> Models) ReadModels(JsonElement modelOption)
    {
        var current = GetString(modelOption, "currentValue");
        var defaultId = ToSelectableId(current);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var models = new List<AgentModelOption>();
        foreach (var (id, label) in ModelChoices(modelOption))
        {
            var selectable = ToSelectableId(id);
            if (seen.Add(selectable))
                models.Add(new(selectable, label, "deepseek-harness-acp", IsCliDefault: selectable == defaultId));
        }
        if (defaultId.Length > 0 && seen.Add(defaultId))
        {
            var label = TryReadRoute(current, out var provider, out var model) && provider != OfficialProvider
                ? $"{model} · {provider}"
                : defaultId;
            models.Insert(0, new(defaultId, label, "deepseek-harness-acp", IsCliDefault: true));
        }

        // An unconfigured Harness can advertise just a placeholder for the current
        // official model. Keep the official presets selectable during first-time setup.
        if (models is [{ IsCliDefault: true } only] && only.Label == defaultId &&
            TryReadRoute(current, out var defaultProvider, out _) && defaultProvider == OfficialProvider)
        {
            var presets = SuggestedModels();
            var index = presets.FindIndex(preset => preset.Id == defaultId);
            if (index >= 0)
            {
                presets[index] = presets[index] with { IsCliDefault = true };
                return (defaultId, presets);
            }
        }
        return (defaultId, models);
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
            var home = env.GetValueOrDefault("DSH_HOME") ?? Environment.GetEnvironmentVariable("DSH_HOME");
            if (string.IsNullOrWhiteSpace(home))
                home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
            if (File.Exists(Path.Combine(home, ".credentials.yaml")) || File.Exists(Path.Combine(home, ".env")))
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
}
