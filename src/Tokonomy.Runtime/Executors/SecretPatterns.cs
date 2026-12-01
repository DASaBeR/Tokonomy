using System.Text.RegularExpressions;
using Tokonomy.Runtime.Git;

namespace Tokonomy.Runtime.Executors;

/// <summary>
/// Built-in secret file patterns that are always read/write denied for workers in the live workspace (T22),
/// even when not git-ignored, unless explicitly listed in <c>isolation.worker_read_allow</c>.
/// </summary>
public static class SecretPatterns
{
    public static bool IsSecretFileName(string relativePath, bool isIgnored)
    {
        var norm = relativePath.Replace('\\', '/').TrimEnd('/');
        var name = Path.GetFileName(norm);
        if (name.Length == 0)
        {
            return false;
        }

        if (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (name.Equals("secrets.json", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".npmrc", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".pypirc", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var ext = Path.GetExtension(name);
        if (ext.Equals(".pem", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pfx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".key", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (isIgnored
            && name.StartsWith("appsettings.", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>Scans <paramref name="repoRoot"/> for non-ignored built-in secret files (skipping <c>.git</c> and <c>.tokonomy</c>).</summary>
    public static IReadOnlyList<string> FindMatchingSecretFiles(string repoRoot, IReadOnlySet<string> ignored)
    {
        var found = new List<string>();
        var fullRoot = Path.GetFullPath(repoRoot);
        if (!Directory.Exists(fullRoot))
        {
            return found;
        }

        var stack = new Stack<string>();
        stack.Push(fullRoot);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(dir).EnumerateFileSystemInfos();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (WorktreeGuard.IsLink(entry.FullName))
                {
                    continue;
                }

                var rel = Path.GetRelativePath(fullRoot, entry.FullName).Replace('\\', '/');
                if (rel.Equals(".git", StringComparison.OrdinalIgnoreCase)
                    || rel.Equals(".tokonomy", StringComparison.OrdinalIgnoreCase)
                    || rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)
                    || rel.StartsWith(".tokonomy/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (entry is DirectoryInfo)
                {
                    // Do not descend into huge git-ignored directories that are already denied as a directory rule.
                    if (!ignored.Contains(rel + "/") && !ignored.Contains(rel))
                    {
                        stack.Push(entry.FullName);
                    }

                    continue;
                }

                var isIgnored = ignored.Contains(rel) || ignored.Any(ig => ig.EndsWith('/') && rel.StartsWith(ig, StringComparison.OrdinalIgnoreCase));
                if (IsSecretFileName(rel, isIgnored))
                {
                    found.Add(rel);
                }
            }
        }

        return found;
    }

    public static bool IsAllowed(string relativePath, IReadOnlyList<string> allowPatterns)
    {
        if (allowPatterns.Count == 0)
        {
            return false;
        }

        var norm = relativePath.Replace('\\', '/').TrimEnd('/');
        if (norm.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || norm.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)
            || norm.Equals(".tokonomy", StringComparison.OrdinalIgnoreCase)
            || norm.StartsWith(".tokonomy/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var raw in allowPatterns)
        {
            var pattern = raw.Replace('\\', '/').Trim();
            if (pattern.Length == 0)
            {
                continue;
            }

            if (pattern.EndsWith('/'))
            {
                if (norm.Equals(pattern.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
                    || norm.StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                continue;
            }

            if (GlobToRegex(pattern).IsMatch(norm))
            {
                return true;
            }
        }

        return false;
    }

    private static Regex GlobToRegex(string pattern)
    {
        var escaped = Regex.Escape(pattern)
            .Replace(@"\*\*/", "(?:.+/)?")
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*")
            .Replace(@"\?", "[^/]");
        return new Regex($"^{escaped}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
