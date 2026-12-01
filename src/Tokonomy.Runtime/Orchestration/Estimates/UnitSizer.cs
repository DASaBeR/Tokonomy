using Tokonomy.Core.Model;

namespace Tokonomy.Runtime.Orchestration.Estimates;

/// <summary>
/// Deterministic size bucketing (<c>S</c>/<c>M</c>/<c>L</c>) and primary language detection for planned work units.
/// </summary>
public static class UnitSizer
{
    public static UnitSizing Classify(WorkUnit unit, string? repoPrimaryLanguage = null)
    {
        ArgumentNullException.ThrowIfNull(unit);
        var fileCount = unit.ExpectedFiles.Count;
        var baselineFiles = Math.Max(1, fileCount);
        var stepCount = unit.Steps.Count;
        var acceptanceCount = unit.Acceptance.Count + unit.AcceptanceItems.Count;
        var specChars = unit.Spec.Length + (unit.Objective?.Length ?? 0);
        var complexityScore = (fileCount * 2) + stepCount + acceptanceCount + (specChars / 300);

        UnitSizeBucket bucket;
        if (fileCount <= 2 && stepCount <= 4 && specChars <= 600 && complexityScore <= 8)
        {
            bucket = UnitSizeBucket.S;
        }
        else if (fileCount <= 5 && stepCount <= 8 && specChars <= 1500 && complexityScore <= 18)
        {
            bucket = UnitSizeBucket.M;
        }
        else
        {
            bucket = UnitSizeBucket.L;
        }

        var (estimatedLines, estimatedDiffChars) = bucket switch
        {
            UnitSizeBucket.S => (Math.Max(40, baselineFiles * 35), Math.Max(1_600, baselineFiles * 1_400)),
            UnitSizeBucket.M => (Math.Max(110, baselineFiles * 45), Math.Max(4_500, baselineFiles * 1_800)),
            _ => (Math.Max(240, baselineFiles * 60), Math.Max(10_000, baselineFiles * 2_400)),
        };

        var language = DetectLanguage(unit.ExpectedFiles, repoPrimaryLanguage);
        return new UnitSizing(bucket, language, estimatedLines, estimatedDiffChars);
    }

    public static string DetectLanguage(IEnumerable<string> paths, string? fallback = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var ext = Path.GetExtension(path);
            if (!string.IsNullOrEmpty(ext) && RepositoryAnalyzer.LanguageByExtension.TryGetValue(ext, out var lang))
            {
                counts[lang] = counts.GetValueOrDefault(lang) + 1;
            }
        }

        if (counts.Count > 0)
        {
            return counts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .First()
                .Key;
        }

        return string.IsNullOrWhiteSpace(fallback) ? "unknown" : fallback;
    }
}
