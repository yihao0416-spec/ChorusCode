using System.Diagnostics;
using System.Text;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Drivers;

/// <summary>
/// Handles one-click CLI installation/upgrade and launching genuine vendor CLI login
/// inside an interactive terminal window (direct to vendor CLI, zero proxy).
/// </summary>
public sealed class CliLifecycleService
{
    private readonly ProviderDiscoveryService _discovery;
    private readonly INodeRuntimeProvisioner _nodeRuntime;

    public CliLifecycleService(ProviderDiscoveryService discovery, INodeRuntimeProvisioner nodeRuntime)
    {
        _discovery = discovery;
        _nodeRuntime = nodeRuntime;
    }

    public async Task<(bool Ok, string Message, AgentConfig? Agent)> InstallOrUpgradeAsync(
        string agentId,
        bool upgrade,
        Func<string, string, Task> onOutput,
        CancellationToken ct)
    {
        var entry = CliCatalog.Find(agentId);
        if (entry is null)
            return (false, $"未在内置清单中找到智能体 `{agentId}`。", null);

        var cmd = upgrade && !string.IsNullOrWhiteSpace(entry.UpgradeCommand)
            ? entry.UpgradeCommand
            : entry.InstallCommand;

        if (string.IsNullOrWhiteSpace(cmd))
        {
            var hint = string.IsNullOrWhiteSpace(entry.DocsUrl)
                ? $"{entry.Name} 暂未提供自动化安装脚本，请使用官方安装包安装。"
                : $"{entry.Name} 需通过官方页面安装：{entry.DocsUrl}";
            await onOutput("stderr", hint);
            return (false, hint, null);
        }

        var prerequisite = await NpmPrerequisite.EnsureReadyAsync(cmd, _nodeRuntime, onOutput, ct);
        if (!prerequisite.Ok)
            return (false, prerequisite.Message, null);

        await onOutput("stdout", $"正在执行官方安装命令: {cmd}");
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-NoLogo");
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(cmd);

        using var proc = Process.Start(psi);
        if (proc is null)
            return (false, "无法启动 PowerShell 执行安装脚本。", null);

        using var reg = ct.Register(() => CliProcessHelper.TryKillTree(proc));

        async Task PumpAsync(StreamReader reader, string kind)
        {
            while (true)
            {
                string? line;
                try { line = await reader.ReadLineAsync(ct); }
                catch { break; }
                if (line is null) break;
                await onOutput(kind, line);
            }
        }

        await Task.WhenAll(PumpAsync(proc.StandardOutput, "stdout"), PumpAsync(proc.StandardError, "stderr"));
        await proc.WaitForExitAsync(CancellationToken.None);

        CliProcessHelper.RefreshProcessPathFromWindowsRegistry();
        var updatedList = await _discovery.DiscoverAndSyncAsync();
        var updatedAgent = updatedList.FirstOrDefault(a => string.Equals(a.Id, agentId, StringComparison.OrdinalIgnoreCase));

        if (proc.ExitCode == 0)
        {
            var note = updatedAgent is { Installed: true }
                ? $"{entry.Name} 安装完成并已就绪 ({updatedAgent.Version})。"
                : $"{entry.Name} 安装命令已结束；如未出现在就绪列表，请点「重新探测」或填写命令路径。";
            await onOutput("stdout", note);
            return (true, note, updatedAgent);
        }

        return (false, $"{entry.Name} 安装命令退出码 {proc.ExitCode}。", updatedAgent);
    }

    public static (bool Ok, string Message, string CommandPreview) LaunchNativeLogin(AgentConfig agent)
    {
        var entry = CliCatalog.Find(agent.Id);
        if (entry is { SupportsNativeLogin: false })
            return (false, entry.LoginHint, string.Empty);

        var resolved = CliProcessHelper.FindOnPath(agent.CommandPath);
        if (resolved is null)
            return (false, $"未找到 `{agent.CommandPath}`，请先安装或确认命令路径。", string.Empty);

        var loginArgs = entry?.LoginArgs ?? [];
        var escapedExe = resolved.Replace("'", "''");
        var quotedArgs = string.Join(' ', loginArgs.Select(a => $"'{a.Replace("'", "''")}'"));
        var displayCmd = loginArgs.Length > 0 ? $"{Path.GetFileName(resolved)} {string.Join(' ', loginArgs)}" : Path.GetFileName(resolved);

        var psScript = $"""
            Write-Host "=================================================" -ForegroundColor Cyan
            Write-Host "  ChorusCode · 原生 CLI 直接登录（零反代直连）" -ForegroundColor Cyan
            Write-Host "  正在运行: {displayCmd.Replace("\"", "'")}" -ForegroundColor DarkGray
            Write-Host "=================================================" -ForegroundColor Cyan
            Write-Host ""
            Remove-Item Env:CLAUDECODE -ErrorAction SilentlyContinue
            Remove-Item Env:CLAUDE_CODE_ENTRYPOINT -ErrorAction SilentlyContinue
            & '{escapedExe}' {quotedArgs}
            Write-Host ""
            Write-Host "登录流程结束，可关闭此窗口并回到 ChorusCode 点「刷新登录态」。" -ForegroundColor Green
            Read-Host "按 Enter 关闭窗口"
            """;

        try
        {
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(psScript));
            var wt = CliProcessHelper.FindOnPath("wt.exe");
            ProcessStartInfo psi;
            if (wt is not null)
            {
                psi = new ProcessStartInfo
                {
                    FileName = wt,
                    Arguments = $"new-tab powershell.exe -NoLogo -NoProfile -EncodedCommand {encoded}",
                    UseShellExecute = true
                };
            }
            else
            {
                psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoLogo -NoProfile -EncodedCommand {encoded}",
                    UseShellExecute = true
                };
            }
            Process.Start(psi);
            var hint = string.IsNullOrWhiteSpace(entry?.LoginHint)
                ? $"已打开原生终端执行 `{displayCmd}`（直接登录原版 CLI，无反代）。完成登录后点击「刷新登录态」。"
                : $"已打开原生终端执行 `{displayCmd}`。{entry.LoginHint}";
            return (true, hint, displayCmd);
        }
        catch (Exception ex)
        {
            return (false, $"无法打开交互终端: {ex.Message}", displayCmd);
        }
    }
}
