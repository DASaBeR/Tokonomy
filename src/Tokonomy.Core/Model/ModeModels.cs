using System.Text.Json.Serialization;

namespace Tokonomy.Core.Model;

/// <summary>Execution mode selected for planning and running units.</summary>
public enum ExecutionMode
{
    Solo,
    Review,
    Supervise,
}

public static class ExecutionModes
{
    public const string SoloWire = "solo";
    public const string ReviewWire = "review";
    public const string SuperviseWire = "supervise";

    public static ExecutionMode Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        SoloWire => ExecutionMode.Solo,
        ReviewWire => ExecutionMode.Review,
        SuperviseWire => ExecutionMode.Supervise,
        _ => throw new ArgumentException($"Unknown mode '{raw}'. Expected solo, review, or supervise."),
    };

    public static bool TryParse(string? raw, out ExecutionMode mode)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case SoloWire:
                mode = ExecutionMode.Solo;
                return true;
            case ReviewWire:
                mode = ExecutionMode.Review;
                return true;
            case SuperviseWire:
                mode = ExecutionMode.Supervise;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    public static string ToWire(this ExecutionMode mode) => mode switch
    {
        ExecutionMode.Solo => SoloWire,
        ExecutionMode.Review => ReviewWire,
        ExecutionMode.Supervise => SuperviseWire,
        _ => ReviewWire,
    };

    public static string DisplayName(this ExecutionMode mode) => mode switch
    {
        ExecutionMode.Solo => "Solo",
        ExecutionMode.Review => "Delegate + Review",
        ExecutionMode.Supervise => "Delegate + Supervise",
        _ => mode.ToString(),
    };
}

/// <summary>When <see cref="ExecutionMode.Supervise"/> asks the strong model to write extra edge-case tests.</summary>
public enum ExtraTestsPolicy
{
    EveryUnit,
    RiskyUnits,
    None,
}

public static class ExtraTestsPolicies
{
    public const string EveryUnitWire = "every_unit";
    public const string RiskyUnitsWire = "risky_units";
    public const string NoneWire = "none";

    public static ExtraTestsPolicy Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        EveryUnitWire => ExtraTestsPolicy.EveryUnit,
        RiskyUnitsWire => ExtraTestsPolicy.RiskyUnits,
        NoneWire => ExtraTestsPolicy.None,
        _ => throw new ArgumentException($"Unknown extra_tests policy '{raw}'. Expected every_unit, risky_units, or none."),
    };

    public static bool TryParse(string? raw, out ExtraTestsPolicy policy)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case EveryUnitWire:
                policy = ExtraTestsPolicy.EveryUnit;
                return true;
            case RiskyUnitsWire:
                policy = ExtraTestsPolicy.RiskyUnits;
                return true;
            case NoneWire:
                policy = ExtraTestsPolicy.None;
                return true;
            default:
                policy = default;
                return false;
        }
    }

    public static string ToWire(this ExtraTestsPolicy policy) => policy switch
    {
        ExtraTestsPolicy.EveryUnit => EveryUnitWire,
        ExtraTestsPolicy.RiskyUnits => RiskyUnitsWire,
        ExtraTestsPolicy.None => NoneWire,
        _ => RiskyUnitsWire,
    };
}

/// <summary>Planner risk tags used by Delegate + Supervise (<see cref="ExtraTestsPolicy.RiskyUnits"/>).</summary>
public static class RiskTags
{
    public static readonly IReadOnlyList<string> Allowed = ["security", "money", "data", "concurrency", "logic"];
    private static readonly HashSet<string> AllowedSet = new(Allowed, StringComparer.OrdinalIgnoreCase);

    public static bool IsValid(string? tag) => !string.IsNullOrWhiteSpace(tag) && AllowedSet.Contains(tag.Trim());

    public static string Normalize(string tag) => tag.Trim().ToLowerInvariant();
}

/// <summary>One structured review comment produced in Delegate + Review mode.</summary>
public sealed record ReviewComment(
    string Severity,
    string File,
    int? Line,
    string Text,
    string Confidence,
    string? Requirement = null)
{
    public const string SeverityBug = "bug";
    public const string SeverityRisk = "risk";
    public const string SeverityImprovement = "improvement";
    public const string SeverityMissingTest = "missing_test";

    public const string ConfidenceHigh = "high";
    public const string ConfidenceMedium = "medium";
    public const string ConfidenceLow = "low";

    [JsonIgnore]
    public bool IsConfirmedBug =>
        Severity.Equals(SeverityBug, StringComparison.OrdinalIgnoreCase) &&
        (Confidence.Equals(ConfidenceHigh, StringComparison.OrdinalIgnoreCase) ||
         Confidence.Equals(ConfidenceMedium, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Parsed comment-mode review outcome for one unit.</summary>
public sealed record ReviewCommentReport(
    string Unit,
    IReadOnlyList<ReviewComment> Comments,
    string Model = "",
    ReviewCoverage? Coverage = null,
    bool Unavailable = false,
    string? UnavailableReason = null,
    string? Effort = null);

/// <summary>Model-authored failure report template (D-4.1); paired with Tokonomy-owned facts before saving.</summary>
public sealed record FailureReportContent
{
    public string WrittenBy { get; init; } = "";
    public string Deliverable { get; init; } = "";
    public string Implemented { get; init; } = "";
    public string Missing { get; init; } = "";
    public IReadOnlyList<string> FailedGates { get; init; } = [];
    public string Tried { get; init; } = "";
    public string FailureLocation { get; init; } = "";
    public string RootCause { get; init; } = "";
    public IReadOnlyList<string> RecommendedNextSteps { get; init; } = [];
    public string DownstreamConsequences { get; init; } = "";
}

/// <summary>Preserved git branch details for a blocked unit or failed bug fix.</summary>
public sealed record BlockedUnitRef(string UnitId, string Branch, string Sha, string Reason);

/// <summary>One edge-case test proposed by the strong model in Supervise mode.</summary>
public sealed record GeneratedExtraTest(
    string Name,
    string Requirement,
    string Behavior,
    string Path,
    string Content);

/// <summary>One generated test dropped because it failed requirement citation or path validation.</summary>
public sealed record DroppedExtraTest(
    string Name,
    string Behavior,
    string? CitedRequirement,
    string Reason);

/// <summary>Audit record of extra-test generation for one unit.</summary>
public sealed record ExtraTestsReport(
    string UnitId,
    string Mode,
    bool Ran,
    IReadOnlyList<GeneratedExtraTest> Accepted,
    IReadOnlyList<DroppedExtraTest> Dropped,
    IReadOnlyList<GateResult> GateResults,
    string Model = "",
    string? Effort = null);
