namespace Tokonomy.Core.Model;

public enum EstimateMethod
{
    Rough,
    Blended,
    History,
}

public static class EstimateMethods
{
    public static string ToWire(this EstimateMethod method) => method switch
    {
        EstimateMethod.Rough => "rough",
        EstimateMethod.Blended => "blended",
        EstimateMethod.History => "history",
        _ => "rough",
    };

    public static EstimateMethod Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "rough" => EstimateMethod.Rough,
        "blended" => EstimateMethod.Blended,
        "history" => EstimateMethod.History,
        _ => EstimateMethod.Rough,
    };
}

public enum UnitSizeBucket
{
    S,
    M,
    L,
}

public static class UnitSizeBuckets
{
    public static string ToWire(this UnitSizeBucket bucket) => bucket switch
    {
        UnitSizeBucket.S => "S",
        UnitSizeBucket.M => "M",
        UnitSizeBucket.L => "L",
        _ => "M",
    };
}

/// <summary>Per-unit pre-run estimate metadata persisted in the SQLite ledger (v7).</summary>
public sealed record UnitEstimateRecord(
    string SizeBucket,
    string Language,
    decimal EstimateLowUsd,
    decimal EstimateHighUsd,
    string EstimateMethod,
    string AlgorithmVersion);

/// <summary>Historical unit row joined with run metadata for similarity-based estimation.</summary>
public sealed record HistoricalUnitSample(
    string RunId,
    string UnitId,
    string Repo,
    string Mode,
    string? ArchitectModel,
    string? WorkerModel,
    string? ExtraTests,
    string SizeBucket,
    string Language,
    string UnitStatus,
    string RunStatus,
    int Attempts,
    int Takeovers,
    decimal Usd,
    bool HasUnknownCost,
    long DurationMs,
    string? ArchitectEffort = null,
    string? WorkerEffort = null);
