using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentCollab.Server;

public static class AppVersion
{
    public static string Current { get; } = ResolveCurrentVersion();

    private static string ResolveCurrentVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(ServerHost).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var clean = info.Split('+')[0].Trim().TrimStart('v', 'V');
            if (clean.Length > 0) return clean;
        }

        var v = asm.GetName().Version;
        if (v is not null)
        {
            return $"{Math.Max(0, v.Major)}.{Math.Max(0, v.Minor)}.{Math.Max(0, v.Build)}";
        }

        return "0.1.47";
    }
}

public sealed record UpdateManifest(
    string Version,
    string Tag,
    string PublishedAt,
    string Notes,
    string ReleaseUrl,
    string AssetName,
    string DownloadUrl,
    string Sha256,
    long Size,
    UpdateHighlights? Highlights = null
);

public sealed record UpdateHighlights(
    string Purpose,
    IReadOnlyList<string> Features,
    IReadOnlyList<string> Fixes,
    IReadOnlyList<string> Improvements
);

public sealed record UpdateStateSnapshot(
    string CurrentVersion,
    string Status,
    string LatestVersion,
    string Tag,
    string PublishedAt,
    string ReleaseNotes,
    string ReleaseUrl,
    string AssetName,
    string DownloadUrl,
    string ExpectedSha256,
    string VerifiedSha256,
    long DownloadedBytes,
    long TotalBytes,
    int Percent,
    bool CanAutoUpdate,
    string AutoUpdateBlockedReason,
    string Error,
    string CheckedAt,
    string Message,
    UpdateHighlights? Highlights
);

public sealed class UpdateService : IDisposable
{
    public const string DefaultManifestUrl =
        "https://github.com/yihao0416-spec/ChorusCode/releases/latest/download/latest.json";

    public const string DefaultApiLatestUrl =
        "https://api.github.com/repos/yihao0416-spec/ChorusCode/releases/latest";

