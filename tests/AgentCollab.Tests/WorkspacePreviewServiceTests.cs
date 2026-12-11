using System.Net;
using System.Net.Http.Json;
using AgentCollab.Server;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace AgentCollab.Tests;

public class WorkspacePreviewServiceTests
{
    [Fact]
    public void ParseLocalPathInput_HandlesFileUrisUtf8AndLineRanges()
    {
        var (p1, s1, e1) = WorkspaceToolService.ParseLocalPathInput(
            "file:///C:/Users/12133/Downloads/%E9%BB%98%E8%AE%A4/pelican-bicycle.html#L10-L25",
            null);
        Assert.Equal(@"C:\Users\12133\Downloads\默认\pelican-bicycle.html", p1);
        Assert.Equal(10, s1);
        Assert.Equal(25, e1);

        var (p2, s2, e2) = WorkspaceToolService.ParseLocalPathInput(
            "file:///C:/Users/12133/Downloads/默认/pelican-bicycle.html",
            null);
        Assert.Equal(@"C:\Users\12133\Downloads\默认\pelican-bicycle.html", p2);
        Assert.Null(s2);
        Assert.Null(e2);

        var ws = @"E:\demo\project";
        var (p3, s3, e3) = WorkspaceToolService.ParseLocalPathInput("src/Program.cs:42", ws);
        Assert.Equal(Path.GetFullPath(@"E:\demo\project\src\Program.cs"), p3);
        Assert.Equal(42, s3);
        Assert.Equal(42, e3);
    }

