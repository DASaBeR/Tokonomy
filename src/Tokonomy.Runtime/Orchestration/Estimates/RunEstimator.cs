using Tokonomy.Core.Config;
using Tokonomy.Core.Model;
using Tokonomy.Llm.Providers;
using Tokonomy.Runtime.Ledger;

namespace Tokonomy.Runtime.Orchestration.Estimates;

/// <summary>
/// Produces rough, blended, or history-based execution estimates for all three modes and picks a rule-based recommendation.
/// </summary>
public static class RunEstimator
{
    public static RunEstimate Estimate(
        Contract contract,
        Policy policy,
        PriceTable prices,
        ILedger? ledger,
        string repoRoot,
        decimal alreadySpentUsd = 0m,
        ExtraTestsPolicy? extraTestsOverride = null,
        string? repoPrimaryLanguage = null)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(prices);

        var sizings = contract.Units.Select(u => UnitSizer.Classify(u, repoPrimaryLanguage)).ToList();
        var totalLines = sizings.Sum(s => s.EstimatedLines);
        var riskyUnits = contract.Units
            .Where(u => u.HasRiskTags || u.Risk == UnitRisk.High)
            .Select(u => new RiskyUnitInfo(u.Id, u.RiskTags.Count > 0 ? u.RiskTags : ["high_risk"]))
            .ToList();

        var budgetCap = EffectiveBudgetCap(policy.Budget, alreadySpentUsd);
        var modeMap = new Dictionary<ExecutionMode, ModeEstimate>();

        foreach (var mode in new[] { ExecutionMode.Solo, ExecutionMode.Review, ExecutionMode.Supervise })
        {
            modeMap[mode] = EstimateMode(contract, sizings, mode, policy, prices, ledger, repoRoot, budgetCap, extraTestsOverride);
        }

