using System.Globalization;
using System.Text;
using System.Text.Json;
using Tokonomy.Core.Abstractions;
using Tokonomy.Core.Config;
using Tokonomy.Core.Decisions;
using Tokonomy.Core.Model;
using Tokonomy.Core.Planning;
using Tokonomy.Core.Supervision;
using Tokonomy.Core.Takeover;
using Tokonomy.Llm.Architect;
using Tokonomy.Llm.Providers;
using Tokonomy.Runtime.Config;
using Tokonomy.Runtime.Executors;
using Tokonomy.Runtime.Gates;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Takeover;

namespace Tokonomy.Runtime.Orchestration;

public sealed partial class RunOrchestrator
{
    internal enum ModeDecisionAction { Paused, Approved, Retry, Stop }

    internal sealed record ModeDecisionStep(ModeDecisionAction Action, string Note, string? Feedback = null);

    internal enum SuperviseReviewAction { Proceed, RequestChanges, Split, Blocked, PauseDecision, UnavailableFail }

    internal sealed record SuperviseReviewOutcome(SuperviseReviewAction Action, string Note = "", string? Feedback = null);

    internal sealed record ExtraTestsOutcome(bool GatesFailed, List<GateResult> Gates, ExtraTestsReport? Report);

    internal IClock Clock => _clock;
    internal bool HasArchitectProvider => architect is not null;

    internal void SetCurrentUnit(string? unitId) => _currentUnit = unitId;
    internal void SetCurrentShellGrant(ShellGrant grant) => Volatile.Write(ref _currentShellGrant, grant);
    internal static string ArchitectModelForMode(RunRequest request) => request.ArchitectModel ?? request.Policy.Models.Architect;
    internal string NextDecisionIdForMode(RunContext ctx) => NextDecisionId(ctx);

    internal void SaveRunStateForMode(RunContext ctx, string phase, string? unitId = null, string? unitStart = null) =>
        SaveRunState(ctx, phase, unitId, unitStart);

    internal void UpsertUnitForMode(string runId, string unitId, string title, string status, int attempts, int takeovers) =>
        ledger.UpsertUnit(runId, unitId, title, status, attempts, takeovers);

    internal Task<ShellApprovalStep> EnsureShellApprovalsForModeAsync(RunContext ctx, WorkUnit unit, string unitStart, CancellationToken ct) =>
        EnsureShellApprovalsAsync(ctx, unit, unitStart, ct);

    internal Task<DecisionAnswer?> RaiseDecisionForModeAsync(
        RunContext ctx, PendingDecision decision, string? attemptPatch, string? unitId, string? unitStart, CancellationToken ct) =>
        RaiseDecisionAsync(ctx, decision, attemptPatch, unitId, unitStart, ct);

    internal Task<UserEditStep> CheckUserEditsForModeAsync(
        RunContext ctx, string? unitId, string? unitStart, IReadOnlySet<string>? ignorePaths, CancellationToken ct) =>
        CheckUserEditsAsync(ctx, unitId, unitStart, ignorePaths, ct);

    internal static Task AcceptCurrentHashesForModeAsync(RunContext ctx, CancellationToken ct) =>
        ctx.Watch.AcceptCurrentHashesAsync(ct);

    internal Task<ModeDecisionStep> HandleHumanDecisionInLoopForModeAsync(
        RunContext ctx, WorkUnit unit, DecisionType type, string contextText,
        UnitDiff diff, string unitStart, HashSet<string> approvedProtectedPaths, CancellationToken ct) =>
        HandleHumanDecisionInLoopAsync(ctx, unit, type, contextText, diff, unitStart, approvedProtectedPaths, ct)
            .ContinueWith(t =>
            {
                var r = t.Result;
                return new ModeDecisionStep((ModeDecisionAction)r.Action, r.Note, r.Feedback);
            }, TaskScheduler.Default);

    internal static async Task<DecisionResumeStep?> TryResumeAnsweredHumanDecisionForModeAsync(
        RunContext ctx, WorkUnit unit, UnitState state, UnitTrack track, string unitStart,
        HashSet<string> approvedProtectedPaths, bool isBugFixUnit, CancellationToken ct)
    {
        if (isBugFixUnit)
        {
            return null;
        }

        return await TryResumeAnsweredHumanDecisionAsync(ctx, unit, state, track, unitStart, approvedProtectedPaths, ct);
    }

    internal static Task<RunResult> InspectAttemptForModeAsync(
        WorkspaceWatch watch, RunResult run, RunArtifacts artifacts, string label, CancellationToken ct) =>
        InspectAttemptAsync(watch, run, artifacts, label, ct);

    internal static Task<(List<GateResult> Results, List<string?> Logs)> RunGatesForModeAsync(
        RunRequest request, string label, string workdir, UnitDiff diff, GateSession gates,
        Dictionary<string, GateRun> baseline, List<LockedRegion> locks, CancellationToken ct) =>
        RunGatesAsync(request, label, workdir, diff, gates, baseline, locks, ct);

    internal bool CanDecomposeForMode(RunContext ctx, WorkUnit unit) =>
        architect is not null && unit.SplitFrom is null && ctx.Splits < ctx.Request.Policy.Supervision.MaxSplitsPerRun && !ctx.Budget.Exhausted;

    internal Task<string?> DecomposeForModeAsync(
        RunContext ctx, WorkUnit unit, Decision decision, UnitDiff diff, List<GateResult> gateResults, string unitStart, CancellationToken ct) =>
        DecomposeAsync(ctx, unit, decision, diff, gateResults, unitStart, ct);

    internal Task<TakeoverResult> TakeOverForModeAsync(
        RunContext ctx, WorkUnit unit, string unitStart, UnitState state, Decision decision, UnitDiff diff, List<GateResult> gateResults, CancellationToken ct) =>
        TakeOverAsync(ctx, unit, unitStart, state, decision, diff, gateResults, ct);

    internal long RecordAttemptForMode(AttemptRecord record, List<GateResult> gates, List<string?> gateLogs)
    {
        var attemptId = ledger.RecordAttempt(record);
        for (var i = 0; i < gates.Count; i++)
        {
            ledger.RecordGateResult(attemptId, gates[i], gateLogs[i]);
        }

        return attemptId;
    }

