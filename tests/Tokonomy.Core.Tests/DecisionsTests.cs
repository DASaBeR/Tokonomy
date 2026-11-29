using Tokonomy.Core.Config;
using Tokonomy.Core.Decisions;

namespace Tokonomy.Core.Tests;

public class DecisionsTests
{
    public static IEnumerable<object[]> SecuritySensitiveTypes()
    {
        foreach (DecisionType t in Enum.GetValues<DecisionType>())
        {
            yield return [t];
        }
    }

    [Theory]
    [MemberData(nameof(SecuritySensitiveTypes))]
    public async Task Policy_gate_never_approves_any_security_sensitive_decision(DecisionType type)
    {
        var gate = new PolicyDecisionGate(new DecisionsConfig
        {
            AllowEscalation = true,
            MaxEscalationUsd = 100m,
            OnUnitFailure = DecisionsConfig.OnUnitFailureSkip,
            OnReviewFindings = DecisionsConfig.OnReviewFindingsIgnore,
            OnDirtyWorkspace = DecisionsConfig.OnDirtyAbort,
        });

        var decision = new PendingDecision(
            "dec_r_1",
            "r",
            "U1",
            type,
            "sensitive op",
            [
                new DecisionOption("approve", "Approve", "Allow it"),
                new DecisionOption("commit", "Commit", "Commit"),
                new DecisionOption("stash", "Stash", "Stash"),
                new DecisionOption("abort", "Abort", "Abort"),
            ],
            DefaultOptionId: "approve",
            SecuritySensitive: true,
            DateTimeOffset.UtcNow);

        var answer = await gate.RequestAsync(decision, default);
        if (type == DecisionType.DirtyWorkspace)
        {
            Assert.NotNull(answer);
            Assert.Equal("abort", answer!.OptionId);
        }
        else
        {
            Assert.Null(answer);
        }
    }

    [Fact]
    public async Task Policy_gate_never_auto_approves_intrinsically_sensitive_types_even_if_flag_false()
    {
        var gate = new PolicyDecisionGate(new DecisionsConfig
        {
            AllowEscalation = true,
            OnUnitFailure = DecisionsConfig.OnUnitFailureSkip,
        });

        foreach (var type in new[]
        {
            DecisionType.ShellApproval,
            DecisionType.ExecutorConsent,
            DecisionType.HostGateConsent,
            DecisionType.ProtectedPath,
            DecisionType.NewDependency,
            DecisionType.HumanReview,
        })
        {
            var decision = new PendingDecision(
                "dec_r_1", "r", "U1", type, "ctx",
                [new DecisionOption("approve", "Approve", "Do it")],
                DefaultOptionId: "approve",
                SecuritySensitive: false,
                DateTimeOffset.UtcNow);

            Assert.Null(await gate.RequestAsync(decision, default));
        }
    }

    [Fact]
    public async Task Policy_gate_resolves_non_sensitive_decisions_within_caps()
    {
        var gate = new PolicyDecisionGate(new DecisionsConfig
        {
            OnUnitFailure = DecisionsConfig.OnUnitFailureStop,
            AllowEscalation = true,
            MaxEscalationUsd = 0.25m,
            OnReviewFindings = DecisionsConfig.OnReviewFindingsDefer,
        });

        var withinCap = new PendingDecision(
            "dec_1", "r", "U1", DecisionType.UnitFailure, "failed",
            [new DecisionOption("escalate", "Escalate", "Strong fix", 0.20m), new DecisionOption("stop", "Stop", "Stop run")],
            null, SecuritySensitive: false, DateTimeOffset.UtcNow);
        var overCap = withinCap with
        {
            Id = "dec_2",
            Options = [new DecisionOption("escalate", "Escalate", "Expensive fix", 0.40m), new DecisionOption("stop", "Stop", "Stop run")],
        };

        Assert.Equal("escalate", (await gate.RequestAsync(withinCap, default))!.OptionId);
        Assert.Equal("stop", (await gate.RequestAsync(overCap, default))!.OptionId);
    }
}
