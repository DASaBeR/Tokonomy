using Tokonomy.Core.Model;

namespace Tokonomy.Bench;

/// <summary>
/// Benchmark arms: the three product modes (<c>solo</c>, <c>review</c>, <c>supervise</c>) plus two bench-only
/// baseline presets (<c>direct</c> and <c>cheap-alone</c>) defined as <see cref="Tokonomy.Runtime.Orchestration.RunRequest"/>
/// configurations.
/// </summary>
public sealed record BenchArm(
    string Id,
    string Description,
    ExecutionMode? Mode,
    bool UsesArchitectPlan,
    bool WorkerIsStrong,
    bool UseGates,
    bool AllowEscalation,
    int? MaxAttempts,
    bool RawPrompt = false)
{
    public static readonly BenchArm Solo = new(
        "solo",
        "architect plans; strong model builds with gates and retries",
        ExecutionMode.Solo,
        UsesArchitectPlan: true,
        WorkerIsStrong: true,
        UseGates: true,
        AllowEscalation: true,
        MaxAttempts: null);

    public static readonly BenchArm Review = new(
        "review",
        "architect plans; cheap worker builds with gates, non-blocking review comments, and end-of-run bug offer",
        ExecutionMode.Review,
        UsesArchitectPlan: true,
        WorkerIsStrong: false,
        UseGates: true,
        AllowEscalation: true,
        MaxAttempts: null);

    public static readonly BenchArm Supervise = new(
        "supervise",
        "architect plans; cheap worker builds with gates, blocking review, extra tests, and takeover",
        ExecutionMode.Supervise,
        UsesArchitectPlan: true,
        WorkerIsStrong: false,
        UseGates: true,
        AllowEscalation: true,
        MaxAttempts: null);

    /// <summary>
    /// Bench-only baseline: strong CLI run headless on the raw task: no Tokonomy brief, no plan, no gates, single shot.
    /// Success is still judged only by the hidden acceptance check.
    /// </summary>
    public static readonly BenchArm Direct = new(
        "direct",
        "strong CLI run headless on the raw task: no brief, no plan, no gates, single shot",
        Mode: null,
        UsesArchitectPlan: false,
        WorkerIsStrong: true,
        UseGates: false,
        AllowEscalation: false,
        MaxAttempts: 1,
        RawPrompt: true);

    /// <summary>
    /// Bench-only baseline: cheap worker run single-shot without an architect plan or gates.
    /// </summary>
    public static readonly BenchArm CheapAlone = new(
        "cheap-alone",
        "cheap model only, single shot: no plan, no gates",
        Mode: null,
        UsesArchitectPlan: false,
        WorkerIsStrong: false,
        UseGates: false,
        AllowEscalation: false,
        MaxAttempts: 1,
        RawPrompt: false);

    public static IReadOnlyList<BenchArm> All { get; } = [Solo, Review, Supervise, Direct, CheapAlone];

    public static BenchArm Parse(string id)
    {
        var key = id.Trim();
        return All.FirstOrDefault(a => string.Equals(a.Id, key, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unknown arm '{id}'. Expected one of: {string.Join(", ", All.Select(a => a.Id))}.");
    }
}