        var (recommended, reason) = Recommend(contract, sizings, modeMap);
        var archDisplay = ThinkingEfforts.FormatModel(policy.Models.Architect, ThinkingEfforts.EffectiveArchitectEffort(policy));
        var workerDisplay = ThinkingEfforts.FormatModel(policy.Models.Worker, ThinkingEfforts.EffectiveWorkerEffort(policy));
        return new RunEstimate(
            contract.Units.Count,
            totalLines,
            riskyUnits,
            modeMap,
            recommended,
            reason,
            RoughEstimator.AlgorithmVersion,
            budgetCap,
            archDisplay,
            workerDisplay);
    }

    private static ModeEstimate EstimateMode(
        Contract contract,
        List<UnitSizing> sizings,
        ExecutionMode mode,
        Policy policy,
        PriceTable prices,
        ILedger? ledger,
        string repoRoot,
        decimal? budgetCap,
        ExtraTestsPolicy? extraTestsOverride)
    {
        var unitEstimates = new List<UnitEstimate>(contract.Units.Count);
        var assumptions = new List<string>();
        var unpriced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < contract.Units.Count; i++)
        {
            var unit = contract.Units[i];
            var sizing = sizings[i];
            var rough = RoughEstimator.EstimateUnit(unit, sizing, mode, policy, prices, extraTestsOverride);
            var hist = HistoryEstimator.Evaluate(mode, sizing, policy, repoRoot, ledger, extraTestsOverride);
            var blended = Blender.Blend(rough, hist, mode);
            unitEstimates.Add(blended);
            foreach (var m in blended.UnpricedModels)
            {
                unpriced.Add(m);
            }

            assumptions.AddRange(blended.Assumptions);
        }

        var lowUsd = unitEstimates.Sum(u => u.LowUsd);
        var highUsd = unitEstimates.Sum(u => u.HighUsd);
        var lowDur = TimeSpan.FromTicks(unitEstimates.Sum(u => u.LowDuration.Ticks));
        var highDur = TimeSpan.FromTicks(unitEstimates.Sum(u => u.HighDuration.Ticks));

        if (policy.Escalation.FinalReview && sizings.Count > 0)
        {
            var finalRev = RoughEstimator.EstimateFinalReview(sizings, policy, prices);
            lowUsd += finalRev.LowUsd;
            highUsd += finalRev.HighUsd;
            lowDur += finalRev.LowDuration;
            highDur += finalRev.HighDuration;
            foreach (var m in finalRev.UnpricedModels)
            {
                unpriced.Add(m);
            }

            assumptions.Add("Includes advisory final_review over combined diff.");
        }

        var budgetCapped = false;
        if (mode == ExecutionMode.Supervise && budgetCap is { } cap && highUsd > cap)
        {
            highUsd = Math.Max(lowUsd, cap);
            budgetCapped = true;
            assumptions.Add($"High range capped by remaining run budget (${cap:0.00}).");
        }

        var method = AggregateMethod(unitEstimates);
        var sampleCount = unitEstimates.Count == 0 ? 0 : unitEstimates.Min(u => u.SampleCount);
        var projectSampleCount = unitEstimates.Count == 0 ? 0 : unitEstimates.Min(u => u.ProjectSampleCount);
        var excludedAnomalies = unitEstimates.Sum(u => u.ExcludedAnomalyCount);

        var summary = mode switch
        {
            ExecutionMode.Solo => "strong model builds every unit (already planned, unlike direct)",
            ExecutionMode.Review => "cheap model builds, strong model comments per unit",
            ExecutionMode.Supervise => "cheap model builds, strong model checks and takes over on failure",
            _ => "",
        };

        return new ModeEstimate(
            mode,
            lowUsd,
            Math.Max(lowUsd, highUsd),
            lowDur,
            highDur >= lowDur ? highDur : lowDur,
            method,
            sampleCount,
            projectSampleCount,
            excludedAnomalies,
            unpriced.Count > 0,
            unpriced.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            budgetCapped,
            RoughEstimator.AlgorithmVersion,
            unitEstimates,
            assumptions.Distinct(StringComparer.Ordinal).ToList(),
            summary);
    }

    private static EstimateMethod AggregateMethod(List<UnitEstimate> units)
    {
        if (units.Count == 0)
        {
            return EstimateMethod.Rough;
        }

        if (units.All(u => u.Method == EstimateMethod.History))
        {
            return EstimateMethod.History;
        }

        if (units.All(u => u.Method == EstimateMethod.Rough))
        {
            return EstimateMethod.Rough;
        }

        return EstimateMethod.Blended;
    }

    private static (ExecutionMode Recommended, string Reason) Recommend(
        Contract contract,
        List<UnitSizing> sizings,
        Dictionary<ExecutionMode, ModeEstimate> modes)
    {
        if (contract.Units.Count == 0)
        {
            return (ExecutionMode.Review, "economical default");
        }

        var riskyIndices = contract.Units
            .Select((u, idx) => (u, idx))
            .Where(x => x.u.HasRiskTags || x.u.Risk == UnitRisk.High)
            .ToList();
        var riskyCount = riskyIndices.Count;
        var largeRiskyCount = riskyIndices.Count(x => sizings[x.idx].Bucket == UnitSizeBucket.L);

        var reviewHistory = modes[ExecutionMode.Review].Units;
        var highRetryHistory = reviewHistory.Any(u => u.TotalMatchingSamples >= 5 && u.HistoricalRetryRate > 0.35m);

        if (riskyCount >= 2 || (largeRiskyCount >= 1 && contract.Units.Count >= 2) || highRetryHistory)
        {
            var why = highRetryHistory
                ? "elevated historical retry rate on similar units"
                : riskyCount >= 2
                    ? $"{riskyCount} risky units"
                    : "large risky unit(s)";
            return (ExecutionMode.Supervise, why);
        }

        if (contract.Units.Count == 1 && riskyCount == 0 && sizings[0].Bucket == UnitSizeBucket.S)
        {
            return (ExecutionMode.Solo, "single small non-risky unit (still plans, unlike direct)");
        }

        var sizeNote = sizings.All(s => s.Bucket == UnitSizeBucket.S)
            ? "small units"
            : sizings.Any(s => s.Bucket == UnitSizeBucket.L)
                ? "mixed unit sizes"
                : "small/medium units";
        var riskNote = riskyCount == 1 ? ", 1 risky unit" : ", no risky units";
        return (ExecutionMode.Review, sizeNote + riskNote);
    }

    private static decimal? EffectiveBudgetCap(BudgetConfig budget, decimal alreadySpentUsd)
    {
        var taskRemaining = budget.MaxUsdPerTask > 0m
            ? Math.Max(0m, budget.MaxUsdPerTask - alreadySpentUsd)
            : (decimal?)null;
        var runCap = budget.MaxUsdPerRun is { } r && r > 0m ? r : (decimal?)null;
        return (taskRemaining, runCap) switch
        {
            (not null, not null) => Math.Min(taskRemaining.Value, runCap.Value),
            (not null, null) => taskRemaining,
            (null, not null) => runCap,
            _ => null,
        };
    }
}
