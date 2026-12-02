using Tokonomy.Core.Abstractions;
using Tokonomy.Core.Decisions;
using Tokonomy.Core.Model;
using Tokonomy.Core.Planning;
using Tokonomy.Core.Supervision;
using Tokonomy.Core.Takeover;
using Tokonomy.Llm.Architect;
using Tokonomy.Runtime.Decisions;
using Tokonomy.Runtime.Executors;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Takeover;

namespace Tokonomy.Runtime.Orchestration;

/// <summary>
/// Shared orchestration helpers used by the mode engine (<see cref="UnitStepLoop"/>): oversized-unit decomposition
/// (<c>supervise</c> mode), validated plan updates, checkpoint persistence, and crash recovery restoration.
/// </summary>
public sealed partial class RunOrchestrator
{
    /// <summary>What the orchestrator tracks about one unit across attempts.</summary>
    internal sealed class UnitTrack
    {
        public int Interventions { get; set; }
        public UnitReviewVerdict? Review { get; set; }
        public List<string> Notes { get; } = [];
    }

    internal sealed class RunContext
    {
        public required RunRequest Request { get; init; }
        public required RunWorkspace Workspace { get; init; }
        public required WorkspaceWatch Watch { get; init; }
        public required IExecutor Executor { get; init; }
        public required IExecutor StrongExecutor { get; init; }
        public Mode? Mode { get; init; }
        public required RunReports Reports { get; init; }
        public required GateSession Gates { get; init; }
        public required Dictionary<string, Tokonomy.Runtime.Gates.GateRun> Baseline { get; init; }
        public required PlanManager Plan { get; init; }
        public required BudgetGuard Budget { get; init; }
        public required IRunObserver Observer { get; init; }
        public string? AcceptanceDir { get; init; }
        public List<WorkUnit> Completed { get; } = [];
        public List<LockedRegion> Locks { get; } = [];
        public List<Handoff> Handoffs { get; } = [];
        public int RunInterventions { get; set; }
        public int Splits { get; set; }

        /// <summary>Per-unit history restored by <c>run --resume</c> (empty for a fresh run).</summary>
        public IReadOnlyDictionary<string, UnitHistory> History { get; set; } = new Dictionary<string, UnitHistory>();

        /// <summary>Units whose acceptance tests are already committed on the branch.</summary>
        public IReadOnlySet<string> TestsCommitted { get; set; } = new HashSet<string>();

        public int Resumes { get; set; }
        public string? RecoveryError { get; set; }
        public string? PendingDecisionId { get; set; }
        public List<string> ConsumedDecisions { get; } = [];
        public IReadOnlyList<PendingDecisionRecord> AnsweredDecisions { get; set; } = [];
        public List<BlockedUnitRef> BlockedBranches { get; } = [];
        public List<RecordedReviewComment> ReviewComments { get; } = [];
        public Dictionary<string, (string? ReviewReport, string? FailureReport, string? ExtraTestsReport)> UnitReportPaths { get; } = new(StringComparer.Ordinal);
        public ReviewSummaryReport? ReviewSummary { get; set; }
        public required DecisionAuditLog Audit { get; init; }
        public int DecisionSequence { get; set; }
        public string DirtyWorkspaceChoice { get; set; } = "clean";
        public string? PreRunStashRef { get; set; }
        public string? ExecutorVerificationStatus { get; set; }
        public string? ExecutorConsentDetail { get; set; }
    }

    private static string ArchitectModel(RunRequest request) => request.ArchitectModel ?? request.Policy.Models.Architect;

