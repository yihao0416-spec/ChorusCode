using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentCollab.Server;
using AgentCollab.Server.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using AgentCollab.Server.Storage;

namespace AgentCollab.Tests;

public sealed class UpdateServiceTests
{
    [Theory]
    [InlineData("0.3.1", "0.3.0", 1)]
    [InlineData("v0.4.0", "0.3.9", 1)]
    [InlineData("1.0.0", "0.9.9", 1)]
    [InlineData("0.3.0", "0.3.0", 0)]
    [InlineData("v0.3.0", "0.3.0", 0)]
    [InlineData("0.3.0", "0.3.1", -1)]
    [InlineData("0.4.0", "0.4.0-rc.1", 1)]
    [InlineData("0.4.0-rc.2", "0.4.0-rc.1", 1)]
    [InlineData("0.4.0-alpha", "0.4.0-beta", -1)]
    public void CompareVersionsFollowsSemVerRules(string left, string right, int expectedSign)
    {
        Assert.Equal(expectedSign, Math.Sign(UpdateService.CompareVersions(left, right)));
    }

    [Fact]
    public void ParseLatestJsonReadsStructuredHighlights()
    {
        const string json = """
        {
          "version": "0.2.0",
          "tag": "v0.2.0",
          "notes": "- raw git log",
          "highlights": {
            "purpose": " 让更新提醒更清楚 ",
            "features": [" 启动更新弹窗 ", " ", 42, "内置下载"],
            "fixes": ["修复轮询"],
            "improvements": ["整理公告"]
          }
        }
        """;

        var manifest = UpdateService.ParseLatestJson(json);

        Assert.NotNull(manifest.Highlights);
        Assert.Equal("让更新提醒更清楚", manifest.Highlights.Purpose);
        Assert.Equal(new[] { "启动更新弹窗", "内置下载" }, manifest.Highlights.Features);
        Assert.Equal(new[] { "修复轮询" }, manifest.Highlights.Fixes);
        Assert.Equal(new[] { "整理公告" }, manifest.Highlights.Improvements);
    }

    [Fact]
    public void ParseLatestJsonKeepsLegacyNotesWhenHighlightsAreMissingOrEmpty()
    {
        var legacy = UpdateService.ParseLatestJson("""
        { "version": "0.2.0", "notes": "- 旧版更新说明" }
        """);
        Assert.Null(legacy.Highlights);
        Assert.Equal("- 旧版更新说明", legacy.Notes);

        var empty = UpdateService.ParseLatestJson("""
        { "version": "0.2.0", "highlights": { "purpose": " ", "features": [], "fixes": [], "improvements": [] } }
        """);
        Assert.Null(empty.Highlights);
    }

    [Fact]
    public void IsAllowedDownloadUrlRestrictsToTrustedGitHubHosts()
    {
        Assert.True(UpdateService.IsAllowedDownloadUrl("https://github.com/yihao0416-spec/ChorusCode/releases/download/v0.4.0/ChorusCode-win-x64.zip"));
        Assert.True(UpdateService.IsAllowedDownloadUrl("https://objects.githubusercontent.com/github-production-release-asset/123"));
        Assert.True(UpdateService.IsAllowedDownloadUrl("https://release-assets.githubusercontent.com/456"));
        Assert.False(UpdateService.IsAllowedDownloadUrl("http://github.com/yihao0416-spec/ChorusCode/releases/download/v0.4.0/a.zip"));
        Assert.False(UpdateService.IsAllowedDownloadUrl("https://evil.example.com/ChorusCode-win-x64.zip"));
        Assert.False(UpdateService.IsAllowedDownloadUrl("http://127.0.0.1:8080/a.zip", allowLocalhostForTests: false));
        Assert.True(UpdateService.IsAllowedDownloadUrl("http://127.0.0.1:8080/a.zip", allowLocalhostForTests: true));
    }

