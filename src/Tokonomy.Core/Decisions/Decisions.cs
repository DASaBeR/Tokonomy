using Tokonomy.Core.Config;

namespace Tokonomy.Core.Decisions;

public enum DecisionType
{
    UnitFailure,
    ReviewFindings,
    BlockedDependency,
    DirtyWorkspace,
    UserEditDuringRun,
    ShellApproval,
    EndOfRunBranch,
    ExecutorConsent,
    HostGateConsent,
    ContainerBaseConsent,
    ContainerLifecycleConsent,
    ProtectedPath,
    NewDependency,
    HumanReview,
}

public sealed record DecisionOption(string Id, string Label, string Consequence, decimal? EstimatedUsd = null);

public enum DecisionSourceKind
{
    Interactive,
    Policy,
    Cli,
}

public sealed record DecisionSource(DecisionSourceKind Kind, string Name)
{
    public string Display(bool includeGitIdentity = false, string? gitIdentity = null)
    {
        var baseText = Kind switch
        {
            DecisionSourceKind.Policy => $"policy: {Name}",
            DecisionSourceKind.Cli => "user (cli)",
            _ => "user (interactive)",
        };
        return includeGitIdentity && !string.IsNullOrWhiteSpace(gitIdentity) && Kind != DecisionSourceKind.Policy
            ? $"{baseText} [{gitIdentity}]"
            : baseText;
    }
}

public sealed record PendingDecision(
    string Id,
    string RunId,
    string? UnitId,
    DecisionType Type,
    string Context,
    IReadOnlyList<DecisionOption> Options,
    string? DefaultOptionId,
    bool SecuritySensitive,
    DateTimeOffset Created,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record DecisionAnswer(
    string DecisionId,
    string OptionId,
    DecisionSource Source,
    string? Detail,
    DateTimeOffset Answered);

public sealed record PendingDecisionRecord(PendingDecision Decision, DecisionAnswer? Answer);

public interface IDecisionGate
{
    Task<DecisionAnswer?> RequestAsync(PendingDecision decision, CancellationToken ct);
}

public static class DecisionSecurity
{
    public static bool IsSecuritySensitive(DecisionType type) => type is
        DecisionType.ShellApproval or
        DecisionType.ExecutorConsent or
        DecisionType.HostGateConsent or
        DecisionType.ContainerBaseConsent or
        DecisionType.ContainerLifecycleConsent or
        DecisionType.DirtyWorkspace or
        DecisionType.ProtectedPath or
        DecisionType.NewDependency or
        DecisionType.HumanReview;

    public static bool IsSecuritySensitive(PendingDecision decision) =>
        decision.SecuritySensitive || IsSecuritySensitive(decision.Type);
}

/// <summary>Defers every decision cleanly so the caller can persist and exit with StoppedNeedsInput (code 3).</summary>
public sealed class PausingDecisionGate : IDecisionGate
{
    public Task<DecisionAnswer?> RequestAsync(PendingDecision decision, CancellationToken ct) =>
        Task.FromResult<DecisionAnswer?>(null);
}

/// <summary>
/// Resolves non-interactive decisions strictly from policy. Security-sensitive decisions are never auto-approved;
/// at most <c>DirtyWorkspace</c> with <c>on_dirty_workspace: abort</c> picks <c>abort</c>.
/// </summary>
public sealed class PolicyDecisionGate(DecisionsConfig policy, Func<DateTimeOffset>? now = null) : IDecisionGate
{
    private readonly DecisionsConfig _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);

    public Task<DecisionAnswer?> RequestAsync(PendingDecision decision, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(decision);

        if (decision.Type == DecisionType.DirtyWorkspace)
        {
            return Task.FromResult(
                _policy.OnDirtyWorkspace == DecisionsConfig.OnDirtyAbort
                    ? Pick(decision, "abort", "on_dirty_workspace")
                    : null);
        }

        if (DecisionSecurity.IsSecuritySensitive(decision))
        {
            return Task.FromResult<DecisionAnswer?>(null);
        }

        DecisionAnswer? answer = decision.Type switch
        {
            DecisionType.UnitFailure => ResolveUnitFailure(decision),
            DecisionType.ReviewFindings => Pick(decision, _policy.OnReviewFindings, "on_review_findings"),
            DecisionType.BlockedDependency => Pick(
                decision,
                _policy.OnUnitFailure == DecisionsConfig.OnUnitFailureSkip ? "skip" : "stop",
                "on_unit_failure"),
            DecisionType.EndOfRunBranch => Pick(decision, "stay", "default_branch"),
            DecisionType.UserEditDuringRun => null,
            _ => null,
        };

        return Task.FromResult(answer);
    }

    private DecisionAnswer? ResolveUnitFailure(PendingDecision decision)
    {
        var escalationAlreadyUsed = decision.Metadata is not null &&
            decision.Metadata.TryGetValue("escalation_used", out var flag) &&
            string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase);

        if (_policy.AllowEscalation && !escalationAlreadyUsed)
        {
            var escalate = decision.Options.FirstOrDefault(o => string.Equals(o.Id, "escalate", StringComparison.OrdinalIgnoreCase));
            if (escalate is not null && (escalate.EstimatedUsd ?? 0m) <= _policy.MaxEscalationUsd)
            {
                return new DecisionAnswer(
                    decision.Id,
                    escalate.Id,
                    new DecisionSource(DecisionSourceKind.Policy, "allow_escalation"),
                    Detail: null,
                    _now());
            }
        }

        if (_policy.OnUnitFailure == DecisionsConfig.OnUnitFailureSkip)
        {
            return Pick(decision, "skip", "on_unit_failure");
        }

        return Pick(decision, "stop", "on_unit_failure");
    }

    private DecisionAnswer? Pick(PendingDecision decision, string optionId, string policyName)
    {
        var option = decision.Options.FirstOrDefault(o => string.Equals(o.Id, optionId, StringComparison.OrdinalIgnoreCase));
        return option is null
            ? null
            : new DecisionAnswer(
                decision.Id,
                option.Id,
                new DecisionSource(DecisionSourceKind.Policy, policyName),
                Detail: null,
                _now());
    }
}
