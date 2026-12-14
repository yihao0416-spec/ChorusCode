using System.Security.Cryptography;
using System.Text.Json;

namespace AgentCollab.Server.Orchestration;

public sealed partial class GitWorktreeService
{
    private readonly SemaphoreSlim _fileMutation = new(1, 1);
    private sealed record FileBackup(string Cwd, string Path, string Index, bool Existed, string After);
    private string BackupDirectory => Path.Combine(Path.GetDirectoryName(_worktreesRoot)!, "file-recovery");

    public async Task<string?> LatestRecoveryTokenAsync(string cwd)
    {
        if (!Directory.Exists(BackupDirectory)) return null;
        foreach (var path in Directory.EnumerateFiles(BackupDirectory, "*.json").OrderByDescending(File.GetLastWriteTimeUtc))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<FileBackup>(await File.ReadAllTextAsync(path));
                if (saved?.Cwd == cwd && !string.IsNullOrEmpty(saved.After)) return Path.GetFileNameWithoutExtension(path);
            }
            catch (IOException) { /* A concurrent undo may have consumed the record. */ }
            catch (JsonException) { /* Skip a partial record after an interrupted write. */ }
        }
        return null;
    }

    public static Task<string> CurrentBranchAsync(string cwd) => CheckedGitAsync(cwd, ["branch", "--show-current"]);

    public async Task<string?> BranchBaseAsync(string cwd)
    {
        var branch = await CurrentBranchAsync(cwd);
        var managed = await ManagedBaseAsync(cwd, branch);
        if (managed != null) return managed;
        foreach (var candidate in new[] { "@{upstream}", "main", "master" })
        {
            if (branch == candidate) continue;
            var result = await RunGitAsync(cwd, ["merge-base", "HEAD", candidate]);
            if (result.ExitCode == 0) return result.Stdout.Trim();
        }
        return null;
    }

    private static async Task<string> IndexEntry(string cwd, string path) =>
        await CheckedGitAsync(cwd, ["--literal-pathspecs", "ls-files", "--stage", "-z", "--", path]);

    public async Task<string> FileVersionAsync(string cwd, string path)
    {
        var full = WorkspacePath.ResolveChild(cwd, path) ?? throw new InvalidOperationException("文件路径不可用。");
        var index = await IndexEntry(cwd, path);
        var head = (await RunGitAsync(cwd, ["rev-parse", "--verify", "HEAD"])).Stdout;
        var file = "missing";
        if (File.Exists(full))
        {
            await using var stream = File.OpenRead(full);
            file = Convert.ToHexString(await SHA256.HashDataAsync(stream));
        }
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(index + head + file)));
    }

    public async Task<(bool Ok, string Error, string Token)> DiscardFileAsync(string cwd, string path, string? expected)
    {
        await _fileMutation.WaitAsync();
        try
        {
            var full = WorkspacePath.ResolveChild(cwd, path);
            if (full == null || Directory.Exists(full)) return (false, "请选择工作区的普通文件。", "");
            var before = await FileVersionAsync(cwd, path);
            if (expected != null && expected != before) return (false, "文件已变化，刷新后请重新确认。", "");
            var index = await IndexEntry(cwd, path);
            if (index.Length > 0 && (!index.Contains(" 0\t") || index.StartsWith("160000")))
                return (false, "冲突文件和子模块请在 Git 中处理。", "");
            var token = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(BackupDirectory);
            var prefix = Path.Combine(BackupDirectory, token);
            var backup = new FileBackup(cwd, path, index, File.Exists(full), "");
            if (backup.Existed) File.Copy(full, prefix + ".bin");
            await File.WriteAllTextAsync(prefix + ".json", JsonSerializer.Serialize(backup));
            if (await FileVersionAsync(cwd, path) != before) return (false, "备份时文件已变化，请刷新。", "");
            var (ok, error) = await RestoreHeadAsync(cwd, path);
            if (!ok) return (false, error, "");
            backup = backup with { After = await FileVersionAsync(cwd, path) };
            await File.WriteAllTextAsync(prefix + ".json", JsonSerializer.Serialize(backup));
            return (true, "", token);
        }
        finally { _fileMutation.Release(); }
    }

    public async Task UndoDiscardAsync(string cwd, string token)
    {
        if (!Guid.TryParseExact(token, "N", out _)) throw new InvalidOperationException("恢复记录无效。");
        await _fileMutation.WaitAsync();
        try
        {
            var prefix = Path.Combine(BackupDirectory, token);
            if (!File.Exists(prefix + ".json")) throw new InvalidOperationException("恢复记录已失效。");
            var saved = JsonSerializer.Deserialize<FileBackup>(await File.ReadAllTextAsync(prefix + ".json"));
            if (saved == null || saved.Cwd != cwd || await FileVersionAsync(cwd, saved.Path) != saved.After)
                throw new InvalidOperationException("文件、暂存区或分支已变化，已保留恢复副本。");
            var full = WorkspacePath.ResolveChild(cwd, saved.Path) ?? throw new InvalidOperationException("路径已变化。");
            if (saved.Existed && !File.Exists(prefix + ".bin")) throw new InvalidOperationException("文件副本缺失。");
            var originalIndex = await IndexEntry(cwd, saved.Path);
            if (originalIndex != saved.Index) await SetIndexAsync(cwd, saved.Path, saved.Index);
            try
            {
                if (saved.Existed)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    var temporary = full + "." + token + ".tmp";
                    File.Copy(prefix + ".bin", temporary);
                    File.Move(temporary, full, overwrite: true);
                }
                else File.Delete(full);
            }
            catch
            {
                if (originalIndex != saved.Index) await SetIndexAsync(cwd, saved.Path, originalIndex);
                throw;
            }
            File.Delete(prefix + ".json");
            if (saved.Existed) File.Delete(prefix + ".bin");
        }
        finally { _fileMutation.Release(); }
    }

    private static async Task SetIndexAsync(string cwd, string path, string entry)
    {
        if (entry.Length == 0)
        {
            await CheckedGitAsync(cwd, ["--literal-pathspecs", "update-index", "--force-remove", "--", path]);
            return;
        }
        var fields = entry.Split(' ', 3);
        await CheckedGitAsync(cwd, ["update-index", "--add", "--cacheinfo", fields[0], fields[1], path]);
    }
}