    [Fact]
    public void InspectInstallCapabilityDistinguishesBrowserDevAndWritablePortable()
    {
        var dir = Directory.CreateTempSubdirectory("chorus-cap-").FullName;
        try
        {
            var browser = UpdateService.InspectInstallCapability(isDesktop: false, dir);
            Assert.False(browser.CanAutoUpdate);
            Assert.Contains("浏览器模式", browser.BlockedReason);

            var dev = UpdateService.InspectInstallCapability(isDesktop: true, dir);
            Assert.False(dev.CanAutoUpdate);
            Assert.Contains("开发", dev.BlockedReason);

            File.WriteAllText(Path.Combine(dir, "ChorusCode.exe"), "stub");
            var portable = UpdateService.InspectInstallCapability(isDesktop: true, dir);
            Assert.True(portable.CanAutoUpdate);
            Assert.Null(portable.BlockedReason);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CheckDownloadVerifyAndPrepareStagingWorkEndToEnd()
    {
        var root = Directory.CreateTempSubdirectory("chorus-upd-e2e-").FullName;
        var installDir = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        var dataDir = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(installDir, "ChorusCode.exe"), "old-exe");

        var zipBytes = CreateZipBytes(("ChorusCode-win-x64/ChorusCode.exe", "new-exe-bytes"), ("ChorusCode-win-x64/appsettings.json", "{}"));
        var zipHash = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();

        var builder = WebApplication.CreateBuilder(["--urls", "http://127.0.0.1:0"]);
        await using var mockHost = builder.Build();
        mockHost.MapGet("/latest.json", (HttpContext ctx) =>
        {
            var origin = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
            return Results.Json(new
            {
                version = "0.4.0",
                tag = "v0.4.0",
                publishedAt = "2026-12-14T08:00:00Z",
                notes = "- Added auto-updater\n- Improved stability",
                highlights = new
                {
                    purpose = "Faster updates",
                    features = new[] { "In-app download" },
                    fixes = new[] { "Polling" },
                    improvements = Array.Empty<string>()
                },
                releaseUrl = "https://github.com/yihao0416-spec/ChorusCode/releases/tag/v0.4.0",
                assetName = "ChorusCode-win-x64.zip",
                downloadUrl = $"{origin}/download/ChorusCode-win-x64.zip",
                sha256 = zipHash,
                size = zipBytes.LongLength
            });
        });
        mockHost.MapGet("/download/ChorusCode-win-x64.zip", () => Results.Bytes(zipBytes, "application/zip"));
        await mockHost.StartAsync();

        try
        {
            var baseUrl = LocalUrl(mockHost);
            using var svc = new UpdateService(
                dataDir: dataDir,
                isDesktop: true,
                installDir: installDir,
                currentVersion: "0.3.0",
                manifestUrl: $"{baseUrl}/latest.json",
                apiLatestUrl: $"{baseUrl}/api-latest",
                allowLocalhostForTests: true);

            var checkedSnap = await svc.CheckForUpdatesAsync();
            Assert.Equal("available", checkedSnap.Status);
            Assert.Equal("0.4.0", checkedSnap.LatestVersion);
            Assert.True(checkedSnap.CanAutoUpdate);
            Assert.Contains("Added auto-updater", checkedSnap.ReleaseNotes);
            Assert.Equal("Faster updates", checkedSnap.Highlights?.Purpose);
            Assert.Equal(new[] { "In-app download" }, checkedSnap.Highlights!.Features);
            Assert.Equal(new[] { "Polling" }, checkedSnap.Highlights.Fixes);
            Assert.Empty(checkedSnap.Highlights.Improvements);
            Assert.Equal("Faster updates", svc.GetStatus().Highlights?.Purpose);

            // A failed directory create must surface as a retryable error.
            var updates = Path.Combine(dataDir, "updates");
            File.WriteAllText(updates, "not a directory");
            svc.StartDownload();
            await svc.WaitForDownloadAsync();
            Assert.Equal("error", svc.GetStatus().Status);
            File.Delete(updates);

            var dlStart = svc.StartDownload();
            Assert.Equal("downloading", dlStart.Status);
            await svc.WaitForDownloadAsync();

            var readySnap = svc.GetStatus();
            Assert.Equal("ready", readySnap.Status);
            Assert.Equal(100, readySnap.Percent);
            Assert.Equal(zipHash, readySnap.VerifiedSha256);

            var zipPath = Path.Combine(dataDir, "updates", "ChorusCode-0.4.0.zip");
            Assert.True(File.Exists(zipPath));

            var (stageDir, payloadDir, scriptPath) = UpdateService.PrepareStagingAndScript(
                zipPath, installDir, Path.Combine(dataDir, "updates"), 999999);
            try
            {
                Assert.True(File.Exists(Path.Combine(payloadDir, "ChorusCode.exe")));
                Assert.Equal("new-exe-bytes", await File.ReadAllTextAsync(Path.Combine(payloadDir, "ChorusCode.exe")));
                var ps1 = await File.ReadAllTextAsync(scriptPath);
                Assert.Contains("$_.Name -ine 'data'", ps1);
                Assert.Contains("ChorusCode.exe", ps1);
            }
            finally
            {
                if (File.Exists(scriptPath)) File.Delete(scriptPath);
                if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true);
            }

            var failure = svc.ApplyUpdate(_ => throw new IOException("launcher unavailable"));
            Assert.Equal("error", failure.Status);
            Assert.Empty(Directory.GetDirectories(updates, "stage-*"));
            Assert.Equal("ready", (await svc.CheckForUpdatesAsync()).Status);
            File.WriteAllBytes(zipPath, CreateZipBytes(("ChorusCode.exe", "unexpected version")));
            var changedPackage = svc.ApplyUpdate(_ => throw new InvalidOperationException("unexpected launch"));
            Assert.Contains("已发生变化", changedPackage.Error);
            File.WriteAllBytes(zipPath, zipBytes);
            Assert.Equal("ready", (await svc.CheckForUpdatesAsync()).Status);
            int launches = 0;
            void Launch(string path)
            {
                Interlocked.Increment(ref launches);
                File.Delete(path);
            }
            var requests = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => svc.ApplyUpdate(Launch))));
            Assert.All(requests, snapshot => Assert.Equal("applying", snapshot.Status));
            Assert.Equal("applying", svc.StartDownload().Status);
            Assert.Equal("applying", (await svc.CheckForUpdatesAsync()).Status);
            Assert.Equal(1, launches);
        }
        finally
        {
            await mockHost.StopAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CheckFallsBackToGitHubApiAndHandlesEmptyReleasesGracefully()
    {
        var root = Directory.CreateTempSubdirectory("chorus-upd-fallback-").FullName;
        var installDir = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        var dataDir = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(installDir, "ChorusCode.exe"), "old");

        var zipBytes = CreateZipBytes(("ChorusCode.exe", "new-root-exe"));
        var zipHash = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        var serveApi = true;

        var builder = WebApplication.CreateBuilder(["--urls", "http://127.0.0.1:0"]);
        await using var mockHost = builder.Build();
        mockHost.MapGet("/latest.json", () => Results.NotFound());
        mockHost.MapGet("/api-latest", (HttpContext ctx) =>
        {
            if (!serveApi) return Results.NotFound();
            var origin = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
            return Results.Json(new
            {
                tag_name = "v0.5.0",
                html_url = "https://github.com/yihao0416-spec/ChorusCode/releases/tag/v0.5.0",
                body = """
                    ## 更新目的
                    让更新提醒更清楚。

                    ## 新增功能
                    - 启动更新弹窗
                    - 内置下载

                    ## 问题修复
                    - 修复轮询

                    ## 体验优化
                    - 整理公告
                    """,
                published_at = "2026-12-14T08:00:00Z",
                assets = new object[]
                {
                    new { name = "SHA256SUMS.txt", browser_download_url = $"{origin}/SHA256SUMS.txt", size = 80L },
                    new { name = "ChorusCode-win-x64.zip", browser_download_url = $"{origin}/zip", size = zipBytes.LongLength }
                }
            });
        });
        mockHost.MapGet("/SHA256SUMS.txt", () => Results.Text($"{zipHash}  ChorusCode-win-x64.zip"));
        mockHost.MapGet("/zip", () => Results.Bytes(zipBytes, "application/zip"));
        await mockHost.StartAsync();

        try
        {
            var baseUrl = LocalUrl(mockHost);
            using var svc = new UpdateService(dataDir, true, installDir: installDir, currentVersion: "0.3.0",
                manifestUrl: $"{baseUrl}/latest.json", apiLatestUrl: $"{baseUrl}/api-latest", allowLocalhostForTests: true);

            var apiSnap = await svc.CheckForUpdatesAsync();
            Assert.Equal("available", apiSnap.Status);
            Assert.Equal("0.5.0", apiSnap.LatestVersion);
            Assert.Equal(zipHash, apiSnap.ExpectedSha256);
            Assert.NotNull(apiSnap.Highlights);
            Assert.Equal("让更新提醒更清楚。", apiSnap.Highlights.Purpose);
            Assert.Equal(new[] { "启动更新弹窗", "内置下载" }, apiSnap.Highlights.Features);
            Assert.Equal(new[] { "修复轮询" }, apiSnap.Highlights.Fixes);
            Assert.Equal(new[] { "整理公告" }, apiSnap.Highlights.Improvements);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                svc.CheckForUpdatesAsync(new CancellationToken(canceled: true)));
            Assert.Equal("available", svc.GetStatus().Status);
            serveApi = false;
            var noneSnap = await svc.CheckForUpdatesAsync();
            Assert.Equal("up_to_date", noneSnap.Status);
            Assert.Equal(string.Empty, noneSnap.Error);
            Assert.Empty(noneSnap.DownloadUrl);
            Assert.Empty(noneSnap.LatestVersion);
            Assert.Throws<InvalidOperationException>(() => svc.StartDownload());
        }
        finally
        {
            await mockHost.StopAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadRejectsBadSha256ZipSlipAndMissingExecutable()
    {
        var root = Directory.CreateTempSubdirectory("chorus-upd-sec-").FullName;
        var installDir = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        var dataDir = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(installDir, "ChorusCode.exe"), "old");

        var mode = "badhash";
        var validZip = CreateZipBytes(("ChorusCode.exe", "v2"));
        var validHash = Convert.ToHexString(SHA256.HashData(validZip)).ToLowerInvariant();
        var slipZip = CreateZipBytes(("ChorusCode.exe", "v2"), ("../evil.txt", "boom"));
        var noExeZip = CreateZipBytes(("readme.txt", "no exe"));

        var builder = WebApplication.CreateBuilder(["--urls", "http://127.0.0.1:0"]);
        await using var mockHost = builder.Build();
        mockHost.MapGet("/latest.json", (HttpContext ctx) =>
        {
            var origin = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
            var payload = mode switch
            {
                "slip" => slipZip,
                "noexe" => noExeZip,
                _ => validZip
            };
            var hash = mode == "badhash"
                ? new string('0', 64)
                : Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            return Results.Json(new
            {
                version = "0.9.0",
                tag = "v0.9.0",
                downloadUrl = $"{origin}/pkg.zip",
                sha256 = hash
            });
        });
        mockHost.MapGet("/pkg.zip", () => Results.Bytes(mode switch
        {
            "slip" => slipZip,
            "noexe" => noExeZip,
            _ => validZip
        }, "application/zip"));
        await mockHost.StartAsync();

        try
        {
            var baseUrl = LocalUrl(mockHost);
            using var svc = new UpdateService(dataDir, true, installDir: installDir, currentVersion: "0.3.0",
                manifestUrl: $"{baseUrl}/latest.json", apiLatestUrl: $"{baseUrl}/404", allowLocalhostForTests: true);

            // 1. Bad SHA-256
            mode = "badhash";
            await svc.CheckForUpdatesAsync();
            svc.StartDownload();
            await svc.WaitForDownloadAsync();
            Assert.Equal("error", svc.GetStatus().Status);
            Assert.Contains("SHA-256", svc.GetStatus().Error);

            // 2. Zip Slip traversal
            mode = "slip";
            await svc.CheckForUpdatesAsync();
            svc.StartDownload();
            await svc.WaitForDownloadAsync();
            Assert.Equal("error", svc.GetStatus().Status);
            Assert.Contains("路径", svc.GetStatus().Error);

            // 3. Missing ChorusCode.exe
            mode = "noexe";
            await svc.CheckForUpdatesAsync();
            svc.StartDownload();
            await svc.WaitForDownloadAsync();
            Assert.Equal("error", svc.GetStatus().Status);
            Assert.Contains("ChorusCode.exe", svc.GetStatus().Error);

            Assert.Empty(Directory.GetFiles(Path.Combine(dataDir, "updates"), "*.part"));
        }
        finally
        {
            await mockHost.StopAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WindowsUpdaterOverlaysExistingDirectoriesAndPreservesDataOnRepeat()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("chorus-overlay-").FullName;
        var install = Directory.CreateDirectory(Path.Combine(root, "installed")).FullName;
        var updates = Path.Combine(root, "updates");
        var web = Directory.CreateDirectory(Path.Combine(install, "wwwroot")).FullName;
        var assets = Directory.CreateDirectory(Path.Combine(web, "assets")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(install, "data")).FullName;
        try
        {
            File.WriteAllText(Path.Combine(web, "app.js"), "old");
            File.WriteAllText(Path.Combine(assets, "logo.png"), "old");
            File.WriteAllText(Path.Combine(data, "sample.txt"), "keep");
            foreach (var version in new[] { "wait", "conflict", "broken", "restart", "first", "second" })
            {
                var stillRunning = version == "wait";
                var failCopy = version == "broken";
                var failRestart = version == "restart";
                var conflict = version == "conflict";
                var target = Path.Combine(web, "agent-switch.js");
                if (conflict) Directory.CreateDirectory(target);
                var zip = Path.Combine(root, "update.zip");
                File.WriteAllBytes(zip, CreateZipBytes(("ChorusCode.exe", version), ("wwwroot/app.js", version),
                    ("wwwroot/assets/logo.png", version), ("wwwroot/agent-switch.js", version),
                    ("wwwroot/file[1].js", version), ("data/sample.txt", "overwrite")));
                var prep = UpdateService.PrepareStagingAndScript(zip, install, updates, stillRunning ? Environment.ProcessId : -1);
                try
                {
                    // Run the real copy logic against an isolated install, without relaunching or sleeping.
                    var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
                    var fail = failCopy ? """
                        function Copy-Item($LiteralPath,$Destination,[switch]$Recurse,[switch]$Force) {
                          Microsoft.PowerShell.Management\Copy-Item -LiteralPath $LiteralPath -Destination $Destination -Recurse -Force
                          [IO.File]::WriteAllText([IO.Path]::Combine($TargetDir, 'wwwroot', 'file[1].js'), 'external')
                          throw 'write failed'
                        }
                        """ : failRestart ? "function Start-Process { throw 'restart failed' }" : "";
                    string[] args = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
                        "function Start-Process {}\nfunction Start-Sleep {}\n" + fail + "\n& '" + prep.ScriptPath.Replace("'", "''") +
                        "'\nexit $LASTEXITCODE"];
                    foreach (var arg in args) info.ArgumentList.Add(arg);
                    using var process = Process.Start(info)!;
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                    if (stillRunning || conflict || failCopy || failRestart)
                    {
                        Assert.Equal("old", File.ReadAllText(Path.Combine(web, "app.js")));
                        Assert.Equal("old", File.ReadAllText(Path.Combine(assets, "logo.png")));
                        Assert.Equal("keep", File.ReadAllText(Path.Combine(data, "sample.txt")));
                        Assert.False(File.Exists(Path.Combine(install, "ChorusCode.exe")));
                        Assert.False(File.Exists(Path.Combine(web, "agent-switch.js")));
                        Assert.NotEqual(0, process.ExitCode);
                        Assert.True(File.Exists(zip));
                        Assert.False(Directory.Exists(prep.StageDir));
                        Assert.False(Directory.Exists(prep.StageDir + ".previous"));
                        if (conflict) Directory.Delete(target);
                        if (failCopy) Assert.Equal("external", File.ReadAllText(Path.Combine(web, "file[1].js")));
                        continue;
                    }
                    Assert.Equal(0, process.ExitCode);
                    Assert.Equal(version, File.ReadAllText(Path.Combine(install, "ChorusCode.exe")));
                    Assert.Equal(version, File.ReadAllText(Path.Combine(web, "app.js")));
                    Assert.Equal(version, File.ReadAllText(Path.Combine(assets, "logo.png")));
                    Assert.Equal(version, File.ReadAllText(Path.Combine(web, "agent-switch.js")));
                    Assert.Equal(version, File.ReadAllText(Path.Combine(web, "file[1].js")));
                    Assert.Equal("keep", File.ReadAllText(Path.Combine(data, "sample.txt")));
                    Assert.False(Directory.Exists(Path.Combine(web, "wwwroot")));
                }
                finally { File.Delete(prep.ScriptPath); }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task UpgradeFromLegacyUpdaterServesMatchingUiAndPrefersCorrectRootOnNextUpdate()
    {
        var root = Directory.CreateTempSubdirectory("chorus-legacy-ui-").FullName;
        var web = Directory.CreateDirectory(Path.Combine(root, "wwwroot")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(web, "wwwroot")).FullName;
        try
        {
            foreach (var path in new[] { web, nested })
            {
                File.WriteAllText(Path.Combine(path, "index.html"), "<!doctype html>");
                File.WriteAllText(Path.Combine(path, "app.js"), path == web ? "outer" : "inner");
            }
            async Task<string> GetScript()
            {
                await using var app = ServerHost.CreateWebApplication(["--urls", "http://127.0.0.1:0"],
                    dataDirectory: Path.Combine(root, "test-data"), contentRootPath: root);
                await app.StartAsync();
                try
                {
                    using var http = new HttpClient { BaseAddress = new Uri(LocalUrl(app)) };
                    return await http.GetStringAsync("/app.js");
                }
                finally { await app.StopAsync(); }
            }
            File.WriteAllText(Path.Combine(nested, "chorus-ui.version"), "0.0.1");
            Assert.Equal("outer", await GetScript());
            File.WriteAllText(Path.Combine(nested, "chorus-ui.version"), AppVersion.Current);
            Assert.Equal("inner", await GetScript());
            File.WriteAllText(Path.Combine(web, "chorus-ui.version"), AppVersion.Current);
            Assert.Equal("outer", await GetScript());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ServerHostExposesUpdateStatusAndUnifiedAppVersion()
    {
        var dir = Directory.CreateTempSubdirectory("chorus-upd-http-").FullName;
        await using var app = ServerHost.CreateWebApplication(["--urls", "http://127.0.0.1:0"], dataDirectory: dir);
        var db = app.Services.GetRequiredService<AppDatabase>();
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(LocalUrl(app)) };
        try
        {
            var sysJson = JsonDocument.Parse(await http.GetStringAsync("/api/system/info")).RootElement;
            var updJson = JsonDocument.Parse(await http.GetStringAsync("/api/update/status")).RootElement;
            Assert.Equal(AppVersion.Current, sysJson.GetProperty("version").GetString());
            Assert.Equal(AppVersion.Current, updJson.GetProperty("currentVersion").GetString());
            Assert.Equal("idle", updJson.GetProperty("status").GetString());
            Assert.False(updJson.GetProperty("canAutoUpdate").GetBoolean());

            var defaults = db.GetAppSettings();
            Assert.Equal(3600, defaults.UpdateCheckIntervalSeconds);
            Assert.Equal(0, new AppSettings { UpdateCheckIntervalSeconds = -10 }.Normalized().UpdateCheckIntervalSeconds);
            Assert.Equal(0, new AppSettings { UpdateCheckIntervalSeconds = 0 }.Normalized().UpdateCheckIntervalSeconds);
            Assert.Equal(5, new AppSettings { UpdateCheckIntervalSeconds = 2 }.Normalized().UpdateCheckIntervalSeconds);
            Assert.Equal(120, db.SaveAppSettings(new AppSettings { UpdateCheckIntervalSeconds = 120 }).UpdateCheckIntervalSeconds);
            Assert.Equal(120, db.GetAppSettings().UpdateCheckIntervalSeconds);
        }
        finally
        {
            await app.StopAsync();
            Directory.Delete(dir, recursive: true);
        }
    }

    private static byte[] CreateZipBytes(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    private static string LocalUrl(WebApplication app) =>
        app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
}