    internal void RecordWorkerUsageForMode(
        string runId, string unitId, RunResult run, BudgetGuard budget, PriceTable prices, string? explicitPurpose, bool isStrongExecutor, string? effort = null)
    {
        if (!isStrongExecutor && explicitPurpose is null)
        {
            RecordReportedUsage(runId, unitId, run, budget, prices, effort);
            return;
        }

        foreach (var use in run.Usage)
        {
            decimal usd;
            CostSource source;
            if (use.Usd is { } known)
            {
                usd = known;
                source = CostSource.Metered;
            }
            else if (UsagePricing.ReportedCost(prices, use.Model, use.InputTokens, use.OutputTokens, use.CachedTokens) is { } priced)
            {
                usd = priced;
                source = CostSource.Estimated;
            }
            else
            {
                usd = 0m;
                source = CostSource.Unknown;
            }

            ledger.RecordLlmCall(new LlmCallRecord
            {
                RunId = runId,
                UnitId = unitId,
                Role = isStrongExecutor ? LlmRole.Architect : LlmRole.Worker,
                Model = use.Model,
                Effort = effort,
                InputTokens = use.InputTokens,
                OutputTokens = use.OutputTokens,
                CachedTokens = use.CachedTokens,
                Usd = usd,
                Source = source,
                Purpose = explicitPurpose,
            });
            budget.Add(usd);
            NotifyUsage(isStrongExecutor ? LlmRole.Architect : LlmRole.Worker, use.Model, use.InputTokens, use.OutputTokens, usd, budget);
        }
    }

    internal Decision EvaluateSupervisorForMode(
        RunContext ctx, UnitState state, RunResult run, List<GateResult> gateResults,
        HashSet<string> approvedProtectedPaths, bool allowDeps)
    {
        var policy = ctx.Request.Policy;
        var unapprovedProtected = policy.Escalation.ProtectedPaths
            .Where(g => !state.ChangedPaths.Any(p => Glob.IsMatch(g, p) && approvedProtectedPaths.Contains(p)))
            .ToList();
        var effectivePolicy = ClonePolicyForDecision(policy, unapprovedProtected, allowDeps);
        return supervisor.Decide(state, run, gateResults, effectivePolicy);
    }

    internal static decimal? EstimateStrongCost(RunRequest request)
    {
        var model = ArchitectModelForMode(request);
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        return request.Prices.Cost(model, inputTokens: 6_000, outputTokens: 1_500, cachedTokens: 0);
    }

    internal async Task<TakeoverResult> EscalateWithStrongModelAsync(
        RunContext ctx, WorkUnit unit, string unitStart, UnitState state, string reason, UnitDiff diff, List<GateResult> gateResults, CancellationToken ct)
    {
        var request = ctx.Request;
        var model = ArchitectModelForMode(request);
        if (architect is not null && diff.ChangedPaths.Count > 0)
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var files = ReadRelevantFiles(ctx.Workspace.Path, diff.ChangedPaths.Concat(unit.Files));
            var repoFiles = await ListRepoFilesAsync(ctx.Workspace.Path, ct);
            var failure = BriefWriter.Feedback(reason, gateResults);
            var prompt = TakeoverPrompt.Build(ctx.Plan.Current, unit, state.Attempts, reason, diff.Patch, failure, files, repoFiles, ctx.Locks, null);
            try
            {
                var response = await CallArchitectAsync(request, unit.Id, CallPurposes.Escalation, new ProviderRequest(model, TakeoverPrompt.System, prompt), ct);
                RecordArchitectCall(request, unit.Id, response, ctx.Budget, CallPurposes.Escalation);
                request.Artifacts.WriteLog($"{unit.Id}-escalation.reply.md", response.Text);
                var reply = TakeoverPrompt.Parse(response.Text);
                var applied = EditApplier.Apply(ctx.Workspace.Path, reply.Edits);
                if (applied.Ok)
                {
                    var verified = await VerifyArchitectEditAsync(ctx, unit, unitStart, state, model, reply.Edits, applied, "escalation", TakeoverTrigger.GateFailures, started, ct);
                    if (verified.Ok)
                    {
                        var summary = reply.Summary ?? "strong model resolved the unit";
                        await CommitArchitectEditAsync(ctx, unit, applied.Files, summary, reply.Why ?? reason, LocksOf(reply.Edits), "[escalation]", ct);
                        return new TakeoverResult(true, summary);
                    }

                    return new TakeoverResult(false, verified.Note);
                }

                return new TakeoverResult(false, string.Join("; ", applied.Errors));
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.ClientModel.ClientResultException or ArchitectShareCapException)
            {
                return new TakeoverResult(false, ex.Message);
            }
        }

        // Fallback when no partial diff exists yet (or no chat architect): invoke StrongExecutor directly on the unit.
        var brief = BriefWriter.Compile(new BriefInput
        {
            Plan = ctx.Plan.Current,
            Unit = unit,
            Attempt = state.Attempts + 1,
            BriefFileName = (request.StrongExecutor ?? request.Executor).BriefFile,
            Feedback = BriefWriter.Feedback(reason, gateResults),
            Completed = ctx.Completed,
            Handoffs = ctx.Handoffs,
            Acceptance = ctx.Gates.Acceptance is { Count: > 0 }
                ? (ctx.Gates.Acceptance.Paths, string.Join(' ', request.Policy.Acceptance.Cmd))
                : null,
            Revision = ctx.Plan.Revision,
        });
        await ctx.Watch.BeforeAttemptAsync(ct);
        var (strongModel, strongEffort) = EffectiveStrongWorker(request);
        var strongRun = await ctx.StrongExecutor.RunAsync(brief, ctx.Workspace.Path, strongModel, strongEffort,
            TimeSpan.FromSeconds(request.Policy.Escalation.WorkerTimeoutSeconds), ct);
        RecordWorkerUsageForMode(request.RunId, unit.Id, strongRun, ctx.Budget, request.Prices, CallPurposes.Escalation, isStrongExecutor: true, strongEffort);
        if (strongRun.Fault is { } fault)
        {
            return new TakeoverResult(false, fault.ToString());
        }

        var postDiff = await ctx.Workspace.DiffAsync(unitStart, ct);
        if (postDiff.ChangedPaths.Count == 0)
        {
            return new TakeoverResult(false, "strong model made no changes");
        }

        var (afterGates, afterLogs) = await RunGatesAsync(request, $"{unit.Id}-escalation", ctx.Workspace.Path, postDiff, ctx.Gates, ctx.Baseline, ctx.Locks, ct);
        RecordAttemptForMode(new AttemptRecord
        {
            RunId = request.RunId,
            UnitId = unit.Id,
            Number = state.Attempts + 1,
            Executor = ctx.StrongExecutor.Name,
            Model = model,
            ExitCode = strongRun.ExitCode,
            Duration = strongRun.Duration,
            DiffLines = postDiff.TotalLines,
            Decision = afterGates.Any(g => g.Blocking) ? DecisionKind.Fail : DecisionKind.Accept,
            Reason = "strong model escalation",
        }, afterGates, afterLogs);

