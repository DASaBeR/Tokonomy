using System.Globalization;
using System.Text.Json;
using Tokonomy.Core.Abstractions;
using Tokonomy.Core.Config;
using Tokonomy.Core.Decisions;
using Tokonomy.Core.Model;
using Tokonomy.Core.Planning;
using Tokonomy.Core.Supervision;
using Tokonomy.Llm.Architect;
using Tokonomy.Llm.Providers;
using Tokonomy.Runtime.Executors;
using Tokonomy.Runtime.Gates;
using Tokonomy.Runtime.Gates.Isolation;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Ledger;

namespace Tokonomy.Runtime.Orchestration;

/// <summary>
/// Mode-driven unit execution pipeline for <c>solo</c>, <c>review</c>, and <c>supervise</c> (P3.2):
/// <c>build (worker by mode) -&gt; gates -&gt; [review by mode] -&gt; [extra tests by mode] -&gt; decide by mode</c>.
/// Shares attempt recording, workspace isolation, gate sessions, ledger updates, and Pending Decisions with <see cref="RunOrchestrator"/>.
/// </summary>
internal sealed class UnitStepLoop(RunOrchestrator orchestrator)
{
    public Task<UnitOutcome> RunUnitAsync(
        RunOrchestrator.RunContext ctx, Mode mode, string unitId, CancellationToken ct) =>
        RunCoreAsync(ctx, mode, ctx.Plan.Unit(unitId), isBugFixUnit: false, ct);

    public Task<UnitOutcome> RunSyntheticUnitAsync(
        RunOrchestrator.RunContext ctx, Mode mode, WorkUnit syntheticUnit, bool isBugFixUnit, CancellationToken ct) =>
        RunCoreAsync(ctx, mode, syntheticUnit, isBugFixUnit, ct);

