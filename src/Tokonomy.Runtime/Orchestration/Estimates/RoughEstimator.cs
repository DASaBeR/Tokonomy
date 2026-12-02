using Tokonomy.Core.Config;
using Tokonomy.Core.Model;
using Tokonomy.Llm.Providers;

namespace Tokonomy.Runtime.Orchestration.Estimates;

/// <summary>
/// Cold-start estimator combining planned unit size buckets, expected call counts per mode, and <see cref="PriceTable"/>.
/// Always produces a range; never invents prices when a model is absent from <c>prices.yaml</c>.
/// </summary>
public static class RoughEstimator
{
    public const string AlgorithmVersion = "est-v1";

    private sealed record TokenBand(
        long LowIn, long LowOut, long LowCached, int LowSeconds,
        long HighIn, long HighOut, long HighCached, int HighSeconds);

    private static readonly Dictionary<UnitSizeBucket, TokenBand> WorkerBands = new()
    {
        [UnitSizeBucket.S] = new(12_000, 2_000, 4_000, 20, 22_000, 4_000, 6_000, 45),
        [UnitSizeBucket.M] = new(22_000, 4_500, 8_000, 35, 40_000, 8_500, 12_000, 75),
        [UnitSizeBucket.L] = new(35_000, 8_000, 12_000, 60, 65_000, 15_000, 20_000, 120),
    };

    public static UnitRoughEstimate EstimateUnit(
        WorkUnit unit,
        UnitSizing sizing,
        ExecutionMode mode,
        Policy policy,
        PriceTable prices,
        ExtraTestsPolicy? extraTestsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(sizing);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(prices);

        var band = WorkerBands[sizing.Bucket];
        var architectModel = policy.Models.Architect;
        var architectEffort = ThinkingEfforts.EffectiveArchitectEffort(policy);
        var workerModel = mode == ExecutionMode.Solo ? architectModel : policy.Models.Worker;
        var workerEffort = mode == ExecutionMode.Solo ? architectEffort : ThinkingEfforts.EffectiveWorkerEffort(policy);
        var maxRetries = Math.Max(0, policy.Escalation.MaxRetriesPerUnit);
        var hasGates = policy.Gates.Count > 0 || policy.Acceptance.Enabled;
        var (gateLowSec, gateHighSec) = hasGates ? (5, 15) : (0, 0);

        var unpriced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assumptions = new List<string>();

        decimal CostOrFlag(string model, long input, long output, long cached)
        {
            if (string.IsNullOrWhiteSpace(model))
            {
                unpriced.Add("<unset>");
                return 0m;
            }

            if (prices.Cost(model, input, output, cached) is { } usd)
            {
                return usd;
            }

            unpriced.Add(model);
            return 0m;
        }

        decimal lowUsd = 0m;
        decimal highUsd = 0m;
        int lowSec = 0;
        int highSec = 0;

        switch (mode)
        {
            case ExecutionMode.Solo:
            {
                var highRetries = Math.Min(maxRetries, sizing.Bucket == UnitSizeBucket.L || unit.HasRiskTags ? 2 : 1);
                var highAttempts = 1 + highRetries;

                lowUsd += CostOrFlag(architectModel, band.LowIn, band.LowOut, band.LowCached);
                highUsd += highAttempts * CostOrFlag(architectModel, band.HighIn, band.HighOut, band.HighCached);

                lowSec += band.LowSeconds + gateLowSec;
                highSec += highAttempts * (band.HighSeconds + gateHighSec);
                assumptions.Add($"{unit.Id} ({sizing.Bucket}): 1–{highAttempts} strong build attempt(s) on {DisplayModel(architectModel, architectEffort)}, no review");
                break;
            }

            case ExecutionMode.Review:
            {
                var highRetries = Math.Min(maxRetries, sizing.Bucket == UnitSizeBucket.L || unit.HasRiskTags ? 2 : 1);
                var highAttempts = 1 + highRetries;

                lowUsd += CostOrFlag(workerModel, band.LowIn, band.LowOut, band.LowCached);
                highUsd += highAttempts * CostOrFlag(workerModel, band.HighIn, band.HighOut, band.HighCached);
                lowSec += band.LowSeconds + gateLowSec;
                highSec += highAttempts * (band.HighSeconds + gateHighSec);

                var (revLowUsd, revHighUsd, revLowSec, revHighSec, chunks) = EstimateReviewCalls(sizing, policy, architectModel, prices, unpriced);
                lowUsd += revLowUsd;
                highUsd += revHighUsd;
                lowSec += revLowSec;
                highSec += revHighSec;
                assumptions.Add($"{unit.Id} ({sizing.Bucket}): 1–{highAttempts} cheap attempt(s) on {DisplayModel(workerModel, workerEffort)} + {chunks}-chunk strong comments review on {DisplayModel(architectModel, architectEffort)}");
                break;
            }

            case ExecutionMode.Supervise:
            {
                // Low: 1 cheap attempt passes gates + 1 strong review (+ optional extra tests).
                // High: 2 cheap failures trigger strong takeover + extra review round (+ optional extra tests).
                const int highCheapAttempts = 2;
                var extraTestsPolicy = ResolveExtraTests(policy, extraTestsOverride);
                var runsExtraTests = extraTestsPolicy == ExtraTestsPolicy.EveryUnit
                    || (extraTestsPolicy == ExtraTestsPolicy.RiskyUnits && unit.HasRiskTags);

                lowUsd += CostOrFlag(workerModel, band.LowIn, band.LowOut, band.LowCached);
                highUsd += highCheapAttempts * CostOrFlag(workerModel, band.HighIn, band.HighOut, band.HighCached);
                lowSec += band.LowSeconds + gateLowSec;
                highSec += highCheapAttempts * (band.HighSeconds + gateHighSec);

                var (revLowUsd, revHighUsd, revLowSec, revHighSec, chunks) = EstimateReviewCalls(sizing, policy, architectModel, prices, unpriced);
                lowUsd += revLowUsd;
                highUsd += 2 * revHighUsd; // initial/rejection review + post-takeover review worst case
                lowSec += revLowSec;
                highSec += 2 * revHighSec;

                if (runsExtraTests)
                {
                    lowUsd += CostOrFlag(architectModel, 12_000, 1_800, 2_000);
                    highUsd += CostOrFlag(architectModel, 15_000, 2_400, 2_000);
                    lowSec += 15 + gateLowSec;
                    highSec += 25 + gateHighSec;
                }

                // High case includes strong takeover.
                highUsd += CostOrFlag(architectModel, 25_000, 4_500, 4_000);
                highSec += 40 + gateHighSec;

                var extraNote = runsExtraTests ? " + extra tests" : "";
                assumptions.Add($"{unit.Id} ({sizing.Bucket}): low=1 cheap ({DisplayModel(workerModel, workerEffort)}) + {chunks}-chunk review ({DisplayModel(architectModel, architectEffort)}){extraNote}; high={highCheapAttempts} cheap + review + strong takeover{extraNote}");
                break;
            }
        }

        if (unpriced.Count > 0)
        {
            assumptions.Add($"Missing prices.yaml entries for: {string.Join(", ", unpriced.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}");
        }

        return new UnitRoughEstimate(
            unit.Id,
            sizing,
            lowUsd,
            Math.Max(lowUsd, highUsd),
            TimeSpan.FromSeconds(lowSec),
            TimeSpan.FromSeconds(Math.Max(lowSec, highSec)),
            unpriced.Count > 0,
            unpriced.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            assumptions);
    }

