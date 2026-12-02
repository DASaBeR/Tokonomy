using Tokonomy.Core.Config;
using Tokonomy.Core.Model;
using Tokonomy.Runtime.Ledger;

namespace Tokonomy.Runtime.Orchestration.Estimates;

public sealed record HistoryUnitStats(
    int ValidSampleCount,
    int ProjectSampleCount,
    int CrossRepoSampleCount,
    int ExcludedAnomalyCount,
    int TotalMatchingSamples,
    decimal RetryRate,
    decimal TakeoverRate,
    decimal LowUsd,
    decimal HighUsd,
    TimeSpan? LowDuration,
    TimeSpan? HighDuration)
{
    public static readonly HistoryUnitStats Empty = new(0, 0, 0, 0, 0, 0m, 0m, 0m, 0m, null, null);
}

/// <summary>
/// Queries historical ledger units matching mode, models, size bucket, language, and extra-tests policy.
/// Prefers the current repository when it has enough samples; excludes failed/incomplete/anomalous (1.5 × IQR)
/// executions from averages while keeping them for retry and takeover rate statistics.
/// </summary>
public static class HistoryEstimator
{
    public const int MinProjectOnlySamples = 5;

    public static HistoryUnitStats Evaluate(
        ExecutionMode mode,
        UnitSizing sizing,
        Policy policy,
        string repoRoot,
        ILedger? ledger,
        ExtraTestsPolicy? extraTestsOverride = null)
    {
        if (ledger is null)
        {
            return HistoryUnitStats.Empty;
        }

        var modeWire = mode.ToWire();
        var sizeWire = sizing.Bucket.ToWire();
        var raw = ledger.ListHistoricalUnitSamples(modeWire, sizeWire, sizing.Language == "unknown" ? null : sizing.Language);
        if (raw.Count == 0)
        {
            return HistoryUnitStats.Empty;
        }

        var architectModel = policy.Models.Architect;
        var architectEffort = ThinkingEfforts.EffectiveArchitectEffort(policy);
        var workerModel = mode == ExecutionMode.Solo ? architectModel : policy.Models.Worker;
        var workerEffort = mode == ExecutionMode.Solo ? architectEffort : ThinkingEfforts.EffectiveWorkerEffort(policy);
        var extraTestsWire = mode == ExecutionMode.Supervise
            ? RoughEstimator.ResolveExtraTests(policy, extraTestsOverride).ToWire()
            : null;

        var normalizedRepo = NormalizeRepo(repoRoot);
        var matching = raw.Where(s => MatchesSimilarity(s, mode, architectModel, architectEffort, workerModel, workerEffort, sizing.Language, extraTestsWire)).ToList();
        if (matching.Count == 0)
        {
            return HistoryUnitStats.Empty;
        }

        var projectAll = matching.Where(s => NormalizeRepo(s.Repo) == normalizedRepo).ToList();
        var otherAll = matching.Where(s => NormalizeRepo(s.Repo) != normalizedRepo).ToList();

        var projectValid = projectAll.Where(IsValidForAverage).ToList();
        var otherValid = otherAll.Where(IsValidForAverage).ToList();

        List<HistoricalUnitSample> statsPool;
        List<HistoricalUnitSample> validPool;
        int projectCount;
        int crossRepoCount;

        if (projectValid.Count >= MinProjectOnlySamples)
        {
            statsPool = projectAll;
            validPool = projectValid;
            projectCount = projectValid.Count;
            crossRepoCount = 0;
        }
        else
        {
            statsPool = matching;
            validPool = [.. projectValid, .. otherValid];
            projectCount = projectValid.Count;
            crossRepoCount = otherValid.Count;
        }

        var totalMatching = statsPool.Count;
        var retryCount = statsPool.Count(s => s.Attempts > 1 || !string.Equals(s.UnitStatus, UnitOutcome.Accepted, StringComparison.OrdinalIgnoreCase));
        var takeoverCount = statsPool.Count(s => s.Takeovers > 0);
        var retryRate = totalMatching > 0 ? (decimal)retryCount / totalMatching : 0m;
        var takeoverRate = totalMatching > 0 ? (decimal)takeoverCount / totalMatching : 0m;

        if (validPool.Count == 0)
        {
            return new HistoryUnitStats(0, projectCount, crossRepoCount, 0, totalMatching, retryRate, takeoverRate, 0m, 0m, null, null);
        }

        // Tukey 1.5 × IQR anomaly exclusion on unit cost when >= 4 samples are available.
        var (filtered, excludedAnomalies) = ExcludeAnomalies(validPool);
        if (filtered.Count == 0)
        {
            return new HistoryUnitStats(0, projectCount, crossRepoCount, excludedAnomalies, totalMatching, retryRate, takeoverRate, 0m, 0m, null, null);
        }

        var costs = filtered.Select(s => s.Usd).OrderBy(x => x).ToList();
        var lowUsd = Quantile(costs, 0.25m);
        var highUsd = Quantile(costs, mode == ExecutionMode.Supervise ? 0.90m : 0.75m);
        if (mode == ExecutionMode.Supervise && highUsd <= lowUsd && lowUsd > 0m)
        {
            highUsd = lowUsd * 1.15m;
        }

        var durations = filtered.Where(s => s.DurationMs > 0).Select(s => (decimal)s.DurationMs).OrderBy(x => x).ToList();
        TimeSpan? lowDur = null;
        TimeSpan? highDur = null;
        if (durations.Count > 0)
        {
            lowDur = TimeSpan.FromMilliseconds((double)Quantile(durations, 0.25m));
            highDur = TimeSpan.FromMilliseconds((double)Quantile(durations, mode == ExecutionMode.Supervise ? 0.90m : 0.75m));
        }

        return new HistoryUnitStats(
            filtered.Count,
            projectCount,
            crossRepoCount,
            excludedAnomalies,
            totalMatching,
            retryRate,
            takeoverRate,
            lowUsd,
            Math.Max(lowUsd, highUsd),
            lowDur,
            highDur);
    }

