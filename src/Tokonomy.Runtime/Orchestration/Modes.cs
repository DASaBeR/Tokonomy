using Tokonomy.Core.Model;

namespace Tokonomy.Runtime.Orchestration;

/// <summary>
/// Runtime descriptor for the three execution modes (D-2, D-10.1):
/// <see cref="Solo"/>, <see cref="Review"/> (<c>Delegate + Review</c>), and <see cref="Supervise"/> (<c>Delegate + Supervise</c>).
/// </summary>
public sealed record Mode(
    ExecutionMode Kind,
    string Id,
    string DisplayName,
    bool WorkerIsStrong,
    bool UsesCommentsReview,
    bool UsesBlockingReview,
    bool AllowsTakeover,
    bool AllowsExtraTests)
{
    public static readonly Mode Solo = new(
        ExecutionMode.Solo,
        ExecutionModes.SoloWire,
        ExecutionModes.DisplayName(ExecutionMode.Solo),
        WorkerIsStrong: true,
        UsesCommentsReview: false,
        UsesBlockingReview: false,
        AllowsTakeover: false,
        AllowsExtraTests: false);

    public static readonly Mode Review = new(
        ExecutionMode.Review,
        ExecutionModes.ReviewWire,
        ExecutionModes.DisplayName(ExecutionMode.Review),
        WorkerIsStrong: false,
        UsesCommentsReview: true,
        UsesBlockingReview: false,
        AllowsTakeover: false,
        AllowsExtraTests: false);

    public static readonly Mode Supervise = new(
        ExecutionMode.Supervise,
        ExecutionModes.SuperviseWire,
        ExecutionModes.DisplayName(ExecutionMode.Supervise),
        WorkerIsStrong: false,
        UsesCommentsReview: false,
        UsesBlockingReview: true,
        AllowsTakeover: true,
        AllowsExtraTests: true);

    public static IReadOnlyList<Mode> All { get; } = [Solo, Review, Supervise];

    public static Mode Parse(string? id) => For(ExecutionModes.Parse(id));

    public static Mode For(ExecutionMode kind) => kind switch
    {
        ExecutionMode.Solo => Solo,
        ExecutionMode.Review => Review,
        ExecutionMode.Supervise => Supervise,
        _ => Review,
    };
}
