using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AgentCollab.Server.Drivers;

namespace AgentCollab.Tests;

public class NodeRuntimeProvisionerTests
{
    private sealed class FakeNodeProvisioner : INodeRuntimeProvisioner
    {
        public NodeRuntimeStatus Before { get; init; } = new(false, false, null, null);
        public NodeRuntimeStatus After { get; init; } = new(true, true, @"C:\node\node.exe", @"C:\node\npm.cmd");
        public NodeRuntimeInstallResult InstallResult { get; init; } = new(true, "installed", @"C:\node");
        public Exception? InstallException { get; init; }
        public int CheckCalls { get; private set; }
        public int InstallCalls { get; private set; }

        public NodeRuntimeStatus Check()
        {
            CheckCalls++;
            return CheckCalls == 1 ? Before : After;
        }

        public Task<NodeRuntimeInstallResult> EnsureInstalledAsync(
            Func<string, string, Task> onOutput, CancellationToken ct)
        {
            InstallCalls++;
            if (InstallException is not null) throw InstallException;
            return Task.FromResult(InstallResult);
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<string> RequestedUrls { get; } = [];

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri!.ToString());
            return Task.FromResult(_respond(request));
        }
    }

    [Theory]
    [InlineData("npm install -g @openai/codex", true)]
    [InlineData("npm.cmd install -g opencode-ai", true)]
    [InlineData("npm --version", true)]
    [InlineData("npm install -g foo && npm install -g bar", true)]
    [InlineData("cd package; npm install", true)]
    [InlineData("echo npm is not a command here", false)]
    [InlineData("npm-install-helper", false)]
    [InlineData("irm https://example.test/install.ps1 | iex", false)]
    [InlineData("", false)]
    public void RequiresNpm_DetectsOnlyActualNpmCommands(string command, bool expected)
    {
        Assert.Equal(expected, NpmPrerequisite.RequiresNpm(command));
    }

    [Fact]
    public void RequiresNpm_CoversEveryBuiltInNpmInstallAndUpgradeCommand()
    {
        var npmCommands = CliCatalog.All
            .SelectMany(entry => new[] { entry.InstallCommand, entry.UpgradeCommand })
            .Where(command => !string.IsNullOrWhiteSpace(command) && command.Contains("npm", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.NotEmpty(npmCommands);
        Assert.All(npmCommands, command => Assert.True(NpmPrerequisite.RequiresNpm(command), command));
    }

    [Fact]
    public async Task EnsureReady_NonNpmCommand_DoesNotCheckOrInstall()
    {
        var provisioner = new FakeNodeProvisioner();
        var logs = new List<string>();

        var (ok, _) = await NpmPrerequisite.EnsureReadyAsync(
            "irm https://example.test/install.ps1 | iex",
            provisioner,
            (_, text) => { logs.Add(text); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(0, provisioner.CheckCalls);
        Assert.Equal(0, provisioner.InstallCalls);
        Assert.Empty(logs);
    }

    [Fact]
    public async Task EnsureReady_AlreadyInstalled_SkipsInstallerAndContinues()
    {
        var provisioner = new FakeNodeProvisioner
        {
            Before = new(true, true, @"C:\node\node.exe", @"C:\node\npm.cmd")
        };
        var logs = new List<string>();

        var (ok, message) = await NpmPrerequisite.EnsureReadyAsync(
            "npm install -g @openai/codex",
            provisioner,
            (_, text) => { logs.Add(text); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(0, provisioner.InstallCalls);
        Assert.Equal(1, provisioner.CheckCalls);
        Assert.Contains(logs, line => line.Contains("已检测到 Node.js 与 npm", StringComparison.Ordinal));
        Assert.Contains("前置已就绪", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, true, "Node.js")]
    [InlineData(true, false, "npm")]
    [InlineData(false, false, "Node.js 和 npm")]
    public async Task EnsureReady_MissingPrerequisite_InstallsBeforeContinuing(bool node, bool npm, string expectedMissing)
    {
        var provisioner = new FakeNodeProvisioner
        {
            Before = new(node, npm, node ? @"C:\node\node.exe" : null, npm ? @"C:\node\npm.cmd" : null)
        };
        var logs = new List<string>();

        var (ok, _) = await NpmPrerequisite.EnsureReadyAsync(
            "npm install -g @deepseek-ai/dsh",
            provisioner,
            (_, text) => { logs.Add(text); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(1, provisioner.InstallCalls);
        Assert.Equal(2, provisioner.CheckCalls);
        Assert.Contains(logs, line => line.Contains($"未检测到 {expectedMissing}", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("Node.js 与 npm 已就绪，开始安装 CLI", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureReady_InstallerFails_DoesNotContinueToCli()
    {
        var provisioner = new FakeNodeProvisioner
        {
            InstallResult = new(false, "下载失败")
        };
        var logs = new List<string>();

        var (ok, message) = await NpmPrerequisite.EnsureReadyAsync(
            "npm install -g @openai/codex",
            provisioner,
            (_, text) => { logs.Add(text); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.False(ok);
        Assert.Equal(1, provisioner.InstallCalls);
        Assert.Contains("下载失败", message, StringComparison.Ordinal);
        Assert.DoesNotContain(logs, line => line.Contains("开始安装 CLI", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureReady_InstallerThrows_ReturnsFailureAndLogsIt()
    {
        var provisioner = new FakeNodeProvisioner
        {
            InstallException = new HttpRequestException("network unavailable")
        };
        var logs = new List<string>();

        var (ok, message) = await NpmPrerequisite.EnsureReadyAsync(
            "npm install -g opencode-ai",
            provisioner,
            (_, text) => { logs.Add(text); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("network unavailable", message, StringComparison.Ordinal);
        Assert.Contains(logs, line => line.Contains("network unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureReady_InstallerReportsSuccessButStillUnavailable_FailsClosed()
    {
        var provisioner = new FakeNodeProvisioner
        {
            After = new(true, false, @"C:\node\node.exe", null)
        };

        var (ok, message) = await NpmPrerequisite.EnsureReadyAsync(
            "npm install -g @openai/codex",
            provisioner,
            (_, _) => Task.CompletedTask,
            CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("仍不可用", message, StringComparison.Ordinal);
        Assert.Equal(2, provisioner.CheckCalls);
    }

    [Fact]
    public async Task EnsureReady_CancelledInstall_PropagatesCancellation()
    {
        var provisioner = new FakeNodeProvisioner
        {
            InstallException = new OperationCanceledException()
        };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NpmPrerequisite.EnsureReadyAsync(
                "npm install -g @openai/codex",
                provisioner,
                (_, _) => Task.CompletedTask,
                cts.Token));
    }

    [Fact]
    public void SelectLatestLts_SkipsNonLtsAndMissingPlatformBuilds()
    {
        const string platform = "win-x64";
        var index = $$"""
            [
              {"version":"v20.19.0","lts":"Iron","files":["{{platform}}-zip"]},
              {"version":"v27.0.0","lts":false,"files":["{{platform}}-zip"]},
              {"version":"v26.15.0","lts":"Lithium","files":["linux-x64","{{platform}}-tar"]},
              {"version":"v24.11.0","lts":"Krypton","files":["linux-x64","{{platform}}-zip"]},
              {"version":"v22.11.0","lts":"Jod","files":["{{platform}}-zip"]}
            ]
            """;

        var selected = NodeRuntimeProvisioner.SelectLatestLts(index, platform);

        Assert.NotNull(selected);
        Assert.Equal("v24.11.0", selected!.Version);
        Assert.Equal("node-v24.11.0-win-x64.zip", selected.FileName);
        Assert.Equal(platform, selected.Platform);
    }

    [Fact]
    public void SelectLatestLts_EmptyOrInvalidIndex_ReturnsNullOrThrows()
    {
        Assert.Null(NodeRuntimeProvisioner.SelectLatestLts("[]", "win-x64"));
        Assert.Null(NodeRuntimeProvisioner.SelectLatestLts(
            """[{"version":"v24.0.0","lts":false,"files":["win-x64-zip"]}]""", "win-x64"));
        Assert.Throws<InvalidDataException>(() =>
            NodeRuntimeProvisioner.SelectLatestLts("{}", "win-x64"));
    }

    [Fact]
    public void ParseExpectedSha256_MatchesExactArchiveAndHandlesCrLf()
    {
        var first = new string('a', 64);
        var second = new string('B', 64);
        var shasums = "\uFEFF" + first + "  node-v24.0.0-win-x64.zip\r\n" +
                      second + " *node-v24.0.0-win-arm64.zip\r\n";

        Assert.Equal(first, NodeRuntimeProvisioner.ParseExpectedSha256(shasums, "node-v24.0.0-win-x64.zip"));
        Assert.Equal(second.ToLowerInvariant(), NodeRuntimeProvisioner.ParseExpectedSha256(shasums, "node-v24.0.0-win-arm64.zip"));
        Assert.Null(NodeRuntimeProvisioner.ParseExpectedSha256(shasums, "node-v24.0.0-linux-x64.tar.xz"));
    }

    [Fact]
    public void WindowsPlatformName_MapsSupportedArchitectures()
    {
        Assert.Equal("win-x64", NodeRuntimeProvisioner.GetWindowsNodePlatformName(Architecture.X64));
        Assert.Equal("win-arm64", NodeRuntimeProvisioner.GetWindowsNodePlatformName(Architecture.Arm64));
        Assert.Equal("win-x86", NodeRuntimeProvisioner.GetWindowsNodePlatformName(Architecture.X86));
    }

    [Fact]
    public async Task WindowsInstaller_DownloadsVerifiesExtractsAndActivatesRuntime()
    {
        if (!OperatingSystem.IsWindows()) return;
        var platform = NodeRuntimeProvisioner.GetWindowsNodePlatformName(RuntimeInformation.ProcessArchitecture);
        if (platform is null) return;

        const string version = "v24.11.0";
        var topDirectory = $"node-{version}-{platform}";
        var archive = BuildNodeArchive(topDirectory, version);
        var archiveName = $"node-{version}-{platform}.zip";
        var archiveHash = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();
        var index = $$"""[{"version":"{{version}}","lts":"Krypton","files":["{{platform}}-zip"]}]""";
        var baseUrl = "https://node.test/dist";
        var root = NewTempDirectory();
        var installDirectory = Path.Combine(root, "node");
        var previousPath = Environment.GetEnvironmentVariable("PATH");

        try
        {
            using var handler = new StubHandler(request =>
            {
                var url = request.RequestUri!.ToString();
                if (url == $"{baseUrl}/index.json") return TextResponse(index);
                if (url == $"{baseUrl}/{version}/SHASUMS256.txt")
                    return TextResponse($"{archiveHash}  {archiveName}\n");
                if (url == $"{baseUrl}/{version}/{archiveName}")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var client = new HttpClient(handler);
            var provisioner = new NodeRuntimeProvisioner(
                client, installDirectory, updateUserPath: false, distributionBases: [baseUrl],
                refreshPathFromRegistry: false, checkStatus: InstalledStatus(installDirectory));
            var logs = new List<string>();

            var result = await provisioner.EnsureInstalledAsync(
                (_, text) => { logs.Add(text); return Task.CompletedTask; },
                CancellationToken.None);

            Assert.True(result.Ok, string.Join("\n", logs));
            Assert.Equal(installDirectory, result.InstallDirectory);
            Assert.True(File.Exists(Path.Combine(installDirectory, "node.exe")));
            Assert.True(File.Exists(Path.Combine(installDirectory, "npm.cmd")));
            Assert.Equal(version, File.ReadAllText(Path.Combine(installDirectory, ".chorus-node-version")));
            Assert.Contains(handler.RequestedUrls, url => url.EndsWith("/SHASUMS256.txt", StringComparison.Ordinal));
            Assert.Contains(logs, line => line.Contains("SHA-256 校验通过", StringComparison.Ordinal));

            var status = provisioner.Check();
            Assert.True(status.Ready);
            Assert.Equal(Path.Combine(installDirectory, "node.exe"), status.NodePath);
            Assert.Equal(Path.Combine(installDirectory, "npm.cmd"), status.NpmPath);
            Assert.False(Directory.Exists(installDirectory + ".staging"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task WindowsInstaller_FallsBackToSecondMirrorAfterChecksumFetchError()
    {
        if (!OperatingSystem.IsWindows()) return;
        var platform = NodeRuntimeProvisioner.GetWindowsNodePlatformName(RuntimeInformation.ProcessArchitecture);
        if (platform is null) return;

        const string version = "v24.11.0";
        var archive = BuildNodeArchive($"node-{version}-{platform}", version);
        var archiveName = $"node-{version}-{platform}.zip";
        var hash = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();
        var index = $$"""[{"version":"{{version}}","lts":"Krypton","files":["{{platform}}-zip"]}]""";
        const string primary = "https://primary.test/dist";
        const string mirror = "https://mirror.test/dist";
        var root = NewTempDirectory();
        var previousPath = Environment.GetEnvironmentVariable("PATH");

        try
        {
            using var handler = new StubHandler(request =>
            {
                var url = request.RequestUri!.ToString();
                if (url == $"{primary}/index.json" || url == $"{mirror}/index.json")
                    return TextResponse(index);
                if (url == $"{primary}/{version}/SHASUMS256.txt")
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (url == $"{mirror}/{version}/SHASUMS256.txt")
                    return TextResponse($"{hash}  {archiveName}\n");
                if (url == $"{mirror}/{version}/{archiveName}")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var client = new HttpClient(handler);
            var provisioner = new NodeRuntimeProvisioner(
                client, Path.Combine(root, "node"), updateUserPath: false, distributionBases: [primary, mirror],
                refreshPathFromRegistry: false, checkStatus: InstalledStatus(Path.Combine(root, "node")));
            var logs = new List<string>();

            var result = await provisioner.EnsureInstalledAsync(
                (_, text) => { logs.Add(text); return Task.CompletedTask; },
                CancellationToken.None);

            Assert.True(result.Ok, string.Join("\n", logs));
            Assert.Contains(logs, line => line.Contains("从 https://primary.test/dist 安装 Node.js 失败", StringComparison.Ordinal));
            Assert.Contains(handler.RequestedUrls, url => url.StartsWith(mirror, StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task WindowsInstaller_ChecksumMismatch_RefusesToExtractOrActivate()
    {
        if (!OperatingSystem.IsWindows()) return;
        var platform = NodeRuntimeProvisioner.GetWindowsNodePlatformName(RuntimeInformation.ProcessArchitecture);
        if (platform is null) return;

        const string version = "v24.11.0";
        var archiveName = $"node-{version}-{platform}.zip";
        var archive = BuildNodeArchive($"node-{version}-{platform}", version);
        var index = $$"""[{"version":"{{version}}","lts":"Krypton","files":["{{platform}}-zip"]}]""";
        var baseUrl = "https://tampered.test/dist";
        var root = NewTempDirectory();
        var installDirectory = Path.Combine(root, "node");
        var previousPath = Environment.GetEnvironmentVariable("PATH");

        try
        {
            using var handler = new StubHandler(request =>
            {
                var url = request.RequestUri!.ToString();
                if (url == $"{baseUrl}/index.json") return TextResponse(index);
                if (url == $"{baseUrl}/{version}/SHASUMS256.txt")
                    return TextResponse(new string('0', 64) + $"  {archiveName}\n");
                if (url == $"{baseUrl}/{version}/{archiveName}")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var client = new HttpClient(handler);
            var provisioner = new NodeRuntimeProvisioner(
                client, installDirectory, updateUserPath: false, distributionBases: [baseUrl],
                refreshPathFromRegistry: false, checkStatus: InstalledStatus(installDirectory));
            var logs = new List<string>();

            var result = await provisioner.EnsureInstalledAsync(
                (_, text) => { logs.Add(text); return Task.CompletedTask; },
                CancellationToken.None);

            Assert.False(result.Ok);
            Assert.Contains("SHA-256 校验失败", string.Join("\n", logs));
            Assert.False(File.Exists(Path.Combine(installDirectory, "node.exe")));
            Assert.False(Directory.Exists(installDirectory));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task OfficialDownload_InstallsWorkingNodeAndNpm_WhenOptIn()
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("CHORUSCODE_TEST_REAL_NODE_DOWNLOAD") != "1")
            return;

        var root = NewTempDirectory();
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            var logs = new List<string>();
            var provisioner = new NodeRuntimeProvisioner(
                new HttpClient { Timeout = TimeSpan.FromMinutes(5) },
                Path.Combine(root, "node"),
                updateUserPath: false,
                refreshPathFromRegistry: false,
                checkStatus: InstalledStatus(Path.Combine(root, "node")));

            var result = await provisioner.EnsureInstalledAsync(
                (_, text) => { logs.Add(text); return Task.CompletedTask; },
                CancellationToken.None);

            Assert.True(result.Ok, string.Join("\n", logs));
            var status = provisioner.Check();
            Assert.True(status.Ready);
            var node = await CliProcessHelper.RunQuickProbeAsync(status.NodePath!, ["--version"], 30_000);
            Assert.True(node.ExitCode == 0, $"node --version: {node.Stdout}\n{node.Stderr}");
            Assert.StartsWith("v", node.Stdout.Trim());
            var npm = await CliProcessHelper.RunQuickProbeAsync(status.NpmPath!, ["--version"], 30_000);
            Assert.True(npm.ExitCode == 0, $"npm --version: {npm.Stdout}\n{npm.Stderr}");
            Assert.Matches(@"^\d+\.\d+\.\d+", npm.Stdout.Trim());
            Assert.Contains(logs, line => line.Contains("SHA-256 校验通过", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
            TryDeleteDirectory(root);
        }
    }

    private static HttpResponseMessage TextResponse(string content) =>
        new(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "text/plain") };

    private static Func<NodeRuntimeStatus> InstalledStatus(string installDirectory)
    {
        var node = Path.Combine(installDirectory, "node.exe");
        var npm = Path.Combine(installDirectory, "npm.cmd");
        return () => File.Exists(node) && File.Exists(npm)
            ? new NodeRuntimeStatus(true, true, node, npm)
            : new NodeRuntimeStatus(false, false, null, null);
    }

    private static byte[] BuildNodeArchive(string topDirectory, string version)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, $"{topDirectory}/node.exe", "stub");
            AddEntry(archive, $"{topDirectory}/npm.cmd", "@echo off\r\n");
            AddEntry(archive, $"{topDirectory}/node_modules/npm/bin/npm-cli.js", "// stub\n");
            AddEntry(archive, $"{topDirectory}/README.md", version);
        }
        return stream.ToArray();
    }

    private static void AddEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"chorus-node-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }
}
