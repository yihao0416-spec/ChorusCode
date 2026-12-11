using System.Diagnostics;
using AgentCollab.Server.Orchestration;

namespace AgentCollab.Tests;

public class GitCheckpointsAndMergeTests
{
    private static async Task RunGit(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        await proc.WaitForExitAsync();
        Assert.Equal(0, proc.ExitCode);
    }

    private static void DeleteTestRepository(DirectoryInfo temp)
    {
        foreach (var file in temp.EnumerateFiles("*", SearchOption.AllDirectories))
            if (file.IsReadOnly) file.IsReadOnly = false;
        temp.Delete(true);
    }

    [Fact]
    public async Task SubprojectRestorePreservesTheSiblingIndexAndWorkingTree()
    {
        var temp = Directory.CreateTempSubdirectory("chorus-scope-");
        try
        {
            var repo = temp.CreateSubdirectory("repo").FullName;
            var project = Directory.CreateDirectory(Path.Combine(repo, "project")).FullName;
            var source = Path.Combine(project, "code.txt");
            var sibling = Path.Combine(repo, "notes.txt");
            await RunGit(repo, "init");
            await RunGit(repo, "config", "user.email", "test@chorus.local");
            await RunGit(repo, "config", "user.name", "Test");
            await File.WriteAllTextAsync(source, "original");
            await File.WriteAllTextAsync(sibling, "original");
            await RunGit(repo, "add", ".");
            await RunGit(repo, "commit", "-m", "initial");

            var git = new GitWorktreeService(temp.CreateSubdirectory("data").FullName);
            await File.WriteAllTextAsync(source, "staged in project");
            await RunGit(project, "add", ".");
            await File.WriteAllTextAsync(source, "working copy in project");
            var checkpoint = await git.CreateCheckpointSnapshotAsync(project, "scoped");
            Assert.True(checkpoint.Ok, checkpoint.Summary);

            await File.WriteAllTextAsync(source, "later edit");
            await File.WriteAllTextAsync(sibling, "staged after snapshot");
            await RunGit(repo, "add", "notes.txt");
            await File.WriteAllTextAsync(sibling, "working copy after snapshot");
            var restore = await git.RestoreCheckpointAsync(project, checkpoint.GitRef, checkpoint.HeadSha);
            Assert.True(restore.Ok, restore.Error);
            Assert.Equal("working copy in project", await File.ReadAllTextAsync(source));
            Assert.Equal("working copy after snapshot", await File.ReadAllTextAsync(sibling));
            await RunGit(repo, "restore", "--worktree", ".");
            Assert.Equal("staged in project", await File.ReadAllTextAsync(source));
            Assert.Equal("staged after snapshot", await File.ReadAllTextAsync(sibling));
        }
        finally { DeleteTestRepository(temp); }
    }

    [Fact]
    public async Task IsolatedSubprojectRefusesChangesOutsideTheSelectedFolder()
    {
        var temp = Directory.CreateTempSubdirectory("chorus-merge-");
        try
        {
            var repo = temp.CreateSubdirectory("repo").FullName;
            var project = Directory.CreateDirectory(Path.Combine(repo, "app")).FullName;
            await RunGit(repo, "init");
            await RunGit(repo, "config", "user.email", "test@chorus.local");
            await RunGit(repo, "config", "user.name", "Test");
            await File.WriteAllTextAsync(Path.Combine(project, "code.txt"), "initial");
            await RunGit(repo, "add", ".");
            await RunGit(repo, "commit", "-m", "initial");
            var git = new GitWorktreeService(temp.CreateSubdirectory("data").FullName);
            var isolated = await git.CreateWorktreeAsync(project, "feature");
            Assert.True(isolated.Ok, isolated.Error);
            Assert.Equal("app", Path.GetFileName(isolated.WorktreePath));
            var outside = Path.Combine(Directory.GetParent(isolated.WorktreePath)!.FullName, "outside.txt");
            await File.WriteAllTextAsync(outside, "sibling");
            var result = await git.MergeWorktreeToMainAsync(project, isolated.BranchName, isolated.WorktreePath, true);
            Assert.False(result.Ok);
            Assert.True(File.Exists(outside));
            Assert.False(File.Exists(Path.Combine(repo, "outside.txt")));
            File.Delete(outside);
            await File.WriteAllTextAsync(Path.Combine(isolated.WorktreePath, "code.txt"), "merged");
            result = await git.MergeWorktreeToMainAsync(project, isolated.BranchName, isolated.WorktreePath, true);
            Assert.True(result.Ok, result.Message);
            Assert.Equal("merged", await File.ReadAllTextAsync(Path.Combine(project, "code.txt")));
            Assert.False(Directory.Exists(isolated.WorktreePath));
        }
        finally { DeleteTestRepository(temp); }
    }

