using Tokonomy.Core.Model;

namespace Tokonomy.Runtime.Orchestration.Estimates;

/// <summary>
/// Blends <see cref="RoughEstimator"/> and <see cref="HistoryEstimator"/> outputs by sample count:
/// 0–4 samples: <c>rough</c>; 5–19 samples: linear blend <c>w = n / 20</c>; 20+ samples: <c>history</c> (with rough fallback).
/// </summary>
public static class Blender
{
    public const int MinBlendedSamples = 5;
    public const int FullHistorySamples = 20;

    public static UnitEstimate Blend(UnitRoughEstimate rough, HistoryUnitStats history, ExecutionMode mode)
    {
        ArgumentNullException.ThrowIfNull(rough);
        ArgumentNullException.ThrowIfNull(history);

        var n = history.ValidSampleCount;
        var assumptions = rough.Assumptions.ToList();

        EstimateMethod method;
        decimal lowUsd;
        decimal highUsd;
        TimeSpan lowDur;
        TimeSpan highDur;

        if (n < MinBlendedSamples)
        {
            method = EstimateMethod.Rough;
            lowUsd = rough.LowUsd;
            highUsd = rough.HighUsd;
            lowDur = rough.LowDuration;
            highDur = rough.HighDuration;
        }
        else if (n < FullHistorySamples)
        {
            method = EstimateMethod.Blended;
            var w = n / (decimal)FullHistorySamples;
            lowUsd = ((1m - w) * rough.LowUsd) + (w * history.LowUsd);
            highUsd = ((1m - w) * rough.HighUsd) + (w * history.HighUsd);

            if (history.LowDuration is { } hLow && history.HighDuration is { } hHigh)
            {
                lowDur = TimeSpan.FromMilliseconds(((1.0 - (double)w) * rough.LowDuration.TotalMilliseconds) + ((double)w * hLow.TotalMilliseconds));
                highDur = TimeSpan.FromMilliseconds(((1.0 - (double)w) * rough.HighDuration.TotalMilliseconds) + ((double)w * hHigh.TotalMilliseconds));
            }
            else
            {
                lowDur = rough.LowDuration;
                highDur = rough.HighDuration;
            }

            assumptions.Add($"Blended with {n} similar unit(s) (history weight {w:P0}; project={history.ProjectSampleCount}, cross-repo={history.CrossRepoSampleCount}, excluded anomalies={history.ExcludedAnomalyCount})");
        }
        else
        {
            method = EstimateMethod.History;
            lowUsd = history.LowUsd;
            highUsd = history.HighUsd;
            if (mode == ExecutionMode.Supervise && highUsd <= lowUsd && rough.HighUsd > rough.LowUsd)
            {
                highUsd = Math.Max(highUsd, lowUsd * 1.15m);
            }

            lowDur = history.LowDuration ?? rough.LowDuration;
            highDur = history.HighDuration ?? rough.HighDuration;
            assumptions.Add($"History-based from {n} similar unit(s) (project={history.ProjectSampleCount}, cross-repo={history.CrossRepoSampleCount}, excluded anomalies={history.ExcludedAnomalyCount})");
        }

        if (history.TotalMatchingSamples > 0)
        {
            assumptions.Add($"Historical retry/non-accept rate: {history.RetryRate:P0} across {history.TotalMatchingSamples} matching unit(s); takeover rate: {history.TakeoverRate:P0}");
        }

        return new UnitEstimate(
            rough.UnitId,
            rough.Sizing,
            lowUsd,
            Math.Max(lowUsd, highUsd),
            lowDur,
            highDur >= lowDur ? highDur : lowDur,
            method,
            n,
            history.ProjectSampleCount,
            history.CrossRepoSampleCount,
            history.ExcludedAnomalyCount,
            history.TotalMatchingSamples,
            history.RetryRate,
            history.TakeoverRate,
            rough.HasUnpricedModel,
            rough.UnpricedModels,
            RoughEstimator.AlgorithmVersion,
            assumptions);
    }
}