    private static readonly HashSet<string> AllowedDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };

    private readonly string _dataDir;
    private readonly string _updatesDir;
    private readonly string _installDir;
    private readonly string _currentVersion;
    private readonly bool _isDesktop;
    private readonly Action? _requestQuit;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _manifestUrl;
    private readonly string _apiLatestUrl;
    private readonly bool _allowLocalhostForTests;
    private readonly object _gate = new();

    private string _status = "idle";
    private string _latestVersion = string.Empty;
    private string _tag = string.Empty;
    private string _publishedAt = string.Empty;
    private string _releaseNotes = string.Empty;
    private UpdateHighlights? _highlights;
    private string _releaseUrl = string.Empty;
    private string _assetName = string.Empty;
    private string _downloadUrl = string.Empty;
    private string _expectedSha256 = string.Empty;
    private string _verifiedSha256 = string.Empty;
    private string _downloadedFilePath = string.Empty;
    private long _downloadedBytes;
    private long _totalBytes;
    private int _percent;
    private string _error = string.Empty;
    private string _checkedAt = string.Empty;
    private string _message = string.Empty;
    private bool _canAutoUpdate;
    private string _blockedReason = string.Empty;
    private Task? _downloadTask;
    private CancellationTokenSource? _downloadCts;

    public UpdateService(
        string dataDir,
        bool isDesktop,
        Action? requestQuit = null,
        string? installDir = null,
        string? currentVersion = null,
        HttpClient? httpClient = null,
        string? manifestUrl = null,
        string? apiLatestUrl = null,
        bool allowLocalhostForTests = false)
    {
        _dataDir = Path.GetFullPath(dataDir);
        _updatesDir = Path.Combine(_dataDir, "updates");
        _installDir = Path.GetFullPath(string.IsNullOrWhiteSpace(installDir) ? AppContext.BaseDirectory : installDir);
        _currentVersion = string.IsNullOrWhiteSpace(currentVersion) ? AppVersion.Current : currentVersion.Trim().TrimStart('v', 'V');
        _isDesktop = isDesktop;
        _requestQuit = requestQuit;
        _manifestUrl = string.IsNullOrWhiteSpace(manifestUrl) ? DefaultManifestUrl : manifestUrl.Trim();
        _apiLatestUrl = string.IsNullOrWhiteSpace(apiLatestUrl) ? DefaultApiLatestUrl : apiLatestUrl.Trim();
        _allowLocalhostForTests = allowLocalhostForTests;

        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.All
            };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ChorusCode", _currentVersion));
            _ownsHttp = true;
        }

        (_canAutoUpdate, var reason) = InspectInstallCapability(_isDesktop, _installDir);
        _blockedReason = reason ?? string.Empty;
    }

    public void Dispose()
    {
        try { _downloadCts?.Cancel(); } catch { }
        try { _downloadCts?.Dispose(); } catch { }
        if (_ownsHttp) _http.Dispose();
    }

    public UpdateStateSnapshot GetStatus()
    {
        lock (_gate)
        {
            return SnapshotLocked();
        }
    }

    public Task WaitForDownloadAsync()
    {
        Task? task;
        lock (_gate) task = _downloadTask;
        return task ?? Task.CompletedTask;
    }

    public static (bool CanAutoUpdate, string? BlockedReason) InspectInstallCapability(bool isDesktop, string installDir)
    {
        if (!isDesktop)
            return (false, "当前以浏览器模式运行，请前往 GitHub Releases 手动下载更新。");

        var exePath = Path.Combine(installDir, "ChorusCode.exe");
        if (!File.Exists(exePath))
            return (false, "当前为开发调试环境，请前往 GitHub Releases 手动下载正式发布包。");

        try
        {
            var probePath = Path.Combine(installDir, $".chorus-update-probe-{Guid.NewGuid():N}");
            using (File.Create(probePath, 1, FileOptions.DeleteOnClose)) { }
            return (true, null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return (false, "程序所在目录无写入权限（如 Program Files），请以管理员身份运行或前往 GitHub Releases 手动更新。");
        }
    }

    public static bool IsAllowedDownloadUrl(string? url, bool allowLocalhostForTests = false)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (allowLocalhostForTests && uri.IsLoopback && uri.Scheme is "http" or "https")
            return true;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        return AllowedDownloadHosts.Contains(uri.Host);
    }

    public static int CompareVersions(string? left, string? right)
    {
        var a = ParseSemVer(left);
        var b = ParseSemVer(right);
        if (a.Major != b.Major) return a.Major.CompareTo(b.Major);
        if (a.Minor != b.Minor) return a.Minor.CompareTo(b.Minor);
        if (a.Patch != b.Patch) return a.Patch.CompareTo(b.Patch);

        if (a.Prerelease.Length == 0 && b.Prerelease.Length == 0) return 0;
        if (a.Prerelease.Length == 0) return 1;  // release > prerelease
        if (b.Prerelease.Length == 0) return -1;

        var partsA = a.Prerelease.Split('.');
        var partsB = b.Prerelease.Split('.');
        var len = Math.Min(partsA.Length, partsB.Length);
        for (var i = 0; i < len; i++)
        {
            var pa = partsA[i];
            var pb = partsB[i];
            var isNumA = int.TryParse(pa, out var numA);
            var isNumB = int.TryParse(pb, out var numB);
            if (isNumA && isNumB)
            {
                if (numA != numB) return numA.CompareTo(numB);
            }
            else if (isNumA != isNumB)
            {
                return isNumA ? -1 : 1; // numeric identifiers have lower precedence than non-numeric
            }
            else
            {
                var cmp = string.Compare(pa, pb, StringComparison.OrdinalIgnoreCase);
                if (cmp != 0) return cmp;
            }
        }
        return partsA.Length.CompareTo(partsB.Length);
    }

    private static (int Major, int Minor, int Patch, string Prerelease) ParseSemVer(string? raw)
    {
        var s = (raw ?? string.Empty).Trim().TrimStart('v', 'V');
        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0) s = s[..plusIdx];

        var dashIdx = s.IndexOf('-');
        var core = dashIdx >= 0 ? s[..dashIdx] : s;
        var pre = dashIdx >= 0 ? s[(dashIdx + 1)..] : string.Empty;

        var nums = core.Split('.');
        var major = nums.Length > 0 && int.TryParse(nums[0], out var m0) ? m0 : 0;
        var minor = nums.Length > 1 && int.TryParse(nums[1], out var m1) ? m1 : 0;
        var patch = nums.Length > 2 && int.TryParse(nums[2], out var m2) ? m2 : 0;
        return (major, minor, patch, pre);
    }

    public async Task<UpdateStateSnapshot> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_status == "downloading")
                return SnapshotLocked();
            _status = "checking";
            _error = string.Empty;
            _message = "正在检查 GitHub 最新版本…";
        }

        try
        {
            var manifest = await FetchManifestAsync(ct);
            if (manifest is null)
            {
                lock (_gate)
                {
                    _status = "up_to_date";
                    _checkedAt = DateTimeOffset.UtcNow.ToString("O");
                    _message = "尚未发布 GitHub Release，当前已是最新版本。";
                    return SnapshotLocked();
                }
            }

            var isNewer = CompareVersions(manifest.Version, _currentVersion) > 0;
            lock (_gate)
            {
                _latestVersion = manifest.Version;
                _tag = manifest.Tag;
                _publishedAt = manifest.PublishedAt;
                _releaseNotes = manifest.Notes;
                _highlights = manifest.Highlights;
                _releaseUrl = manifest.ReleaseUrl;
                _assetName = manifest.AssetName;
                _downloadUrl = manifest.DownloadUrl;
                _expectedSha256 = manifest.Sha256;
                if (manifest.Size > 0) _totalBytes = manifest.Size;
                _checkedAt = DateTimeOffset.UtcNow.ToString("O");
                _error = string.Empty;

                if (!isNewer)
                {
                    _status = "up_to_date";
                    _message = $"已是最新版本（v{_currentVersion}）";
                }
                else
                {
                    var cachedZip = Path.Combine(_updatesDir, $"ChorusCode-{manifest.Version}.zip");
                    if (File.Exists(cachedZip) &&
                        VerifyCachedPackage(cachedZip, manifest.Sha256, out var verifiedHash))
                    {
                        _downloadedFilePath = cachedZip;
                        _verifiedSha256 = verifiedHash;
                        _totalBytes = new FileInfo(cachedZip).Length;
                        _downloadedBytes = _totalBytes;
                        _percent = 100;
                        _status = "ready";
                        _message = $"新版本 v{manifest.Version} 已下载并校验就绪，可立即安装并重启。";
                    }
                    else
                    {
                        _verifiedSha256 = string.Empty;
                        _downloadedFilePath = string.Empty;
                        _downloadedBytes = 0;
                        _percent = 0;
                        _status = "available";
                        _message = $"发现新版本 v{manifest.Version}";
                    }
                }
                return SnapshotLocked();
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            lock (_gate)
            {
                _status = "error";
                _checkedAt = DateTimeOffset.UtcNow.ToString("O");
                _error = $"检查更新失败：{ex.Message}";
                _message = _error;
                return SnapshotLocked();
            }
        }
    }

    public UpdateStateSnapshot StartDownload()
    {
        lock (_gate)
        {
            if (_status == "downloading")
                return SnapshotLocked();
            if (!_canAutoUpdate)
                throw new InvalidOperationException(_blockedReason.Length > 0 ? _blockedReason : "当前环境不支持应用内自动更新。");
            if (string.IsNullOrWhiteSpace(_latestVersion) || string.IsNullOrWhiteSpace(_downloadUrl))
                throw new InvalidOperationException("请先检查更新获取新版本信息。");
            if (!IsAllowedDownloadUrl(_downloadUrl, _allowLocalhostForTests))
                throw new InvalidOperationException($"更新包下载地址不在允许的可信域名范围内：{_downloadUrl}");

            if (_status == "ready" && !string.IsNullOrWhiteSpace(_downloadedFilePath) && File.Exists(_downloadedFilePath))
                return SnapshotLocked();

            _downloadCts?.Cancel();
            _downloadCts?.Dispose();
            _downloadCts = new CancellationTokenSource();

            _status = "downloading";
            _error = string.Empty;
            _verifiedSha256 = string.Empty;
            _downloadedBytes = 0;
            _percent = 0;
            _message = $"正在下载 v{_latestVersion}…";

            var targetUrl = _downloadUrl;
            var targetVer = _latestVersion;
            var expectedSha = _expectedSha256;
            var token = _downloadCts.Token;

            _downloadTask = Task.Run(() => DownloadWorkerAsync(targetUrl, targetVer, expectedSha, token), CancellationToken.None);
            return SnapshotLocked();
        }
    }

    private async Task DownloadWorkerAsync(string url, string version, string expectedSha, CancellationToken ct)
    {
        Directory.CreateDirectory(_updatesDir);
        var finalZip = Path.Combine(_updatesDir, $"ChorusCode-{version}.zip");
        var partPath = finalZip + ".part";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            var finalUri = resp.RequestMessage?.RequestUri;
            if (finalUri is not null && !IsAllowedDownloadUrl(finalUri.ToString(), _allowLocalhostForTests))
                throw new InvalidOperationException($"重定向目标地址不可信：{finalUri.Host}");

            var contentLength = resp.Content.Headers.ContentLength ?? 0;
            lock (_gate)
            {
                if (contentLength > 0) _totalBytes = contentLength;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long downloaded = 0;
                while (true)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                    if (read <= 0) break;
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    hasher.AppendData(buffer, 0, read);
                    downloaded += read;

                    lock (_gate)
                    {
                        _downloadedBytes = downloaded;
                        _percent = _totalBytes > 0
                            ? (int)Math.Clamp(downloaded * 100 / _totalBytes, 0, 99)
                            : 0;
                    }
                }
                await fs.FlushAsync(ct);
            }

            var actualHash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(expectedSha) &&
                !string.Equals(actualHash, expectedSha.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(partPath);
                throw new InvalidOperationException($"更新包 SHA-256 校验失败（期望 {expectedSha[..Math.Min(12, expectedSha.Length)]}，实际 {actualHash[..12]}）。");
            }

            var zipCheck = ValidateZipArchive(partPath);
            if (!zipCheck.Ok)
            {
                TryDeleteFile(partPath);
                throw new InvalidOperationException(zipCheck.Error ?? "更新包压缩格式无效。");
            }

            File.Move(partPath, finalZip, overwrite: true);

            lock (_gate)
            {
                _downloadedFilePath = finalZip;
                _verifiedSha256 = actualHash;
                _downloadedBytes = new FileInfo(finalZip).Length;
                _totalBytes = _downloadedBytes;
                _percent = 100;
                _status = "ready";
                _error = string.Empty;
                _message = $"v{version} 下载并校验完成，点击「立即安装并重启」完成升级。";
            }
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partPath);
            lock (_gate)
            {
                _status = "error";
                _error = "更新下载已取消。";
                _message = _error;
            }
        }
        catch (Exception ex)
        {
            TryDeleteFile(partPath);
            lock (_gate)
            {
                _status = "error";
                _error = $"下载更新失败：{ex.Message}";
                _message = _error;
            }
        }
    }

    public UpdateStateSnapshot ApplyUpdate()
    {
        string zipPath;
        lock (_gate)
        {
            if (!_canAutoUpdate)
                throw new InvalidOperationException(_blockedReason.Length > 0 ? _blockedReason : "当前环境不支持应用内自动安装。");
            if (_status != "ready" || string.IsNullOrWhiteSpace(_downloadedFilePath) || !File.Exists(_downloadedFilePath))
                throw new InvalidOperationException("请先下载并校验更新包。");
            zipPath = _downloadedFilePath;
        }

        var prep = PrepareStagingAndScript(zipPath, _installDir, _updatesDir, Environment.ProcessId);

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath()
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(prep.ScriptPath);

        Process.Start(psi);

        UpdateStateSnapshot snapshot;
        lock (_gate)
        {
            _status = "applying";
            _message = "正在关闭并安装新版本，应用将自动重启…";
            snapshot = SnapshotLocked();
        }

        if (_requestQuit is not null)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(250);
                try { _requestQuit(); } catch { }
            });
        }

        return snapshot;
    }

    public static (string StageDir, string PayloadDir, string ScriptPath) PrepareStagingAndScript(
        string zipPath,
        string installDir,
        string updatesDir,
        int targetPid)
    {
        var check = ValidateZipArchive(zipPath);
        if (!check.Ok)
            throw new InvalidOperationException(check.Error ?? "更新包校验失败。");

        Directory.CreateDirectory(updatesDir);
        var stageDir = Path.Combine(updatesDir, $"stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        ExtractArchiveSafely(zipPath, stageDir);

        var payloadDir = ResolvePayloadDirectory(stageDir)
            ?? throw new InvalidOperationException("解压后的更新包中未找到 ChorusCode.exe。");

        var logPath = Path.Combine(updatesDir, "update.log");
        var scriptPath = Path.Combine(Path.GetTempPath(), $"chorus-apply-update-{Guid.NewGuid():N}.ps1");

        var script = $$"""
            param()
            $ErrorActionPreference = 'Stop'
            $TargetPid = {{targetPid}}
            $SourceDir = '{{EscapePsSingleQuote(payloadDir)}}'
            $TargetDir = '{{EscapePsSingleQuote(Path.GetFullPath(installDir).TrimEnd('\\'))}}'
            $StageDir  = '{{EscapePsSingleQuote(stageDir)}}'
            $ZipPath   = '{{EscapePsSingleQuote(zipPath)}}'
            $LogPath   = '{{EscapePsSingleQuote(logPath)}}'

            function Write-UpdateLog([string]$msg) {
              try {
                $line = "[$(Get-Date -Format 'o')] $msg"
                Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
              } catch {}
            }

            Write-UpdateLog "Waiting for ChorusCode PID=$TargetPid to exit..."
            for ($i = 0; $i -lt 120; $i++) {
              if (-not (Get-Process -Id $TargetPid -ErrorAction SilentlyContinue)) { break }
              Start-Sleep -Milliseconds 250
            }

            Write-UpdateLog "Copying updated files from $SourceDir to $TargetDir..."
            $copied = $false
            for ($attempt = 1; $attempt -le 8; $attempt++) {
              try {
                # Copy-Item appends the source name when the destination directory already exists.
                Get-ChildItem -LiteralPath $SourceDir -Force | ForEach-Object {
                  if ($_.Name -ieq 'data') { return }
                  Copy-Item -LiteralPath $_.FullName -Destination $TargetDir -Recurse -Force
                }
                $copied = $true
                break
              } catch {
                Write-UpdateLog "Attempt $attempt copy failed: $($_.Exception.Message)"
                Start-Sleep -Milliseconds 500
              }
            }

            if ($copied) {
              Write-UpdateLog "Copy succeeded. Cleaning staging files and restarting..."
              try { if (Test-Path -LiteralPath $StageDir) { Remove-Item -LiteralPath $StageDir -Recurse -Force } } catch {}
              try { if (Test-Path -LiteralPath $ZipPath) { Remove-Item -LiteralPath $ZipPath -Force } } catch {}
              $exe = Join-Path $TargetDir 'ChorusCode.exe'
              if (Test-Path -LiteralPath $exe) {
                Start-Process -FilePath $exe -WorkingDirectory $TargetDir
              }
            } else {
              Write-UpdateLog "Update copy failed after retries."
            }

            try { Remove-Item -LiteralPath $PSCommandPath -Force } catch {}
            """;

        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return (stageDir, payloadDir, scriptPath);
    }

    private static string EscapePsSingleQuote(string value) => value.Replace("'", "''");

    private static bool VerifyCachedPackage(string zipPath, string expectedSha256, out string actualHash)
    {
        actualHash = string.Empty;
        try
        {
            using var fs = File.OpenRead(zipPath);
            actualHash = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(expectedSha256) &&
                !string.Equals(actualHash, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;

            return ValidateZipArchive(zipPath).Ok;
        }
        catch
        {
            return false;
        }
    }

    public static (bool Ok, string? Error) ValidateZipArchive(string zipPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var dummyRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "chorus-zip-check")) + Path.DirectorySeparatorChar;
            var rootExeFound = false;
            string? singleTopWrapper = null;
            var wrapperExeFound = false;
            var multipleRoots = false;

            foreach (var entry in archive.Entries)
            {
                var rel = entry.FullName.Replace('\\', '/');
                if (rel.StartsWith('/') || rel.Contains(':'))
                    return (false, $"更新包包含非法路径条目：{entry.FullName}");

                var resolved = Path.GetFullPath(Path.Combine(dummyRoot, rel));
                if (!resolved.StartsWith(dummyRoot, StringComparison.OrdinalIgnoreCase))
                    return (false, $"更新包存在路径穿越风险条目：{entry.FullName}");

                var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 1 && parts[0].Equals("ChorusCode.exe", StringComparison.OrdinalIgnoreCase))
                    rootExeFound = true;
                else if (parts.Length == 2 && parts[1].Equals("ChorusCode.exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (singleTopWrapper is null || singleTopWrapper.Equals(parts[0], StringComparison.OrdinalIgnoreCase))
                    {
                        singleTopWrapper = parts[0];
                        wrapperExeFound = true;
                    }
                    else
                    {
                        multipleRoots = true;
                    }
                }
            }

            if (rootExeFound || (wrapperExeFound && !multipleRoots))
                return (true, null);

            return (false, "更新包中缺少 ChorusCode.exe 主程序文件。");
        }
        catch (Exception ex)
        {
            return (false, $"更新包损坏或无法读取：{ex.Message}");
        }
    }

    private static void ExtractArchiveSafely(string zipPath, string destinationDir)
    {
        var destRoot = Path.GetFullPath(destinationDir);
        if (!destRoot.EndsWith(Path.DirectorySeparatorChar))
            destRoot += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName)) continue;
            var relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            var targetPath = Path.GetFullPath(Path.Combine(destRoot, relative));
            if (!targetPath.StartsWith(destRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"拒绝解压越权路径：{entry.FullName}");

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static string? ResolvePayloadDirectory(string stageDir)
    {
        if (File.Exists(Path.Combine(stageDir, "ChorusCode.exe")))
            return stageDir;

        var subDirs = Directory.GetDirectories(stageDir);
        foreach (var dir in subDirs)
        {
            if (File.Exists(Path.Combine(dir, "ChorusCode.exe")))
                return dir;
        }
        return null;
    }

    private async Task<UpdateManifest?> FetchManifestAsync(CancellationToken ct)
    {
        using (var manifestResp = await _http.GetAsync(_manifestUrl, ct))
        {
            if (manifestResp.IsSuccessStatusCode)
            {
                var json = await manifestResp.Content.ReadAsStringAsync(ct);
                return ParseLatestJson(json);
            }
            if (manifestResp.StatusCode != HttpStatusCode.NotFound)
            {
                manifestResp.EnsureSuccessStatusCode();
            }
        }

        // Fallback to GitHub Releases API when latest.json isn't attached to a manual release
        using var apiReq = new HttpRequestMessage(HttpMethod.Get, _apiLatestUrl);
        apiReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var apiResp = await _http.SendAsync(apiReq, ct);
        if (apiResp.StatusCode == HttpStatusCode.NotFound)
            return null;

        apiResp.EnsureSuccessStatusCode();
        var apiJson = await apiResp.Content.ReadAsStringAsync(ct);
        return await ParseGitHubReleaseApiAsync(apiJson, ct);
    }

    public static UpdateManifest ParseLatestJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var version = GetJsonString(root, "version").TrimStart('v', 'V');
        var tag = GetJsonString(root, "tag");
        if (tag.Length == 0 && version.Length > 0) tag = $"v{version}";
        if (version.Length == 0 && tag.Length > 0) version = tag.TrimStart('v', 'V');
        if (version.Length == 0)
            throw new InvalidOperationException("latest.json 缺少 version 字段。");

        var size = root.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var szVal) ? szVal : 0;
        var highlights = ParseLatestHighlights(root);
        return new UpdateManifest(
            Version: version,
            Tag: tag,
            PublishedAt: GetJsonString(root, "publishedAt"),
            Notes: GetJsonString(root, "notes"),
            ReleaseUrl: GetJsonString(root, "releaseUrl"),
            AssetName: GetJsonString(root, "assetName"),
            DownloadUrl: GetJsonString(root, "downloadUrl"),
            Sha256: GetJsonString(root, "sha256").ToLowerInvariant(),
            Size: size,
            Highlights: highlights);
    }

    private static UpdateHighlights? ParseLatestHighlights(JsonElement root)
    {
        if (!root.TryGetProperty("highlights", out var highlights) || highlights.ValueKind != JsonValueKind.Object)
            return null;

        return BuildHighlights(
            GetJsonString(highlights, "purpose"),
            GetJsonStringList(highlights, "features"),
            GetJsonStringList(highlights, "fixes"),
            GetJsonStringList(highlights, "improvements"));
    }

    private static IReadOnlyList<string> GetJsonStringList(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val) || val.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();

        return val.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => (item.GetString() ?? string.Empty).Trim())
            .Where(item => item.Length > 0)
            .ToArray();
    }

    private static UpdateHighlights? BuildHighlights(
        string purpose,
        IReadOnlyList<string> features,
        IReadOnlyList<string> fixes,
        IReadOnlyList<string> improvements)
    {
        var cleanPurpose = purpose.Trim();
        if (cleanPurpose.Length == 0 && features.Count == 0 && fixes.Count == 0 && improvements.Count == 0)
            return null;

        return new UpdateHighlights(cleanPurpose, features, fixes, improvements);
    }

    private static UpdateHighlights? ParseReleaseBodyHighlights(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;

        var purposeLines = new List<string>();
        var features = new List<string>();
        var fixes = new List<string>();
        var improvements = new List<string>();
        string? section = null;

        foreach (var raw in body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                section = line[3..].Trim();
                continue;
            }

            if (section is null || line.Length == 0) continue;
            if (section == "更新目的")
            {
                purposeLines.Add(line);
                continue;
            }

            if (section is not ("新增功能" or "问题修复" or "体验优化")) continue;
            if (!(line.StartsWith("- ", StringComparison.Ordinal) ||
                  line.StartsWith("* ", StringComparison.Ordinal) ||
                  line.StartsWith("• ", StringComparison.Ordinal)))
                continue;

            var item = line[2..].Trim();
            if (item.Length == 0) continue;
            if (section == "新增功能") features.Add(item);
            else if (section == "问题修复") fixes.Add(item);
            else improvements.Add(item);
        }

        return BuildHighlights(string.Join("\n", purposeLines), features, fixes, improvements);
    }

    private async Task<UpdateManifest> ParseGitHubReleaseApiAsync(string json, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = GetJsonString(root, "tag_name");
        var version = tag.TrimStart('v', 'V');
        if (version.Length == 0)
            throw new InvalidOperationException("GitHub Release 缺少 tag_name。");

        var releaseUrl = GetJsonString(root, "html_url");
        var notes = GetJsonString(root, "body");
        var publishedAt = GetJsonString(root, "published_at");

        string assetName = string.Empty;
        string downloadUrl = string.Empty;
        long size = 0;
        string? shaAssetUrl = null;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = GetJsonString(asset, "name");
                var dl = GetJsonString(asset, "browser_download_url");
                if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    shaAssetUrl = dl;

                if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                    (downloadUrl.Length == 0 || name.Contains("win-x64", StringComparison.OrdinalIgnoreCase)))
                {
                    assetName = name;
                    downloadUrl = dl;
                    if (asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var szVal))
                        size = szVal;
                }
            }
        }

        var sha256 = string.Empty;
        if (!string.IsNullOrWhiteSpace(shaAssetUrl) && assetName.Length > 0 && IsAllowedDownloadUrl(shaAssetUrl, _allowLocalhostForTests))
        {
            try
            {
                var sums = await _http.GetStringAsync(shaAssetUrl, ct);
                foreach (var line in sums.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && parts[^1].TrimStart('*').Equals(assetName, StringComparison.OrdinalIgnoreCase))
                    {
                        sha256 = parts[0].Trim().ToLowerInvariant();
                        break;
                    }
                }
            }
            catch
            {
                // Best-effort SHA256SUMS parse
            }
        }

        return new UpdateManifest(
            version,
            tag,
            publishedAt,
            notes,
            releaseUrl,
            assetName,
            downloadUrl,
            sha256,
            size,
            ParseReleaseBodyHighlights(notes));
    }

    private static string GetJsonString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString() ?? string.Empty
            : string.Empty;

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private UpdateStateSnapshot SnapshotLocked() => new(
        CurrentVersion: _currentVersion,
        Status: _status,
        LatestVersion: _latestVersion,
        Tag: _tag,
        PublishedAt: _publishedAt,
        ReleaseNotes: _releaseNotes,
        ReleaseUrl: _releaseUrl,
        AssetName: _assetName,
        DownloadUrl: _downloadUrl,
        ExpectedSha256: _expectedSha256,
        VerifiedSha256: _verifiedSha256,
        DownloadedBytes: _downloadedBytes,
        TotalBytes: _totalBytes,
        Percent: _percent,
        CanAutoUpdate: _canAutoUpdate,
        AutoUpdateBlockedReason: _blockedReason,
        Error: _error,
        CheckedAt: _checkedAt,
        Message: _message,
        Highlights: _highlights);
}