    internal static (List<HistoricalUnitSample> Kept, int ExcludedCount) ExcludeAnomalies(List<HistoricalUnitSample> samples)
    {
        if (samples.Count < 4)
        {
            return (samples, 0);
        }

        var sorted = samples.Select(s => s.Usd).OrderBy(x => x).ToList();
        var q1 = Quantile(sorted, 0.25m);
        var q3 = Quantile(sorted, 0.75m);
        var iqr = q3 - q1;
        var lower = q1 - (1.5m * iqr);
        var upper = q3 + (1.5m * iqr);

        var kept = samples.Where(s => s.Usd >= lower && s.Usd <= upper).ToList();
        return (kept, samples.Count - kept.Count);
    }

    internal static decimal Quantile(IReadOnlyList<decimal> sortedAscending, decimal q)
    {
        if (sortedAscending.Count == 0)
        {
            return 0m;
        }

        if (sortedAscending.Count == 1)
        {
            return sortedAscending[0];
        }

        var pos = q * (sortedAscending.Count - 1);
        var lowerIndex = (int)Math.Floor(pos);
        var upperIndex = (int)Math.Ceiling(pos);
        if (lowerIndex == upperIndex)
        {
            return sortedAscending[lowerIndex];
        }

        var fraction = pos - lowerIndex;
        return sortedAscending[lowerIndex] + (fraction * (sortedAscending[upperIndex] - sortedAscending[lowerIndex]));
    }

    private static bool MatchesSimilarity(
        HistoricalUnitSample s,
        ExecutionMode mode,
        string architectModel,
        string? architectEffort,
        string workerModel,
        string? workerEffort,
        string language,
        string? extraTestsWire)
    {
        if (!string.IsNullOrWhiteSpace(architectModel) && !string.IsNullOrWhiteSpace(s.ArchitectModel)
            && !string.Equals(s.ArchitectModel, architectModel, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!EffortMatches(s.ArchitectEffort, architectEffort))
        {
            return false;
        }

        if (mode != ExecutionMode.Solo && !string.IsNullOrWhiteSpace(workerModel) && !string.IsNullOrWhiteSpace(s.WorkerModel)
            && !string.Equals(s.WorkerModel, workerModel, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (mode != ExecutionMode.Solo && !EffortMatches(s.WorkerEffort, workerEffort))
        {
            return false;
        }

        if (!string.Equals(language, "unknown", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(s.Language)
            && !string.Equals(s.Language, "unknown", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(s.Language, language, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (mode == ExecutionMode.Supervise && extraTestsWire is not null && !string.IsNullOrWhiteSpace(s.ExtraTests)
            && !string.Equals(s.ExtraTests, extraTestsWire, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool EffortMatches(string? sampleEffort, string? targetEffort)
    {
        static string? Norm(string? e) => string.IsNullOrWhiteSpace(e) ? null : e.Trim().ToLowerInvariant();
        return string.Equals(Norm(sampleEffort), Norm(targetEffort), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidForAverage(HistoricalUnitSample s) =>
        !s.HasUnknownCost
        && string.Equals(s.UnitStatus, UnitOutcome.Accepted, StringComparison.OrdinalIgnoreCase)
        && (string.Equals(s.RunStatus, nameof(RunStatus.Pass), StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.RunStatus, nameof(RunStatus.PassWithBlocked), StringComparison.OrdinalIgnoreCase));

    private static string NormalizeRepo(string repo)
    {
        if (string.IsNullOrWhiteSpace(repo))
        {
            return "";
        }

        var normalized = Path.GetFullPath(repo).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return OperatingSystem.IsWindows() ? normalized.ToLowerInvariant() : normalized;
    }
}
