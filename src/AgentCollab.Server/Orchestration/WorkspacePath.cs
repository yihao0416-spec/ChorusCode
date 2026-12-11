namespace AgentCollab.Server.Orchestration;

internal static class WorkspacePath
{
    internal static string Require(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path))
            throw new InvalidOperationException("工作目录不存在或不是绝对路径，请重新选择。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    internal static bool Contains(string root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static bool Overlaps(string first, string second) =>
        Path.IsPathFullyQualified(first) && Path.IsPathFullyQualified(second) &&
        (Contains(first, second) || Contains(second, first));

    // Reject links in the relative path, including junctions and dangling links.
    internal static string? ResolveChild(string root, string input)
    {
        if (string.IsNullOrWhiteSpace(input) || Path.IsPathRooted(input)) return null;
        var full = Path.GetFullPath(input, root);
        var relative = Path.GetRelativePath(root, full);
        if (Path.IsPathRooted(relative) || relative == "." || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        var current = root;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            if (part.Equals(".git", StringComparison.OrdinalIgnoreCase) || part.Contains(':')) return null;
            current = Path.Combine(current, part);
            try
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return null;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return full;
    }
}
