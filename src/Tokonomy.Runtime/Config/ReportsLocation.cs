using Tokonomy.Core.Config;

namespace Tokonomy.Runtime.Config;

/// <summary>
/// Resolves the directory where run and unit reports are stored.
/// Precedence: run flag &gt; project config (<c>reports.dir</c>) &gt; global config &gt; default (<c>.tokonomy/reports/</c>).
/// </summary>
public static class ReportsLocation
{
    /// <summary>Default reports directory relative to the repository root.</summary>
    public const string DefaultRelativeDir = ReportsConfig.DefaultDir;

    public static string Resolve(TokonomyConfig config, string? runFlag = null, string? globalConfig = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Resolve(config.RepoRoot, runFlag, config.Policy.Reports.Dir, globalConfig);
    }

    public static string Resolve(string repoRoot, string? runFlag = null, string? projectConfig = null, string? globalConfig = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        var root = Path.GetFullPath(repoRoot);
        var selected = FirstConfigured(runFlag, projectConfig, globalConfig) ?? DefaultRelativeDir;
        var expanded = Environment.ExpandEnvironmentVariables(selected.Trim());
        return Path.IsPathRooted(expanded)
            ? Path.GetFullPath(expanded)
            : Path.GetFullPath(Path.Combine(root, expanded));
    }

    private static string? FirstConfigured(params string?[] candidates) =>
        candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
}
