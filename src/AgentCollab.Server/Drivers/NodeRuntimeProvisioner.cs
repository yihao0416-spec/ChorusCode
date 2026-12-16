using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentCollab.Server.Drivers;

public sealed record NodeRuntimeStatus(bool NodeAvailable, bool NpmAvailable, string? NodePath, string? NpmPath)
{
    public bool Ready => NodeAvailable && NpmAvailable;

    public string MissingDescription => (NodeAvailable, NpmAvailable) switch
    {
        (false, false) => "Node.js 和 npm",
        (false, true) => "Node.js",
        (true, false) => "npm",
        _ => ""
    };
}

public sealed record NodeRuntimeInstallResult(bool Ok, string Message, string? InstallDirectory = null);

public sealed record NodeArchiveSelection(string Version, string FileName, string Platform);

public interface INodeRuntimeProvisioner
{
    NodeRuntimeStatus Check();
    Task<NodeRuntimeInstallResult> EnsureInstalledAsync(Func<string, string, Task> onOutput, CancellationToken ct);
}

/// <summary>
/// Detects whether a command needs npm and makes sure the Node.js + npm prerequisite is usable
/// before that command runs. The installer is deliberately behind an interface so command
/// orchestration can be unit-tested without downloading anything.
/// </summary>
public static class NpmPrerequisite
{
    private static readonly Regex NpmInvocation = new(
        @"(?:^|[;&|]\s*)npm(?:\.cmd|\.exe)?(?=\s)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool RequiresNpm(string? command) =>
        !string.IsNullOrWhiteSpace(command) && NpmInvocation.IsMatch(command);

    public static async Task<(bool Ok, string Message)> EnsureReadyAsync(
        string command,
        INodeRuntimeProvisioner provisioner,
        Func<string, string, Task> onOutput,
        CancellationToken ct)
    {
        if (!RequiresNpm(command))
            return (true, "该安装命令不需要 Node.js/npm 前置。");

        // Provider discovery normally refreshes PATH; do it here too so the check is correct even
        // when the very first install request arrives before discovery has completed.
        CliProcessHelper.RefreshProcessPathFromWindowsRegistry();
        await onOutput("stdout", "[前置检查] 正在检查 Node.js / npm 是否已安装...");
        var before = provisioner.Check();
        if (before.Ready)
        {
            await onOutput("stdout", $"[前置检查] 已检测到 Node.js 与 npm（{before.NpmPath}），继续安装 CLI。");
            return (true, "Node.js/npm 前置已就绪。");
        }

        await onOutput(
            "stdout",
            $"[前置检查] 未检测到 {before.MissingDescription}，将先自动安装 Node.js LTS（自带 npm），完成后再安装 CLI。");

        NodeRuntimeInstallResult installed;
        try
        {
            installed = await provisioner.EnsureInstalledAsync(onOutput, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var failed = $"Node.js/npm 前置安装失败：{ex.Message}";
            await onOutput("stderr", failed);
            return (false, failed);
        }

        if (!installed.Ok)
        {
            var failed = $"Node.js/npm 前置安装失败：{installed.Message}";
            await onOutput("stderr", failed);
            return (false, failed);
        }

        var after = provisioner.Check();
        if (!after.Ready)
        {
            var failed = $"Node.js/npm 自动安装结束后仍不可用（缺少 {after.MissingDescription}）。";
            await onOutput("stderr", failed);
            return (false, failed);
        }

        await onOutput("stdout", "[前置检查] Node.js 与 npm 已就绪，开始安装 CLI。");
        return (true, "Node.js/npm 前置已就绪。");
    }
}

/// <summary>
/// Installs an isolated, user-scoped Node.js LTS runtime with npm when an npm-based agent CLI
/// cannot find Node.js/npm. It uses the official Windows zip (with a mirror fallback), verifies
/// its published SHA-256 before extracting, never requires administrator rights, and makes the
/// runtime available to the current process and the user's PATH.
/// </summary>
public sealed class NodeRuntimeProvisioner : INodeRuntimeProvisioner
{
    private static readonly string[] DefaultDistributionBases =
    [
        "https://nodejs.org/dist",
        "https://npmmirror.com/mirrors/node"
    ];

    private static readonly TimeSpan IndexTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ChecksumTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ArchiveTimeout = TimeSpan.FromMinutes(3);

    private readonly HttpClient _http;
    private readonly string _installDirectory;
    private readonly bool _updateUserPath;
    private readonly bool _refreshPathFromRegistry;
    private readonly IReadOnlyList<string> _distributionBases;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    private readonly Func<NodeRuntimeStatus> _checkStatus;

    public NodeRuntimeProvisioner()
        : this(CreateHttpClient(), GetManagedNodeDirectory(), updateUserPath: true)
    {
    }

    public NodeRuntimeProvisioner(
        HttpClient httpClient,
        string installDirectory,
        bool updateUserPath = false,
        IEnumerable<string>? distributionBases = null,
        bool refreshPathFromRegistry = true,
        Func<NodeRuntimeStatus>? checkStatus = null)
    {
        _http = httpClient;
        _installDirectory = Path.GetFullPath(installDirectory);
        _updateUserPath = updateUserPath;
        _refreshPathFromRegistry = refreshPathFromRegistry;
        _checkStatus = checkStatus ?? CheckFromEnvironment;
        _distributionBases = (distributionBases ?? DefaultDistributionBases)
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Select(b => b.TrimEnd('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (_distributionBases.Count == 0)
            throw new ArgumentException("At least one Node.js distribution base URL is required.", nameof(distributionBases));
    }

    public static string GetManagedNodeDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ChorusCode", "runtimes", "node");

    public static string GetNpmGlobalDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "npm");

    public NodeRuntimeStatus Check() => _checkStatus();

    private static NodeRuntimeStatus CheckFromEnvironment()
    {
        var node = CliProcessHelper.FindNodeExecutable();
        var npm = OperatingSystem.IsWindows()
            ? CliProcessHelper.FindOnPath("npm.cmd")
            : CliProcessHelper.FindOnPath("npm");
        return new NodeRuntimeStatus(node is not null, npm is not null, node, npm);
    }

    public static string? GetWindowsNodePlatformName(Architecture architecture) => architecture switch
    {
        Architecture.X64 => "win-x64",
        Architecture.Arm64 => "win-arm64",
        Architecture.X86 => "win-x86",
        _ => null
    };

    /// <summary>
    /// Picks the highest Node.js LTS release that publishes a zip for the requested Windows
    /// platform. Used as a pure function from tests with real or synthetic index.json documents.
    /// </summary>
    public static NodeArchiveSelection? SelectLatestLts(string indexJson, string platform)
    {
        using var doc = JsonDocument.Parse(indexJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Node.js 版本清单格式无效：根节点不是数组。");

        string? bestVersion = null;
        Version? bestParsed = null;
        var requiredFile = $"{platform}-zip";

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("version", out var versionElement) ||
                versionElement.ValueKind != JsonValueKind.String)
                continue;

            if (!item.TryGetProperty("lts", out var lts) ||
                lts.ValueKind == JsonValueKind.False ||
                lts.ValueKind == JsonValueKind.Null ||
                (lts.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(lts.GetString())))
                continue;

            if (!item.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
                continue;
            if (!files.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.String && f.GetString() == requiredFile))
                continue;

            var version = versionElement.GetString() ?? "";
            if (!version.StartsWith('v') || !Version.TryParse(version[1..], out var parsed))
                continue;

            if (bestParsed is null || parsed > bestParsed)
            {
                bestParsed = parsed;
                bestVersion = version;
            }
        }

        if (bestVersion is null)
            return null;

        return new NodeArchiveSelection(bestVersion, $"node-{bestVersion}-{platform}.zip", platform);
    }

    /// <summary>Returns the expected lowercase SHA-256 for an archive from a SHASUMS256.txt.</summary>
    public static string? ParseExpectedSha256(string shasums, string archiveName)
    {
        foreach (var rawLine in shasums.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimStart('\uFEFF').Trim();
            var separator = line.IndexOfAny([' ', '\t']);
            if (separator <= 0) continue;
            var hash = line[..separator].Trim();
            var name = line[separator..].Trim().TrimStart('*');
            if (!string.Equals(name, archiveName, StringComparison.Ordinal)) continue;
            if (hash.Length == 64 && hash.All(Uri.IsHexDigit))
                return hash.ToLowerInvariant();
            return null;
        }
        return null;
    }

    public async Task<NodeRuntimeInstallResult> EnsureInstalledAsync(
        Func<string, string, Task> onOutput,
        CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return new(false, "自动安装 Node.js 前置目前仅支持 Windows；请手动安装 Node.js LTS（包含 npm）后重试。");

        var platform = GetWindowsNodePlatformName(RuntimeInformation.ProcessArchitecture);
        if (platform is null)
            return new(false, $"当前 CPU 架构 {RuntimeInformation.ProcessArchitecture} 没有可用的 Node.js Windows 构建，请手动安装 Node.js LTS。");

        await _installGate.WaitAsync(ct);
        try
        {
            if (IsDistributionPresent(_installDirectory))
            {
                await ActivateInstalledRuntimeAsync(onOutput, ct);
                if (Check().Ready)
                    return new(true, "检测到已下载的 Node.js 便携运行时，已加入当前环境。", _installDirectory);
            }

            if (Check().Ready)
                return new(true, "Node.js 与 npm 已安装。");

            await onOutput("stdout", "[前置检查] 正在获取 Node.js LTS 版本信息...");
            var (indexJson, indexBase, indexError) = await FetchStringFromAnyBaseAsync("index.json", IndexTimeout, onOutput, ct);
            if (indexJson is null)
                return new(false, $"无法获取 Node.js 版本清单：{indexError?.Message ?? "所有镜像均不可用"}");

            NodeArchiveSelection selection;
            try
            {
                selection = SelectLatestLts(indexJson, platform)
                    ?? throw new InvalidDataException($"没有找到支持 {platform} 的 Node.js LTS 版本。");
            }
            catch (Exception ex)
            {
                return new(false, $"Node.js 版本清单无效：{ex.Message}");
            }

            await onOutput("stdout", $"[前置检查] 将安装 Node.js {selection.Version}（{platform}，含 npm）到 {_installDirectory}。");

            var bases = new List<string>();
            if (indexBase is not null) bases.Add(indexBase);
            bases.AddRange(_distributionBases.Where(b => !string.Equals(b, indexBase, StringComparison.OrdinalIgnoreCase)));

            Exception? lastError = null;
            foreach (var baseUrl in bases)
            {
                string? archivePath = null;
                try
                {
                    var versionBase = $"{baseUrl}/{selection.Version}";
                    var checksums = await FetchStringAsync($"{versionBase}/SHASUMS256.txt", ChecksumTimeout, ct);
                    var expectedHash = ParseExpectedSha256(checksums, selection.FileName)
                        ?? throw new InvalidDataException($"SHASUMS256.txt 中没有 {selection.FileName} 的校验值。");

                    archivePath = Path.Combine(Path.GetTempPath(), $"choruscode-{selection.FileName}-{Guid.NewGuid():N}.part");
                    var archiveUrl = $"{versionBase}/{selection.FileName}";
                    await onOutput("stdout", $"[前置检查] 正在下载 Node.js 安装包（校验通过后才会解压）：{archiveUrl}");
                    await DownloadToFileAsync(archiveUrl, archivePath, ArchiveTimeout, ct);

                    var actualHash = await ComputeSha256Async(archivePath, ct);
                    if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"SHA-256 校验失败（期望 {expectedHash}，实际 {actualHash}），已拒绝解压。");

                    await onOutput("stdout", "[前置检查] Node.js 安装包 SHA-256 校验通过，正在解压...");
                    ExtractArchive(archivePath, _installDirectory, selection.Version);
                    await ActivateInstalledRuntimeAsync(onOutput, ct);
                    var status = Check();
                    if (!status.Ready)
                        throw new InvalidOperationException($"解压后仍未找到 {status.MissingDescription}，安装目录：{_installDirectory}");

                    var okMessage = $"Node.js {selection.Version} 与 npm 已安装到 {_installDirectory}。";
                    await onOutput("stdout", okMessage);
                    return new(true, okMessage, _installDirectory);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    await onOutput("stderr", $"[前置检查] 从 {baseUrl} 安装 Node.js 失败：{ex.Message}");
                }
                finally
                {
                    TryDeleteFile(archivePath);
                }
            }

            return new(false, $"无法自动安装 Node.js LTS：{lastError?.Message ?? "所有下载源均不可用"}");
        }
        finally
        {
            _installGate.Release();
        }
    }

    private async Task<(string? Content, string? BaseUrl, Exception? Error)> FetchStringFromAnyBaseAsync(
        string relativePath,
        TimeSpan timeout,
        Func<string, string, Task> onOutput,
        CancellationToken ct)
    {
        Exception? lastError = null;
        foreach (var baseUrl in _distributionBases)
        {
            var url = $"{baseUrl}/{relativePath}";
            try
            {
                var content = await FetchStringAsync(url, timeout, ct);
                return (content, baseUrl, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                await onOutput("stderr", $"[前置检查] 无法访问 {url}：{ex.Message}，尝试其他下载源...");
            }
        }
        return (null, null, lastError);
    }

    private Task<string> FetchStringAsync(string url, TimeSpan timeout, CancellationToken ct) =>
        WithAttemptTimeoutAsync(async token =>
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(token);
        }, timeout, ct);

    private Task DownloadToFileAsync(string url, string destination, TimeSpan timeout, CancellationToken ct) =>
        WithAttemptTimeoutAsync(async token =>
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(token);
            await using var output = new FileStream(
                destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await input.CopyToAsync(output, 81920, token);
            await output.FlushAsync(token);
            return true;
        }, timeout, ct);

    private static async Task<T> WithAttemptTimeoutAsync<T>(
        Func<CancellationToken, Task<T>> action,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await action(timeoutCts.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"操作超过 {timeout.TotalSeconds:0} 秒未完成。", ex);
        }
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var stream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void ExtractArchive(string archivePath, string installDirectory, string version)
    {
        var parent = Path.GetDirectoryName(installDirectory);
        if (string.IsNullOrWhiteSpace(parent))
            throw new InvalidOperationException($"无效的 Node.js 安装目录：{installDirectory}");
        Directory.CreateDirectory(parent);

        var staging = $"{installDirectory}.staging-{Guid.NewGuid():N}";
        Directory.CreateDirectory(staging);
        try
        {
            ZipFile.ExtractToDirectory(archivePath, staging);
            var topDirectories = Directory.GetDirectories(staging);
            if (topDirectories.Length != 1 || Directory.GetFiles(staging).Length != 0)
                throw new InvalidDataException("Node.js 压缩包目录结构异常，已拒绝安装。");

            var extracted = topDirectories[0];
            if (!File.Exists(Path.Combine(extracted, "node.exe")) ||
                !File.Exists(Path.Combine(extracted, "npm.cmd")))
                throw new InvalidDataException("Node.js 压缩包中缺少 node.exe 或 npm.cmd，已拒绝安装。");

            if (Directory.Exists(installDirectory))
                Directory.Delete(installDirectory, recursive: true);
            Directory.Move(extracted, installDirectory);
            File.WriteAllText(Path.Combine(installDirectory, ".chorus-node-version"), version);
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    private async Task ActivateInstalledRuntimeAsync(Func<string, string, Task> onOutput, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        PrependProcessPathEntry(_installDirectory);

        if (_updateUserPath)
        {
            await EnsureUserPathEntryAsync(_installDirectory, onOutput);
            var npmGlobal = GetNpmGlobalDirectory();
            if (!string.IsNullOrWhiteSpace(npmGlobal))
                await EnsureUserPathEntryAsync(npmGlobal, onOutput);
        }

        if (_refreshPathFromRegistry)
        {
            // Rebuild from user/machine PATH so extra merged entries (such as %APPDATA%\npm) are present.
            CliProcessHelper.RefreshProcessPathFromWindowsRegistry();
        }
        // Persisting the user PATH is best effort; keep the managed runtime usable in this process
        // even if a policy or registry restriction prevents the persistent write.
        PrependProcessPathEntry(_installDirectory);
    }

    private static async Task EnsureUserPathEntryAsync(string directory, Func<string, string, Task> onOutput)
    {
        try
        {
            var existing = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? "";
            if (PathContains(existing, directory)) return;
            var updated = string.IsNullOrWhiteSpace(existing)
                ? directory
                : directory + Path.PathSeparator + existing;
            Environment.SetEnvironmentVariable("PATH", updated, EnvironmentVariableTarget.User);
        }
        catch (Exception ex)
        {
            await onOutput("stderr", $"[前置检查] 无法写入用户 PATH（本次运行仍可使用 Node.js）：{ex.Message}");
        }
    }

    private static void PrependProcessPathEntry(string directory)
    {
        var existing = Environment.GetEnvironmentVariable("PATH") ?? "";
        var parts = existing
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => !PathEquals(p, directory))
            .ToList();
        parts.Insert(0, directory);
        Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, parts));
    }

    private static bool PathContains(string pathValue, string directory) =>
        pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(p => PathEquals(p, directory));

    private static bool PathEquals(string? left, string? right)
    {
        static string Normalize(string value) =>
            Path.TrimEndingDirectorySeparator(value.Trim().Trim('"'));
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        return string.Equals(
            Normalize(left), Normalize(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static bool IsDistributionPresent(string directory) =>
        File.Exists(Path.Combine(directory, "node.exe")) &&
        File.Exists(Path.Combine(directory, "npm.cmd"));

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ChorusCode-NodeRuntimeProvisioner/1.0");
        return client;
    }

    private static void TryDeleteFile(string? path)
    {
        try { if (path is not null && File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }
}