    /// <summary>
    /// Splits an oversized unit through a validated plan revision and resets the worktree to the unit start. Returns a
    /// note on success, null when the split could not be made (the unit then fails as before).
    /// </summary>
    private async Task<string?> DecomposeAsync(
        RunContext ctx, WorkUnit unit, Decision decision, UnitDiff diff, List<GateResult> gateResults, string unitStart, CancellationToken ct)
    {
        var request = ctx.Request;
        var model = ArchitectModel(request);
        SaveRunState(ctx, RunPhases.Decomposition, unit.Id, unitStart);
        ctx.Observer.Stage($"Split: the architect ({model}) breaks {unit.Id} into smaller units ({decision.Reason})");
        string text;
        decimal cost;
        try
        {
            var prompt = DecomposePrompt.Build(ctx.Plan.Current, unit, decision.Reason, diff.ChangedPaths, diff.TotalLines, BriefWriter.Feedback(decision.Reason, gateResults));
            var response = await CallArchitectAsync(request, unit.Id, CallPurposes.Decomposition, new ProviderRequest(model, DecomposePrompt.System, prompt, JsonOutput: true), ct);
            RecordArchitectCall(request, unit.Id, response, ctx.Budget, CallPurposes.Decomposition);
            request.Artifacts.WriteLog($"{unit.Id}-split.reply.md", response.Text);
            text = response.Text;
            cost = response.Usd ?? 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.ClientModel.ClientResultException)
        {
            ctx.Observer.Warning($"The architect could not split {unit.Id}: {ex.Message}");
            return null;
        }

        var (parts, reason) = DecomposePrompt.Parse(text);
        if (parts.Count == 0)
        {
            ctx.Observer.Warning($"The architect's split of {unit.Id} could not be read.");
            return null;
        }

        var result = ApplyPlan(ctx, "decomposition", reason.Length > 0 ? reason : decision.Reason, $"{unit.Id}:oversized", reason,
            diff.ChangedPaths.Take(20).ToList(), [new PlanOperation { Op = PlanOps.SplitUnit, Unit = unit.Id, Parts = parts }]);
        if (!result.Applied)
        {
            return null;
        }

        ctx.Splits++;
        await ctx.Workspace.ResetAsync(unitStart, CancellationToken.None, ctx.Watch.KnownLinks);
        var ids = string.Join(", ", parts.Select(p => p.Id));
        var record = new InterventionRecord
        {
            RunId = request.RunId,
            UnitId = unit.Id,
            At = _clock.UtcNow,
            Trigger = "oversized",
            Level = 0,
            RootCause = "plan_error",
            Diagnosis = reason,
            Action = $"split into {ids}",
            Outcome = "split",
            PlanRevision = result.Revision,
            Evidence = diff.ChangedPaths.Take(20).ToList(),
            Usd = cost,
        };
        ledger.RecordIntervention(record);
        request.Artifacts.Append("intervention", record);
        ctx.Observer.InterventionFinished(unit, record);
        return $"split into {ids} (plan revision {result.Revision})";
    }

    /// <summary>Validates and applies a plan update atomically, then records, persists and announces the new revision.</summary>
    private PlanUpdateResult ApplyPlan(
        RunContext ctx, string source, string reason, string? trigger, string? decision, IReadOnlyList<string> evidence, IReadOnlyList<PlanOperation> operations)
    {
        var request = ctx.Request;
        var result = ctx.Plan.Apply(new PlanUpdate
        {
            BaseRevision = ctx.Plan.Revision,
            Source = source,
            Reason = Shorten(reason, 2000),
            Trigger = trigger,
            Decision = decision,
            Evidence = evidence,
            Operations = operations,
        });
        if (result.Applied && result.Record is { } record)
        {
            // The plan state is saved first: after a crash the ledger can only lag behind it, and resume re-records the gap.
            SavePlanState(ctx);
            ledger.RecordPlanRevision(request.RunId, record);
            request.Artifacts.Append("plan_revision", new { record.Number, record.Source, record.Reason, record.Trigger, changes = record.Changes.Count, lessons = result.NewLessons?.Select(l => l.Id) });
            ctx.Observer.PlanUpdated(record);
        }
        else
        {
            request.Artifacts.Append("plan_update_rejected", new { source, trigger, errors = result.Errors });
            ctx.Observer.Warning($"A plan update from the {source} was rejected: {string.Join("; ", result.Errors.Take(3))}");
        }

        return result;
    }

    private static void SavePlanState(RunContext ctx) => ctx.Request.Artifacts.SavePlanState(ctx.Plan.Snapshot());