    [Fact]
    public async Task CheckpointSnapshot_AndRestore_RevertsTrackedAndUntrackedFilesWithoutMovingHead()
    {
        var root = Path.Combine(Path.GetTempPath(), $"chorus-git-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(root, "_data");
        var repoDir = Path.Combine(root, "repo");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(dataDir);

        try
        {
            await RunGit(repoDir, "init");
            await RunGit(repoDir, "config", "user.email", "test@chorus.local");
            await RunGit(repoDir, "config", "user.name", "ChorusTest");

            await File.WriteAllTextAsync(Path.Combine(repoDir, "main.txt"), "v1\n");
            await RunGit(repoDir, "add", ".");
            await RunGit(repoDir, "commit", "-m", "initial");

            // Add an untracked note before checkpoint
            await File.WriteAllTextAsync(Path.Combine(repoDir, "keep-untracked.txt"), "before-cp");

            var svc = new GitWorktreeService(dataDir);
            var (ok, snapSha, headSha, summary) = await svc.CreateCheckpointSnapshotAsync(repoDir, "cp1");
            Assert.True(ok);
            Assert.False(string.IsNullOrEmpty(snapSha));
            Assert.False(string.IsNullOrEmpty(headSha));
            Assert.Contains("1", summary);

            // Mutate tracked file and add a new rogue file after checkpoint
            await File.WriteAllTextAsync(Path.Combine(repoDir, "main.txt"), "v2-broken\n");
            await File.WriteAllTextAsync(Path.Combine(repoDir, "rogue.txt"), "should-be-removed");

            var diff = await svc.GetDiffSummaryAsync(repoDir);
            Assert.True(diff.IsGitRepo);
            Assert.NotNull(diff.Files);
            Assert.Contains(diff.Files!, f => f.Path == "main.txt" && f.Additions >= 1);

            // Restore checkpoint -> main.txt reverts to v1, keep-untracked stays, rogue disappears
            var (rOk, rErr) = await svc.RestoreCheckpointAsync(repoDir, snapSha, headSha);
            Assert.True(rOk, rErr);
            Assert.Equal("v1", (await File.ReadAllTextAsync(Path.Combine(repoDir, "main.txt"))).Trim());
            Assert.True(File.Exists(Path.Combine(repoDir, "keep-untracked.txt")));
            Assert.False(File.Exists(Path.Combine(repoDir, "rogue.txt")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task Worktree_Create_RevertFile_AndMergeToMain()
    {
        var root = Path.Combine(Path.GetTempPath(), $"chorus-wt-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(root, "_data");
        var repoDir = Path.Combine(root, "repo");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(dataDir);

        try
        {
            await RunGit(repoDir, "init");
            await RunGit(repoDir, "config", "user.email", "test@chorus.local");
            await RunGit(repoDir, "config", "user.name", "ChorusTest");
            await File.WriteAllTextAsync(Path.Combine(repoDir, "app.cs"), "class App {}\n");
            await RunGit(repoDir, "add", ".");
            await RunGit(repoDir, "commit", "-m", "init");

            var svc = new GitWorktreeService(dataDir);
            var (wtOk, wtPath, branch, wtErr) = await svc.CreateWorktreeAsync(repoDir, "feat");
            Assert.True(wtOk, wtErr);
            Assert.False(string.IsNullOrEmpty(branch));

            await File.WriteAllTextAsync(Path.Combine(wtPath, "feature.txt"), "new feature");
            await File.WriteAllTextAsync(Path.Combine(wtPath, "temp.txt"), "discard me");
            var (revOk, revErr) = await svc.RevertFileAsync(wtPath, "temp.txt");
            Assert.True(revOk, revErr);
            Assert.False(File.Exists(Path.Combine(wtPath, "temp.txt")));

            var (mOk, mMsg) = await svc.MergeWorktreeToMainAsync(repoDir, branch, wtPath, removeAfter: true, "feat merge");
            Assert.True(mOk, mMsg);
            Assert.True(File.Exists(Path.Combine(repoDir, "feature.txt")));
            Assert.False(Directory.Exists(wtPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }
}