        if (afterGates.Any(g => g.Blocking))
        {
            return new TakeoverResult(false, "gates still failing after strong escalation");
        }

        await ctx.Workspace.CommitAsync($"tokonomy({unit.Id}): {unit.Title} [escalation]", ct);
        return new TakeoverResult(true, "strong model completed unit");
    }

    internal async Task RunCommentsReviewAsync(RunContext ctx, WorkUnit unit, UnitDiff diff, CancellationToken ct)
    {
        var request = ctx.Request;
        var policy = request.Policy;
        var (model, archEffort) = EffectiveArchitect(request);
        ReviewCommentReport report;

        if (architect is null)
        {
            report = new ReviewCommentReport(unit.Id, [], model, Unavailable: true, UnavailableReason: "no architect provider configured", Effort: archEffort);
        }
        else if (ctx.Budget.Exhausted)
        {
            report = new ReviewCommentReport(unit.Id, [], model, Unavailable: true, UnavailableReason: "budget exhausted", Effort: archEffort);
        }
        else
        {
            var chunkPlan = DiffChunker.Chunk(diff.Patch, policy.Review.MaxChunkChars);
            var allPaths = chunkPlan.Files.Select(f => f.Path).ToList();
            var input = new UnitReviewInput
            {
                Plan = ctx.Plan.Current,
                Revision = ctx.Plan.Revision,
                Unit = unit,
                Diff = diff.Patch,
                Why = "delegate_review",
            };

            if (chunkPlan.Chunks.Count > policy.Review.MaxChunksPerReview ||
                (chunkPlan.Chunks.Count == 0 && chunkPlan.PreExcluded.Count > 0))
            {
                var reason = chunkPlan.Chunks.Count > policy.Review.MaxChunksPerReview
                    ? $"diff requires {chunkPlan.Chunks.Count} chunks (max_chunks_per_review is {policy.Review.MaxChunksPerReview})"
                    : "every changed file exceeded max_chunk_chars";
                report = new ReviewCommentReport(unit.Id, [], model, chunkPlan.UnreviewedAll(reason), Unavailable: true, UnavailableReason: reason);
            }
            else if (chunkPlan.Chunks.Count <= 1 && chunkPlan.PreExcluded.Count == 0)
            {
                try
                {
                    var singleBudget = chunkPlan.Chunks.Count == 1
                        ? Math.Max(policy.Review.MaxChunkChars, chunkPlan.Chunks[0].Chars)
                        : policy.Review.MaxChunkChars;
                    var prompt = UnitReviewPrompt.BuildComments(input, singleBudget);
                    var response = await CallArchitectAsync(request, unit.Id, CallPurposes.UnitReviewComments,
                        new ProviderRequest(model, UnitReviewPrompt.CommentsSystem, prompt, JsonOutput: true), ct);
                    RecordArchitectCall(request, unit.Id, response, ctx.Budget, CallPurposes.UnitReviewComments);
                    request.Artifacts.WriteLog($"{unit.Id}-review-comments.reply.md", response.Text);
                    var cov = new ReviewCoverage(allPaths, [], chunkPlan.Chunks.Count, Truncated: false);
                    report = UnitReviewPrompt.ParseComments(response.Text, unit.Id, response.Model) with { Coverage = cov };
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.ClientModel.ClientResultException or ArchitectShareCapException)
                {
                    report = new ReviewCommentReport(unit.Id, [], model, chunkPlan.UnreviewedAll(ex.Message), Unavailable: true, UnavailableReason: ex.Message);
                }
            }
            else
            {
                report = await RunCommentsReviewChunkedAsync(ctx, unit, input, model, chunkPlan, ct);
            }
        }

        foreach (var comment in report.Comments)
        {
            ctx.ReviewComments.Add(new RecordedReviewComment(unit.Id, comment));
        }

        var reportPath = ctx.Reports.WriteUnitReview(report with { Effort = archEffort }, _clock.UtcNow);
        UpdateUnitReportPath(ctx, unit.Id, reviewReport: reportPath);

        ledger.RecordEvent(request.RunId, _clock.UtcNow, "review_coverage", JsonSerializer.Serialize(new
        {
            kind = "unit_review_comments",
            unit = unit.Id,
            unavailable = report.Unavailable,
            comments = report.Comments.Count,
            coverage = report.Coverage,
        }, RunArtifacts.JsonOptions));
        request.Artifacts.Append("unit_review_comments", new
        {
            unit = unit.Id,
            unavailable = report.Unavailable,
            comments = report.Comments,
            coverage = report.Coverage,
            report = reportPath,
        });
        ctx.Observer.ReviewCommentsRecorded(unit, report, reportPath);
    }

    private async Task<ReviewCommentReport> RunCommentsReviewChunkedAsync(
        RunContext ctx, WorkUnit unit, UnitReviewInput input, string model, ChunkPlan chunkPlan, CancellationToken ct)
    {
        var request = ctx.Request;
        var chunkReports = new List<ReviewCommentReport>(chunkPlan.Chunks.Count);
        var reviewedFiles = new HashSet<string>(StringComparer.Ordinal);

        foreach (var chunk in chunkPlan.Chunks)
        {
            if (ctx.Budget.Exhausted)
            {
                return new ReviewCommentReport(unit.Id, [], model, chunkPlan.BuildCoverage(reviewedFiles, "budget exhausted"), true, "budget exhausted");
            }

            try
            {
                var prompt = UnitReviewPrompt.BuildCommentsChunk(input, chunk);
                var response = await CallArchitectAsync(request, unit.Id, CallPurposes.UnitReviewComments,
                    new ProviderRequest(model, UnitReviewPrompt.CommentsSystem, prompt, JsonOutput: true), ct);
                RecordArchitectCall(request, unit.Id, response, ctx.Budget, CallPurposes.UnitReviewComments);
                request.Artifacts.WriteLog($"{unit.Id}-review-comments-c{chunk.Index}.reply.md", response.Text);
                chunkReports.Add(UnitReviewPrompt.ParseComments(response.Text, unit.Id, response.Model));
                foreach (var f in chunk.Files)
                {
                    reviewedFiles.Add(f);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.ClientModel.ClientResultException or ArchitectShareCapException)
            {
                return new ReviewCommentReport(unit.Id, [], model, chunkPlan.BuildCoverage(reviewedFiles, ex.Message), true, ex.Message);
            }
        }

        var coverage = chunkPlan.BuildCoverage(reviewedFiles, "excluded before chunking");
        try
        {
            var mergePrompt = UnitReviewPrompt.BuildCommentsMerge(input, chunkReports, coverage);
            var mergeResponse = await CallArchitectAsync(request, unit.Id, CallPurposes.UnitReviewComments,
                new ProviderRequest(model, UnitReviewPrompt.CommentsSystem, mergePrompt, JsonOutput: true), ct);
            RecordArchitectCall(request, unit.Id, mergeResponse, ctx.Budget, CallPurposes.UnitReviewComments);
            request.Artifacts.WriteLog($"{unit.Id}-review-comments.reply.md", mergeResponse.Text);
            return UnitReviewPrompt.ParseComments(mergeResponse.Text, unit.Id, mergeResponse.Model) with { Coverage = coverage };
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.ClientModel.ClientResultException or ArchitectShareCapException)
        {
            return new ReviewCommentReport(unit.Id, [], model, coverage with { Truncated = true }, true, ex.Message);
        }
    }

    internal async Task<SuperviseReviewOutcome> RunSuperviseReviewAsync(
        RunContext ctx, WorkUnit unit, UnitState state, UnitTrack track, UnitDiff diff, List<GateResult> gateResults, string unitStart, CancellationToken ct)
    {
        var request = ctx.Request;
        var policy = request.Policy;
        var model = ArchitectModelForMode(request);
        var chunkPlan = DiffChunker.Chunk(diff.Patch, policy.Review.MaxChunkChars);
        var allPaths = chunkPlan.Files.Select(f => f.Path).ToList();
        var input = new UnitReviewInput
        {
            Plan = ctx.Plan.Current,
            Revision = ctx.Plan.Revision,
            Unit = unit,
            Diff = diff.Patch,
            Why = "supervise",
            Gates = gateResults.Select(g => $"{g.Gate}: {g.Status}").ToList(),
        };

        UnitReview review;
        if (chunkPlan.Chunks.Count > policy.Review.MaxChunksPerReview ||
            (chunkPlan.Chunks.Count == 0 && chunkPlan.PreExcluded.Count > 0))
        {
            var reason = chunkPlan.Chunks.Count > policy.Review.MaxChunksPerReview
                ? $"diff requires {chunkPlan.Chunks.Count} chunks (max_chunks_per_review is {policy.Review.MaxChunksPerReview})"
                : "every changed file exceeded max_chunk_chars";
            review = new UnitReview(UnitReviewVerdict.SplitRecommended, reason, [], model, chunkPlan.UnreviewedAll(reason));
        }
        else if (chunkPlan.Chunks.Count <= 1 && chunkPlan.PreExcluded.Count == 0)
        {
            try
            {
                var singleBudget = chunkPlan.Chunks.Count == 1
                    ? Math.Max(policy.Review.MaxChunkChars, chunkPlan.Chunks[0].Chars)
                    : policy.Review.MaxChunkChars;
                var prompt = UnitReviewPrompt.Build(input, singleBudget);
                var response = await CallArchitectAsync(request, unit.Id, CallPurposes.Review,
                    new ProviderRequest(model, UnitReviewPrompt.System, prompt, JsonOutput: true), ct);
                RecordArchitectCall(request, unit.Id, response, ctx.Budget, CallPurposes.Review);
                request.Artifacts.WriteLog($"{unit.Id}-supervise-review.reply.md", response.Text);
                var cov = new ReviewCoverage(allPaths, [], chunkPlan.Chunks.Count, Truncated: false);
                review = UnitReviewPrompt.Parse(response.Text, response.Model, unit.Id).Review with { Coverage = cov };
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.ClientModel.ClientResultException or ArchitectShareCapException)
            {
                review = new UnitReview(UnitReviewVerdict.Unavailable, ex.Message, [], model, chunkPlan.UnreviewedAll(ex.Message));
            }
        }
        else
        {
            review = await RunSuperviseReviewChunkedAsync(ctx, unit, input, model, chunkPlan, ct);
        }

        track.Review = review.Verdict;
        ledger.RecordUnitReview(new UnitReviewRecord(request.RunId, unit.Id, _clock.UtcNow, review.Verdict, review.Summary, "supervise", review.Findings));
        ledger.RecordEvent(request.RunId, _clock.UtcNow, "review_coverage", JsonSerializer.Serialize(new
        {
            kind = "unit_review",
            unit = unit.Id,
            verdict = review.Verdict.ToString(),
            coverage = review.Coverage,
        }, RunArtifacts.JsonOptions));
        ctx.Observer.ReviewFinished(unit, review, "supervise");

        switch (review.Verdict)
        {
            case UnitReviewVerdict.Approve or UnitReviewVerdict.ApproveWithWarnings:
                return new SuperviseReviewOutcome(SuperviseReviewAction.Proceed);
            case UnitReviewVerdict.SplitRecommended:
                if (CanDecomposeForMode(ctx, unit) &&
                    await DecomposeAsync(ctx, unit, new Decision(DecisionKind.Split, review.Summary), diff, gateResults, unitStart, ct) is { } splitNote)
                {
                    ledger.UpsertUnit(request.RunId, unit.Id, unit.Title, "split", state.Attempts, state.Takeovers);
                    return new SuperviseReviewOutcome(SuperviseReviewAction.Split, splitNote);
                }

                return new SuperviseReviewOutcome(SuperviseReviewAction.Proceed, review.Summary);
            case UnitReviewVerdict.Blocked:
                return new SuperviseReviewOutcome(SuperviseReviewAction.Blocked, $"review blocked unit: {review.Summary} {Findings(review)}".Trim());
            case UnitReviewVerdict.HumanDecisionRequired:
                return new SuperviseReviewOutcome(SuperviseReviewAction.PauseDecision, $"review requires human decision: {review.Summary} {Findings(review)}".Trim());
            case UnitReviewVerdict.Unavailable:
                if (policy.Review.OnUnavailable == Tokonomy.Core.Config.ReviewConfig.OnUnavailableFail)
                {
                    return new SuperviseReviewOutcome(SuperviseReviewAction.UnavailableFail, $"required review unavailable: {review.Summary}");
                }

                ctx.Observer.Warning($"Review of {unit.Id} unavailable ({review.Summary}); continuing on gates.");
                return new SuperviseReviewOutcome(SuperviseReviewAction.Proceed);
            default:
                var fb = $"Review requested changes ({review.Summary}):\n" + string.Join("\n", review.Findings.Select(f => "- " + f));
                return new SuperviseReviewOutcome(SuperviseReviewAction.RequestChanges, review.Summary, fb);
        }
    }

    private async Task<UnitReview> RunSuperviseReviewChunkedAsync(
        RunContext ctx, WorkUnit unit, UnitReviewInput input, string model, ChunkPlan chunkPlan, CancellationToken ct)
    {
        var request = ctx.Request;
        var chunkOutcomes = new List<UnitReviewChunkOutcome>(chunkPlan.Chunks.Count);
        var reviewedFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in chunkPlan.Chunks)
        {
            if (ctx.Budget.Exhausted)
            {
                return new UnitReview(UnitReviewVerdict.Unavailable, "budget exhausted", [], model, chunkPlan.BuildCoverage(reviewedFiles, "budget exhausted"));
            }

            try
            {
                var prompt = UnitReviewPrompt.BuildChunk(input, chunk);
                var response = await CallArchitectAsync(request, unit.Id, CallPurposes.Review,
                    new ProviderRequest(model, UnitReviewPrompt.System, prompt, JsonOutput: true), ct);
                RecordArchitectCall(request, unit.Id, response, ctx.Budget, CallPurposes.Review);
                chunkOutcomes.Add(new UnitReviewChunkOutcome(chunk.Index, chunk.Files, UnitReviewPrompt.Parse(response.Text, response.Model, unit.Id).Review));
                foreach (var f in chunk.Files)
                {
                    reviewedFiles.Add(f);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.ClientModel.ClientResultException or ArchitectShareCapException)
            {
                return new UnitReview(UnitReviewVerdict.Unavailable, ex.Message, [], model, chunkPlan.BuildCoverage(reviewedFiles, ex.Message));
            }
        }

        var coverage = chunkPlan.BuildCoverage(reviewedFiles, "excluded before chunking");
        try
        {
            var mergePrompt = UnitReviewPrompt.BuildMerge(input, chunkOutcomes, coverage);
            var mergeResponse = await CallArchitectAsync(request, unit.Id, CallPurposes.Review,
                new ProviderRequest(model, UnitReviewPrompt.System, mergePrompt, JsonOutput: true), ct);
            RecordArchitectCall(request, unit.Id, mergeResponse, ctx.Budget, CallPurposes.Review);
            return UnitReviewPrompt.Parse(mergeResponse.Text, mergeResponse.Model, unit.Id).Review with { Coverage = coverage };
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.ClientModel.ClientResultException or ArchitectShareCapException)
        {
            return new UnitReview(UnitReviewVerdict.Unavailable, ex.Message, [], model, coverage with { Truncated = true });
        }
    }

    internal async Task<ExtraTestsOutcome> RunExtraTestsAsync(
        RunContext ctx, WorkUnit unit, string unitStart, UnitDiff diff, CancellationToken ct)
    {
        var request = ctx.Request;
        var policy = request.Policy;
        var (model, archEffort) = EffectiveArchitect(request);
        var extraPolicy = (request.ExtraTests ?? (ExtraTestsPolicies.TryParse(policy.ExtraTests, out var parsed)
            ? parsed
            : ExtraTestsPolicy.RiskyUnits)).ToWire();

        if (architect is null || ctx.Budget.Exhausted)
        {
            return new ExtraTestsOutcome(false, [], null);
        }

        var repoFiles = await ListRepoFilesAsync(ctx.Workspace.Path, ct);
        var existingTests = repoFiles.Where(f =>
            f.Contains("test", StringComparison.OrdinalIgnoreCase) ||
            f.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase) ||
            f.EndsWith("_test.py", StringComparison.OrdinalIgnoreCase) ||
            f.EndsWith(".test.ts", StringComparison.OrdinalIgnoreCase)).ToList();

        var prompt = ExtraTestsPrompt.Build(ctx.Plan.Current, unit, diff.Patch, existingTests);
        ProviderResponse response;
        try
        {
            response = await CallArchitectAsync(request, unit.Id, CallPurposes.ExtraTests,
                new ProviderRequest(model, ExtraTestsPrompt.System, prompt, JsonOutput: true), ct);
            RecordArchitectCall(request, unit.Id, response, ctx.Budget, CallPurposes.ExtraTests);
            request.Artifacts.WriteLog($"{unit.Id}-extra-tests.reply.md", response.Text);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.ClientModel.ClientResultException or ArchitectShareCapException)
        {
            ctx.Observer.Warning($"Extra tests skipped for {unit.Id}: {ex.Message}");
            return new ExtraTestsOutcome(false, [], null);
        }

        var protectedGlobs = Supervisor.BuiltInProtectedPaths.Concat(policy.Escalation.ProtectedPaths).ToList();
        var validRequirements = ctx.Plan.Current.AllRequirementIds();
        var (accepted, dropped) = ExtraTestsPrompt.ParseAndValidate(response.Text, validRequirements, protectedGlobs, ctx.AcceptanceDir);

        foreach (var test in accepted)
        {
            try
            {
                var full = WorktreeGuard.ResolveInside(ctx.Workspace.Path, test.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, test.Content.ReplaceLineEndings("\n"), new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WorktreeEscapeException)
            {
                dropped = [.. dropped, new DroppedExtraTest(test.Name, test.Behavior, test.Requirement, $"could not write test file '{test.Path}': {ex.Message}")];
                accepted = accepted.Where(a => !string.Equals(a.Path, test.Path, StringComparison.OrdinalIgnoreCase)).ToList();
            }
        }

        List<GateResult> gateResults = [];
        if (accepted.Count > 0)
        {
            var afterDiff = await ctx.Workspace.DiffAsync(unitStart, ct);
            (gateResults, _) = await RunGatesAsync(request, $"{unit.Id}-extra-tests", ctx.Workspace.Path, afterDiff, ctx.Gates, ctx.Baseline, ctx.Locks, ct);
        }

        var report = new ExtraTestsReport(unit.Id, extraPolicy, Ran: true, accepted, dropped, gateResults, response.Model, archEffort);
        string? reportPath = null;
        if (accepted.Count > 0 || dropped.Count > 0)
        {
            reportPath = ctx.Reports.WriteExtraTests(report, _clock.UtcNow);
            UpdateUnitReportPath(ctx, unit.Id, extraTestsReport: reportPath);
            request.Artifacts.Append("extra_tests", new
            {
                unit = unit.Id,
                accepted = accepted.Select(a => new { a.Name, a.Requirement, a.Path }),
                dropped,
                gates = gateResults.Select(g => new { g.Gate, g.Status }),
                report = reportPath,
            });
            ctx.Observer.ExtraTestsFinished(unit, report, reportPath);
        }

        return new ExtraTestsOutcome(gateResults.Any(g => g.Blocking), gateResults, report);
    }

    internal async Task<(BlockedUnitRef Ref, string ReportPath)> PreserveBlockedUnitAsync(
        RunContext ctx,
        WorkUnit unit,
        int attempts,
        string reason,
        IReadOnlyList<GateResult> lastGates,
        UnitDiff diff,
        string unitStart,
        string sideBranch,
        bool useStrongModel,
        CancellationToken ct)
    {
        var request = ctx.Request;
        var (archModel, archEffort) = EffectiveArchitect(request);
        var (workModel, workEffort) = EffectiveWorker(request);
        var modelLabel = useStrongModel
            ? ThinkingEfforts.FormatModel(archModel, archEffort)
            : ThinkingEfforts.FormatModel(workModel, workEffort);
        var fallback = new FailureReportContent
        {
            WrittenBy = $"model ({modelLabel}) — narrative unavailable; using Tokonomy recorded facts",
            Deliverable = unit.Objective ?? unit.Spec,
            Implemented = diff.ChangedPaths.Count > 0 ? "Modified: " + string.Join(", ", diff.ChangedPaths) : "No files modified.",
            Missing = "Unit failed to pass gates.",
            FailedGates = lastGates.Where(g => g.Blocking).Select(g => $"{g.Gate}: {g.Status}").ToList(),
            Tried = $"{attempts} attempt(s): {reason}",
            FailureLocation = diff.ChangedPaths.Count > 0 ? string.Join(", ", diff.ChangedPaths) : "(none)",
            RootCause = reason,
            RecommendedNextSteps = [$"Inspect branch {sideBranch} and resolve failing checks."],
            DownstreamConsequences = string.Join(", ", ctx.Plan.Current.Units.Where(u => u.DependsOn.Contains(unit.Id, StringComparer.Ordinal)).Select(u => u.Id)),
        };

        FailureReportContent narrative = fallback;
        if (architect is not null && !ctx.Budget.Exhausted)
        {
            try
            {
                var prompt = FailureReportPrompt.Build(ctx.Plan.Current, unit, attempts, reason, lastGates, diff.Patch);
                var callModel = ArchitectModelForMode(request);
                var response = await CallArchitectAsync(request, unit.Id, CallPurposes.FailureReport,
                    new ProviderRequest(callModel, FailureReportPrompt.System, prompt, JsonOutput: true), ct);
                RecordArchitectCall(request, unit.Id, response, ctx.Budget, CallPurposes.FailureReport);
                narrative = FailureReportPrompt.Parse(response.Text, $"model ({modelLabel})", fallback);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.ClientModel.ClientResultException or ArchitectShareCapException)
            {
                narrative = fallback;
            }
        }

        var sha = await ctx.Workspace.CommitSideBranchAsync(
            sideBranch, unitStart, $"tokonomy({unit.Id}): partial work (blocked)", ct, ctx.Watch.KnownLinks);

        var unitUsd = GetUnitSpend(request.RunId, unit.Id);
        var facts = new UnitFailureFacts(
            unit.Id, unit.Title, attempts, reason, sideBranch, sha,
            diff.ChangedPaths, diff.AddedLines, diff.DeletedLines, unitUsd, lastGates);
        var reportPath = ctx.Reports.WriteFailureReport(narrative, facts, _clock.UtcNow);
        UpdateUnitReportPath(ctx, unit.Id, failureReport: reportPath);

        var blockedRef = new BlockedUnitRef(unit.Id, sideBranch, sha, reason);
        ctx.BlockedBranches.RemoveAll(b => string.Equals(b.UnitId, unit.Id, StringComparison.Ordinal));
        ctx.BlockedBranches.Add(blockedRef);
        request.Artifacts.Append("unit_blocked", new { unit = unit.Id, branch = sideBranch, sha, reason, report = reportPath });
        ctx.Observer.UnitBlocked(unit, blockedRef, reportPath);
        return (blockedRef, reportPath);
    }

    private async Task<(bool Paused, bool Stopped, string? Error)> HandleBlockedDependenciesAsync(
        RunContext ctx, List<UnitOutcome> units, CancellationToken ct)
    {
        while (ctx.Plan.NextPending() is null && ctx.Plan.NextBlockedDependent() is { } pair)
        {
            var (unit, blockedDeps) = pair;
            var depList = string.Join(", ", blockedDeps);
            var existingAnswer = ctx.AnsweredDecisions.FirstOrDefault(r =>
                r.Decision.Type == DecisionType.BlockedDependency &&
                r.Decision.UnitId == unit.Id &&
                r.Answer is not null &&
                !ctx.ConsumedDecisions.Contains(r.Decision.Id));

            DecisionAnswer? answer;
            if (existingAnswer is not null)
            {
                ctx.ConsumedDecisions.Add(existingAnswer.Decision.Id);
                answer = existingAnswer.Answer;
            }
            else
            {
                var decision = new PendingDecision(
                    NextDecisionId(ctx),
                    ctx.Request.RunId,
                    unit.Id,
                    DecisionType.BlockedDependency,
                    $"{unit.Id} depends on {depList}, which is blocked. Skip {unit.Id} too / stop the run.",
                    [
                        new DecisionOption("skip", $"Skip {unit.Id} too", "Mark unit blocked due to dependency and continue remaining independent units"),
                        new DecisionOption("stop", "Stop the run", "Stop execution now"),
                    ],
                    DefaultOptionId: null,
                    SecuritySensitive: false,
                    _clock.UtcNow,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["blocked_dependencies"] = depList });

                answer = await RaiseDecisionAsync(ctx, decision, attemptPatch: null, unit.Id, unitStart: null, ct);
                if (answer is null)
                {
                    return (true, false, $"needs a decision ({decision.Id}): {decision.Context}");
                }
            }

            if (string.Equals(answer!.OptionId, "skip", StringComparison.OrdinalIgnoreCase))
            {
                var reason = $"blocked by dependency: {depList}";
                var narrative = new FailureReportContent
                {
                    WrittenBy = "tokonomy",
                    Deliverable = unit.Objective ?? unit.Spec,
                    Implemented = "Not started (dependency blocked).",
                    Missing = unit.Title,
                    RootCause = reason,
                    RecommendedNextSteps = [$"Unblock {depList} first, then re-run {unit.Id}."],
                    DownstreamConsequences = string.Join(", ", ctx.Plan.Current.Units.Where(u => u.DependsOn.Contains(unit.Id, StringComparer.Ordinal)).Select(u => u.Id)),
                };
                var reportPath = ctx.Reports.WriteFailureReport(
                    narrative,
                    new UnitFailureFacts(unit.Id, unit.Title, 0, reason, "", "", [], 0, 0, 0m, []),
                    _clock.UtcNow);
                UpdateUnitReportPath(ctx, unit.Id, failureReport: reportPath);

                ctx.Plan.MarkBlocked(unit.Id);
                ledger.UpsertUnit(ctx.Request.RunId, unit.Id, unit.Title, "blocked", 0, 0);
                units.Add(new UnitOutcome(unit.Id, UnitOutcome.Blocked, 0, reason) { FailureReport = reportPath });
                SavePlanState(ctx);
                SaveRunState(ctx, RunPhases.Idle);
                continue;
            }

            ctx.Plan.MarkFailed(unit.Id);
            SavePlanState(ctx);
            SaveRunState(ctx, RunPhases.Finished);
            return (false, true, $"{unit.Id}: stopped because dependency {depList} is blocked");
        }

        return (false, false, null);
    }

    private async Task<(bool Paused, string? Error)> HandleEndOfRunBugOfferAsync(
        RunContext ctx, List<UnitOutcome> units, CancellationToken ct)
    {
        var confirmed = new List<(string BugId, string UnitId, ReviewComment Comment)>();
        var manual = new List<BugFindingEntry>();
        var bugSeq = 1;
        var manualSeq = 1;

        foreach (var entry in ctx.ReviewComments)
        {
            if (entry.Comment.IsConfirmedBug)
            {
                confirmed.Add(($"B{bugSeq++}", entry.UnitId, entry.Comment));
            }
            else if (entry.Comment.Severity == ReviewComment.SeverityBug ||
                     ((entry.Comment.Severity is ReviewComment.SeverityRisk or ReviewComment.SeverityMissingTest) &&
                      entry.Comment.Confidence is ReviewComment.ConfidenceHigh or ReviewComment.ConfidenceMedium))
            {
                manual.Add(new BugFindingEntry(
                    $"M{manualSeq++}", entry.UnitId, entry.Comment.File, entry.Comment.Line,
                    entry.Comment.Confidence, entry.Comment.Text, "manual_investigation"));
            }
        }

        if (confirmed.Count == 0)
        {
            ctx.ReviewSummary = new ReviewSummaryReport([], [], [], manual);
            return (false, null);
        }

        var existingAnswer = ctx.AnsweredDecisions.FirstOrDefault(r =>
            r.Decision.Type == DecisionType.ReviewFindings &&
            r.Answer is not null &&
            !ctx.ConsumedDecisions.Contains(r.Decision.Id));

        DecisionAnswer? answer;
        if (existingAnswer is not null)
        {
            ctx.ConsumedDecisions.Add(existingAnswer.Decision.Id);
            answer = existingAnswer.Answer;
        }
        else
        {
            var estOne = EstimateStrongCost(ctx.Request);
            var estAll = estOne is { } e ? e * confirmed.Count : (decimal?)null;
            var summaryLines = confirmed.Select(b =>
                $"- {b.BugId} ({b.UnitId}, {b.Comment.File}{(b.Comment.Line is { } l ? $":{l}" : "")}, {b.Comment.Confidence}): {b.Comment.Text}");
            var meta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["bugs"] = JsonSerializer.Serialize(confirmed.Select(b => new
                {
                    id = b.BugId,
                    unit = b.UnitId,
                    file = b.Comment.File,
                    line = b.Comment.Line,
                    confidence = b.Comment.Confidence,
                    text = b.Comment.Text,
                }), RunArtifacts.JsonOptions),
            };
            var decision = new PendingDecision(
                NextDecisionId(ctx),
                ctx.Request.RunId,
                UnitId: null,
                DecisionType.ReviewFindings,
                $"Review found {confirmed.Count} confirmed bug(s):\n{string.Join("\n", summaryLines)}",
                [
                    new DecisionOption("fix_all", $"Fix all {confirmed.Count} confirmed bug(s) now", "Strong model builds one fix commit per bug on this run branch", estAll),
                    new DecisionOption("pick", "Pick bugs to fix", "Choose specific bug IDs (B1, B2, ...) to fix now", estOne),
                    new DecisionOption("defer", "Save findings and fix later", "Record bugs in the run report without editing code now"),
                    new DecisionOption("ignore", "Ignore and finish", "Mark findings ignored and finish run"),
                ],
                DefaultOptionId: "defer",
                SecuritySensitive: false,
                _clock.UtcNow,
                meta);

            answer = await RaiseDecisionAsync(ctx, decision, attemptPatch: null, unitId: null, unitStart: null, ct);
            if (answer is null)
            {
                SaveRunState(ctx, RunPhases.ReviewFindings);
                return (true, $"needs a decision ({decision.Id}): end-of-run review found {confirmed.Count} bug(s)");
            }
        }

        List<(string BugId, string UnitId, ReviewComment Comment)> toFix = [];
        var deferredStatus = "deferred";
        switch (answer!.OptionId)
        {
            case "fix_all":
                toFix = confirmed;
                break;
            case "pick":
                var pickedIds = (answer.Detail ?? "")
                    .Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                toFix = confirmed.Where(b => pickedIds.Contains(b.BugId)).ToList();
                break;
            case "ignore":
                deferredStatus = "ignored";
                break;
            default:
                deferredStatus = "deferred";
                break;
        }

        var fixedBugs = new List<BugFindingEntry>();
        var remainingBugs = new List<BugFindingEntry>();
        var foundBugs = confirmed.Select(b => new BugFindingEntry(b.BugId, b.UnitId, b.Comment.File, b.Comment.Line, b.Comment.Confidence, b.Comment.Text, "found")).ToList();

        var loop = new UnitStepLoop(this);
        var fixIndex = 1;
        foreach (var bug in confirmed)
        {
            if (!toFix.Contains(bug))
            {
                remainingBugs.Add(new BugFindingEntry(bug.BugId, bug.UnitId, bug.Comment.File, bug.Comment.Line, bug.Comment.Confidence, bug.Comment.Text, deferredStatus));
                continue;
            }

            var fixId = $"F{fixIndex++}";
            var loc = string.IsNullOrWhiteSpace(bug.Comment.File) ? "" : bug.Comment.Line is { } ln ? $" in {bug.Comment.File}:{ln}" : $" in {bug.Comment.File}";
            var fixUnit = new WorkUnit
            {
                Id = fixId,
                Title = $"Fix {bug.BugId} from {bug.UnitId}",
                Objective = $"Fix confirmed bug {bug.BugId}{loc}: {bug.Comment.Text}",
                Spec = $"Confirmed bug {bug.BugId} raised during review of {bug.UnitId}{loc}:\n{bug.Comment.Text}\nFix only this bug cleanly without breaking existing functionality.",
                Files = string.IsNullOrWhiteSpace(bug.Comment.File) ? [] : [bug.Comment.File],
                Acceptance = [$"Fix {bug.BugId}{loc} passes all project gates."],
            };
            var outcome = await loop.RunSyntheticUnitAsync(ctx, Mode.Solo with { UsesCommentsReview = true }, fixUnit, isBugFixUnit: true, ct);
            units.Add(outcome);
            if (outcome.Status == UnitOutcome.Accepted)
            {
                fixedBugs.Add(new BugFindingEntry(bug.BugId, bug.UnitId, bug.Comment.File, bug.Comment.Line, bug.Comment.Confidence, bug.Comment.Text, "fixed", fixId));
            }
            else
            {
                remainingBugs.Add(new BugFindingEntry(bug.BugId, bug.UnitId, bug.Comment.File, bug.Comment.Line, bug.Comment.Confidence, bug.Comment.Text, "fix_failed", fixId));
            }
        }

        ctx.ReviewSummary = new ReviewSummaryReport(foundBugs, fixedBugs, remainingBugs, manual);
        return (false, null);
    }

    private (string JsonPath, string MarkdownPath) WriteRunSummaryReport(
        RunContext ctx, RunStatus status, string headSha, List<UnitOutcome> units)
    {
        var request = ctx.Request;
        var summary = ledger.GetSummary(request.RunId);
        var decisions = ledger.ListDecisions(request.RunId);
        var (gitName, gitEmail) = request.Policy.Reports.IncludeGitIdentity ? ctx.Audit.ReadGitIdentityClaim() : (null, null);
        var identity = string.Join(" ", new[] { gitName, gitEmail is null ? null : $"<{gitEmail}>" }.Where(s => !string.IsNullOrWhiteSpace(s)));

        var blockedById = ctx.BlockedBranches.ToDictionary(b => b.UnitId, StringComparer.Ordinal);
        var outcomeById = units.ToDictionary(u => u.UnitId, StringComparer.Ordinal);
        var reportUnits = new List<RunReportUnitEntry>();
        foreach (var unit in ctx.Plan.Current.Units)
        {
            outcomeById.TryGetValue(unit.Id, out var uo);
            ctx.UnitReportPaths.TryGetValue(unit.Id, out var paths);
            blockedById.TryGetValue(unit.Id, out var blk);
            var st = uo?.Status ?? ctx.Plan.ProgressOf(unit.Id).ToString().ToLowerInvariant();
            reportUnits.Add(new RunReportUnitEntry
            {
                UnitId = unit.Id,
                Title = unit.Title,
                Status = st,
                Attempts = uo?.Attempts ?? 0,
                Takeovers = 0,
                Reason = uo?.Reason ?? "",
                BlockedBranch = uo?.BlockedBranch ?? blk?.Branch,
                BlockedSha = uo?.BlockedSha ?? blk?.Sha,
                ReviewReport = uo?.ReviewReport ?? paths.ReviewReport,
                FailureReport = uo?.FailureReport ?? paths.FailureReport,
                ExtraTestsReport = uo?.ExtraTestsReport ?? paths.ExtraTestsReport,
            });
        }

        // Also include any synthetic bug-fix units (F1, F2, ...) if executed.
        foreach (var uo in units.Where(u => !ctx.Plan.Contains(u.UnitId)))
        {
            ctx.UnitReportPaths.TryGetValue(uo.UnitId, out var paths);
            reportUnits.Add(new RunReportUnitEntry
            {
                UnitId = uo.UnitId,
                Title = $"Fix unit {uo.UnitId}",
                Status = uo.Status,
                Attempts = uo.Attempts,
                Reason = uo.Reason,
                BlockedBranch = uo.BlockedBranch,
                BlockedSha = uo.BlockedSha,
                ReviewReport = uo.ReviewReport ?? paths.ReviewReport,
                FailureReport = uo.FailureReport ?? paths.FailureReport,
                ExtraTestsReport = uo.ExtraTestsReport ?? paths.ExtraTestsReport,
            });
        }

        var tiers = summary?.Tiers ?? [];
        var purposes = summary?.Purposes ?? [];
        var meteredUsd = tiers.Where(t => !t.AnyEstimated).Sum(t => t.Usd);
        var estimatedUsd = tiers.Where(t => t.AnyEstimated).Sum(t => t.Usd);
        var totalUsd = summary?.Run.TotalUsd ?? ctx.Budget.Spent;
        var decisionEntries = decisions.Select(d => new RunReportDecisionEntry(
            d.Decision.Id,
            d.Decision.Type.ToString(),
            d.Decision.UnitId,
            d.Answer?.OptionId,
            d.Answer?.Source.Display(request.Policy.Reports.IncludeGitIdentity, identity) ?? "pending",
            d.Answer?.Answered ?? d.Decision.Created)).ToList();

        var (archModel, archEffort) = EffectiveArchitect(request);
        var (workModel, workEffort) = ctx.Mode?.WorkerIsStrong == true ? (archModel, archEffort) : EffectiveWorker(request);
        var doc = new RunSummaryDocument
        {
            RunId = request.RunId,
            Task = request.Contract.Task,
            Mode = ctx.Mode?.Id,
            Strategy = ctx.Mode?.Id ?? ledger.GetRun(request.RunId)?.Strategy ?? (request.RawPrompt ? "direct" : "cheap-alone"),
            ArchitectModel = summary?.Run.ArchitectModel ?? archModel,
            ArchitectEffort = summary?.Run.ArchitectEffort ?? archEffort,
            WorkerModel = summary?.Run.WorkerModel ?? workModel,
            WorkerEffort = summary?.Run.WorkerEffort ?? workEffort,
            Status = RunReports.MapMachineStatus(status),
            ExitCode = status switch
            {
                RunStatus.Pass => 0,
                RunStatus.PassWithBlocked => 2,
                RunStatus.AwaitingDecision => 3,
                _ => 1,
            },
            Branch = ctx.Workspace.Branch,
            BaseSha = request.BaseSha,
            HeadSha = headSha,
            DirtyWorkspaceChoice = ctx.DirtyWorkspaceChoice,
            ExecutorVerification = ctx.ExecutorVerificationStatus,
            ExecutorConsent = ctx.ExecutorConsentDetail,
            GeneratedAt = _clock.UtcNow,
            Costs = new RunReportCostEntry(
                totalUsd,
                meteredUsd,
                estimatedUsd,
                summary?.Run.CostSource == CostSource.Unknown,
                tiers,
                purposes),
            Units = reportUnits,
            Decisions = decisionEntries,
            ReviewSummary = ctx.ReviewSummary,
        };

        return ctx.Reports.WriteRunSummary(doc);
    }

    private decimal GetUnitSpend(string runId, string unitId) =>
        ledger.GetUnitSpend(runId, unitId);

    private static void UpdateUnitReportPath(
        RunContext ctx, string unitId, string? reviewReport = null, string? failureReport = null, string? extraTestsReport = null)
    {
        ctx.UnitReportPaths.TryGetValue(unitId, out var existing);
        ctx.UnitReportPaths[unitId] = (
            reviewReport ?? existing.ReviewReport,
            failureReport ?? existing.FailureReport,
            extraTestsReport ?? existing.ExtraTestsReport);
    }
}
