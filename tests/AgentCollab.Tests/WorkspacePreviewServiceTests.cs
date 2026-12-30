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
    [Theory]
    [InlineData("/C:/tmp/screenshot.png")]
    [InlineData(@"\C:\tmp\screenshot.png")]
    [InlineData(@"D:\C:\tmp\screenshot.png")]
    [InlineData("d:/C:/tmp/screenshot.png")]
    [InlineData("file:///D:/C:/tmp/screenshot.png")]
    public void ParseLocalPathInput_PreservesDriveInMarkdownAbsolutePath(string input)
    {
        var (path, _, _) = WorkspaceToolService.ParseLocalPathInput(input, @"D:\work");

        Assert.Equal(@"C:\tmp\screenshot.png", path);
    }

    [Theory]
    [InlineData("/C:/my%20folder/%E5%9B%BE.png", @"C:\my folder\图.png")]
    [InlineData("/C:/", @"C:\")]
    [InlineData(@"C:\tmp\literal%20.png", @"C:\tmp\literal%20.png")]
    [InlineData("file:///C:/tmp/literal%2520.png", @"C:\tmp\literal%20.png")]
    [InlineData(@"\\server\share\file.png", @"\\server\share\file.png")]
    [InlineData("file://server/share/file.png", @"\\server\share\file.png")]
    public void ParseLocalPathInput_DecodesOnlyUriPathsOnce(string input, string expected)
    {
        Assert.Equal(expected, WorkspaceToolService.ParseLocalPathInput(input, null).NormalizedPath);
    }

    [Fact]
    public void InspectLocalPath_FindsImageAndParentFromMarkdownLink()
    {
        var root = Directory.CreateTempSubdirectory("chorus-image-preview-");
        try
        {
            var svc = new WorkspaceToolService(root.FullName);
            var folder = root.CreateSubdirectory("截图 1");
            var image = Path.Combine(folder.FullName, "screenshot.png");
            File.WriteAllBytes(image, []);
            var link = "/" + image.Replace('\\', '/').Replace(" ", "%20");

            var result = svc.InspectLocalPath(link, root.FullName);

            Assert.True(result.Exists);
            Assert.Equal("image", result.ViewerType);
            Assert.Equal(image, result.FullPath);
            Assert.Equal(folder.FullName, result.ParentPath);
            Assert.Equal(image, result.Breadcrumbs.Last().FullPath);
            Assert.NotNull(result.PreviewUrl);
            var preview = result.PreviewUrl.Split('/', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(image, svc.ResolvePreviewSessionAsset(preview[1], preview[2])?.FullPath);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void InspectLocalPath_FindsUniqueShortReferencesAndPreservesLineNumbers()
    {
        var root = Directory.CreateTempSubdirectory("chorus-short-ref-");
        try
        {
            var svc = new WorkspaceToolService(root.FullName);
            var assets = root.CreateSubdirectory("app/desktop/dist/assets");
            var script = Path.Combine(assets.FullName, "index-BmtOMV8W.js");
            File.WriteAllText(script, "one\ntwo\nthree");
            File.WriteAllText(Path.Combine(assets.FullName, "theme.css"), "body {}");
            File.WriteAllText(Path.Combine(assets.FullName, "说明 1.md"), "# Demo");
            File.WriteAllBytes(Path.Combine(assets.FullName, "plot.png"), []);

            var result = svc.InspectLocalPath("index-BmtOMV8W.js#L2-L3", root.FullName);
            Assert.True(result.Exists);
            Assert.Equal(script, result.FullPath);
            Assert.Equal(2, result.StartLine);
            Assert.Equal(3, result.EndLine);
            Assert.Equal("code", result.ViewerType);
            Assert.Equal(assets.FullName, svc.InspectLocalPath("dist/assets/", root.FullName).FullPath);
            Assert.Equal("code", svc.InspectLocalPath("assets/theme.css", root.FullName).ViewerType);
            Assert.Equal("markdown", svc.InspectLocalPath("说明%201.md", root.FullName).ViewerType);
            Assert.Equal("image", svc.InspectLocalPath("plot.png", root.FullName).ViewerType);

            var other = root.CreateSubdirectory("second");
            File.WriteAllText(Path.Combine(other.FullName, "theme.css"), "other");
            var ambiguous = svc.InspectLocalPath("theme.css", root.FullName);
            Assert.False(ambiguous.Exists);
            Assert.Equal(2, ambiguous.CandidatePaths?.Count);
            Assert.Equal(Path.Combine(assets.FullName, "theme.css"), svc.InspectLocalPath("assets/theme.css", root.FullName).FullPath);
            File.WriteAllText(Path.Combine(root.FullName, "theme.css"), "root");
            Assert.Equal("root", svc.InspectLocalPath("theme.css", root.FullName).TextContent);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void InspectLocalPath_OffersRenamedBuildAssetsWithoutOpeningAnotherFile()
    {
        var root = Directory.CreateTempSubdirectory("chorus-build-ref-");
        try
        {
            var svc = new WorkspaceToolService(root.FullName);
            var assets = root.CreateSubdirectory("app/dist/assets");
            var script = Path.Combine(assets.FullName, "index-BmtOMV8W.js");
            var css = Path.Combine(assets.FullName, "index-D8uqOEq_.css");
            File.WriteAllText(script, "current");
            File.WriteAllText(css, "body {}");
            File.WriteAllText(Path.Combine(assets.FullName, "index-helpers.js"), "helper");
            File.WriteAllText(Path.Combine(assets.FullName, "index-vendor-Tg3x3O9a.js"), "other bundle");
            File.WriteAllText(Path.Combine(root.CreateSubdirectory("node_modules/pkg").FullName, "index-C5ffQZdd.js"), "dependency");

            var stale = svc.InspectLocalPath("index-C5ffQZdd.js", root.FullName);
            Assert.False(stale.Exists);
            Assert.Equal(script, Assert.Single(stale.CandidatePaths!));
            var absolute = svc.InspectLocalPath(Path.Combine(root.FullName, "index-FfsSw2sS.css"), root.FullName);
            Assert.False(absolute.Exists);
            Assert.Equal(css, Assert.Single(absolute.CandidatePaths!));
            var missing = svc.InspectLocalPath("../index-C5ffQZdd.js", root.FullName);
            Assert.Null(missing.CandidatePaths);
            Assert.False(svc.InspectLocalPath("missing%00file.js", root.FullName).Exists);
            var wrongFolder = svc.InspectLocalPath("other/index-BmtOMV8W.js", root.FullName);
            Assert.False(wrongFolder.Exists);
            Assert.Equal(script, Assert.Single(wrongFolder.CandidatePaths!));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void InspectLocalPath_DoesNotLetInvalidDecodedPathHideLiteralPercentNames()
    {
        var root = Directory.CreateTempSubdirectory("chorus-literal-percent-");
        try
        {
            var svc = new WorkspaceToolService(root.FullName);
            var nested = root.CreateSubdirectory("nested");
            var literal = Path.Combine(nested.FullName, "rate%00.txt");
            File.WriteAllText(literal, "literal percent");

            var found = svc.InspectLocalPath("rate%00.txt", root.FullName);
            Assert.True(found.Exists);
            Assert.Equal(literal, found.FullPath);

            var other = root.CreateSubdirectory("other");
            File.WriteAllText(Path.Combine(other.FullName, "rate%00.txt"), "second");
            var ambiguous = svc.InspectLocalPath("rate%00.txt", root.FullName);
            Assert.False(ambiguous.Exists);
            Assert.Equal(2, ambiguous.CandidatePaths?.Count);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void InspectLocalPath_PreservesLegacyHashesPreviewLimitsAndSymlinkSkipping()
    {
        var root = Directory.CreateTempSubdirectory("chorus-preview-contract-");
        try
        {
            var svc = new WorkspaceToolService(root.FullName);
            var assets = root.CreateSubdirectory("dist/assets");
            var legacy = Path.Combine(assets.FullName, "app.0123456789abcdef0123456789abcdef.js");
            File.WriteAllText(legacy, string.Join("\n", Enumerable.Repeat("x", 1000)));
            var renamed = svc.InspectLocalPath("app.fedcba9876543210fedcba9876543210.js", root.FullName);
            Assert.Equal(legacy, Assert.Single(renamed.CandidatePaths!));
            var full = svc.InspectLocalPath(legacy, root.FullName);
            Assert.Equal(1000, full.TotalLines);

            var dir = root.CreateSubdirectory("many");
            for (var i = 0; i < 301; i++) File.WriteAllText(Path.Combine(dir.FullName, $"f{i:D3}.txt"), "x");
            Directory.CreateDirectory(Path.Combine(dir.FullName, "zdir"));
            var listing = svc.InspectLocalPath(dir.FullName, null);
            Assert.Equal(302, listing.TotalEntries);
            Assert.Equal(300, listing.Entries!.Count);
            Assert.True(listing.EntriesTruncated);
            Assert.True(listing.Entries[0].IsDirectory);

            try
            {
                var pkg = root.CreateSubdirectory("node_modules/pkg");
                File.WriteAllText(Path.Combine(pkg.FullName, "only-link.txt"), "hidden behind ignored dir");
                Directory.CreateSymbolicLink(Path.Combine(root.FullName, "link"), pkg.FullName);
                var viaLink = svc.InspectLocalPath("only-link.txt", root.FullName);
                Assert.False(viaLink.Exists);
                Assert.Null(viaLink.CandidatePaths);
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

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