    private async Task<UnitOutcome> RunCoreAsync(
        RunOrchestrator.RunContext ctx, Mode mode, WorkUnit initialUnit, bool isBugFixUnit, CancellationToken ct)
    {
        var request = ctx.Request;
        var policy = request.Policy;
        var artifacts = request.Artifacts;
        var workspace = ctx.Workspace;
        var unit = initialUnit;
        var unitId = unit.Id;
        var state = new UnitState { Unit = unit };

        if (!isBugFixUnit && ctx.Gates.Acceptance is { } acceptanceFiles && acceptanceFiles.Add(unit).Count > 0)
        {
            acceptanceFiles.Enforce(workspace.Path);
            if (!ctx.TestsCommitted.Contains(unit.Id))
            {
                await workspace.CommitAsync($"tokonomy({unit.Id}): acceptance tests", ct);
            }

            artifacts.Append("acceptance", new { unit = unit.Id, files = acceptanceFiles.Paths });
            await RunOrchestrator.AcceptCurrentHashesForModeAsync(ctx, ct);
        }

        var unitStart = await workspace.HeadAsync(ct);
        string? feedback = null;
        var track = new RunOrchestrator.UnitTrack();
        var approvedProtectedPaths = new HashSet<string>(StringComparer.Ordinal);
        var allowDeps = false;
        var counters = new ModeLoopCounters();
        var extraTestsWritten = false;
        UnitDiff? lastDiff = null;
        List<GateResult> lastGateResults = [];

        if (ctx.History.TryGetValue(unitId, out var history))
        {
            state.Attempts = history.Attempts;
            state.RetryWindowStart = history.Attempts;
            state.Takeovers = history.Takeovers;
            counters.TakeoverDone = history.Takeovers > 0;
        }

        var shellStep = await orchestrator.EnsureShellApprovalsForModeAsync(ctx, unit, unitStart, ct);
        if (shellStep.Paused)
        {
            return await DoneAsync(UnitOutcome.AwaitingDecision, shellStep.Reason!);
        }

        if (shellStep.Stopped)
        {
            return await DoneAsync(UnitOutcome.Failed, shellStep.Reason!);
        }

        orchestrator.SetCurrentShellGrant(shellStep.Grant);

        var resumedDecision = await TryResumeUnitDecisionAsync(ctx, mode, unit, state, track, unitStart, approvedProtectedPaths, isBugFixUnit, ct);
        if (resumedDecision is not null)
        {
            switch (resumedDecision.Kind)
            {
                case ResumeOutcomeKind.Done:
                    return await DoneAsync(resumedDecision.Status!, resumedDecision.Reason, resumedDecision.BlockedRef);
                case ResumeOutcomeKind.Continue:
                    feedback = resumedDecision.Feedback;
                    allowDeps |= resumedDecision.AllowDeps;
                    counters.EscalationUsed |= resumedDecision.EscalationUsed;
                    if (resumedDecision.ResetRetryWindow)
                    {
                        state.RetryWindowStart = state.Attempts;
                        counters.SharedFailures = 0;
                    }

                    await RunOrchestrator.AcceptCurrentHashesForModeAsync(ctx, ct);
                    break;
            }
        }

        orchestrator.SaveRunStateForMode(ctx, RunPhases.Unit, unitId, unitStart);
        ctx.Observer.UnitStarted(unit);
        orchestrator.UpsertUnitForMode(request.RunId, unit.Id, unit.Title, "running", state.Attempts, state.Takeovers);
        orchestrator.SetCurrentUnit(unit.Id);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, ctx.Budget.Token);
        try
        {
            while (true)
            {
                if (!isBugFixUnit && ctx.Plan.Contains(unitId))
                {
                    unit = ctx.Plan.Unit(unitId);
                }

                state.Attempts++;

                var userEdit = await orchestrator.CheckUserEditsForModeAsync(ctx, unit.Id, unitStart, null, ct);
                if (userEdit.Outcome == RunOrchestrator.UserEditOutcome.Paused)
                {
                    return await DoneAsync(UnitOutcome.AwaitingDecision, userEdit.Note!);
                }

                if (userEdit.Outcome == RunOrchestrator.UserEditOutcome.Stopped)
                {
                    return await DoneAsync(UnitOutcome.Failed, userEdit.Note!);
                }

                if (userEdit.Outcome == RunOrchestrator.UserEditOutcome.Kept && userEdit.KeptFiles is { Count: > 0 })
                {
                    var keptNote = $"User edited and kept: {string.Join(", ", userEdit.KeptFiles)}. Include and preserve those changes.";
                    feedback = string.IsNullOrWhiteSpace(feedback) ? keptNote : feedback + "\n" + keptNote;
                }

                var usesStrongWorker = isBugFixUnit || mode.WorkerIsStrong;
                var workerExecutor = usesStrongWorker ? ctx.StrongExecutor : ctx.Executor;
                var (workerModel, workerEffort) = usesStrongWorker
                    ? RunOrchestrator.EffectiveStrongWorker(request)
                    : RunOrchestrator.EffectiveWorker(request);
                var briefFileName = usesStrongWorker && request.StrongExecutor is not null ? request.StrongExecutor.BriefFile : request.Executor.BriefFile;

                var brief = BriefWriter.Compile(new BriefInput
                {
                    Plan = ctx.Plan.Current,
                    Unit = unit,
                    Attempt = state.Attempts,
                    BriefFileName = briefFileName,
                    Feedback = feedback,
                    Completed = ctx.Completed,
                    Handoffs = ctx.Handoffs,
                    Acceptance = ctx.Gates.Acceptance is { Count: > 0 }
                        ? (ctx.Gates.Acceptance.Paths, string.Join(' ', policy.Acceptance.Cmd))
                        : null,
                    Revision = ctx.Plan.Revision,
                    ReviewLessons = mode.Kind == ExecutionMode.Review && !isBugFixUnit
                        ? ctx.ReviewComments.Select(c => (c.UnitId, c.Comment)).ToList()
                        : [],
                });
                artifacts.WriteLog($"{brief.Label}.brief.md", brief.Body);

                await ctx.Watch.BeforeAttemptAsync(ct);
                ctx.Observer.AttemptStarted(unit, state.Attempts);
                var run = await workerExecutor.RunAsync(brief, workspace.Path, workerModel, workerEffort,
                    TimeSpan.FromSeconds(policy.Escalation.WorkerTimeoutSeconds), linked.Token);
                orchestrator.RecordWorkerUsageForMode(request.RunId, unit.Id, run, ctx.Budget, request.Prices,
                    usesStrongWorker ? CallPurposes.BugFix : null, isBugFixUnit, workerEffort);

                run = await RunOrchestrator.InspectAttemptForModeAsync(ctx.Watch, run, artifacts, brief.Label, ct);
                var violated = run.Fault is { Kind: WorkerFaultKind.WorkspaceViolation };

                var diff = await workspace.DiffAsync(unitStart, ct);
                lastDiff = diff;
                state.ChangedPaths = diff.ChangedPaths;
                state.DiffLines = diff.TotalLines;
                var unapproved = diff.Dependencies.Unapproved(policy.Escalation.AllowedDependencies);
                state.AddedDependency = unapproved.Any;
                state.AddedDependencyNames = unapproved.Unnamed ? [.. unapproved.Names, "(a lockfile or manifest change with no package name)"] : unapproved.Names;
                if (diff.Patch.Length > 0)
                {
                    artifacts.WriteLog($"{brief.Label}.diff", diff.Patch);
                }

                List<GateResult> gateResults = [];
                List<string?> gateLogs = [];
                if (!violated)
                {
                    if (diff.ChangedPaths.Count > 0)
                    {
                        ctx.Observer.GatesStarted(unit);
                    }

                    try
                    {
                        (gateResults, gateLogs) = await RunOrchestrator.RunGatesForModeAsync(
                            request, brief.Label, workspace.Path, diff, ctx.Gates, ctx.Baseline, ctx.Locks, linked.Token);
                    }
                    catch (GateSecurityException ex)
                    {
                        violated = true;
                        artifacts.Append("violation", new { attempt = brief.Label, detail = ex.Message });
                        run = run with { Fault = new WorkerFault(WorkerFaultKind.WorkspaceViolation, $"gate environment: {ex.Message}") };
                    }
                }

                if (!violated && ctx.Watch.CheckLinks("after the gates ran") is { } gateViolation)
                {
                    run = run with { Fault = new WorkerFault(WorkerFaultKind.WorkspaceViolation, gateViolation) };
                }

                lastGateResults = gateResults;
                var rawDecision = orchestrator.EvaluateSupervisorForMode(ctx, state, run, gateResults, approvedProtectedPaths, allowDeps);
                var humanGate = rawDecision.Kind == DecisionKind.Takeover &&
                                rawDecision.Trigger is TakeoverTrigger.ProtectedPath or TakeoverTrigger.NewDependency;

                ctx.Observer.AttemptFinished(unit, state.Attempts, run, diff, gateResults, rawDecision);
                var attemptId = orchestrator.RecordAttemptForMode(new AttemptRecord
                {
                    RunId = request.RunId,
                    UnitId = unit.Id,
                    Number = state.Attempts,
                    Executor = workerExecutor.Name,
                    Model = workerModel,
                    ExitCode = run.ExitCode,
                    Duration = run.Duration,
                    DiffLines = diff.TotalLines,
                    Decision = rawDecision.Kind,
                    Reason = rawDecision.Reason,
                }, gateResults, gateLogs);

                artifacts.Append("attempt", new
                {
                    unit = unit.Id,
                    attempt = state.Attempts,
                    mode = mode.Id,
                    revision = ctx.Plan.Revision,
                    run.ExitCode,
                    run.TimedOut,
                    fault = run.Fault is null ? null : new { kind = run.Fault.Kind.ToString(), run.Fault.Detail },
                    reported_model = run.ReportedModel,
                    audit = run.Audit,
                    diff_lines = diff.TotalLines,
                    changed = diff.ChangedPaths,
                    gates = gateResults.Select(g => new { g.Gate, g.Status, g.NewFailures }),
                    decision = rawDecision.Kind,
                    rawDecision.Reason,
                });

                if (humanGate)
                {
                    var decisionType = rawDecision.Trigger == TakeoverTrigger.ProtectedPath ? DecisionType.ProtectedPath : DecisionType.NewDependency;
                    var loopStep = await orchestrator.HandleHumanDecisionInLoopForModeAsync(
                        ctx, unit, decisionType, rawDecision.Reason, diff, unitStart, approvedProtectedPaths, ct);
                    switch (loopStep.Action)
                    {
                        case RunOrchestrator.ModeDecisionAction.Paused:
                            return await DoneAsync(UnitOutcome.AwaitingDecision, loopStep.Note);
                        case RunOrchestrator.ModeDecisionAction.Retry:
                            feedback = loopStep.Feedback;
                            await RunOrchestrator.AcceptCurrentHashesForModeAsync(ctx, ct);
                            continue;
                        case RunOrchestrator.ModeDecisionAction.Stop:
                            return await DoneAsync(UnitOutcome.Failed, loopStep.Note);
                        case RunOrchestrator.ModeDecisionAction.Approved:
                            if (rawDecision.Trigger == TakeoverTrigger.NewDependency)
                            {
                                allowDeps = true;
                            }

                            rawDecision = orchestrator.EvaluateSupervisorForMode(ctx, state, run, gateResults, approvedProtectedPaths, allowDeps);
                            break;
                    }
                }

                // Hard faults (ModelMismatch, WorkspaceViolation) never retry or pause.
                if (rawDecision.Kind == DecisionKind.Fail)
                {
                    await workspace.ResetAsync(unitStart, CancellationToken.None, ctx.Watch.KnownLinks);
                    return await DoneAsync(UnitOutcome.Failed, rawDecision.Reason);
                }

                // Supervise keeps oversized diff decomposition (D-P3.2).
                if (mode.Kind == ExecutionMode.Supervise && !isBugFixUnit && rawDecision.Kind == DecisionKind.Split &&
                    orchestrator.CanDecomposeForMode(ctx, unit))
                {
                    if (await orchestrator.DecomposeForModeAsync(ctx, unit, rawDecision, diff, gateResults, unitStart, ct) is { } splitNote)
                    {
                        await RunOrchestrator.AcceptCurrentHashesForModeAsync(ctx, CancellationToken.None);
                        orchestrator.UpsertUnitForMode(request.RunId, unit.Id, unit.Title, "split", state.Attempts, state.Takeovers);
                        return new UnitOutcome(unit.Id, UnitOutcome.Split, state.Attempts, splitNote);
                    }
                }

                var gatesOrBuildFailed = rawDecision.Kind != DecisionKind.Accept;
                if (gatesOrBuildFailed)
                {
                    var failureOutcome = await HandleModeFailureAsync(
                        ctx, mode, unit, state, track, unitStart, diff, gateResults, rawDecision.Reason, isBugFixUnit,
                        counters, approvedProtectedPaths, ct);
                    if (failureOutcome is { } finished)
                    {
                        return finished;
                    }

                    feedback = track.Notes.LastOrDefault() ?? BriefWriter.Feedback(rawDecision.Reason, gateResults);
                    await RunOrchestrator.AcceptCurrentHashesForModeAsync(ctx, ct);
                    continue;
                }

                // ---- Gates passed ----
                if (isBugFixUnit || mode.Kind == ExecutionMode.Review)
                {
                    await workspace.CommitAsync($"tokonomy({unit.Id}): {unit.Title}", ct);
                    if (mode.UsesCommentsReview)
                    {
                        await orchestrator.RunCommentsReviewAsync(ctx, unit, diff, ct);
                    }

                    return await DoneAsync(UnitOutcome.Accepted, rawDecision.Reason);
                }

                if (mode.Kind == ExecutionMode.Solo)
                {
                    await workspace.CommitAsync($"tokonomy({unit.Id}): {unit.Title}", ct);
                    return await DoneAsync(UnitOutcome.Accepted, rawDecision.Reason);
                }

                // ---- Supervise: Review + Extra Tests before commit ----
                if (mode.UsesBlockingReview && orchestrator.HasArchitectProvider)
                {
                    var verdict = await orchestrator.RunSuperviseReviewAsync(ctx, unit, state, track, diff, gateResults, unitStart, ct);
                    switch (verdict.Action)
                    {
                        case RunOrchestrator.SuperviseReviewAction.Split:
                            await RunOrchestrator.AcceptCurrentHashesForModeAsync(ctx, CancellationToken.None);
                            return new UnitOutcome(unit.Id, UnitOutcome.Split, state.Attempts, verdict.Note);
                        case RunOrchestrator.SuperviseReviewAction.PauseDecision:
                            var human = await orchestrator.HandleHumanDecisionInLoopForModeAsync(
                                ctx, unit, DecisionType.HumanReview, verdict.Note, diff, unitStart, approvedProtectedPaths, ct);
                            if (human.Action == RunOrchestrator.ModeDecisionAction.Paused)
                            {
                                return await DoneAsync(UnitOutcome.AwaitingDecision, human.Note);
                            }

                            if (human.Action == RunOrchestrator.ModeDecisionAction.Retry)
                            {
                                feedback = human.Feedback;
                                await RunOrchestrator.AcceptCurrentHashesForModeAsync(ctx, ct);
                                continue;
                            }

                            if (human.Action == RunOrchestrator.ModeDecisionAction.Stop)
                            {
                                return await DoneAsync(UnitOutcome.Failed, human.Note);
                            }

                            break;
                        case RunOrchestrator.SuperviseReviewAction.Blocked:
                        case RunOrchestrator.SuperviseReviewAction.UnavailableFail:
                            await workspace.ResetAsync(unitStart, CancellationToken.None, ctx.Watch.KnownLinks);
                            return await DoneAsync(UnitOutcome.Failed, verdict.Note);
                        case RunOrchestrator.SuperviseReviewAction.RequestChanges:
                            var outcome = await HandleModeFailureAsync(
                                ctx, mode, unit, state, track, unitStart, diff, gateResults, verdict.Feedback ?? verdict.Note, isBugFixUnit: false,
                                counters, approvedProtectedPaths, ct);
                            if (outcome is { } doneAfterReview)
                            {
                                return doneAfterReview;
                            }

                            feedback = verdict.Feedback ?? verdict.Note;
                            await RunOrchestrator.AcceptCurrentHashesForModeAsync(ctx, ct);
                            continue;
                    }
                }

                // ---- Supervise: Optional extra edge-case tests ----
                if (mode.AllowsExtraTests && orchestrator.HasArchitectProvider && ShouldRunExtraTests(request, unit) && !extraTestsWritten)
                {
                    extraTestsWritten = true;
                    var extraResult = await orchestrator.RunExtraTestsAsync(ctx, unit, unitStart, diff, ct);
                    if (extraResult.GatesFailed)
                    {
                        var testFeedback = BriefWriter.Feedback("Generated edge-case tests failed", extraResult.Gates);
                        var outcome = await HandleModeFailureAsync(
                            ctx, mode, unit, state, track, unitStart, diff, extraResult.Gates, testFeedback, isBugFixUnit: false,
                            counters, approvedProtectedPaths, ct);
                        if (outcome is { } doneAfterExtra)
                        {
                            return doneAfterExtra;
                        }

                        feedback = testFeedback;
                        await RunOrchestrator.AcceptCurrentHashesForModeAsync(ctx, ct);
                        continue;
                    }
                }

                await workspace.CommitAsync($"tokonomy({unit.Id}): {unit.Title}", ct);
                return await DoneAsync(UnitOutcome.Accepted, rawDecision.Reason);
            }
        }
        finally
        {
            orchestrator.SetCurrentShellGrant(ShellGrant.None);
        }

