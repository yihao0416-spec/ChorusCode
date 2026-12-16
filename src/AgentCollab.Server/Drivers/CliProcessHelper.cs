using System.Diagnostics;
using System.Text;

namespace AgentCollab.Server.Drivers;

public sealed record ResolvedExecutable(string FileName, IReadOnlyList<string> PrefixArgs);

/// <summary>
/// Cross-platform / Windows-friendly CLI resolution and UTF-8 process spawning utilities.
/// </summary>
public static class CliProcessHelper
{
    public static string? FindOnPath(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        if (Path.IsPathRooted(command) && File.Exists(command))
            return command;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var exts = OperatingSystem.IsWindows()
            ? new[] { ".exe", ".cmd", ".bat", "" }
            : new[] { "" };

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = command.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
                    ? Path.Combine(dir, command)
                    : Path.Combine(dir, command + ext);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    /// <summary>
    /// Unwraps Windows npm .cmd/.ps1 shims into direct native .exe or node.exe + script invocations
    /// so we avoid cmd.exe quoting pitfalls and ensure clean process-tree termination.
    /// </summary>
    public static ResolvedExecutable ResolveWindowsLaunch(string commandPath, IReadOnlyList<string>? extraArgs = null)
    {
        var args = extraArgs is not null ? new List<string>(extraArgs) : [];
        var trimmed = commandPath.Trim();

        if (!OperatingSystem.IsWindows())
            return new ResolvedExecutable(trimmed, args);

        var resolved = FindOnPath(trimmed) ?? trimmed;
        var dir = Path.GetDirectoryName(resolved) ?? string.Empty;
        var fileName = Path.GetFileName(resolved).ToLowerInvariant();

        // Unwrap npm .cmd shims when native binary / JS entry is present
        if (fileName is "claude.cmd" or "claude")
        {
            var nativeExe = Path.Combine(dir, "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
            if (File.Exists(nativeExe) && new FileInfo(nativeExe).Length > 10_000)
                return new ResolvedExecutable(nativeExe, args);
        }
        else if (fileName is "opencode.cmd" or "opencode")
        {
            var nativeExe = Path.Combine(dir, "node_modules", "opencode-ai", "bin", "opencode.exe");
            if (File.Exists(nativeExe) && new FileInfo(nativeExe).Length > 10_000)
                return new ResolvedExecutable(nativeExe, args);
        }
        else if (fileName is "codex.cmd" or "codex")
        {
            var codexJs = Path.Combine(dir, "node_modules", "@openai", "codex", "bin", "codex.js");
            var nodeExe = FindNodeExecutable(dir);
            if (File.Exists(codexJs) && nodeExe is not null)
            {
                var prefix = new List<string> { codexJs };
                prefix.AddRange(args);
                return new ResolvedExecutable(nodeExe, prefix);
            }
        }
        else if (fileName is "codebuddy.cmd" or "codebuddy")
        {
            var cbEntry = Path.Combine(dir, "node_modules", "@tencent-ai", "codebuddy-code", "bin", "codebuddy");
            var nodeExe = FindNodeExecutable(dir);
            if (File.Exists(cbEntry) && nodeExe is not null)
            {
                var prefix = new List<string> { cbEntry };
                prefix.AddRange(args);
                return new ResolvedExecutable(nodeExe, prefix);
            }
        }
        else if (fileName is "qodercli.cmd" or "qodercli")
        {
            var qBundle = Path.Combine(dir, "node_modules", "@qoder-ai", "qodercli", "bundle", "qodercli.js");
            var qEntry = Path.Combine(dir, "node_modules", "@qoder-ai", "qodercli", "cli.js");
            var qAlt = Path.Combine(dir, "node_modules", "@qoder-ai", "qodercli", "bin", "qodercli.js");
            var targetJs = File.Exists(qBundle) ? qBundle : (File.Exists(qEntry) ? qEntry : (File.Exists(qAlt) ? qAlt : null));
            var nodeExe = FindNodeExecutable(dir);
            if (targetJs is not null && nodeExe is not null)
            {
                var prefix = new List<string> { targetJs };
                prefix.AddRange(args);
                return new ResolvedExecutable(nodeExe, prefix);
            }
        }
        else if (fileName is "qoderclicn.cmd" or "qoderclicn")
        {
            var qBundle = Path.Combine(dir, "node_modules", "@qodercn-ai", "qoderclicn", "bundle", "qoderclicn.js");
            var nodeExe = FindNodeExecutable(dir);
            if (File.Exists(qBundle) && nodeExe is not null)
            {
                var prefix = new List<string> { qBundle };
                prefix.AddRange(args);
                return new ResolvedExecutable(nodeExe, prefix);
            }
        }

        // Generic npm .cmd unwrapper (%dp0%\node_modules\...\*.js) avoids cmd.exe space-in-path bugs
        if (resolved.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            var unwrapped = TryUnwrapNpmCmd(resolved, dir, args);
            if (unwrapped is not null) return unwrapped;
        }

        // Generic .cmd/.bat fallback (use /d /c so spaces in resolved path stay quoted properly by ArgumentList)
        if (resolved.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
            resolved.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            var prefix = new List<string> { "/d", "/c", resolved };
            prefix.AddRange(args);
            return new ResolvedExecutable("cmd.exe", prefix);
        }

        return new ResolvedExecutable(resolved, args);
    }

    private static ResolvedExecutable? TryUnwrapNpmCmd(string cmdPath, string dir, IReadOnlyList<string> args)
    {
        try
        {
            var text = File.ReadAllText(cmdPath);
            var marker = "%dp0%\\node_modules\\";
            var idx = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;

            var start = idx + "%dp0%\\".Length;
            var end = text.IndexOf('"', start);
            if (end <= start) return null;

            var relPath = text[start..end].Replace('\\', Path.DirectorySeparatorChar);
            var fullJs = Path.Combine(dir, relPath);
            if (!File.Exists(fullJs)) return null;

            var nodeExe = FindNodeExecutable(dir);
            if (nodeExe is null) return null;

            var prefix = new List<string> { fullJs };
            prefix.AddRange(args);
            return new ResolvedExecutable(nodeExe, prefix);
        }
        catch
        {
            return null;
        }
    }

    public static string? FindNodeExecutable(string? preferredDir = null)
    {
        if (!string.IsNullOrEmpty(preferredDir))
        {
            var sibling = Path.Combine(preferredDir, "node.exe");
            if (File.Exists(sibling)) return sibling;
        }
        return FindOnPath("node.exe") ?? FindOnPath("node");
    }

    /// <summary>
    /// Refreshes the current process's PATH from Windows User + Machine registry entries
    /// (plus common user CLI bin folders) so freshly installed CLIs work without app restart.
    /// </summary>
    public static void RefreshProcessPathFromWindowsRegistry()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var machine = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) ?? "";
            var user = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? "";
            var existing = Environment.GetEnvironmentVariable("PATH") ?? "";

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var extraDirs = new[]
            {
                Path.Combine(localApp, "agy", "bin"),
                Path.Combine(home, ".local", "bin"),
                Path.Combine(home, ".kimi-code", "bin"),
                Path.Combine(home, ".grok", "bin"),
                Path.Combine(home, ".qoder-cn", "bin", "qoderclicn"),
                Path.Combine(localApp, "Programs", "Tuanjie Cowork", "cli", "bin", "win32-x64"),
                Path.Combine(localApp, "ChorusCode", "runtimes", "node"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm")
            };

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ordered = new List<string>();
            void AddEntries(string raw)
            {
                foreach (var p in raw.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (seen.Add(p)) ordered.Add(p);
                }
            }

            AddEntries(user);
            AddEntries(machine);
            AddEntries(existing);
            foreach (var d in extraDirs)
            {
                if (Directory.Exists(d) && seen.Add(d)) ordered.Add(d);
            }

            Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, ordered));
        }
        catch
        {
            // Best-effort PATH refresh
        }
    }

    /// <summary>
    /// Builds native direct environment variable overrides (Zero-Proxy) from agent configuration
    /// or a borrowed Model Provider.
    /// </summary>
    public static Dictionary<string, string> BuildAgentEnvironment(Models.AgentConfig agent)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var entry = CliCatalog.Find(agent.Id);

        if (agent.BorrowedProvider is { } bp)
        {
            if (!string.IsNullOrWhiteSpace(bp.ApiKey))
                env["CHORUS_PROVIDER_API_KEY"] = bp.ApiKey;

            var idLower = (agent.Id ?? string.Empty).Trim().ToLowerInvariant();
            if (DeepSeekHarness.IsAgent(agent.Id))
            {
                // DeepSeek Harness reads CHORUS_PROVIDER_API_KEY via its temporary --patch provider block;
                // avoid setting DEEPSEEK_* env vars so ConfigureEnvironment keeps the user's native DSH_HOME.
            }
            else if (agent.Driver == Models.AgentDriverType.Codex || idLower == "codex")
            {
                env["OPENAI_BASE_URL"] = bp.BaseUrl;
                if (!string.IsNullOrWhiteSpace(bp.ApiKey))
                    env["OPENAI_API_KEY"] = bp.ApiKey;
            }
            else if (agent.Driver == Models.AgentDriverType.Claude || idLower == "claude")
            {
                env["ANTHROPIC_BASE_URL"] = bp.BaseUrl;
                if (!string.IsNullOrWhiteSpace(bp.ApiKey))
                    env["ANTHROPIC_AUTH_TOKEN"] = bp.ApiKey;
                if (!string.IsNullOrWhiteSpace(bp.ModelId))
                    env["ANTHROPIC_MODEL"] = bp.ModelId;
            }
            else if (agent.Driver == Models.AgentDriverType.OpenCode || idLower == "opencode")
            {
                var isAnthropic = bp.Protocol == ModelProviderProtocols.AnthropicMessages;
                var ocBaseUrl = isAnthropic ? ModelProviderRouting.EnsureV1Suffix(bp.BaseUrl) : bp.BaseUrl;
                var ocConfig = new
                {
                    schema = "https://opencode.ai/config.json",
                    provider = new Dictionary<string, object>
                    {
                        ["chorus_provider"] = new
                        {
                            npm = isAnthropic ? "@ai-sdk/anthropic" : "@ai-sdk/openai-compatible",
                            name = string.IsNullOrWhiteSpace(bp.ProviderName) ? "Chorus Provider" : bp.ProviderName,
                            options = new
                            {
                                baseURL = ocBaseUrl,
                                apiKey = bp.ApiKey
                            },
                            models = new Dictionary<string, object>
                            {
                                [bp.ModelId] = new { name = bp.ModelId }
                            }
                        }
                    }
                };
                var json = System.Text.Json.JsonSerializer.Serialize(ocConfig).Replace("\"schema\":", "\"$schema\":", StringComparison.Ordinal);
                env["OPENCODE_CONFIG_CONTENT"] = json;
                if (isAnthropic)
                {
                    env["ANTHROPIC_BASE_URL"] = ocBaseUrl;
                    if (!string.IsNullOrWhiteSpace(bp.ApiKey)) env["ANTHROPIC_API_KEY"] = bp.ApiKey;
                }
                else
                {
                    env["OPENAI_BASE_URL"] = bp.BaseUrl;
                    if (!string.IsNullOrWhiteSpace(bp.ApiKey)) env["OPENAI_API_KEY"] = bp.ApiKey;
                }
            }
            else
            {
                if (entry is not null && !string.IsNullOrWhiteSpace(entry.BaseUrlEnvVar))
                    env[entry.BaseUrlEnvVar] = bp.BaseUrl;
                if (entry is not null && !string.IsNullOrWhiteSpace(entry.ApiKeyEnvVar) && !string.IsNullOrWhiteSpace(bp.ApiKey))
                    env[entry.ApiKeyEnvVar] = bp.ApiKey;

                if (bp.Protocol == ModelProviderProtocols.AnthropicMessages)
                {
                    env.TryAdd("ANTHROPIC_BASE_URL", bp.BaseUrl);
                    if (!string.IsNullOrWhiteSpace(bp.ApiKey)) env.TryAdd("ANTHROPIC_AUTH_TOKEN", bp.ApiKey);
                }
                else if (bp.Protocol == ModelProviderProtocols.Gemini)
                {
                    env.TryAdd("GOOGLE_GEMINI_BASE_URL", bp.BaseUrl);
                    if (!string.IsNullOrWhiteSpace(bp.ApiKey)) env.TryAdd("GEMINI_API_KEY", bp.ApiKey);
                }
                else
                {
                    env.TryAdd("OPENAI_BASE_URL", bp.BaseUrl);
                    if (!string.IsNullOrWhiteSpace(bp.ApiKey)) env.TryAdd("OPENAI_API_KEY", bp.ApiKey);
                }
            }

            if (agent.EnvVars is { Count: > 0 })
            {
                foreach (var (k, v) in agent.EnvVars)
                {
                    if (!string.IsNullOrWhiteSpace(k) && v is not null)
                        env[k.Trim()] = v;
                }
            }
            return env;
        }

        var hasBaseUrl = !string.IsNullOrWhiteSpace(agent.CustomBaseUrl);
        var hasApiKey = !string.IsNullOrWhiteSpace(agent.CustomApiKey);

        if (hasBaseUrl && entry is not null && !string.IsNullOrWhiteSpace(entry.BaseUrlEnvVar))
        {
            env[entry.BaseUrlEnvVar] = agent.CustomBaseUrl.Trim();
        }

        if (hasApiKey)
        {
            if (agent.Driver == Models.AgentDriverType.Claude || string.Equals(agent.Id, "claude", StringComparison.OrdinalIgnoreCase))
            {
                // Official Anthropic API uses ANTHROPIC_API_KEY; third-party/direct compatible endpoints use ANTHROPIC_AUTH_TOKEN
                var keyVar = hasBaseUrl ? "ANTHROPIC_AUTH_TOKEN" : "ANTHROPIC_API_KEY";
                env[keyVar] = agent.CustomApiKey.Trim();
            }
            else if (entry is not null && !string.IsNullOrWhiteSpace(entry.ApiKeyEnvVar))
            {
                env[entry.ApiKeyEnvVar] = agent.CustomApiKey.Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(agent.DefaultModel) && entry is not null && !string.IsNullOrWhiteSpace(entry.ModelEnvVar))
        {
            env[entry.ModelEnvVar] = agent.DefaultModel.Trim();
        }

        if (agent.EnvVars is { Count: > 0 })
        {
            foreach (var (k, v) in agent.EnvVars)
            {
                if (!string.IsNullOrWhiteSpace(k) && v is not null)
                    env[k.Trim()] = v;
            }
        }

        return env;
    }

    public static ProcessStartInfo CreateStartInfo(
        ResolvedExecutable exe,
        IEnumerable<string> args,
        string workingDirectory,
        bool redirectStdin = true,
        IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe.FileName,
            WorkingDirectory = AgentCollab.Server.Orchestration.WorkspacePath.Require(workingDirectory),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectStdin,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (redirectStdin)
            psi.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        foreach (var a in exe.PrefixArgs)
            psi.ArgumentList.Add(a);
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        // Remove nested-session guard env vars so spawned CLIs don't refuse to start
        psi.Environment.Remove("CLAUDECODE");
        psi.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");

        if (extraEnv is not null)
        {
            foreach (var (k, v) in extraEnv)
            {
                if (!string.IsNullOrWhiteSpace(k))
                    psi.Environment[k] = v;
            }
        }

        return psi;
    }

    public static async Task<(int ExitCode, string Stdout, string Stderr)> RunQuickProbeAsync(
        string commandPath,
        IReadOnlyList<string> args,
        int timeoutMs = 6000,
        IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        Process? proc = null;
        try
        {
            var exe = ResolveWindowsLaunch(commandPath);
            var psi = CreateStartInfo(exe, args, Environment.CurrentDirectory, redirectStdin: false, extraEnv: extraEnv);
            proc = Process.Start(psi);
            if (proc is null) return (-1, "", "Failed to start process");

            using var cts = new CancellationTokenSource(timeoutMs);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            return (proc.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (Exception ex)
        {
            if (proc is not null)
            {
                TryKillTree(proc);
                try { await proc.WaitForExitAsync(CancellationToken.None); } catch { }
            }
            return (-1, "", ex.Message);
        }
        finally
        {
            proc?.Dispose();
        }
    }

    public static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore race on already-exited process
        }
    }
}
