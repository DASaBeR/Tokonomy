using System.Text.Json;

namespace Tokonomy.Runtime.Executors;

public sealed record ClaudeSettingsFile(string Json, IReadOnlyList<string> DeniedPatterns);

/// <summary>
/// Builds a per-attempt <c>--settings</c> JSON file for Claude Code enforcing <c>permissions.deny</c>
/// rules (<c>Read(...)</c>, <c>Edit(...)</c>, <c>Write(...)</c>) for <c>.git</c>, <c>.tokonomy</c>,
/// git-ignored/secret files, and user credential directories (T22).
/// </summary>
public static class ClaudeSettings
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static ClaudeSettingsFile Build(
        string workdir,
        IEnumerable<PathRestriction>? restrictions = null,
        string? homeDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workdir);
        var root = Path.GetFullPath(workdir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var deny = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRule(string tool, string target)
        {
            var rule = $"{tool}({target})";
            if (seen.Add(rule))
            {
                deny.Add(rule);
            }
        }

        void AddPathRules(string relOrAbs, bool denyRead, bool isDir)
        {
            var clean = relOrAbs.Replace('\\', '/').TrimEnd('/');
            var pattern = isDir ? $"{clean}/**" : clean;
            AddRule("Edit", pattern);
            AddRule("Write", pattern);
            if (denyRead)
            {
                AddRule("Read", pattern);
            }
        }

        // Always protect .git and .tokonomy (both relative and absolute forms).
        AddPathRules(".git", denyRead: true, isDir: true);
        AddPathRules(".tokonomy", denyRead: true, isDir: true);
        AddPathRules(Path.Combine(root, ".git"), denyRead: true, isDir: true);
        AddPathRules(Path.Combine(root, ".tokonomy"), denyRead: true, isDir: true);

        // Built-in secret globs as defense in depth.
        foreach (var glob in new[] { "**/.env", "**/.env.*", "**/*.pem", "**/*.pfx", "**/*.key", "**/secrets.json", "**/.npmrc", "**/.pypirc" })
        {
            AddRule("Read", glob);
            AddRule("Edit", glob);
            AddRule("Write", glob);
        }

        var collapsed = AgySettings.CollapseRestrictions(restrictions ?? [], int.MaxValue);
        foreach (var r in collapsed.Items)
        {
            var isDir = r.RelativePath.EndsWith('/');
            var rel = r.RelativePath.TrimEnd('/').Replace('\\', '/');
            AddPathRules(rel, r.DenyRead, isDir);

            var abs = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)).Replace('\\', '/');
            AddPathRules(abs, r.DenyRead, isDir);
        }

        var home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            foreach (var name in AgySettings.CredentialDirectories)
            {
                var full = Path.Combine(home, name).Replace('\\', '/');
                var isCredentialFile = name is ".claude.json" or ".git-credentials" or ".gitconfig" or ".npmrc" or ".pypirc" or ".netrc";
                AddPathRules(full, denyRead: true, isDir: !isCredentialFile);
            }
        }

        var json = JsonSerializer.Serialize(new { permissions = new { deny } }, Indented);
        return new ClaudeSettingsFile(json, deny);
    }
}