    public static (decimal LowUsd, decimal HighUsd, TimeSpan LowDuration, TimeSpan HighDuration, IReadOnlyList<string> UnpricedModels) EstimateFinalReview(
        IReadOnlyList<UnitSizing> unitSizings,
        Policy policy,
        PriceTable prices)
    {
        if (!policy.Escalation.FinalReview || unitSizings.Count == 0)
        {
            return (0m, 0m, TimeSpan.Zero, TimeSpan.Zero, []);
        }

        var totalDiffChars = unitSizings.Sum(s => s.EstimatedDiffChars);
        var combined = new UnitSizing(UnitSizeBucket.M, "mixed", unitSizings.Sum(s => s.EstimatedLines), totalDiffChars);
        var unpriced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var (lowUsd, highUsd, lowSec, highSec, _) = EstimateReviewCalls(combined, policy, policy.Models.Architect, prices, unpriced);
        return (lowUsd, highUsd, TimeSpan.FromSeconds(lowSec), TimeSpan.FromSeconds(highSec),
            unpriced.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList());
    }

    internal static ExtraTestsPolicy ResolveExtraTests(Policy policy, ExtraTestsPolicy? overridePolicy)
    {
        if (overridePolicy is { } ov)
        {
            return ov;
        }

        return ExtraTestsPolicies.TryParse(policy.ExtraTests, out var parsed)
            ? parsed
            : ExtraTestsPolicy.RiskyUnits;
    }

    private static (decimal LowUsd, decimal HighUsd, int LowSec, int HighSec, int Chunks) EstimateReviewCalls(
        UnitSizing sizing,
        Policy policy,
        string architectModel,
        PriceTable prices,
        HashSet<string> unpriced)
    {
        var maxChunkChars = Math.Max(1_000, policy.Review.MaxChunkChars);
        var maxChunks = Math.Max(1, policy.Review.MaxChunksPerReview);
        var chunks = Math.Clamp((sizing.EstimatedDiffChars + maxChunkChars - 1) / maxChunkChars, 1, maxChunks);

        decimal Cost(long input, long output, long cached)
        {
            if (string.IsNullOrWhiteSpace(architectModel))
            {
                unpriced.Add("<unset>");
                return 0m;
            }

            if (prices.Cost(architectModel, input, output, cached) is { } usd)
            {
                return usd;
            }

            unpriced.Add(architectModel);
            return 0m;
        }

        var diffTokensPerChunk = Math.Min(sizing.EstimatedDiffChars, maxChunkChars) / 4;
        var chunkLowIn = 10_000 + diffTokensPerChunk;
        var chunkHighIn = 13_000 + diffTokensPerChunk;

        var lowUsd = chunks * Cost(chunkLowIn, 800, 2_000);
        var highUsd = chunks * Cost(chunkHighIn, 1_200, 2_000);
        var lowSec = chunks * 12;
        var highSec = chunks * 22;

        if (chunks > 1)
        {
            lowUsd += Cost(4_000, 500, 0);
            highUsd += Cost(6_000, 800, 0);
            lowSec += 8;
            highSec += 15;
        }

        return (lowUsd, highUsd, lowSec, highSec, chunks);
    }

    private static string DisplayModel(string model, string? effort) => ThinkingEfforts.FormatModel(model, effort);
}