    /// <summary>Saves the orchestrator's checkpoint (see <see cref="RunState"/>).</summary>
    private void SaveRunState(RunContext ctx, string phase, string? unitId = null, string? unitStart = null) =>
        ctx.Request.Artifacts.SaveRunState(new RunState
        {
            RunId = ctx.Request.RunId,
            Phase = phase,
            CurrentUnit = unitId,
            UnitStart = unitStart,
            PlanRevision = ctx.Plan.Revision,
            Locks = ctx.Locks.ToList(),
            Handoffs = ctx.Handoffs.ToList(),
            RunInterventions = ctx.RunInterventions,
            Splits = ctx.Splits,
            Updated = _clock.UtcNow,
            Resumes = ctx.Resumes,
            PendingDecisionId = ctx.PendingDecisionId,
            ConsumedDecisions = ctx.ConsumedDecisions.ToList(),
            BlockedBranches = ctx.BlockedBranches.ToList(),
            ReviewComments = ctx.ReviewComments.ToList(),
            OriginalBranch = ctx.Workspace.OriginalBranch,
            OriginalHead = ctx.Workspace.OriginalHead,
            PreRunStashRef = ctx.PreRunStashRef,
            DirtyWorkspaceChoice = ctx.DirtyWorkspaceChoice,
            ExecutorVerificationStatus = ctx.ExecutorVerificationStatus,
            ExecutorConsent = ctx.ExecutorConsentDetail,
        });

    /// <summary>
    /// Restores a resumed run's context from the reconciled state, then proves the accepted units still pass: every gate
    /// (plus the locked-region check) runs on the branch tip against the base-commit baseline. A tip that fails is not
    /// built on; the run stops and says why.
    /// </summary>
    private async Task<bool> RestoreAsync(RunContext ctx, RecoveryDecision recovery, CancellationToken ct)
    {
        var request = ctx.Request;
        var run = recovery.Run!;
        ctx.Locks.AddRange(run.Locks);
        ctx.Handoffs.AddRange(run.Handoffs);
        ctx.RunInterventions = run.RunInterventions;
        ctx.Splits = run.Splits;
        ctx.Resumes = run.Resumes + 1;
        ctx.History = recovery.History;
        ctx.TestsCommitted = recovery.TestsCommitted;
        ctx.ConsumedDecisions.AddRange(run.ConsumedDecisions);
        ctx.AnsweredDecisions = recovery.AnsweredDecisions;
        ctx.BlockedBranches.AddRange(run.BlockedBranches);
        ctx.ReviewComments.AddRange(run.ReviewComments);
        ctx.PreRunStashRef ??= run.PreRunStashRef;
        if (!string.IsNullOrWhiteSpace(run.DirtyWorkspaceChoice) && ctx.DirtyWorkspaceChoice == "clean")
        {
            ctx.DirtyWorkspaceChoice = run.DirtyWorkspaceChoice;
        }

        ctx.ExecutorVerificationStatus ??= run.ExecutorVerificationStatus;
        ctx.ExecutorConsentDetail ??= run.ExecutorConsent;
        var accepted = ContractValidator.Order(ctx.Plan.Current).Where(u => ctx.Plan.ProgressOf(u.Id) == UnitProgress.Accepted).ToList();
        ctx.Completed.AddRange(accepted);
        if (ctx.Gates.Acceptance is { } acceptanceFiles)
        {
            foreach (var unit in accepted)
            {
                acceptanceFiles.Add(unit);
            }
        }

        ledger.RecordEvent(request.RunId, _clock.UtcNow, "resumed", System.Text.Json.JsonSerializer.Serialize(new
        {
            resume = ctx.Resumes,
            accepted = accepted.Select(u => u.Id),
            revision = ctx.Plan.Revision,
            notes = recovery.Notes,
        }));

        if (accepted.Count == 0 || !request.UseGates)
        {
            return true;
        }

        ctx.Observer.Stage($"Resuming: re-checking the {accepted.Count} accepted unit(s) on the branch tip");
        var tip = await ctx.Workspace.DiffAsync(request.BaseSha, ct);
        var (results, _) = await RunGatesAsync(request, "resume-check", ctx.Workspace.Path, tip, ctx.Gates, ctx.Baseline, ctx.Locks, ct);
        request.Artifacts.Append("resume_check", new { gates = results.Select(g => new { g.Gate, g.Status }) });
        var failing = results.Where(g => g.Blocking).Select(g => g.Gate).ToList();
        if (failing.Count == 0)
        {
            return true;
        }

        ctx.RecoveryError = $"the accepted units no longer pass their gates on the branch tip ({string.Join(", ", failing)}); " +
                            "the branch or the environment changed since the interruption. Inspect the branch before continuing by hand.";
        return false;
    }

    private static string Findings(UnitReview review) =>
        review.Findings.Count == 0 ? "" : "(" + string.Join("; ", review.Findings.Take(3).Select(f => f.ToString())) + ")";

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 3)] + "...";
}