        Task<UnitOutcome> DoneAsync(string status, string reason, BlockedUnitRef? blockedRef = null) =>
            BuildOutcomeAsync(ctx, unit, status, state, track, reason, blockedRef);
    }

    private sealed class ModeLoopCounters
    {
        public int SharedFailures { get; set; }
        public bool TakeoverDone { get; set; }
        public bool EscalationUsed { get; set; }
    }

    private async Task<UnitOutcome?> HandleModeFailureAsync(
        RunOrchestrator.RunContext ctx,
        Mode mode,
        WorkUnit unit,
        UnitState state,
        RunOrchestrator.UnitTrack track,
        string unitStart,
        UnitDiff diff,
        List<GateResult> gateResults,
        string failureReason,
        bool isBugFixUnit,
        ModeLoopCounters counters,
        HashSet<string> approvedProtectedPaths,
        CancellationToken ct)
    {
        var policy = ctx.Request.Policy;
        var maxRetries = Math.Max(1, policy.Escalation.MaxRetriesPerUnit);
        counters.SharedFailures++;
        track.Notes.Clear();
        track.Notes.Add(BriefWriter.Feedback(failureReason, gateResults));

        if (isBugFixUnit)
        {
            if (state.AttemptsInWindow < maxRetries)
            {
                return null;
            }

            // Failed bug fix -> save on F<n>-failed side branch + write failure report, keep main run intact (D-2.3 / P3.5).
            var failedBranch = SideBranchName(ctx.Request.RunId, unit.Id, "failed");
            var (blockedRef, _) = await orchestrator.PreserveBlockedUnitAsync(
                ctx, unit, state.Attempts, failureReason, gateResults, diff, unitStart, failedBranch, useStrongModel: true, ct);
            return await BuildOutcomeAsync(ctx, unit, UnitOutcome.Failed, state, track, $"fix failed: {failureReason}", blockedRef);
        }

        if (mode.Kind == ExecutionMode.Supervise)
        {
            if (counters.SharedFailures < 2)
            {
                return null; // Cheap worker retries with gate/review/test feedback.
            }

            if (!counters.TakeoverDone && orchestrator.HasArchitectProvider)
            {
                counters.TakeoverDone = true;
                var est = RunOrchestrator.EstimateStrongCost(ctx.Request);
                ctx.Observer.TakingOver(unit, est);
                var result = await orchestrator.TakeOverForModeAsync(
                    ctx, unit, unitStart, state, new Decision(DecisionKind.Takeover, failureReason, TakeoverTrigger.GateFailures), diff, gateResults, ct);
                ctx.Observer.TakeoverFinished(unit, result.Success, result.Note);
                if (result.Success)
                {
                    if (mode.AllowsExtraTests && ShouldRunExtraTests(ctx.Request, unit))
                    {
                        var postTakeoverDiff = await ctx.Workspace.DiffAsync(unitStart, ct);
                        var extraResult = await orchestrator.RunExtraTestsAsync(ctx, unit, unitStart, postTakeoverDiff, ct);
                        if (extraResult.GatesFailed)
                        {
                            // Takeover succeeded initial gates but failed newly added extra tests -> pause menu (no second takeover).
                            return await RaiseUnitFailureDecisionAsync(
                                ctx, mode, unit, state, track, unitStart, postTakeoverDiff, extraResult.Gates,
                                "takeover failed on extra edge-case tests",
                                afterTakeover: true, escalationUsed: counters.EscalationUsed, approvedProtectedPaths, ct);
                        }
                    }

                    return await BuildOutcomeAsync(ctx, unit, UnitOutcome.Accepted, state, track, $"architect takeover: {result.Note}", null);
                }

                // Takeover failed -> pause menu (D-2.4 / D-3). Keep diff on disk for failure report or strong retry, reset when stopped/skipped.
                return await RaiseUnitFailureDecisionAsync(
                    ctx, mode, unit, state, track, unitStart, diff, gateResults,
                    $"{failureReason}; takeover failed: {result.Note}",
                    afterTakeover: true, escalationUsed: counters.EscalationUsed, approvedProtectedPaths, ct);
            }

            // Second round failed after takeover retry -> pause menu again.
            return await RaiseUnitFailureDecisionAsync(
                ctx, mode, unit, state, track, unitStart, diff, gateResults, failureReason,
                afterTakeover: true, escalationUsed: counters.EscalationUsed, approvedProtectedPaths, ct);
        }

        // Solo & Review modes: retry up to max_retries_per_unit attempts in the current window before pause menu.
        if (state.AttemptsInWindow < maxRetries)
        {
            return null;
        }

        return await RaiseUnitFailureDecisionAsync(
            ctx, mode, unit, state, track, unitStart, diff, gateResults, failureReason,
            afterTakeover: false, escalationUsed: counters.EscalationUsed, approvedProtectedPaths, ct);
    }

    private async Task<UnitOutcome?> RaiseUnitFailureDecisionAsync(
        RunOrchestrator.RunContext ctx,
        Mode mode,
        WorkUnit unit,
        UnitState state,
        RunOrchestrator.UnitTrack track,
        string unitStart,
        UnitDiff diff,
        List<GateResult> gateResults,
        string failureReason,
        bool afterTakeover,
        bool escalationUsed,
        HashSet<string> approvedProtectedPaths,
        CancellationToken ct)
    {
        var est = RunOrchestrator.EstimateStrongCost(ctx.Request);
        var options = BuildUnitFailureOptions(mode, afterTakeover, est);
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["mode"] = mode.Id,
            ["after_takeover"] = afterTakeover ? "true" : "false",
            ["escalation_used"] = escalationUsed ? "true" : "false",
            ["unit_start"] = unitStart,
        };

        var contextText = $"{unit.Id} failed ({failureReason})";
        var decision = new PendingDecision(
            orchestrator.NextDecisionIdForMode(ctx),
            ctx.Request.RunId,
            unit.Id,
            DecisionType.UnitFailure,
            contextText,
            options,
            DefaultOptionId: null,
            SecuritySensitive: false,
            orchestrator.Clock.UtcNow,
            meta);

        var answer = await orchestrator.RaiseDecisionForModeAsync(ctx, decision, diff.Patch, unit.Id, unitStart, ct);
        if (answer is null)
        {
            return await BuildOutcomeAsync(ctx, unit, UnitOutcome.AwaitingDecision, state, track, $"needs a decision ({decision.Id}): {contextText}", null);
        }

        return await ApplyUnitFailureAnswerAsync(
            ctx, mode, unit, state, track, unitStart, diff, gateResults, failureReason, answer, approvedProtectedPaths, ct);
    }

    private async Task<UnitOutcome?> ApplyUnitFailureAnswerAsync(
        RunOrchestrator.RunContext ctx,
        Mode mode,
        WorkUnit unit,
        UnitState state,
        RunOrchestrator.UnitTrack track,
        string unitStart,
        UnitDiff diff,
        List<GateResult> gateResults,
        string failureReason,
        DecisionAnswer answer,
        HashSet<string> approvedProtectedPaths,
        CancellationToken ct)
    {
        switch (answer.OptionId)
        {
            case "retry":
                state.RetryWindowStart = state.Attempts;
                track.Notes.Clear();
                track.Notes.Add(string.IsNullOrWhiteSpace(answer.Detail)
                    ? BriefWriter.Feedback(failureReason, gateResults)
                    : BriefWriter.Feedback(answer.Detail, gateResults));
                return null;

            case "escalate":
            {
                if (!orchestrator.HasArchitectProvider && !CanStrongExecutorRun(ctx))
                {
                    await ctx.Workspace.ResetAsync(unitStart, CancellationToken.None, ctx.Watch.KnownLinks);
                    return await BuildOutcomeAsync(ctx, unit, UnitOutcome.Failed, state, track, "escalation selected but no strong model provider/executor is available", null);
                }

                var est = RunOrchestrator.EstimateStrongCost(ctx.Request);
                var policy = ctx.Request.Policy;
                if (answer.Source.Kind == DecisionSourceKind.Policy && est is { } cost && cost > policy.Decisions.MaxEscalationUsd)
                {
                    await ctx.Workspace.ResetAsync(unitStart, CancellationToken.None, ctx.Watch.KnownLinks);
                    return await BuildOutcomeAsync(ctx, unit, UnitOutcome.Failed, state, track,
                        $"escalation skipped: estimated cost ${cost:0.00} exceeds decisions.max_escalation_usd ${policy.Decisions.MaxEscalationUsd:0.00}", null);
                }

                var result = await orchestrator.EscalateWithStrongModelAsync(ctx, unit, unitStart, state, failureReason, diff, gateResults, ct);
                if (result.Success)
                {
                    if (mode.UsesCommentsReview)
                    {
                        var afterDiff = await ctx.Workspace.DiffAsync(unitStart, ct);
                        await orchestrator.RunCommentsReviewAsync(ctx, unit, afterDiff, ct);
                    }

                    return await BuildOutcomeAsync(ctx, unit, UnitOutcome.Accepted, state, track, $"escalated to strong model: {result.Note}", null);
                }

                // Escalation failed -> either skip per policy if non-interactive skip, or fail/ask without repeating escalate forever.
                if (answer.Source.Kind == DecisionSourceKind.Policy && policy.Decisions.OnUnitFailure == DecisionsConfig.OnUnitFailureSkip)
                {
                    var branch = SideBranchName(ctx.Request.RunId, unit.Id, "blocked");
                    var (blocked, _) = await orchestrator.PreserveBlockedUnitAsync(
                        ctx, unit, state.Attempts, $"{failureReason}; escalation failed: {result.Note}", gateResults, diff, unitStart, branch, mode.WorkerIsStrong, ct);
                    return await BuildOutcomeAsync(ctx, unit, UnitOutcome.Blocked, state, track, $"blocked after failed escalation: {result.Note}", blocked);
                }

                await ctx.Workspace.ResetAsync(unitStart, CancellationToken.None, ctx.Watch.KnownLinks);
                return await BuildOutcomeAsync(ctx, unit, UnitOutcome.Failed, state, track, $"{failureReason}; strong escalation failed: {result.Note}", null);
            }

            case "skip":
            {
                var blockedBranch = SideBranchName(ctx.Request.RunId, unit.Id, "blocked");
                var (blockedRef, _) = await orchestrator.PreserveBlockedUnitAsync(
                    ctx, unit, state.Attempts, failureReason, gateResults, diff, unitStart, blockedBranch, mode.WorkerIsStrong, ct);
                return await BuildOutcomeAsync(ctx, unit, UnitOutcome.Blocked, state, track, $"blocked (skipped): {failureReason}", blockedRef);
            }

            default:
                await ctx.Workspace.ResetAsync(unitStart, CancellationToken.None, ctx.Watch.KnownLinks);
                return await BuildOutcomeAsync(ctx, unit, UnitOutcome.Failed, state, track, $"stopped by decision ({answer.DecisionId}): {failureReason}", null);
        }
    }

    private enum ResumeOutcomeKind { Done, Continue }

    private sealed record ResumeOutcome(
        ResumeOutcomeKind Kind,
        string? Status = null,
        string Reason = "",
        string? Feedback = null,
        bool AllowDeps = false,
        bool EscalationUsed = false,
        bool ResetRetryWindow = false,
        BlockedUnitRef? BlockedRef = null);

    private async Task<ResumeOutcome?> TryResumeUnitDecisionAsync(
        RunOrchestrator.RunContext ctx, Mode mode, WorkUnit unit, UnitState state, RunOrchestrator.UnitTrack track,
        string unitStart, HashSet<string> approvedProtectedPaths, bool isBugFixUnit, CancellationToken ct)
    {
        var failureRecord = ctx.AnsweredDecisions.FirstOrDefault(r =>
            r.Decision.UnitId == unit.Id &&
            r.Answer is not null &&
            r.Decision.Type == DecisionType.UnitFailure &&
            !ctx.ConsumedDecisions.Contains(r.Decision.Id));
        if (failureRecord is not null)
        {
            ctx.ConsumedDecisions.Add(failureRecord.Decision.Id);
            var patchPath = failureRecord.Decision.Metadata?.TryGetValue("patch_file", out var rel) == true
                ? Path.Combine(ctx.Request.Artifacts.Directory, rel)
                : null;
            if (patchPath is not null && File.Exists(patchPath))
            {
                await ctx.Workspace.ApplyPatchAsync(patchPath, ct);
            }

            var diff = await ctx.Workspace.DiffAsync(unitStart, ct);
            var answer = failureRecord.Answer!;
            if (string.Equals(answer.OptionId, "retry", StringComparison.OrdinalIgnoreCase))
            {
                return new ResumeOutcome(
                    ResumeOutcomeKind.Continue,
                    Reason: "retrying after pause menu",
                    Feedback: string.IsNullOrWhiteSpace(answer.Detail)
                        ? $"Retrying {unit.Id} after previous failure ({failureRecord.Decision.Context})."
                        : answer.Detail,
                    ResetRetryWindow: true);
            }

            var applied = await ApplyUnitFailureAnswerAsync(
                ctx, mode, unit, state, track, unitStart, diff, [], failureRecord.Decision.Context, answer, approvedProtectedPaths, ct);
            if (applied is not null)
            {
                var blockedRef = applied.BlockedBranch is not null
                    ? new BlockedUnitRef(unit.Id, applied.BlockedBranch, applied.BlockedSha ?? "", applied.Reason)
                    : null;
                return new ResumeOutcome(ResumeOutcomeKind.Done, applied.Status, applied.Reason, BlockedRef: blockedRef);
            }
        }

        var humanStep = await RunOrchestrator.TryResumeAnsweredHumanDecisionForModeAsync(
            ctx, unit, state, track, unitStart, approvedProtectedPaths, isBugFixUnit, ct);
        if (humanStep is null)
        {
            return null;
        }

        if (humanStep.Failed)
        {
            return new ResumeOutcome(ResumeOutcomeKind.Done, UnitOutcome.Failed, humanStep.Note);
        }

        if (humanStep.Accepted)
        {
            return new ResumeOutcome(ResumeOutcomeKind.Done, UnitOutcome.Accepted, humanStep.Note);
        }

        return new ResumeOutcome(ResumeOutcomeKind.Continue, Reason: humanStep.Note, Feedback: humanStep.Feedback, AllowDeps: humanStep.AllowDeps);
    }

    private static List<DecisionOption> BuildUnitFailureOptions(Mode mode, bool afterTakeover, decimal? estUsd)
    {
        var list = new List<DecisionOption>
        {
            new("retry",
                mode.Kind == ExecutionMode.Solo ? "Retry with the strong model" : "Retry with the cheap model",
                "Run another attempt with failure feedback"),
        };

        if (mode.Kind != ExecutionMode.Solo)
        {
            var label = afterTakeover ? "Try the strong model once more" : "Escalate to the strong model";
            list.Add(new DecisionOption("escalate", label, "Hand the current diff and failures to the strong model", estUsd));
        }

        list.Add(new DecisionOption("skip", "Skip this unit and continue", "Write failure report and preserve partial work on a side branch"));
        list.Add(new DecisionOption("stop", "Stop the run", "Preserve branch and resume state; exit now"));
        return list;
    }

    private async Task<UnitOutcome> BuildOutcomeAsync(
        RunOrchestrator.RunContext ctx, WorkUnit unit, string status, UnitState state, RunOrchestrator.UnitTrack track, string reason, BlockedUnitRef? blockedRef)
    {
        if (status != UnitOutcome.AwaitingDecision)
        {
            await RunOrchestrator.AcceptCurrentHashesForModeAsync(ctx, CancellationToken.None);
        }

        var ledgerStatus = status == UnitOutcome.Blocked ? "blocked" : status;
        orchestrator.UpsertUnitForMode(ctx.Request.RunId, unit.Id, unit.Title, ledgerStatus, state.Attempts, state.Takeovers);
        ctx.UnitReportPaths.TryGetValue(unit.Id, out var paths);
        return new UnitOutcome(unit.Id, status, state.Attempts, reason)
        {
            Interventions = track.Interventions,
            Review = track.Review,
            BlockedBranch = blockedRef?.Branch,
            BlockedSha = blockedRef?.Sha,
            ReviewReport = paths.ReviewReport,
            FailureReport = paths.FailureReport,
            ExtraTestsReport = paths.ExtraTestsReport,
        };
    }

    internal static bool ShouldRunExtraTests(RunRequest request, WorkUnit unit)
    {
        var policy = request.ExtraTests ?? (ExtraTestsPolicies.TryParse(request.Policy.ExtraTests, out var parsed)
            ? parsed
            : ExtraTestsPolicy.RiskyUnits);
        return policy switch
        {
            ExtraTestsPolicy.EveryUnit => true,
            ExtraTestsPolicy.RiskyUnits => unit.HasRiskTags || unit.Risk == UnitRisk.High,
            _ => false,
        };
    }

    private static bool CanStrongExecutorRun(RunOrchestrator.RunContext ctx) =>
        !string.IsNullOrWhiteSpace(ctx.Request.ArchitectModel ?? ctx.Request.Policy.Models.Architect);

    internal static string SideBranchName(string runId, string unitId, string kind) =>
        $"tokonomy/{runId}-{unitId}-{kind}";
}
