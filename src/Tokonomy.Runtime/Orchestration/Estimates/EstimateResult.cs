using Tokonomy.Core.Model;

namespace Tokonomy.Runtime.Orchestration.Estimates;

public sealed record UnitSizing(
    UnitSizeBucket Bucket,
    string Language,
    int EstimatedLines,
    int EstimatedDiffChars);

public sealed record UnitRoughEstimate(
    string UnitId,
    UnitSizing Sizing,
    decimal LowUsd,
    decimal HighUsd,
    TimeSpan LowDuration,
    TimeSpan HighDuration,
    bool HasUnpricedModel,
    IReadOnlyList<string> UnpricedModels,
    IReadOnlyList<string> Assumptions);

public sealed record UnitEstimate(
    string UnitId,
    UnitSizing Sizing,
    decimal LowUsd,
    decimal HighUsd,
    TimeSpan LowDuration,
    TimeSpan HighDuration,
    EstimateMethod Method,
    int SampleCount,
    int ProjectSampleCount,
    int CrossRepoSampleCount,
    int ExcludedAnomalyCount,
    int TotalMatchingSamples,
    decimal HistoricalRetryRate,
    decimal HistoricalTakeoverRate,
    bool HasUnpricedModel,
    IReadOnlyList<string> UnpricedModels,
    string AlgorithmVersion,
    IReadOnlyList<string> Assumptions);

public sealed record ModeEstimate(
    ExecutionMode Mode,
    decimal LowUsd,
    decimal HighUsd,
    TimeSpan LowDuration,
    TimeSpan HighDuration,
    EstimateMethod Method,
    int SampleCount,
    int ProjectSampleCount,
    int ExcludedAnomalyCount,
    bool HasUnpricedModel,
    IReadOnlyList<string> UnpricedModels,
    bool BudgetCapped,
    string AlgorithmVersion,
    IReadOnlyList<UnitEstimate> Units,
    IReadOnlyList<string> Assumptions,
    string Summary);

public sealed record RiskyUnitInfo(string UnitId, IReadOnlyList<string> Tags);

public sealed record RunEstimate(
    int UnitCount,
    int EstimatedChangedLines,
    IReadOnlyList<RiskyUnitInfo> RiskyUnits,
    IReadOnlyDictionary<ExecutionMode, ModeEstimate> Modes,
    ExecutionMode RecommendedMode,
    string RecommendationReason,
    string AlgorithmVersion,
    decimal? BudgetCapUsd,
    string ArchitectDisplay = "",
    string WorkerDisplay = "");
