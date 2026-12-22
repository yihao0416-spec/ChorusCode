using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentCollab.Server.Models;
using AgentCollab.Server.Drivers;

namespace AgentCollab.Server.Orchestration;

/// <summary>
/// Provides workspace file discovery (`@file`), attachment image storage, built-in team presets,
/// external IDE launchers, and interactive command execution.
/// </summary>
public sealed partial class WorkspaceToolService
{
    private static readonly HashSet<string> PreviewIgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea", "target",
        "__pycache__", ".venv", "venv", ".next", ".nuxt", "packages"
    };

    // Generated frontend assets are valid preview targets but omitted from @file suggestions.
    private static readonly HashSet<string> IgnoredDirs = new(PreviewIgnoredDirs, StringComparer.OrdinalIgnoreCase)
    {
        "dist", "build"
    };

    private readonly string _attachmentsDir;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _runningTerminals = new();
    private readonly ConcurrentDictionary<string, (string RootDir, DateTimeOffset ExpiresAt)> _previewSessions = new();

    private static readonly HashSet<string> DangerousExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".ps1", ".psm1", ".msi", ".msp", ".vbs", ".vbe",
        ".jse", ".wsf", ".wsh", ".scr", ".com", ".pif", ".reg", ".hta", ".cpl", ".lnk"
    };

    private static readonly HashSet<string> CodeTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".css", ".scss", ".less", ".sass",
        ".json", ".jsonc", ".cs", ".csproj", ".sln", ".slnx", ".xaml", ".xml", ".config",
        ".py", ".go", ".rs", ".java", ".kt", ".kts", ".c", ".cpp", ".cc", ".h", ".hpp",
        ".sh", ".bash", ".zsh", ".ps1", ".psm1", ".bat", ".cmd", ".yaml", ".yml", ".toml",
        ".ini", ".env", ".sql", ".txt", ".log", ".csv", ".tsv", ".gitignore", ".gitattributes",
        ".editorconfig", ".dockerfile", ".vue", ".svelte", ".astro", ".php", ".rb", ".swift",
        ".dart", ".lua", ".r", ".proto", ".graphql", ".gql", ".http", ".rest"
    };

    private static readonly HashSet<string> KnownTextFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Dockerfile", "Makefile", "Procfile", "LICENSE", "NOTICE", "CHANGELOG", "README",
        ".gitignore", ".gitattributes", ".editorconfig", ".env", ".npmrc", ".prettierrc"
    };

    [GeneratedRegex(@"#L(\d+)(?:-L?(\d+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex HashLineRangeRegex();

    [GeneratedRegex(@":(\d+)(?:-(\d+))?$")]
    private static partial Regex ColonLineRangeRegex();

    // Markdown links can start with /C:/ or carry a drive added by an older preview (D:\C:\).
    [GeneratedRegex(@"^(?:[A-Za-z]:)?[\\/](?=[A-Za-z]:[\\/])")]
    private static partial Regex ExtraDrivePrefixRegex();

    [GeneratedRegex(@"^(.+?[.-])(?:[a-z0-9_-]{8}|[a-f0-9]{6,64})(\.(?:[cm]?js|css))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BuildAssetRegex();

    [GeneratedRegex(@"^data:image/([a-zA-Z0-9+.-]+);base64,(.+)$", RegexOptions.Singleline)]
    private static partial Regex DataUrlRegex();

    public WorkspaceToolService(string dataDirectory)
    {
        _attachmentsDir = Path.Combine(dataDirectory, "attachments");
        Directory.CreateDirectory(_attachmentsDir);
    }

    public List<WorkspaceFileEntry> SearchWorkspaceFiles(string workspacePath, string? query, int limit = 40)
    {
        var results = new List<WorkspaceFileEntry>();
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
            return results;

        var root = Path.GetFullPath(workspacePath);
        var q = (query ?? string.Empty).Trim();
        var stack = new Stack<string>();
        stack.Push(root);
        var visited = 0;
        const int maxWalk = 4500;

        while (stack.Count > 0 && visited < maxWalk)
        {
            var dir = stack.Pop();
            IEnumerable<string> subDirs;
            try { subDirs = Directory.GetDirectories(dir); }
            catch { continue; }

            foreach (var sub in subDirs)
            {
                var name = Path.GetFileName(sub);
                if (IgnoredDirs.Contains(name) || WorkspacePath.ResolveChild(root, Path.GetRelativePath(root, sub)) is null) continue;
                visited++;
                var rel = Path.GetRelativePath(root, sub).Replace('\\', '/');
                if (string.IsNullOrEmpty(q) || rel.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new WorkspaceFileEntry(rel + "/", name, true, 0));
                }
                if (visited < maxWalk) stack.Push(sub);
            }

            IEnumerable<string> files;
            try { files = Directory.GetFiles(dir); }
            catch { continue; }

            foreach (var file in files)
            {
                visited++;
                if (WorkspacePath.ResolveChild(root, Path.GetRelativePath(root, file)) is null) continue;
                var name = Path.GetFileName(file);
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (string.IsNullOrEmpty(q) || rel.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    long len = 0;
                    try { len = new FileInfo(file).Length; } catch { }
                    results.Add(new WorkspaceFileEntry(rel, name, false, len));
                }
            }
        }

        return results
            .OrderBy(e => e.IsDirectory ? 1 : 0)
            .ThenBy(e => string.IsNullOrEmpty(q) ? e.RelativePath.Length : (e.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1))
            .ThenBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(limit, 1, 100))
            .ToList();
    }

    public string? ReadFileContextSnippet(string workspacePath, string relativePath, int maxLines = 220, int maxChars = 14000)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || string.IsNullOrWhiteSpace(relativePath))
            return null;

        try
        {
            var root = Path.GetFullPath(workspacePath);
            var cleanRel = relativePath.Trim();
            var candidate = WorkspacePath.ResolveChild(root, cleanRel);
            if (candidate is null) return null;

            if (Directory.Exists(candidate))
            {
                var children = Directory.EnumerateFileSystemEntries(candidate)
                    .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/'))
                    .Take(50);
                return $"### 目录 `{cleanRel}/`\n```\n{string.Join("\n", children)}\n```";
            }

            if (!File.Exists(candidate))
                return null;

            var lines = new List<string>();
            var charCount = 0;
            var truncated = false;
            using var sr = new StreamReader(candidate, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (lines.Count < maxLines && sr.ReadLine() is { } line)
            {
                if (charCount + line.Length > maxChars)
                {
                    truncated = true;
                    break;
                }
                lines.Add(line);
                charCount += line.Length + 1;
            }
            if (!sr.EndOfStream) truncated = true;

            var ext = Path.GetExtension(candidate).TrimStart('.');
            var body = string.Join("\n", lines);
            var note = truncated ? "\n...(已截断)" : "";
            return $"### 文件 `{cleanRel}`\n```{ext}\n{body}{note}\n```";
        }
        catch
        {
            return null;
        }
    }

    public async Task<AttachmentRef> SaveBase64ImageAsync(string dataUrl, string? fileName = null)
    {
        var m = DataUrlRegex().Match(dataUrl.Trim());
        if (!m.Success)
            throw new InvalidOperationException("图片数据格式无效，仅支持 data:image/*;base64,...");

        var extRaw = m.Groups[1].Value.ToLowerInvariant();
        var ext = extRaw switch
        {
            "png" => ".png",
            "jpeg" or "jpg" => ".jpg",
            "webp" => ".webp",
            "gif" => ".gif",
            _ => ".png"
        };

        var bytes = Convert.FromBase64String(m.Groups[2].Value);
        if (bytes.Length > 15 * 1024 * 1024)
            throw new InvalidOperationException("图片大小超过 15 MB 限制。");

        var id = $"img_{Guid.NewGuid():N}"[..14];
        var safeBase = string.IsNullOrWhiteSpace(fileName)
            ? id
            : SanitizeFileName(Path.GetFileNameWithoutExtension(fileName));
        var storedName = $"{id}_{safeBase}{ext}";
        var fullPath = Path.Combine(_attachmentsDir, storedName);
        await File.WriteAllBytesAsync(fullPath, bytes);

        return new AttachmentRef(
            Id: id,
            FileName: string.IsNullOrWhiteSpace(fileName) ? storedName : fileName!,
            LocalPath: fullPath,
            Url: $"/api/attachments/{Uri.EscapeDataString(storedName)}",
            Kind: "image"
        );
    }

    public async Task<AttachmentRef> SaveBase64FileAsync(string base64Content, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new InvalidOperationException("文件名不能为空。");

        var raw = (base64Content ?? string.Empty).Trim();
        var commaIdx = raw.IndexOf(',');
        if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && commaIdx >= 0)
            raw = raw[(commaIdx + 1)..];

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(raw);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("文件内容编码无效。");
        }

        if (bytes.Length > 10 * 1024 * 1024)
            throw new InvalidOperationException("上传文件大小超过 10 MB 限制。");

        var id = $"file_{Guid.NewGuid():N}"[..14];
        var ext = Path.GetExtension(fileName);
        var safeBase = SanitizeFileName(Path.GetFileNameWithoutExtension(fileName));
        var safeExt = string.IsNullOrWhiteSpace(ext) ? ".bin" : "." + SanitizeFileName(ext.TrimStart('.'));
        var storedName = $"{id}_{safeBase}{safeExt}";
        var fullPath = Path.Combine(_attachmentsDir, storedName);
        await File.WriteAllBytesAsync(fullPath, bytes);

        return new AttachmentRef(
            Id: id,
            FileName: Path.GetFileName(fileName),
            LocalPath: fullPath,
            Url: $"/api/attachments/{Uri.EscapeDataString(storedName)}",
            Kind: "file"
        );
    }

    public string? ResolveAttachmentPath(string storedFileName)
    {
        if (string.IsNullOrWhiteSpace(storedFileName)) return null;
        var full = WorkspacePath.ResolveChild(_attachmentsDir, storedFileName);
        return File.Exists(full) ? full : null;
    }

    public async Task<(string RunId, int ExitCode, string Output)> RunTerminalCommandAsync(
        string workingDirectory,
        string command,
        CancellationToken ct,
        string? requestedRunId = null)
    {
        var runId = requestedRunId ?? Guid.NewGuid().ToString("D");
        if (!Guid.TryParseExact(runId, "D", out _))
            throw new InvalidOperationException("终端运行标识无效。");
        var cwd = WorkspacePath.Require(workingDirectory);

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);

        using var proc = new Process { StartInfo = psi };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));
        if (!_runningTerminals.TryAdd(runId, timeoutCts))
            throw new InvalidOperationException("终端运行标识已在使用。");

        Task<string>? outTask = null;
        Task<string>? errTask = null;
        try
        {
            timeoutCts.Token.ThrowIfCancellationRequested();
            if (!proc.Start()) throw new InvalidOperationException("无法启动终端进程。");
            outTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
            errTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var stdout = (await outTask).TrimEnd();
            var stderr = (await errTask).TrimEnd();
            var combined = string.IsNullOrEmpty(stderr) ? stdout
                : string.IsNullOrEmpty(stdout) ? stderr
                : $"{stdout}\n{stderr}";

            if (combined.Length > 40_000)
                combined = combined[..40_000] + "\n...(输出已截断)";

            return (runId, proc.ExitCode, combined);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            var stdout = outTask is null ? string.Empty : (await outTask).TrimEnd();
            var stderr = errTask is null ? string.Empty : (await errTask).TrimEnd();
            var combined = string.IsNullOrEmpty(stderr) ? stdout
                : string.IsNullOrEmpty(stdout) ? stderr
                : $"{stdout}\n{stderr}";
            if (combined.Length > 40_000)
                combined = combined[..40_000] + "\n...(输出已截断)";
            return (runId, -1, string.IsNullOrEmpty(combined) ? "[已取消或超时]" : $"{combined}\n[已取消或超时]");
        }
        finally
        {
            _runningTerminals.TryRemove(runId, out _);
        }
    }

    public bool KillTerminalRun(string runId)
    {
        if (!_runningTerminals.TryGetValue(runId, out var cancellation)) return false;
        try { cancellation.Cancel(); return true; }
        catch (ObjectDisposedException) { return false; }
    }

    public bool OpenInExternalTool(string path, string tool)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var target = File.Exists(path) ? Path.GetDirectoryName(path) ?? path : path;
        if (!Directory.Exists(target)) return false;

        try
        {
            var command = tool?.ToLowerInvariant() switch
            {
                "vscode" => "code",
                "cursor" => "cursor",
                "wt" => "wt.exe",
                "explorer" => "explorer.exe",
                _ => null
            };
            if (command is null) return false;
            var executable = command == "explorer.exe"
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), command)
                : CliProcessHelper.FindOnPath(command);
            if (executable is null || !File.Exists(executable)) return false;
            // Windows editor installations expose a launcher in their bin folder.
            if (command is "code" or "cursor" && Path.GetExtension(executable) is ".cmd" or ".bat")
            {
                var app = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(executable)!, "..",
                    command == "code" ? "Code.exe" : "Cursor.exe"));
                if (File.Exists(app)) executable = app;
            }
            var psi = new ProcessStartInfo(executable) { UseShellExecute = true };
            if (command == "wt.exe") psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add(target);
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsDangerousExecutable(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path.Trim());
        return !string.IsNullOrEmpty(ext) && DangerousExtensions.Contains(ext);
    }

    public static (string NormalizedPath, int? StartLine, int? EndLine) ParseLocalPathInput(string rawPath, string? workspacePath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return (string.Empty, null, null);

        var cleaned = rawPath.Trim().Trim('"', '\'', '`', '<', '>').Trim();
        int? startLine = null;
        int? endLine = null;

        var hashMatch = HashLineRangeRegex().Match(cleaned);
        if (hashMatch.Success)
        {
            startLine = int.TryParse(hashMatch.Groups[1].Value, out var s1) ? s1 : null;
            endLine = hashMatch.Groups[2].Success && int.TryParse(hashMatch.Groups[2].Value, out var e1) ? e1 : startLine;
            cleaned = cleaned[..hashMatch.Index];
        }
        else
        {
            var colonMatch = ColonLineRangeRegex().Match(cleaned);
            if (colonMatch.Success && colonMatch.Index > 2)
            {
                startLine = int.TryParse(colonMatch.Groups[1].Value, out var s2) ? s2 : null;
                endLine = colonMatch.Groups[2].Success && int.TryParse(colonMatch.Groups[2].Value, out var e2) ? e2 : startLine;
                cleaned = cleaned[..colonMatch.Index];
            }
        }

        var isFileUri = cleaned.StartsWith("file://", StringComparison.OrdinalIgnoreCase);
        if (isFileUri)
        {
            var rest = cleaned["file://".Length..];
            if (rest.StartsWith("localhost/", StringComparison.OrdinalIgnoreCase))
            {
                rest = rest["localhost/".Length..];
            }
            else if (rest.StartsWith('/'))
            {
                // Local drive path like file:///C:/... -> strip leading slash(es)
                var trimmed = rest.TrimStart('/');
                if (trimmed.Length >= 2 && trimmed[1] == ':')
                    rest = trimmed;
            }
            // Otherwise if UNC like file://server/share/..., preserve \\server\share\...
            else if (!(rest.Length >= 2 && rest[1] == ':'))
            {
                rest = @"\\" + rest;
            }

            cleaned = rest;
        }

        // Decode URI paths once. Percent escapes in native filenames are literal.
        if (isFileUri || (cleaned.StartsWith('/') && ExtraDrivePrefixRegex().IsMatch(cleaned)))
        {
            try { cleaned = Uri.UnescapeDataString(cleaned); }
            catch (UriFormatException) { }
        }

        // GetFullPath would otherwise resolve \C:\... against the process's current drive.
        cleaned = ExtraDrivePrefixRegex().Replace(cleaned, string.Empty);
        cleaned = cleaned.Replace('/', Path.DirectorySeparatorChar);
        // Strip accidental trailing separator on non-root drive paths (e.g. C:\foo\ -> C:\foo)
        if (cleaned.Length > 3 && cleaned.EndsWith(Path.DirectorySeparatorChar))
            cleaned = cleaned.TrimEnd(Path.DirectorySeparatorChar);

        try
        {
            if (!Path.IsPathRooted(cleaned))
            {
                if (!string.IsNullOrWhiteSpace(workspacePath))
                    cleaned = Path.GetFullPath(Path.Combine(workspacePath, cleaned));
            }
            else
            {
                cleaned = Path.GetFullPath(cleaned);
            }
        }
        catch
        {
            // Keep best-effort cleaned string when path contains invalid characters
        }

        return (cleaned, startLine, endLine);
    }

    private static (string NormalizedPath, int? StartLine, int? EndLine) ResolveLocalReference(
        string rawPath, string? workspacePath, out IReadOnlyList<string>? candidates)
    {
        candidates = null;
        var parsed = ParseLocalPathInput(rawPath, workspacePath);
        var path = parsed.NormalizedPath;
        if (File.Exists(path) || Directory.Exists(path) || string.IsNullOrWhiteSpace(workspacePath) ||
            !Path.IsPathFullyQualified(workspacePath) || !Directory.Exists(workspacePath) || !WorkspacePath.Contains(workspacePath, path))
            return parsed;

        var root = new DirectoryInfo(workspacePath);
        if (root.Parent is null) return parsed;
        var input = rawPath.Trim().Trim('"', '\'', '`', '<', '>').Trim();
        var relative = !Path.IsPathRooted(input) && !input.StartsWith("file://", StringComparison.OrdinalIgnoreCase);
        var requested = Path.GetRelativePath(root.FullName, path);
        if (relative && requested.Contains('%'))
        {
            // Prefer the literal filename above, then try the Markdown-encoded spelling.
            var decoded = Uri.UnescapeDataString(requested);
            if (decoded.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return parsed;
            string? local;
            try { local = WorkspacePath.ResolveChild(root.FullName, decoded); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return parsed; }
            if (local is null) return parsed;
            if (File.Exists(local) || Directory.Exists(local))
                return (local, parsed.StartLine, parsed.EndLine);
            requested = Path.GetRelativePath(root.FullName, local);
        }

        var directoryOnly = Path.EndsInDirectorySeparator(input);
        var matches = FindWorkspaceMatches(root, requested, directoryOnly, out var uniqueSuffix);
        // Only a unique suffix match for a relative reference can be opened automatically.
        if (relative && uniqueSuffix)
            return (matches[0], parsed.StartLine, parsed.EndLine);

        if (matches.Count > 0)
            candidates = matches.Order(StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
        return parsed;
    }

    private static string? BuildAssetKey(string name)
    {
        var match = BuildAssetRegex().Match(name);
        return match.Success ? match.Groups[1].Value + match.Groups[2].Value : null;
    }

    private static List<string> FindWorkspaceMatches(DirectoryInfo root, string requested, bool directoryOnly, out bool uniqueSuffix)
    {
        const int maxEntries = 12000;
        var name = Path.GetFileName(requested);
        var suffix = Path.DirectorySeparatorChar + requested;
        var assetKey = BuildAssetKey(name);
        var exact = new List<string>();
        var sameName = new List<string>();
        var related = new List<string>();
        var pending = new Queue<DirectoryInfo>();
        pending.Enqueue(root);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        var visited = 0;
        var complete = true;
        while (pending.TryDequeue(out var folder))
        {
            try
            {
                foreach (var entry in folder.EnumerateFileSystemInfos("*", options))
                {
                    if (++visited > maxEntries)
                    {
                        complete = false;
                        pending.Clear();
                        break;
                    }
                    if (entry is DirectoryInfo directory)
                    {
                        if (PreviewIgnoredDirs.Contains(entry.Name)) continue;
                        pending.Enqueue(directory);
                    }
                    else if (directoryOnly) continue;

                    if (entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        var matches = entry.FullName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? exact : sameName;
                        matches.Add(entry.FullName);
                    }
                    else if (assetKey is not null && entry is FileInfo &&
                             assetKey.Equals(BuildAssetKey(entry.Name), StringComparison.OrdinalIgnoreCase))
                    {
                        related.Add(entry.FullName);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                complete = false;
            }
        }
        uniqueSuffix = complete && exact.Count == 1;
        if (exact.Count > 0) return exact;
        return sameName.Count > 0 ? sameName : related;
    }

    public string RegisterPreviewSession(string directoryPath)
    {
        var fullDir = Path.GetFullPath(directoryPath);
        var now = DateTimeOffset.UtcNow;
        if (_previewSessions.Count >= 120)
        {
            foreach (var kv in _previewSessions)
            {
                if (kv.Value.ExpiresAt < now)
                    _previewSessions.TryRemove(kv.Key, out _);
            }
            while (_previewSessions.Count >= 120)
            {
                var first = _previewSessions.Keys.FirstOrDefault();
                if (first is null) break;
                _previewSessions.TryRemove(first, out _);
            }
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        _previewSessions[token] = (fullDir, now.AddHours(6));
        return token;
    }

    public (string FullPath, string MimeType)? ResolvePreviewSessionAsset(string token, string relativeAssetPath)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(relativeAssetPath))
            return null;

        if (!_previewSessions.TryGetValue(token, out var session))
            return null;

        if (session.ExpiresAt < DateTimeOffset.UtcNow)
        {
            _previewSessions.TryRemove(token, out _);
            return null;
        }

        var decoded = relativeAssetPath;
        try { decoded = Uri.UnescapeDataString(decoded); }
        catch (UriFormatException) { }

        var normalizedRel = decoded.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        var full = WorkspacePath.ResolveChild(session.RootDir, normalizedRel);
        if (full is null || !File.Exists(full))
            return null;

        return (full, GetMimeType(Path.GetExtension(full)));
    }

    public LocalPathInspectResponse InspectLocalPath(string rawPath, string? workspacePath)
    {
        var (fullPath, startLine, endLine) = ResolveLocalReference(rawPath, workspacePath, out var candidates);
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return new LocalPathInspectResponse(
                Exists: false,
                Kind: "missing",
                FullPath: string.Empty,
                Name: string.Empty,
                Extension: string.Empty,
                ViewerType: "missing",
                MimeType: "application/octet-stream",
                SizeBytes: 0,
                LastModifiedIso: string.Empty,
                ParentPath: null,
                Breadcrumbs: [],
                Error: "路径为空");
        }

        var breadcrumbs = BuildBreadcrumbs(fullPath);

        if (Directory.Exists(fullPath))
        {
            var dirInfo = new DirectoryInfo(fullPath);
            var entries = new List<LocalDirectoryEntry>();
            var totalEntries = 0;
            var entriesTruncated = false;

            try
            {
                var dirs = dirInfo.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase);
                var files = dirInfo.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase);

                foreach (var d in dirs)
                {
                    totalEntries++;
                    if (entries.Count < 300)
                    {
                        entries.Add(new LocalDirectoryEntry(
                            Name: d.Name,
                            FullPath: d.FullName,
                            IsDirectory: true,
                            SizeBytes: 0,
                            Extension: string.Empty,
                            LastModifiedIso: d.LastWriteTimeUtc.ToString("O")));
                    }
                    else
                    {
                        entriesTruncated = true;
                    }
                }

                foreach (var f in files)
                {
                    totalEntries++;
                    if (entries.Count < 300)
                    {
                        entries.Add(new LocalDirectoryEntry(
                            Name: f.Name,
                            FullPath: f.FullName,
                            IsDirectory: false,
                            SizeBytes: f.Length,
                            Extension: f.Extension.ToLowerInvariant(),
                            LastModifiedIso: f.LastWriteTimeUtc.ToString("O")));
                    }
                    else
                    {
                        entriesTruncated = true;
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return new LocalPathInspectResponse(
                    Exists: true,
                    Kind: "directory",
                    FullPath: dirInfo.FullName,
                    Name: dirInfo.Name,
                    Extension: string.Empty,
                    ViewerType: "directory",
                    MimeType: "inode/directory",
                    SizeBytes: 0,
                    LastModifiedIso: dirInfo.LastWriteTimeUtc.ToString("O"),
                    ParentPath: dirInfo.Parent?.FullName,
                    Breadcrumbs: breadcrumbs,
                    Entries: entries,
                    EntriesTruncated: entriesTruncated,
                    TotalEntries: totalEntries,
                    Error: $"部分内容无法访问: {ex.Message}");
            }

            return new LocalPathInspectResponse(
                Exists: true,
                Kind: "directory",
                FullPath: dirInfo.FullName,
                Name: string.IsNullOrEmpty(dirInfo.Name) ? dirInfo.FullName : dirInfo.Name,
                Extension: string.Empty,
                ViewerType: "directory",
                MimeType: "inode/directory",
                SizeBytes: 0,
                LastModifiedIso: dirInfo.LastWriteTimeUtc.ToString("O"),
                ParentPath: dirInfo.Parent?.FullName,
                Breadcrumbs: breadcrumbs,
                Entries: entries,
                EntriesTruncated: entriesTruncated,
                TotalEntries: totalEntries);
        }

        if (File.Exists(fullPath))
        {
            var fileInfo = new FileInfo(fullPath);
            var ext = fileInfo.Extension.ToLowerInvariant();
            var mime = GetMimeType(ext);
            var viewer = DetermineViewerType(fileInfo.FullName, fileInfo.Name, ext);

            string? textContent = null;
            var truncated = false;
            var totalLines = 0;
            string? previewUrl = null;

            if (viewer is "html" or "markdown" or "svg" or "code")
            {
                try
                {
                    const int maxPreviewBytes = 512 * 1024;
                    using var fs = new FileStream(fileInfo.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (fs.Length > maxPreviewBytes)
                    {
                        truncated = true;
                        var buf = new byte[maxPreviewBytes];
                        var read = fs.Read(buf, 0, buf.Length);
                        textContent = DecodeUtf8Prefix(buf, read);
                    }
                    else
                    {
                        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                        textContent = reader.ReadToEnd();
                    }

                    if (!string.IsNullOrEmpty(textContent))
                        totalLines = textContent.Split('\n').Length;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    return new LocalPathInspectResponse(
                        Exists: true,
                        Kind: "file",
                        FullPath: fileInfo.FullName,
                        Name: fileInfo.Name,
                        Extension: ext,
                        ViewerType: "binary",
                        MimeType: mime,
                        SizeBytes: fileInfo.Length,
                        LastModifiedIso: fileInfo.LastWriteTimeUtc.ToString("O"),
                        ParentPath: fileInfo.DirectoryName,
                        Breadcrumbs: breadcrumbs,
                        Error: $"无法读取文件内容: {ex.Message}");
                }
            }

            if (viewer is "html" or "svg" or "image" or "video" or "audio" or "pdf")
            {
                var parentDir = fileInfo.DirectoryName;
                if (!string.IsNullOrEmpty(parentDir))
                {
                    var token = RegisterPreviewSession(parentDir);
                    previewUrl = $"/preview-session/{token}/{Uri.EscapeDataString(fileInfo.Name)}";
                }
            }

            return new LocalPathInspectResponse(
                Exists: true,
                Kind: "file",
                FullPath: fileInfo.FullName,
                Name: fileInfo.Name,
                Extension: ext,
                ViewerType: viewer,
                MimeType: mime,
                SizeBytes: fileInfo.Length,
                LastModifiedIso: fileInfo.LastWriteTimeUtc.ToString("O"),
                ParentPath: fileInfo.DirectoryName,
                Breadcrumbs: breadcrumbs,
                StartLine: startLine,
                EndLine: endLine,
                TextContent: textContent,
                Truncated: truncated,
                TotalLines: totalLines,
                PreviewUrl: previewUrl);
        }

        var parent = Path.GetDirectoryName(fullPath);
        return new LocalPathInspectResponse(
            Exists: false,
            Kind: "missing",
            FullPath: fullPath,
            Name: Path.GetFileName(fullPath),
            Extension: Path.GetExtension(fullPath).ToLowerInvariant(),
            ViewerType: "missing",
            MimeType: "application/octet-stream",
            SizeBytes: 0,
            LastModifiedIso: string.Empty,
            ParentPath: string.IsNullOrEmpty(parent) ? null : parent,
            Breadcrumbs: breadcrumbs,
            StartLine: startLine,
            EndLine: endLine,
            Error: "文件或文件夹不存在",
            CandidatePaths: candidates);
    }

    public OpenExternalResponse OpenExternalPath(OpenExternalRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Path))
            return new OpenExternalResponse(false, string.Empty, "none", false, "目标路径不能为空");

        var mode = (req.Mode ?? "default").Trim().ToLowerInvariant();
        var trimmedRaw = req.Path.Trim();

        if (mode == "url" || trimmedRaw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || trimmedRaw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(trimmedRaw, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return new OpenExternalResponse(false, trimmedRaw, "url", false, "仅支持打开 http/https 链接");

            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                return new OpenExternalResponse(true, uri.AbsoluteUri, "url");
            }
            catch (Exception ex)
            {
                return new OpenExternalResponse(false, uri.AbsoluteUri, "url", false, ex.Message);
            }
        }

        var (fullPath, parsedLine, _) = ResolveLocalReference(trimmedRaw, req.WorkspacePath, out var candidates);
        if (candidates is not null)
            return new OpenExternalResponse(false, fullPath, mode, false, "原路径未找到，请在预览中选择匹配的文件或目录");
        if (string.IsNullOrWhiteSpace(fullPath))
            return new OpenExternalResponse(false, trimmedRaw, mode, false, "无法解析路径");

        var isFile = File.Exists(fullPath);
        var isDir = Directory.Exists(fullPath);
        if (!isFile && !isDir)
            return new OpenExternalResponse(false, fullPath, mode, false, "文件或文件夹不存在");

        var effectiveLine = req.Line ?? parsedLine;

        try
        {
            if (mode == "reveal")
            {
                LaunchExplorerReveal(fullPath, isFile);
                return new OpenExternalResponse(true, fullPath, "reveal");
            }

            if (mode == "ide")
            {
                var command = string.Equals(req.Tool, "cursor", StringComparison.OrdinalIgnoreCase) ? "cursor" : "code";
                var executable = ResolveIdeExecutable(command);
                if (executable is null)
                    return new OpenExternalResponse(false, fullPath, "ide", false, $"未检测到 {(command == "cursor" ? "Cursor" : "VS Code")} CLI");

                var psi = new ProcessStartInfo(executable) { UseShellExecute = true };
                if (isFile && effectiveLine is > 0)
                {
                    psi.ArgumentList.Add("-g");
                    psi.ArgumentList.Add($"{fullPath}:{effectiveLine.Value}");
                }
                else
                {
                    psi.ArgumentList.Add(fullPath);
                }
                Process.Start(psi);
                return new OpenExternalResponse(true, fullPath, "ide");
            }

            // Default mode: folder opens in Explorer; dangerous executables downgrade safely to reveal
            if (isDir)
            {
                LaunchExplorerReveal(fullPath, isFile: false);
                return new OpenExternalResponse(true, fullPath, "default");
            }

            if (IsDangerousExecutable(fullPath))
            {
                LaunchExplorerReveal(fullPath, isFile: true);
                var ext = Path.GetExtension(fullPath);
                return new OpenExternalResponse(
                    Opened: true,
                    ResolvedPath: fullPath,
                    ModeUsed: "reveal",
                    DowngradedToReveal: true,
                    Message: $"安全保护：已阻止直接运行 {ext}，并在资源管理器中定位选中该文件");
            }

            Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
            return new OpenExternalResponse(true, fullPath, "default");
        }
        catch (Exception ex)
        {
            return new OpenExternalResponse(false, fullPath, mode, false, ex.Message);
        }
    }

    private static void LaunchExplorerReveal(string fullPath, bool isFile)
    {
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (isFile)
        {
            var psi = new ProcessStartInfo(explorer)
            {
                UseShellExecute = false,
                Arguments = $"/select,\"{fullPath}\""
            };
            Process.Start(psi);
        }
        else
        {
            var psi = new ProcessStartInfo(explorer) { UseShellExecute = true };
            psi.ArgumentList.Add(fullPath);
            Process.Start(psi);
        }
    }

    private static string? ResolveIdeExecutable(string command)
    {
        var executable = CliProcessHelper.FindOnPath(command);
        if (executable is null || !File.Exists(executable)) return null;
        if (Path.GetExtension(executable) is ".cmd" or ".bat")
        {
            var app = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(executable)!, "..",
                command == "cursor" ? "Cursor.exe" : "Code.exe"));
            if (File.Exists(app)) return app;
        }
        return executable;
    }

    private static List<PathBreadcrumbSegment> BuildBreadcrumbs(string fullPath)
    {
        var list = new List<PathBreadcrumbSegment>();
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
            return list;

        list.Add(new PathBreadcrumbSegment(root.TrimEnd('\\'), root));
        var rel = fullPath[root.Length..].Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(rel))
            return list;

        var current = root;
        foreach (var seg in rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, seg);
            list.Add(new PathBreadcrumbSegment(seg, current));
        }
        return list;
    }

    private static string DetermineViewerType(string fullPath, string fileName, string ext)
    {
        if (ext is ".html" or ".htm") return "html";
        if (ext is ".md" or ".markdown" or ".mdx") return "markdown";
        if (ext == ".svg") return "svg";
        if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".ico" or ".avif") return "image";
        if (ext is ".mp4" or ".webm" or ".mov" or ".m4v") return "video";
        if (ext is ".mp3" or ".wav" or ".ogg" or ".m4a" or ".flac") return "audio";
        if (ext == ".pdf") return "pdf";
        if (CodeTextExtensions.Contains(ext) || KnownTextFileNames.Contains(fileName)) return "code";

        if (string.IsNullOrEmpty(ext))
        {
            try
            {
                var buf = new byte[4096];
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var read = fs.Read(buf, 0, buf.Length);
                if (!buf.AsSpan(0, read).Contains((byte)0))
                    return "code";
            }
            catch { }
        }

        return "binary";
    }

    private static string DecodeUtf8Prefix(byte[] bytes, int length)
    {
        // Trim incomplete trailing UTF-8 multi-byte sequence when truncated mid-character
        var validLen = length;
        if (validLen > 0 && validLen == bytes.Length)
        {
            var i = validLen - 1;
            while (i >= Math.Max(0, validLen - 4) && (bytes[i] & 0b1100_0000) == 0b1000_0000)
                i--;
            if (i >= 0 && (bytes[i] & 0b1000_0000) != 0)
            {
                var lead = bytes[i];
                var expectedBytes = (lead & 0b1110_0000) == 0b1100_0000 ? 2
                    : (lead & 0b1111_0000) == 0b1110_0000 ? 3
                    : (lead & 0b1111_1000) == 0b1111_0000 ? 4 : 1;
                if (i + expectedBytes > validLen)
                    validLen = i;
            }
        }
        var offset = validLen >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(bytes, offset, validLen - offset);
    }

    private static string GetMimeType(string ext) => ext.ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".js" or ".mjs" or ".cjs" => "application/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" or ".jsonc" => "application/json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".ico" => "image/x-icon",
        ".avif" => "image/avif",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".ogg" => "audio/ogg",
        ".m4a" => "audio/mp4",
        ".flac" => "audio/flac",
        ".pdf" => "application/pdf",
        ".md" or ".markdown" => "text/markdown; charset=utf-8",
        ".txt" or ".log" or ".cs" or ".ts" or ".py" or ".xml" or ".yaml" or ".yml" => "text/plain; charset=utf-8",
        _ => "application/octet-stream"
    };

    public static List<TeamPreset> GetBuiltInPresets() =>
    [
        new TeamPreset(
            Id: "team_moderator_core",
            Name: "敏捷交付团队（主持人调度）",
            Description: "3人精简闭环：主持分工 → 专人写代码 → 专人审查与验证，适合全自动接力交付。",
            GroupMode: GroupModes.Moderator,
            UseWorktree: false,
            MaxAutoHops: 5,
            IsBuiltIn: true,
            Roles:
            [
                TeamRoleCatalog.CreatePresetRole("lead", isModerator: true),
                TeamRoleCatalog.CreatePresetRole("coder"),
                TeamRoleCatalog.CreatePresetRole("reviewer")
            ]
        ),
        FullStackTeam.Create()
    ];

    private static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }
        var s = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(s) ? "image" : (s.Length > 24 ? s[..24] : s);
    }

    // ---- Feature #1: Project Shared Rules & Memory ----

    public (ProjectRulesResponse Response, string CombinedPrompt) LoadProjectRules(string workspacePath, bool autoInjectEnabled)
    {
        var detected = new List<ProjectRuleFileInfo>();
        var chorusContent = string.Empty;
        var agentsContent = string.Empty;

        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
        {
            return (new ProjectRulesResponse(workspacePath, autoInjectEnabled, detected, chorusContent, agentsContent), string.Empty);
        }

        var root = Path.GetFullPath(workspacePath);
        var candidateRelPaths = new List<string> { "CHORUS.md", "AGENTS.md", "CLAUDE.md", ".cursorrules" };
        var cursorRulesDir = WorkspacePath.ResolveChild(root, ".cursor/rules");
        if (Directory.Exists(cursorRulesDir))
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(cursorRulesDir)
                             .Where(p => p.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".mdc", StringComparison.OrdinalIgnoreCase))
                             .Take(8))
                {
                    candidateRelPaths.Add(Path.GetRelativePath(root, f).Replace('\\', '/'));
                }
            }
            catch { }
        }

        var promptSb = new StringBuilder();
        foreach (var rel in candidateRelPaths)
        {
            var full = WorkspacePath.ResolveChild(root, rel);
            if (!File.Exists(full))
                continue;

            try
            {
                var content = File.ReadAllText(full, Encoding.UTF8);
                if (string.Equals(rel, "CHORUS.md", StringComparison.OrdinalIgnoreCase))
                    chorusContent = content;
                else if (string.Equals(rel, "AGENTS.md", StringComparison.OrdinalIgnoreCase))
                    agentsContent = content;

                var preview = content.Length > 280 ? content[..280] + "..." : content;
                detected.Add(new ProjectRuleFileInfo(rel, full, Encoding.UTF8.GetByteCount(content), preview));

                if (!string.IsNullOrWhiteSpace(content) && promptSb.Length < 6000)
                {
                    var remaining = 6000 - promptSb.Length;
                    var slice = content.Length > remaining ? content[..remaining] + "\n...(已截断)" : content;
                    promptSb.AppendLine($"### {rel}");
                    promptSb.AppendLine(slice.Trim());
                    promptSb.AppendLine();
                }
            }
            catch { }
        }

        var resp = new ProjectRulesResponse(root, autoInjectEnabled, detected, chorusContent, agentsContent);
        return (resp, promptSb.ToString().Trim());
    }

    public ProjectRuleFileInfo SaveProjectRuleFile(string workspacePath, string fileName, string content)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
            throw new InvalidOperationException("当前工作目录不存在，请先设置有效的项目目录。");

        var cleanName = Path.GetFileName(fileName?.Trim() ?? "");
        if (!cleanName.Equals("CHORUS.md", StringComparison.OrdinalIgnoreCase) &&
            !cleanName.Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("只允许在线编辑项目根目录的 CHORUS.md 或 AGENTS.md。");
        }

        // Preserve canonical casing
        var canonical = cleanName.Equals("CHORUS.md", StringComparison.OrdinalIgnoreCase) ? "CHORUS.md" : "AGENTS.md";
        var root = Path.GetFullPath(workspacePath);
        var full = WorkspacePath.ResolveChild(root, canonical);
        if (full is null)
            throw new InvalidOperationException("非法文件路径。");

        File.WriteAllText(full, content ?? string.Empty, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        var preview = content is { Length: > 280 } ? content[..280] + "..." : (content ?? string.Empty);
        return new ProjectRuleFileInfo(canonical, full, Encoding.UTF8.GetByteCount(content ?? string.Empty), preview);
    }

    // ---- Feature #8: Local Dev Port Monitor ----

    public async Task<List<ListeningPortInfo>> GetListeningDevPortsAsync(int excludePort = 0)
    {
        var portToPid = await ReadListeningPidsAsync();
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
        var seenPorts = new HashSet<int>();
        var list = new List<ListeningPortInfo>();

        foreach (var ep in listeners)
        {
            var p = ep.Port;
            if (p < 1024 || p == excludePort || !seenPorts.Add(p)) continue;
            // Skip typical Windows ephemeral high ports unless known dev ports
            if (p >= 49152) continue;

            portToPid.TryGetValue(p, out var pid);
            var procName = ResolveProcessName(pid);
            // Ignore OS RPC/svchost noise on low/system ports unless it looks like a dev runtime
            if (p < 3000 && p != 1420 && p != 18789 && !IsDevRuntime(procName)) continue;

            list.Add(new ListeningPortInfo(p, procName, pid, $"http://localhost:{p}"));
        }

        return list
            .OrderBy(x => IsPriorityDevPort(x.Port) ? 0 : 1)
            .ThenBy(x => x.Port)
            .Take(24)
            .ToList();
    }

    private static bool IsPriorityDevPort(int port) =>
        port is 3000 or 3001 or 4173 or 4200 or 5000 or 5173 or 5174 or 5188 or 8000 or 8080 or 8888;

    private static bool IsDevRuntime(string procName) =>
        procName.Contains("node", StringComparison.OrdinalIgnoreCase) ||
        procName.Contains("dotnet", StringComparison.OrdinalIgnoreCase) ||
        procName.Contains("python", StringComparison.OrdinalIgnoreCase) ||
        procName.Contains("vite", StringComparison.OrdinalIgnoreCase) ||
        procName.Contains("bun", StringComparison.OrdinalIgnoreCase) ||
        procName.Contains("deno", StringComparison.OrdinalIgnoreCase) ||
        procName.Contains("go", StringComparison.OrdinalIgnoreCase) ||
        procName.Contains("java", StringComparison.OrdinalIgnoreCase) ||
        procName.Contains("uvicorn", StringComparison.OrdinalIgnoreCase);

    private static string ResolveProcessName(int pid)
    {
        if (pid <= 4) return "system";
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch
        {
            return "app";
        }
    }

    private static async Task<Dictionary<int, int>> ReadListeningPidsAsync()
    {
        var map = new Dictionary<int, int>();
        try
        {
            var psi = new ProcessStartInfo("netstat", "-ano -p tcp")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return map;
            using var cts = new CancellationTokenSource(1800);
            var stdout = await proc.StandardOutput.ReadToEndAsync(cts.Token);
            foreach (var raw in stdout.Split('\n'))
            {
                var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5 || !parts[3].Equals("LISTENING", StringComparison.OrdinalIgnoreCase))
                    continue;
                var colonIdx = parts[1].LastIndexOf(':');
                if (colonIdx > 0 &&
                    int.TryParse(parts[1][(colonIdx + 1)..], out var port) &&
                    int.TryParse(parts[^1], out var pid))
                {
                    map.TryAdd(port, pid);
                }
            }
        }
        catch { }
        return map;
    }
}
