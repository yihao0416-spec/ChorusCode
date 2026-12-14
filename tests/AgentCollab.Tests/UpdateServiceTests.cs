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
using Microsoft.Data.Sqlite;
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
                Assert.Contains("if ($_.Name -ieq 'data') { return }", ps1);
                Assert.Contains("ChorusCode.exe", ps1);
            }
            finally
            {
                if (File.Exists(scriptPath)) File.Delete(scriptPath);
                if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true);
            }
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
                body = "Release from API",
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

            serveApi = false;
            var noneSnap = await svc.CheckForUpdatesAsync();
            Assert.Equal("up_to_date", noneSnap.Status);
            Assert.Equal(string.Empty, noneSnap.Error);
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
            SqliteConnection.ClearPool(new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = db.DbPath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared
            }.ToString()));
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
