using System.Diagnostics;
using System.Text;
using AgentCollab.Server.Models;

namespace AgentCollab.Server.Orchestration;

/// <summary>
/// Manages isolated Git worktrees, non-destructive turn checkpoints, structured diff parsing,
/// single-file revert, branch merging, and optional GitHub PR creation.
/// </summary>
public sealed partial class GitWorktreeService
{
    private readonly string _worktreesRoot;

    public GitWorktreeService(string dataDirectory)
    {
        _worktreesRoot = Path.Combine(dataDirectory, "worktrees");
        Directory.CreateDirectory(_worktreesRoot);
    }

    public async Task<string?> GetRepoRootAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return null;
        var (code, stdout, _) = await RunGitAsync(path, ["rev-parse", "--show-toplevel"]);
        if (code != 0) return null;
        var root = stdout.Trim();
        return string.IsNullOrEmpty(root) ? null : Path.GetFullPath(root);
    }

    public async Task<(bool Ok, string WorktreePath, string BranchName, string Error)> CreateWorktreeAsync(
        string workspacePath,
        string slug)
    {
        var repoRoot = await GetRepoRootAsync(workspacePath);
        if (repoRoot is null)
            return (false, string.Empty, string.Empty, "当前目录不是 Git 仓库，无法创建 Worktree。");

        var repoName = new DirectoryInfo(repoRoot).Name;
        var safeSlug = SanitizeSlug(slug);
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var branchName = $"ac/{safeSlug}-{suffix}";
        var worktreePath = Path.Combine(_worktreesRoot, $"{repoName}-{safeSlug}-{suffix}");

        var (baseCode, baseOut, baseErr) = await RunGitAsync(repoRoot, ["rev-parse", "--verify", "HEAD"]);
        if (baseCode != 0) return (false, "", "", baseErr.Trim());
        var baseSha = baseOut.Trim();
        var (code, _, stderr) = await RunGitAsync(repoRoot, ["worktree", "add", "-b", branchName, worktreePath, baseSha]);
        if (code != 0)
            return (false, string.Empty, string.Empty, $"创建 Worktree 失败: {stderr.Trim()}");

        var marker = await WorktreeMarkerPathAsync(worktreePath);
        try
        {
            if (marker is null) throw new IOException("找不到工作树元数据。");
            await File.WriteAllLinesAsync(marker, [Path.GetFullPath(worktreePath), branchName, baseSha]);
        }
        catch (IOException ex)
        {
            return (false, "", "", $"工作树已创建，但登记失败，请检查 {worktreePath}。{ex.Message}");
        }
        var prefix = Path.GetRelativePath(repoRoot, workspacePath);
        if (prefix == ".") return (true, worktreePath, branchName, "");
        var scoped = WorkspacePath.ResolveChild(worktreePath, prefix);
        try
        {
            if (scoped is null) throw new IOException("子项目路径无法安全定位。");
            Directory.CreateDirectory(scoped);
            return (true, scoped, branchName, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var (_, report) = await CleanupWorktreeAsync(repoRoot, worktreePath, branchName);
            return (false, "", "", $"无法在隔离工作树中打开子项目。{ex.Message} {report}");
        }
    }

    public async Task<List<WorktreeInfo>> ListWorktreesAsync(string workspacePath)
    {
        var repoRoot = await GetRepoRootAsync(workspacePath);
        if (repoRoot is null) return [];

        var (code, stdout, _) = await RunGitAsync(repoRoot, ["worktree", "list", "--porcelain"]);
        if (code != 0) return [];

        var list = new List<WorktreeInfo>();
        string? curPath = null;
        string? curHead = null;
        string? curBranch = null;

        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                if (curPath is not null)
                {
                    list.Add(new WorktreeInfo(curPath, curBranch ?? "", curHead ?? ""));
                    curPath = curHead = curBranch = null;
                }
                continue;
            }
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
                curPath = line[9..].Trim();
            else if (line.StartsWith("HEAD ", StringComparison.Ordinal))
                curHead = line[5..].Trim();
            else if (line.StartsWith("branch ", StringComparison.Ordinal))
                curBranch = line[7..].Trim().Replace("refs/heads/", "");
        }
        if (curPath is not null)
            list.Add(new WorktreeInfo(curPath, curBranch ?? "", curHead ?? ""));

        return list;
    }

    private static async Task<string?> WorktreeMarkerPathAsync(string cwd)
    {
        var (code, dir, _) = await RunGitAsync(cwd, ["rev-parse", "--absolute-git-dir"]);
        return code == 0 ? Path.Combine(dir.Trim(), "chorus-worktree") : null;
    }

    private async Task<string?> ManagedBaseAsync(string path, string branch)
    {
        var full = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(_worktreesRoot), StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(full) || new DirectoryInfo(full).Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        var marker = await WorktreeMarkerPathAsync(full);
        if (marker is null || !File.Exists(marker)) return null;
        var lines = await File.ReadAllLinesAsync(marker);
        return lines.Length == 3 && string.Equals(lines[0], full, StringComparison.OrdinalIgnoreCase) && lines[1] == branch ? lines[2] : null;
    }

    public async Task<(bool Ok, string Error)> RemoveWorktreeAsync(string workspacePath, string worktreePath)
        => await CleanupWorktreeAsync(workspacePath, worktreePath, null, false);

    public async Task<(bool Ok, string GitRef, string HeadSha, string Summary)> CreateCheckpointSnapshotAsync(
        string cwd,
        string checkpointId)
    {
        var repoRoot = await GetRepoRootAsync(cwd);
        if (repoRoot is null) return (false, string.Empty, string.Empty, "非 Git 仓库");

        var (headCode, headOut, _) = await RunGitAsync(repoRoot, ["rev-parse", "--verify", "HEAD"]);
        if (headCode != 0) return (false, string.Empty, string.Empty, "仓库尚无提交");
        var headSha = headOut.Trim();

        var (branchCode, branch, err) = await RunGitAsync(repoRoot, ["symbolic-ref", "-q", "HEAD"]);
        if (branchCode is not (0 or 1)) return (false, "", "", err);
        var tempIndex = Path.Combine(Path.GetTempPath(), $"chorus-idx-{Guid.NewGuid():N}");
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = tempIndex };
        try
        {
            var indexTree = await CheckedGitAsync(repoRoot, ["write-tree"]);
            var indexCommit = await CheckedGitAsync(repoRoot, ["commit-tree", indexTree, "-p", headSha, "-m", "ChorusCode index"]);
            await CheckedGitAsync(repoRoot, ["read-tree", indexTree], env);
            await CheckedGitAsync(cwd, ["add", "-A", "--", "."], env);
            var tree = await CheckedGitAsync(repoRoot, ["write-tree"], env);
            var identity = SnapshotIdentity(cwd, branch);
            var snap = await CheckedGitAsync(repoRoot, ["commit-tree", tree, "-p", headSha, "-p", indexCommit, "-m", identity]);
            var state = await StatusAsync(repoRoot, cwd);
            var (_, finalBranch, _) = await RunGitAsync(repoRoot, ["symbolic-ref", "-q", "HEAD"]);
            if (finalBranch != branch || await CheckedGitAsync(repoRoot, ["rev-parse", "HEAD"]) != headSha)
                throw new InvalidOperationException("生成快照期间 HEAD 发生变化。");
            await CheckedGitAsync(repoRoot, ["update-ref", $"refs/chorus/cp/{checkpointId}", snap]);
            return (true, snap, headSha, state.Count == 0 ? "工作区干净快照" : $"{state.Count} 个未提交改动文件");
        }
        catch (InvalidOperationException ex) { return (false, "", "", ex.Message); }
        finally { File.Delete(tempIndex); File.Delete(tempIndex + ".lock"); }
    }

    private static string SnapshotIdentity(string root, string branch) =>
        "chorus-snapshot-v2 " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Path.GetFullPath(root).Replace('\\', '/') + "\n" + branch.Trim()));

    private static async Task<string> CheckedGitAsync(string cwd, string[] args, Dictionary<string,string>? env = null)
    {
        var (code, value, error) = await RunGitAsync(cwd, args, env);
        if (code != 0) throw new InvalidOperationException($"Git {args[0]} 失败。{error.Trim()}");
        return value.TrimEnd('\r', '\n');
    }

    public async Task DeleteCheckpointRefAsync(CheckpointRecord cp, string? workspace = null)
    {
        var root = await GetRepoRootAsync(cp.WorkingDirectory) ?? await GetRepoRootAsync(workspace ?? "");
        if (root is null) throw new InvalidOperationException("请重新连接快照仓库后回收。");
        if ((await RunGitAsync(root, ["show-ref", "--verify", "--quiet", $"refs/chorus/cp/{cp.Id}"])).ExitCode == 1) return;
        await CheckedGitAsync(root, ["update-ref", "-d", $"refs/chorus/cp/{cp.Id}", cp.GitRef]);
    }

    public Task<(bool Ok, string Error)> RestoreCheckpointAsync(string cwd, string snapSha, string headSha) =>
        RestoreCheckpointAsync(cwd, snapSha, headSha, () => { });

    internal async Task<(bool Ok, string Error)> RestoreCheckpointAsync(
        string cwd, string snapSha, string headSha, Action commit)
    {
        var root = await GetRepoRootAsync(cwd);
        if (root is null) return (false, "找不到快照原仓库。");
        try
        {
            var (_, branch, _) = await RunGitAsync(root, ["symbolic-ref", "-q", "HEAD"]);
            var identity = await CheckedGitAsync(root, ["show", "-s", "--format=%s", snapSha]);
            if (identity != SnapshotIdentity(cwd, branch) && identity != SnapshotIdentity(root, branch))
                return (false, "工作树或分支与快照不符，或快照来自旧版。可仅恢复对话记录。");
            if (string.IsNullOrWhiteSpace(branch) && await CheckedGitAsync(root, ["rev-parse", "HEAD"]) != headSha)
                return (false, "分离 HEAD 已发生变化。");
            await CheckedGitAsync(root, ["rev-parse", "--verify", snapSha + "^2^{tree}"]);
            if (!string.IsNullOrWhiteSpace(await CheckedGitAsync(cwd, ["ls-files", "-u", "--", "."])))
                return (false, "请先处理当前仓库的合并冲突。");

            // Preserve the worktree and index separately until the caller has committed its history.
            var backupId = $"undo-{Guid.NewGuid():N}";
            var backup = await CreateCheckpointSnapshotAsync(cwd, backupId);
            if (!backup.Ok) return (false, $"无法保存回退前的工作区。{backup.Summary}");
            var reference = $"refs/chorus/cp/{backupId}";
            var release = false;
            var applied = false;
            try
            {
                if ((branch.Length == 0 && backup.HeadSha != headSha) || !await SameCheckoutAsync())
                    return (false, $"生成备份时仓库已切换，备份保留在 {reference}。");
                await ApplyAsync(snapSha);
                applied = true;
                commit();
                release = true;
                return (true, "");
            }
            catch (Exception ex)
            {
                try
                {
                    if (applied && !await MatchesSnapshotAsync(cwd, snapSha))
                        throw new InvalidOperationException("检测到恢复期间新增的编辑，已保留当前文件。");
                    if (!await SameCheckoutAsync()) throw new InvalidOperationException("仓库已切换。");
                    await ApplyAsync(backup.GitRef);
                    release = true;
                }
                catch (Exception failure) when (failure is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    return (false, $"恢复失败，回退前的文件与暂存区已保留在 {reference}。{failure.Message}");
                }
                return (false, $"恢复失败，已还原操作前的文件和暂存区。{ex.Message}");
            }
            finally
            {
                if (release) await RunGitAsync(root, ["update-ref", "-d", reference, backup.GitRef]);
            }

            async Task<bool> SameCheckoutAsync()
            {
                var (code, current, _) = await RunGitAsync(root, ["symbolic-ref", "-q", "HEAD"]);
                return code is 0 or 1 && current == branch && await CheckedGitAsync(root, ["rev-parse", "HEAD"]) == backup.HeadSha;
            }

            async Task ApplyAsync(string snapshot)
            {
                var indexTree = snapshot + "^2^{tree}";
                if (Path.GetRelativePath(root, cwd) == ".")
                {
                    await CheckedGitAsync(root, ["read-tree", "--reset", "-u", snapshot]);
                    await CheckedGitAsync(root, ["clean", "-fd"]);
                    await CheckedGitAsync(root, ["read-tree", indexTree]);
                }
                else
                {
                    await RestoreScopedTreeAsync(cwd, snapshot, updateFiles: true);
                    await CheckedGitAsync(cwd, ["clean", "-fd", "--", "."]);
                    await RestoreScopedTreeAsync(cwd, indexTree, updateFiles: false);
                }
            }
        }
        catch (InvalidOperationException ex) { return (false, ex.Message); }
    }

    private static async Task RestoreScopedTreeAsync(string cwd, string tree, bool updateFiles)
    {
        if ((await CheckedGitAsync(cwd, ["ls-files", "-z", "--", "."])).Length == 0 &&
            (await CheckedGitAsync(cwd, ["ls-tree", "-r", "-z", tree, "--", "."])).Length == 0)
            return;
        var options = new List<string> { "restore", "--source=" + tree, "--staged" };
        if (updateFiles) options.Add("--worktree");
        options.AddRange(["--", "."]);
        await CheckedGitAsync(cwd, [.. options]);
    }

    // The target may contain untracked files. Compare it with the working copy using a temporary
    // index, then check the user's staging area separately. Never clean new edits on a failed commit.
    private static async Task<bool> MatchesSnapshotAsync(string cwd, string snapshot)
    {
        var index = Path.Combine(Path.GetTempPath(), $"chorus-verify-{Guid.NewGuid():N}");
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
        try
        {
            await CheckedGitAsync(cwd, ["read-tree", snapshot], env);
            return (await RunGitAsync(cwd, ["diff", "--quiet", "--no-ext-diff", "--", "."], env)).ExitCode == 0
                && (await CheckedGitAsync(cwd, ["ls-files", "-z", "--others", "--exclude-standard", "--", "."], env)).Length == 0
                && (await RunGitAsync(cwd, ["diff", "--cached", "--quiet", "--no-ext-diff", snapshot + "^2", "--", "."])).ExitCode == 0;
        }
        finally { File.Delete(index); File.Delete(index + ".lock"); }
    }

    private static async Task<List<(string Code, string Path)>> StatusAsync(string root, string? scope = null)
    {
        scope ??= root;
        var raw = await CheckedGitAsync(scope, ["--no-optional-locks", "status", "--porcelain=v1", "--no-renames", "-z", "--untracked-files=all", "--", "."]);
        return raw.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(x => x.Length >= 4)
            .Select(x => (x[..2], Path.GetRelativePath(scope, Path.Join(root, x[3..])).Replace('\\', '/'))).ToList();
    }

    // Avoid spawning a process for ordinary directories. Let Git resolve worktrees, links and overrides.
    private static bool MayHaveRepository(string cwd)
    {
        if (Environment.GetEnvironmentVariable("GIT_DIR") != null ||
            Environment.GetEnvironmentVariable("GIT_WORK_TREE") != null) return true;
        if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd)) return false;
        for (var dir = new DirectoryInfo(cwd); dir != null; dir = dir.Parent)
            if (Path.Exists(Path.Combine(dir.FullName, ".git")) || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                return true;
        return false;
    }

    public async Task<GitDiffResponse> GetDiffSummaryAsync(string cwd, bool isWorktreeBranch = false,
        int offset = 0, string? selected = null, string? checkpoint = null, bool listOnly = false)
    {
        var repoRoot = MayHaveRepository(cwd) ? await GetRepoRootAsync(cwd) : null;
        if (repoRoot is null)
            return new GitDiffResponse(false, cwd, "", "", "", "当前工作区不是 Git 仓库。");

        var branch = await CheckedGitAsync(repoRoot, ["branch", "--show-current"]);
        var baseline = checkpoint ?? (isWorktreeBranch ? await ManagedBaseAsync(repoRoot, branch) : null);
        if (baseline == null)
            return await ReadDiffAsync(repoRoot, cwd, branch, isWorktreeBranch, offset, selected, listOnly, null, null);

        // A checkpoint also tracks files that the user's index still considers untracked.
        var tempIndex = Path.Combine(Path.GetTempPath(), $"chorus-review-{Guid.NewGuid():N}");
        var env = new Dictionary<string,string> { ["GIT_INDEX_FILE"] = tempIndex };
        try
        {
            await CheckedGitAsync(repoRoot, ["read-tree", baseline], env);
            await CheckedGitAsync(cwd, ["add", "--intent-to-add", "--", "."], env);
            return await ReadDiffAsync(repoRoot, cwd, branch, isWorktreeBranch, offset, selected, listOnly, baseline, env);
        }
        finally { File.Delete(tempIndex); File.Delete(tempIndex + ".lock"); }
    }

    private static async Task<GitDiffResponse> ReadDiffAsync(string repoRoot, string cwd, string branch,
        bool isWorktreeBranch, int offset, string? selected, bool listOnly, string? baseline, Dictionary<string,string>? env)
    {
        var headTask = RunGitAsync(repoRoot, ["rev-parse", "--short", "--verify", "HEAD"]);
        var changes = await StatusAsync(repoRoot, cwd);
        var local = changes.GroupBy(c => c.Path, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count() > 1 ? "DM" : g.First().Code, StringComparer.Ordinal);
        if (changes.Count != local.Count) changes = local.Select(entry => (entry.Value, entry.Key)).ToList();
        if (baseline is not null)
        {
            var names = await CheckedGitAsync(cwd, ["diff", "--relative", "--no-renames", "--name-status", "-z", baseline, "--", "."], env);
            changes.Clear();
            var fields = names.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i + 1 < fields.Length; i += 2)
                changes.Add((fields[i], fields[i + 1]));
        }
        var files = new List<GitFileDiff>();
        var comparison = baseline ?? "HEAD";
        var (headCode, head, _) = await headTask;
        var combined = new StringBuilder();
        var page = selected == null ? changes.Skip(offset).Take(60) : changes.Where(change => change.Path == selected);
        foreach (var (code, path) in page)
        {
            var staging = local.GetValueOrDefault(path) switch
            {
                null => null,
                "??" => "new",
                [' ', _] => "unstaged",
                [_, ' '] => "staged",
                _ => "mixed"
            };
            if (listOnly)
            {
                files.Add(new(path, code.Trim(), 0, 0, "", false, staging));
                continue;
            }
            var diff = code == "??" || headCode != 0
                ? await ReadUntrackedPreviewAsync(cwd, path)
                : await CheckedGitAsync(cwd, ["--literal-pathspecs", "diff", "--no-ext-diff", "--relative", comparison, "--", path], env);
            if (diff.Length == 0 && headCode == 0 && baseline == null && staging != null)
            {
                var staged = await CheckedGitAsync(cwd, ["--literal-pathspecs", "diff", "--cached", "--", path]);
                var unstaged = await CheckedGitAsync(cwd, ["--literal-pathspecs", "diff", "--", path]);
                diff = $"已暂存\n{staged}\n\n工作区\n{unstaged}";
            }
            var (adds, dels) = CountDiffStats(diff);
            files.Add(new(path, code.Trim(), adds, dels, diff.Length > 30000 ? diff[..30000] + "\n… 已截断" : diff,
                staging != null && (headCode == 0 || code == "??") && WorkspacePath.ResolveChild(cwd, path) is not null, staging));
            if (combined.Length < 150000) combined.AppendLine(files[^1].Diff);
        }
        if (selected == null && changes.Count > offset + files.Count) combined.AppendLine($"另有 {changes.Count - offset - files.Count} 个文件，可在工作区查看。");
        return new GitDiffResponse(true, cwd, branch, string.Join('\n', changes.Select(c => $"{c.Code.Trim()} {c.Path}")),
            combined.ToString().TrimEnd(), Files: files, CanMergeToMain: isWorktreeBranch, Total: changes.Count)
            { ShortHead = headCode == 0 ? head.Trim() : null };
    }

    public async Task<(bool Ok, string Error)> RevertFileAsync(string cwd, string relativePath)
    {
        var result = await DiscardFileAsync(cwd, relativePath, null);
        return (result.Ok, result.Error);
    }

    private async Task<(bool Ok, string Error)> RestoreHeadAsync(string cwd, string relativePath)
    {
        var root = await GetRepoRootAsync(cwd);
        if (root is null) return (false, "当前目录不是 Git 仓库。");
        var full = WorkspacePath.ResolveChild(cwd, relativePath);
        if (full is null) return (false, "文件必须位于工作区内。");
        var path = Path.GetRelativePath(cwd, full).Replace('\\', '/');
        var change = (await StatusAsync(root, cwd)).FirstOrDefault(c => c.Path == path);
        if (change.Path is null) return (false, "文件没有可撤销的本地修改。");
        if (change.Code == "??")
        {
            if (!File.Exists(full)) return (false, "仅支持撤销单个普通文件。");
            File.Delete(full);
            return (true, "");
        }
        var (code, _, err) = await RunGitAsync(cwd, ["--literal-pathspecs", "restore", "--source=HEAD", "--staged", "--worktree", "--", path]);
        return (code == 0, err.Trim());
    }

    public async Task<(bool Ok, string Message)> MergeWorktreeToMainAsync(
        string mainWorkspace,
        string branchName,
        string? worktreePath,
        bool removeAfter,
        string? commitMessage = null)
    {
        var mainRoot = await GetRepoRootAsync(mainWorkspace);
        if (mainRoot is null) return (false, "找不到主工作区 Git 仓库。");
        if (string.IsNullOrWhiteSpace(branchName)) return (false, "当前会话没有关联的 Worktree 分支。");

        var workRoot = await GetRepoRootAsync(worktreePath ?? "");
        if (workRoot is null || !(await ListWorktreesAsync(mainRoot)).Any(w => w.Branch == branchName &&
                Path.GetFullPath(w.Path).Equals(workRoot, StringComparison.OrdinalIgnoreCase)))
            return (false, "找不到对应分支的工作树，请刷新后重试。");

        var changes = await StatusAsync(workRoot);
        var scope = Path.GetRelativePath(mainRoot, mainWorkspace);
        if (scope != ".")
        {
            var prefix = scope.Replace('\\', '/') + "/";
            var committed = await CheckedGitAsync(mainRoot, ["diff", "--no-renames", "--name-only", "-z", $"HEAD...{branchName}"]);
            if (changes.Select(c => c.Path).Concat(committed.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                .Any(path => !path.StartsWith(prefix, StringComparison.Ordinal)))
                return (false, "该分支含所选子项目以外的改动。请在仓库中检查后合并。");
        }
        if (changes.Count > 0)
        {
            await CheckedGitAsync(workRoot, ["add", "-A"]);
            var msg = string.IsNullOrWhiteSpace(commitMessage) ? $"ChorusCode worktree {branchName}" : commitMessage.Trim();
            await CheckedGitAsync(workRoot, ["commit", "-m", msg]);
        }

        var (mCode, mOut, mErr) = await RunGitAsync(mainRoot, ["merge", "--no-ff", branchName, "-m", $"Merge {branchName} into workspace"]);
        if (mCode != 0)
            return (false, $"合并失败（可能存在冲突，请处理后重试）：{mErr.Trim()}");

        if (removeAfter)
        {
            var (removed, report) = await CleanupWorktreeAsync(mainRoot, workRoot, branchName);
            if (!removed) return (true, $"分支已合并，工作树已保留。{report}");
        }

        return (true, string.IsNullOrWhiteSpace(mOut) ? $"已成功合并分支 {branchName}" : mOut.Trim());
    }

    public async Task<(bool Ok, string ResultOrError)> CreatePullRequestAsync(string cwd, string title, string body)
    {
        var repoRoot = await GetRepoRootAsync(cwd);
        if (repoRoot is null) return (false, "当前工作区不是 Git 仓库。");

        var (_, branchOut, _) = await RunGitAsync(cwd, ["branch", "--show-current"]);
        var branch = branchOut.Trim();
        if (string.IsNullOrWhiteSpace(branch)) return (false, "无法确定当前分支。");

        var psi = new ProcessStartInfo
        {
            FileName = "gh",
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("pr");
        psi.ArgumentList.Add("create");
        psi.ArgumentList.Add("--title");
        psi.ArgumentList.Add(title);
        psi.ArgumentList.Add("--body");
        psi.ArgumentList.Add(body);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return (false, "无法启动 gh CLI。");
            using var cts = new CancellationTokenSource(20_000);
            var stdout = await proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = await proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            return proc.ExitCode == 0
                ? (true, stdout.Trim())
                : (false, $"gh pr create 失败（请确认已执行 gh auth login 并已推送分支）：{stderr.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, $"未检测到可用的 GitHub CLI (gh)：{ex.Message}");
        }
    }

    // ---- Feature #6: Cross-Worktree Conflict Audit & Orphan Cleanup ----

    public async Task<WorktreeAuditResponse> AuditWorktreesAsync(string workspacePath, IReadOnlyList<Conversation> conversations)
    {
        var repoRoot = await GetRepoRootAsync(workspacePath);
        if (repoRoot is null)
            return new WorktreeAuditResponse(false, workspacePath, [], []);

        var worktrees = await ListWorktreesAsync(repoRoot);
        if (worktrees.Count == 0)
            return new WorktreeAuditResponse(true, repoRoot, [], []);

        repoRoot = Path.GetFullPath(worktrees[0].Path);
        var items = new List<WorktreeAuditItem>();
        var fileOwners = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var wt in worktrees)
        {
            var normWt = Path.GetFullPath(wt.Path).TrimEnd('\\', '/');
            var isMain = string.Equals(normWt, repoRoot.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

            var linkedConv = conversations.FirstOrDefault(c =>
                WorkspacePath.Contains(normWt, c.WorktreePath) || WorkspacePath.Contains(normWt, c.WorkspacePath));

            var changedFiles = new List<string>();
            var owned = !isMain && await ManagedBaseAsync(normWt, wt.Branch) is not null;
            var clean = false;
            var merged = false;
            if (Directory.Exists(normWt))
            {
                changedFiles.AddRange((await StatusAsync(normWt)).Select(c => c.Path));
                if (!isMain && !string.IsNullOrWhiteSpace(wt.Branch))
                {
                    var (code, names, _) = await RunGitAsync(repoRoot, ["diff", "--name-only", "-z", $"HEAD...{wt.Branch}"]);
                    if (code == 0)
                        changedFiles = changedFiles.Concat(names.Split('\0', StringSplitOptions.RemoveEmptyEntries)).Distinct().ToList();
                    merged = (await RunGitAsync(repoRoot, ["merge-base", "--is-ancestor", wt.Head, "HEAD"])).ExitCode == 0;
                    if (owned && linkedConv is null && merged)
                        clean = (await CheckedGitAsync(normWt, ["status", "--porcelain", "--untracked-files=all", "--ignored", "-z"])).Length == 0;
                }
            }

            var label = string.IsNullOrWhiteSpace(wt.Branch) ? Path.GetFileName(normWt) : wt.Branch;
            foreach (var f in changedFiles)
            {
                if (!fileOwners.TryGetValue(f, out var list))
                {
                    list = [];
                    fileOwners[f] = list;
                }
                if (!list.Contains(label, StringComparer.OrdinalIgnoreCase))
                    list.Add(label);
            }

            var isOrphan = owned && linkedConv is null;
            var sizeMb = isMain ? 0.0 : EstimateDirectorySizeMb(normWt);

            items.Add(new WorktreeAuditItem(
                Path: normWt,
                Branch: wt.Branch,
                Head: wt.Head,
                IsMain: isMain,
                ConversationId: linkedConv?.Id,
                ConversationTitle: linkedConv?.Title,
                ChangedFiles: changedFiles,
                IsMerged: merged,
                IsOrphan: isOrphan,
                SizeMb: sizeMb, CanCleanup: isOrphan && merged && clean
            ));
        }

        var conflicts = fileOwners
            .Where(kv => kv.Value.Count > 1)
            .OrderByDescending(kv => kv.Value.Count)
            .Select(kv => new WorktreeConflictInfo(kv.Key, kv.Value))
            .ToList();

        return new WorktreeAuditResponse(true, repoRoot, items, conflicts);
    }

    public async Task<(bool Ok, string Message)> CleanupWorktreeAsync(
        string workspacePath,
        string worktreePath,
        string? branchName,
        bool deleteBranch = true,
        IReadOnlyList<Conversation>? conversations = null)
    {
        var audit = await AuditWorktreesAsync(workspacePath, conversations ?? []);
        var candidate = audit.Worktrees.FirstOrDefault(w => Path.GetFullPath(worktreePath)
            .Equals(w.Path, StringComparison.OrdinalIgnoreCase));
        if (candidate is not { CanCleanup: true } || (branchName is not null && branchName != candidate.Branch))
            return (false, "已保留工作树。只有本应用创建、已合并、无关联会话且无本地文件改动的工作树可以清理。");
        var (code, _, error) = await RunGitAsync(audit.WorkspacePath, ["worktree", "remove", candidate.Path]);
        if (code != 0) return (false, $"清理失败。{error.Trim()}");
        if (deleteBranch)
        {
            var (branchCode, _, reason) = await RunGitAsync(audit.WorkspacePath, ["branch", "-d", candidate.Branch]);
            if (branchCode != 0) return (true, $"工作树已清理，分支已保留。{reason.Trim()}");
        }
        return (true, $"已清理 {candidate.Branch}");
    }

    public async Task<(int RemovedCount, List<string> Logs)> PruneOrphanWorktreesAsync(
        string workspacePath, IReadOnlyList<Conversation> conversations, bool deleteMergedBranches = true,
        IReadOnlyList<string>? candidates = null)
    {
        var logs = new List<string>();
        var count = 0;
        foreach (var path in (candidates ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (ok, message) = await CleanupWorktreeAsync(workspacePath, path, null, deleteMergedBranches, conversations);
            logs.Add(message);
            if (ok) count++;
        }
        return (count, logs);
    }

    private static double EstimateDirectorySizeMb(string path)
    {
        if (!Directory.Exists(path)) return 0;
        long bytes = 0;
        var visited = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                if (f.Contains("\\.git\\", StringComparison.OrdinalIgnoreCase) || f.Contains("\\node_modules\\", StringComparison.OrdinalIgnoreCase))
                    continue;
                bytes += new FileInfo(f).Length;
                if (++visited > 2000) break;
            }
        }
        catch { }
        return Math.Round(bytes / (1024.0 * 1024.0), 2);
    }

    private static async Task<string> ReadUntrackedPreviewAsync(string repoRoot, string relPath)
    {
        try
        {
            var full = WorkspacePath.ResolveChild(repoRoot, relPath);
            if (!File.Exists(full)) return string.Empty;
            using var reader = File.OpenText(full!);
            var buffer = new char[30001];
            var length = await reader.ReadBlockAsync(buffer);
            var lines = new string(buffer, 0, length).Split('\n').Select(l => $"+{l}");
            return $"--- /dev/null\n+++ b/{relPath}\n{string.Join("\n", lines)}";
        }
        catch
        {
            return string.Empty;
        }
    }

    private static (int Additions, int Deletions) CountDiffStats(string diffText)
    {
        int adds = 0, dels = 0;
        foreach (var line in diffText.Split('\n'))
        {
            if (line.StartsWith('+') && !line.StartsWith("+++")) adds++;
            else if (line.StartsWith('-') && !line.StartsWith("---")) dels++;
        }
        return (adds, dels);
    }

    private static string SanitizeSlug(string input)
    {
        var sb = new StringBuilder();
        foreach (var ch in input.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_')
                sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-')
                sb.Append('-');
        }
        var res = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(res) ? "task" : (res.Length > 24 ? res[..24] : res);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunGitAsync(
        string cwd,
        IEnumerable<string> args,
        IDictionary<string, string>? extraEnv = null)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = cwd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            if (extraEnv is not null)
            {
                foreach (var kv in extraEnv)
                    psi.Environment[kv.Key] = kv.Value;
            }
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc is null) return (-1, "", "无法启动 git");
            using var cts = new CancellationTokenSource(15_000);
            var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
            try { await proc.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { if (!proc.HasExited) proc.Kill(entireProcessTree: true); throw; }
            return (proc.ExitCode, await outTask, await errTask);
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }
}