    [Fact]
    public void InspectLocalPath_InspectsHtmlDirectoryMissingAndBlocksSessionTraversal()
    {
        var root = Path.Combine(Path.GetTempPath(), $"chorus-prev-{Guid.NewGuid():N}");
        var data = Path.Combine(root, "data");
        var folder = Path.Combine(root, "默认");
        var subDir = Path.Combine(folder, "sub");
        var outsideFile = Path.Combine(root, "secret.txt");

        Directory.CreateDirectory(subDir);
        var htmlPath = Path.Combine(folder, "pelican.html");
        File.WriteAllText(htmlPath, "<!doctype html><html><body>Hi</body></html>");
        File.WriteAllText(Path.Combine(folder, "alpha.cs"), "class A {}\nclass B {}");
        File.WriteAllText(outsideFile, "secret");

        try
        {
            var svc = new WorkspaceToolService(data);

            // Inspect HTML file
            var htmlRes = svc.InspectLocalPath(htmlPath, null);
            Assert.True(htmlRes.Exists);
            Assert.Equal("file", htmlRes.Kind);
            Assert.Equal("html", htmlRes.ViewerType);
            Assert.Contains("Hi", htmlRes.TextContent);
            Assert.NotNull(htmlRes.PreviewUrl);
            Assert.StartsWith("/preview-session/", htmlRes.PreviewUrl);

            // Validate preview session resolves child & blocks traversal
            var parts = htmlRes.PreviewUrl!.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var token = parts[1]; // preview-session / {token} / {file}
            var okAsset = svc.ResolvePreviewSessionAsset(token, "pelican.html");
            Assert.NotNull(okAsset);
            Assert.Equal(Path.GetFullPath(htmlPath), okAsset!.Value.FullPath);
            Assert.Null(svc.ResolvePreviewSessionAsset(token, "../secret.txt"));

            // Inspect directory
            var dirRes = svc.InspectLocalPath(folder, null);
            Assert.True(dirRes.Exists);
            Assert.Equal("directory", dirRes.Kind);
            Assert.NotNull(dirRes.Entries);
            Assert.Equal(3, dirRes.Entries!.Count);
            Assert.True(dirRes.Entries[0].IsDirectory); // directory sorted first
            Assert.Equal("sub", dirRes.Entries[0].Name);

            // Inspect missing path
            var missingRes = svc.InspectLocalPath(Path.Combine(folder, "nope.txt"), null);
            Assert.False(missingRes.Exists);
            Assert.Equal("missing", missingRes.Kind);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }

    [Theory]
    [InlineData(@"C:\tools\run.exe", true)]
    [InlineData(@"C:\tools\setup.BAT", true)]
    [InlineData(@"C:\tools\script.ps1", true)]
    [InlineData(@"C:\tools\install.msi", true)]
    [InlineData(@"C:\tools\macro.vbs", true)]
    [InlineData(@"C:\tools\pelican.html", false)]
    [InlineData(@"C:\tools\README.md", false)]
    [InlineData(@"C:\tools\ServerHost.cs", false)]
    [InlineData(@"C:\tools\logo.png", false)]
    [InlineData(@"C:\tools\spec.pdf", false)]
    public void IsDangerousExecutable_ClassifiesExtensionsSafely(string path, bool expected)
    {
        Assert.Equal(expected, WorkspaceToolService.IsDangerousExecutable(path));
    }

    [Fact]
    public async Task PreviewSessionHttp_AllowsFramingWithoutApiSession_WhileApiRemainsProtected()
    {
        var root = Path.Combine(Path.GetTempPath(), $"chorus-prev-http-{Guid.NewGuid():N}");
        var data = Path.Combine(root, "data");
        var ws = Path.Combine(root, "ws");
        Directory.CreateDirectory(ws);
        var htmlPath = Path.Combine(ws, "pelican.html");
        await File.WriteAllTextAsync(htmlPath, "<!doctype html><html><body><svg></svg></body></html>");

        const string sessionSecret = "unit-test-session-token";
        var app = ServerHost.CreateWebApplication(["--urls", "http://127.0.0.1:0"], data, desktopSession: sessionSecret);
        await app.StartAsync();

        try
        {
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            using var client = new HttpClient { BaseAddress = new Uri(addresses.Addresses.Single()) };

            // 1. /api/workspace/inspect without X-Chorus-Session must return 403
            using var unauthResp = await client.GetAsync($"/api/workspace/inspect?path={Uri.EscapeDataString(htmlPath)}");
            Assert.Equal(HttpStatusCode.Forbidden, unauthResp.StatusCode);

            // 2. With X-Chorus-Session, /api/workspace/inspect succeeds, carries X-Frame-Options: DENY, and returns /preview-session/{token}/pelican.html
            using var authReq = new HttpRequestMessage(HttpMethod.Get, $"/api/workspace/inspect?path={Uri.EscapeDataString(htmlPath)}");
            authReq.Headers.Add("X-Chorus-Session", sessionSecret);
            using var authResp = await client.SendAsync(authReq);
            authResp.EnsureSuccessStatusCode();
            Assert.True(authResp.Headers.TryGetValues("X-Frame-Options", out var xfoDeny));
            Assert.Contains("DENY", xfoDeny);
            var payload = await authResp.Content.ReadFromJsonAsync<LocalPathInspectResponse>();
            Assert.NotNull(payload);
            Assert.NotNull(payload!.PreviewUrl);
            Assert.StartsWith("/preview-session/", payload.PreviewUrl);

            // 3. Sandboxed iframe fetches /preview-session/{token}/pelican.html WITHOUT X-Chorus-Session -> 200 OK + frame-ancestors 'self'
            using var frameResp = await client.GetAsync(payload.PreviewUrl);
            Assert.Equal(HttpStatusCode.OK, frameResp.StatusCode);
            Assert.True(frameResp.Headers.TryGetValues("Content-Security-Policy", out var cspValues));
            Assert.Contains(cspValues, v => v.Contains("frame-ancestors 'self'", StringComparison.OrdinalIgnoreCase));
            Assert.True(frameResp.Headers.TryGetValues("X-Frame-Options", out var xfoPreview));
            Assert.DoesNotContain("DENY", xfoPreview);
            var body = await frameResp.Content.ReadAsStringAsync();
            Assert.Contains("<svg></svg>", body);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }
}
