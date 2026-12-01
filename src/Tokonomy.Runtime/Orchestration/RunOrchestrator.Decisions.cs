using System.Globalization;
using System.Text;
using System.Text.Json;
using Tokonomy.Core.Abstractions;
using Tokonomy.Core.Config;
using Tokonomy.Core.Decisions;
using Tokonomy.Core.Model;
using Tokonomy.Core.Supervision;
using Tokonomy.Runtime.Decisions;
using Tokonomy.Runtime.Executors;
using Tokonomy.Runtime.Gates.Isolation;
using Tokonomy.Runtime.Git;

namespace Tokonomy.Runtime.Orchestration;

public sealed partial class RunOrchestrator
{
    private enum DecisionLoopAction
    {
        Paused,
        Approved,
        Retry,
        Stop,
    }

    private sealed record DecisionLoopStep(DecisionLoopAction Action, string Note, string? Feedback = null);

    internal sealed record DecisionResumeStep(bool Failed, bool Accepted, string Note, string? Feedback, bool AllowDeps);

    internal sealed record ShellApprovalStep(bool Paused, bool Stopped, string? Reason, ShellGrant Grant);

    private string NextDecisionId(RunContext ctx)
    {
        ctx.DecisionSequence = Math.Max(ctx.DecisionSequence, ledger.ListDecisions(ctx.Request.RunId).Count) + 1;
        return string.Create(CultureInfo.InvariantCulture, $"dec_{ctx.Request.RunId}_{ctx.DecisionSequence}");
    }

    private async Task<DecisionAnswer?> RaiseDecisionAsync(
        RunContext ctx, PendingDecision decision, string? attemptPatch, string? unitId, string? unitStart, CancellationToken ct)
    {
        var request = ctx.Request;
        var patchRelative = string.Empty;
        if (!string.IsNullOrEmpty(attemptPatch))
        {
            patchRelative = Path.Combine("decisions", $"{decision.Id}.patch");
            var full = Path.Combine(request.Artifacts.Directory, patchRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, attemptPatch.ReplaceLineEndings("\n"), new UTF8Encoding(false), ct);
        }

        if (patchRelative.Length > 0)
        {
            var meta = new Dictionary<string, string>(decision.Metadata ?? new Dictionary<string, string>(), StringComparer.Ordinal)
            {
                ["patch_file"] = patchRelative,
            };
            decision = decision with { Metadata = meta };
        }

        ledger.RecordPendingDecision(decision);
        ctx.Audit.RecordCreated(decision);
        ledger.RecordEvent(request.RunId, _clock.UtcNow, "decision_requested", JsonSerializer.Serialize(new
        {
            decision_id = decision.Id,
            unit_id = decision.UnitId,
            type = decision.Type.ToString(),
            security_sensitive = DecisionSecurity.IsSecuritySensitive(decision),
        }, RunArtifacts.JsonOptions));
        request.Artifacts.Append("decision_requested", new { decision.Id, decision.UnitId, type = decision.Type.ToString(), decision.Context });

        var answer = await _decisionGate.RequestAsync(decision, ct);
        if (answer is null)
        {
            if (unitStart is not null)
            {
                await ctx.Workspace.ResetAsync(unitStart, CancellationToken.None, ctx.Watch.KnownLinks);
            }

            ctx.PendingDecisionId = decision.Id;
            if (unitId is not null)
            {
                ledger.UpsertUnit(request.RunId, unitId, ctx.Plan.Unit(unitId).Title, "awaiting_decision",
                    ctx.History.TryGetValue(unitId, out var h) ? h.Attempts : 0,
                    ctx.History.TryGetValue(unitId, out var h2) ? h2.Takeovers : 0);
            }

            SavePlanState(ctx);
            SaveRunState(ctx, RunPhases.AwaitingDecision, unitId, unitStart);
            return null;
        }

        ledger.RecordDecisionAnswer(answer);
        ctx.ConsumedDecisions.Add(decision.Id);
        var (gitName, gitEmail) = request.Policy.Reports.IncludeGitIdentity ? ctx.Audit.ReadGitIdentityClaim() : (null, null);
        var identity = string.Join(" ", new[] { gitName, gitEmail is null ? null : $"<{gitEmail}>" }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var sourceDisplay = answer.Source.Display(request.Policy.Reports.IncludeGitIdentity, identity);
        ctx.Audit.RecordAnswered(decision, answer, "answered");
        ledger.RecordEvent(request.RunId, _clock.UtcNow, "decision_answered", JsonSerializer.Serialize(new
        {
            decision_id = decision.Id,
            option_id = answer.OptionId,
            source = sourceDisplay,
        }, RunArtifacts.JsonOptions));
        request.Artifacts.Append("decision_answered", new { decision.Id, answer.OptionId, source = sourceDisplay });
        return answer;
    }

    private async Task<ShellApprovalStep> EnsureShellApprovalsAsync(RunContext ctx, WorkUnit unit, string unitStart, CancellationToken ct)
    {
        var request = ctx.Request;
        if (request.RawPrompt || unit.ShellNeeds.Count == 0 || request.Executor.Permissions.AllowAllCommands)
        {
            return new ShellApprovalStep(false, false, null, ShellGrant.None);
        }

        var commands = unit.ShellNeeds.Select(c => c.Trim()).Where(c => c.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var enforcement = ShellAccess.Enforcement(request.Executor);
        var approved = new List<string>();
        foreach (var cmd in commands)
        {
            var existing = ctx.AnsweredDecisions.FirstOrDefault(r =>
                r.Decision.Type == DecisionType.ShellApproval &&
                r.Decision.UnitId == unit.Id &&
                r.Decision.Metadata is { } m &&
                m.TryGetValue("command", out var recordedCmd) &&
                string.Equals(recordedCmd, cmd, StringComparison.Ordinal));

            DecisionAnswer? answer = existing?.Answer;
            if (answer is null)
            {
                var decision = new PendingDecision(
                    NextDecisionId(ctx),
                    request.RunId,
                    unit.Id,
                    DecisionType.ShellApproval,
                    $"Unit {unit.Id} ({unit.Title}) requests shell permission for command `{cmd}` (enforcement: {enforcement}).",
                    [
                        new DecisionOption("approve", $"Allow `{cmd}` for {unit.Id}", $"Worker in {unit.Id} may run `{cmd}` (per-command grant)"),
                        new DecisionOption("deny_no_shell", $"Deny `{cmd}` (run without it)", "Worker attempts the unit with no grant for this command"),
                        new DecisionOption("stop", "Stop run", "Fail the unit and stop execution"),
                    ],
                    DefaultOptionId: null,
                    SecuritySensitive: true,
                    _clock.UtcNow,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["repo"] = request.RepoRoot,
                        ["unit"] = unit.Id,
                        ["command"] = cmd,
                        ["executor"] = request.ExecutorName,
                        ["enforcement"] = enforcement.ToString(),
                    });
                answer = await RaiseDecisionAsync(ctx, decision, attemptPatch: null, unit.Id, unitStart, ct);
                if (answer is null)
                {
                    return new ShellApprovalStep(true, false, $"needs a human decision ({decision.Id}): {decision.Context}", ShellGrant.None);
                }
            }
            else if (!ctx.ConsumedDecisions.Contains(existing!.Decision.Id))
            {
                ctx.ConsumedDecisions.Add(existing.Decision.Id);
            }

            switch (answer.OptionId)
            {
                case "approve":
                    approved.Add(cmd);
                    break;
                case "stop":
                    return new ShellApprovalStep(false, true, $"shell permission '{cmd}' denied (stop)", ShellGrant.None);
            }
        }

        return new ShellApprovalStep(false, false, null, ShellGrant.Of(approved));
    }

    private async Task<DecisionResumeStep?> TryResumeAnsweredHumanDecisionAsync(
        RunContext ctx, WorkUnit unit, UnitState state, UnitTrack track, string unitStart,
        HashSet<string> approvedProtectedPaths, CancellationToken ct)
    {
        var pending = ctx.AnsweredDecisions.FirstOrDefault(r =>
            r.Decision.UnitId == unit.Id &&
            r.Answer is not null &&
            r.Decision.Type is DecisionType.ProtectedPath or DecisionType.NewDependency or DecisionType.HumanReview &&
            !ctx.ConsumedDecisions.Contains(r.Decision.Id));
        if (pending is null)
        {
            return null;
        }

        ctx.ConsumedDecisions.Add(pending.Decision.Id);
        var answer = pending.Answer!;
        if (string.Equals(answer.OptionId, "stop", StringComparison.OrdinalIgnoreCase))
        {
            return new DecisionResumeStep(Failed: true, Accepted: false, Note: $"human stopped {unit.Id} on decision {pending.Decision.Id}", Feedback: null, AllowDeps: false);
        }

        if (string.Equals(answer.OptionId, "retry", StringComparison.OrdinalIgnoreCase))
        {
            var reason = string.IsNullOrWhiteSpace(answer.Detail)
                ? $"Human rejected the previous attempt ({pending.Decision.Context}). Solve the unit another way."
                : $"Human feedback ({pending.Decision.Type}): {answer.Detail}";
            return new DecisionResumeStep(Failed: false, Accepted: false, Note: "retrying after decision", Feedback: reason, AllowDeps: false);
        }

        var allowDeps = pending.Decision.Type == DecisionType.NewDependency;
        if (pending.Decision.Type == DecisionType.ProtectedPath &&
            pending.Decision.Metadata is { } meta &&
            meta.TryGetValue("paths", out var pathsJson))
        {
            foreach (var p in JsonSerializer.Deserialize<List<string>>(pathsJson) ?? [])
            {
                approvedProtectedPaths.Add(p);
            }
        }

        var patchPath = pending.Decision.Metadata?.TryGetValue("patch_file", out var rel) == true
            ? Path.Combine(ctx.Request.Artifacts.Directory, rel)
            : null;
        if (patchPath is not null && File.Exists(patchPath))
        {
            await ctx.Workspace.ApplyPatchAsync(patchPath, ct);
        }

        var diff = await ctx.Workspace.DiffAsync(unitStart, ct);
        if (diff.ChangedPaths.Count == 0)
        {
            return new DecisionResumeStep(Failed: false, Accepted: false, Note: "approved", Feedback: answer.Detail, AllowDeps: allowDeps);
        }

        var (gateResults, _) = await RunGatesAsync(ctx.Request, $"{unit.Id}-dec", ctx.Workspace.Path, diff, ctx.Gates, ctx.Baseline, ctx.Locks, ct,
            ctx.Adaptive ? ctx.Plan.LessonsFor(unit.Id) : []);
        if (gateResults.Any(g => g.Blocking))
        {
            return new DecisionResumeStep(Failed: false, Accepted: false, Note: "approved but gates failed",
                Feedback: BriefWriter.Feedback("Approved human decision, but checks failed", gateResults), AllowDeps: allowDeps);
        }

        if (ctx.Adaptive && architect is not null && pending.Decision.Type != DecisionType.HumanReview)
        {
            var deviation = PlanDeviation.Detect(unit, diff.ChangedPaths, ctx.AcceptanceDir);
            var verdict = await ReviewAsync(ctx, unit, state, track, null, diff, gateResults, deviation, unitStart, ct);
            if (verdict.Kind == StepKind.Resume)
            {
                return new DecisionResumeStep(Failed: false, Accepted: false, Note: "approved; review asked changes", Feedback: verdict.Feedback, AllowDeps: allowDeps);
            }

            if (verdict.Kind is StepKind.Failed or StepKind.Human or StepKind.Replaced)
            {
                await ctx.Workspace.ResetAsync(unitStart, CancellationToken.None, ctx.Watch.KnownLinks);
                return new DecisionResumeStep(Failed: true, Accepted: false, Note: verdict.Note, Feedback: null, AllowDeps: allowDeps);
            }
        }

        await ctx.Workspace.CommitAsync($"tokonomy({unit.Id}): {unit.Title}", ct);
        return new DecisionResumeStep(Failed: false, Accepted: true, Note: $"accepted after human approval ({pending.Decision.Id})", Feedback: null, AllowDeps: allowDeps);
    }

    private async Task<DecisionLoopStep> HandleHumanDecisionInLoopAsync(
        RunContext ctx, WorkUnit unit, DecisionType type, string contextText,
        UnitDiff diff, string unitStart, HashSet<string> approvedProtectedPaths, CancellationToken ct)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["unit_start"] = unitStart,
        };
        if (type == DecisionType.ProtectedPath)
        {
            metadata["paths"] = JsonSerializer.Serialize(diff.ChangedPaths);
        }

        var decision = new PendingDecision(
            NextDecisionId(ctx),
            ctx.Request.RunId,
            unit.Id,
            type,
            contextText,
            [
                new DecisionOption("approve", "Approve and keep this change", "Accept the guarded/protected change for this unit"),
                new DecisionOption("retry", "Reject and retry unit", "Discard this attempt and ask the worker to try another approach"),
                new DecisionOption("stop", "Stop unit", "Discard this attempt and stop the unit as failed"),
            ],
            DefaultOptionId: null,
            SecuritySensitive: true,
            _clock.UtcNow,
            metadata);

        var answer = await RaiseDecisionAsync(ctx, decision, diff.Patch, unit.Id, unitStart, ct);
        if (answer is null)
        {
            return new DecisionLoopStep(DecisionLoopAction.Paused, $"needs a human decision ({decision.Id}): {contextText}");
        }

        switch (answer.OptionId)
        {
            case "approve":
                if (type == DecisionType.ProtectedPath)
                {
                    foreach (var p in diff.ChangedPaths)
                    {
                        approvedProtectedPaths.Add(p);
                    }
                }

                return new DecisionLoopStep(DecisionLoopAction.Approved, $"approved by {answer.Source.Display()} ({decision.Id})");
            case "retry":
                await ctx.Workspace.ResetAsync(unitStart, CancellationToken.None, ctx.Watch.KnownLinks);
                return new DecisionLoopStep(
                    DecisionLoopAction.Retry,
                    $"rejected by {answer.Source.Display()}",
                    string.IsNullOrWhiteSpace(answer.Detail)
                        ? $"Human rejected the previous attempt ({contextText}). Solve without it."
                        : $"Human feedback ({type}): {answer.Detail}");
            default:
                await ctx.Workspace.ResetAsync(unitStart, CancellationToken.None, ctx.Watch.KnownLinks);
                return new DecisionLoopStep(DecisionLoopAction.Stop, $"stopped by human decision ({decision.Id}): {contextText}");
        }
    }

    internal sealed record PreRunExecutorResult(
        bool Ok, bool AwaitingDecision, string VerificationStatus, string? ConsentDetail, string? Error);

    internal sealed record PreRunDirtyResult(
        bool Ok, bool AwaitingDecision, string Choice, string? StashRef, string BaseSha, string? Error);

    internal enum UserEditOutcome { Continue, Kept, Discarded, Paused, Stopped }

    internal sealed record UserEditStep(UserEditOutcome Outcome, string? Note = null, IReadOnlyList<string>? KeptFiles = null);

    private async Task<PreRunExecutorResult> EnsureGateConsentsAsync(
        RunRequest request, IGateExecutionProvider provider, IRunObserver observer, CancellationToken ct)
    {
        var requireConsent = executorFactory is null || request.EnforceLiveWorkspaceConsents;
        if (!provider.IsIsolated)
        {
            if (!requireConsent || ConsentsStore.HasHostGateConsent(request.Artifacts.ConfigDirectory))
            {
                return new PreRunExecutorResult(true, false, "host-unsafe consented", null, null);
            }

            var answered = (request.Resume?.Decisions ?? ledger.ListDecisions(request.RunId))
                .FirstOrDefault(r => r.Decision.Type == DecisionType.HostGateConsent && r.Answer is not null);
            var answer = answered?.Answer;
            if (answer is null)
            {
                var seq = ledger.ListDecisions(request.RunId).Count + 1;
                var decision = new PendingDecision(
                    string.Create(CultureInfo.InvariantCulture, $"dec_{request.RunId}_{seq}"),
                    request.RunId,
                    null,
                    DecisionType.HostGateConsent,
                    "gate_execution.provider is 'host-unsafe': build/test commands (and any code the worker writes) will run directly on this host machine with your privileges. Allow host gate execution in this repository?",
                    [
                        new DecisionOption("approve", "Allow host-unsafe in this repo", "Record host-gate consent in .tokonomy/consents.yaml and continue"),
                        new DecisionOption("abort", "Abort run", "Stop before executing any gate or worker"),
                    ],
                    DefaultOptionId: "abort",
                    SecuritySensitive: true,
                    _clock.UtcNow);
                answer = await RaisePreRunDecisionAsync(request, decision, ct);
                if (answer is null)
                {
                    return new PreRunExecutorResult(false, true, "host-unsafe unconsented", null,
                        $"host gate consent required ({decision.Id}); answer with `tokonomy decide {decision.Id} approve`");
                }
            }

            if (answer.OptionId == "approve")
            {
                ConsentsStore.RecordHostGateConsent(request.Artifacts.ConfigDirectory, $"approved by {answer.Source.Display()}");
                return new PreRunExecutorResult(true, false, "host-unsafe consented", answer.Source.Display(), null);
            }

            return new PreRunExecutorResult(false, false, "host-unsafe aborted", null,
                "aborted: host-unsafe gate execution requires consent");
        }

        if (provider is ContainerGateProvider container)
        {
            var insp = container.SelectedImage.Inspection;
            if (insp.StrippedSettings.Count > 0)
            {
                observer.Warning("Stripped unsafe settings from repository container config (official-image fallback is available via gate_execution.container.use_repo_config: false): " +
                                 string.Join(", ", insp.StrippedSettings));
            }

            if (insp.FloatingTags.Count > 0)
            {
                observer.Warning("Repository container config uses floating tag(s): " + string.Join(", ", insp.FloatingTags) + " (pinned digest will be recorded at runtime).");
            }

            if (!requireConsent)
            {
                return new PreRunExecutorResult(true, false, "container ready", null, null);
            }

            if (insp.HasUntrustedBase)
            {
                var target = string.Join(", ", insp.UntrustedBaseImages);
                if (!ConsentsStore.HasContainerBaseConsent(request.Artifacts.ConfigDirectory, target, insp.ConfigHash))
                {
                    var answered = (request.Resume?.Decisions ?? ledger.ListDecisions(request.RunId))
                        .FirstOrDefault(r => r.Decision.Type == DecisionType.ContainerBaseConsent && r.Answer is not null);
                    var answer = answered?.Answer;
                    if (answer is null)
                    {
                        var seq = ledger.ListDecisions(request.RunId).Count + 1;
                        var decision = new PendingDecision(
                            string.Create(CultureInfo.InvariantCulture, $"dec_{request.RunId}_{seq}"),
                            request.RunId,
                            null,
                            DecisionType.ContainerBaseConsent,
                            $"Repository container config uses non-official base image(s): {target} (hash {insp.ConfigHash[..12]}). Allow pulling/running this image for isolated gates?",
                            [
                                new DecisionOption("approve", "Allow this image in this repo", "Record consent for this container config hash in .tokonomy/consents.yaml"),
                                new DecisionOption("abort", "Abort run", "Stop so you can review or switch to official fallback images"),
                            ],
                            DefaultOptionId: "abort",
                            SecuritySensitive: true,
                            _clock.UtcNow);
                        answer = await RaisePreRunDecisionAsync(request, decision, ct);
                        if (answer is null)
                        {
                            return new PreRunExecutorResult(false, true, "container base unconsented", null,
                                $"container base image consent required ({decision.Id}); answer with `tokonomy decide {decision.Id} approve`");
                        }
                    }

                    if (answer.OptionId != "approve")
                    {
                        return new PreRunExecutorResult(false, false, "container base aborted", null,
                            $"aborted: untrusted container base image '{target}' was not approved");
                    }

                    ConsentsStore.RecordContainerBaseConsent(request.Artifacts.ConfigDirectory, target, insp.ConfigHash, answer.Source.Display());
                }
            }

            if (insp.HasLifecycleOrFeatures)
            {
                var target = string.Join("; ", insp.Features.Concat(insp.LifecycleCommands));
                if (!ConsentsStore.HasContainerLifecycleConsent(request.Artifacts.ConfigDirectory, target, insp.ConfigHash))
                {
                    var answered = (request.Resume?.Decisions ?? ledger.ListDecisions(request.RunId))
                        .FirstOrDefault(r => r.Decision.Type == DecisionType.ContainerLifecycleConsent && r.Answer is not null);
                    var answer = answered?.Answer;
                    if (answer is null)
                    {
                        var seq = ledger.ListDecisions(request.RunId).Count + 1;
                        var decision = new PendingDecision(
                            string.Create(CultureInfo.InvariantCulture, $"dec_{request.RunId}_{seq}"),
                            request.RunId,
                            null,
                            DecisionType.ContainerLifecycleConsent,
                            $"Repository container config declares features/lifecycle scripts ({target}; hash {insp.ConfigHash[..12]}). They run only inside the container, never on the host. Allow for this config hash?",
                            [
                                new DecisionOption("approve", "Allow inside container", "Record consent for this container config hash in .tokonomy/consents.yaml"),
                                new DecisionOption("abort", "Abort run", "Stop before building or running repository container config"),
                            ],
                            DefaultOptionId: "abort",
                            SecuritySensitive: true,
                            _clock.UtcNow);
                        answer = await RaisePreRunDecisionAsync(request, decision, ct);
                        if (answer is null)
                        {
                            return new PreRunExecutorResult(false, true, "container lifecycle unconsented", null,
                                $"container lifecycle consent required ({decision.Id}); answer with `tokonomy decide {decision.Id} approve`");
                        }
                    }

                    if (answer.OptionId != "approve")
                    {
                        return new PreRunExecutorResult(false, false, "container lifecycle aborted", null,
                            "aborted: repository container lifecycle scripts/features were not approved");
                    }

                    ConsentsStore.RecordContainerLifecycleConsent(request.Artifacts.ConfigDirectory, target, insp.ConfigHash, answer.Source.Display());
                }
            }
        }

        return new PreRunExecutorResult(true, false, "gate ready", null, null);
    }

    private async Task<PreRunExecutorResult> EnsureLiveExecutorConsentAsync(RunRequest request, IRunObserver observer, CancellationToken ct)
    {
        var primary = await EnsureSingleExecutorConsentAsync(
            request, request.ExecutorName, request.Executor, request.ExecutorDetectedVersion, observer, ct);
        if (!primary.Ok)
        {
            return primary;
        }

        if (request.StrongExecutor is not null
            && !string.IsNullOrWhiteSpace(request.StrongExecutorName)
            && !string.Equals(request.StrongExecutorName, request.ExecutorName, StringComparison.OrdinalIgnoreCase)
            && (request.AllowEscalation || request.Mode is ExecutionMode.Review or ExecutionMode.Supervise))
        {
            var strong = await EnsureSingleExecutorConsentAsync(
                request, request.StrongExecutorName, request.StrongExecutor, request.StrongExecutorDetectedVersion, observer, ct);
            if (!strong.Ok)
            {
                return strong;
            }

            var combinedStatus = $"{primary.VerificationStatus}; strong '{request.StrongExecutorName}': {strong.VerificationStatus}";
            var combinedConsent = (primary.ConsentDetail, strong.ConsentDetail) switch
            {
                (null, null) => null,
                (not null, null) => primary.ConsentDetail,
                (null, not null) => $"{request.StrongExecutorName}: {strong.ConsentDetail}",
                _ => $"{primary.ConsentDetail}; {request.StrongExecutorName}: {strong.ConsentDetail}",
            };
            return new PreRunExecutorResult(true, false, combinedStatus, combinedConsent, null);
        }

        return primary;
    }

    private async Task<PreRunExecutorResult> EnsureSingleExecutorConsentAsync(
        RunRequest request,
        string executorName,
        ExecutorDefinition definition,
        string? detectedVersion,
        IRunObserver observer,
        CancellationToken ct)
    {
        var report = ExecutorVerificationStore.Evaluate(
            executorName,
            definition,
            detectedVersion,
            request.ExecutorVerificationPath);
        var verificationStatus = report.IsVerifiedForLiveWorkspace
            ? $"verified ({report.DetectedVersion ?? "unknown"})"
            : $"unverified ({report.Reason})";

        if (report.IsVerifiedForLiveWorkspace)
        {
            return new PreRunExecutorResult(true, false, verificationStatus, null, null);
        }

        observer.Warning($"Executor '{executorName}' is unverified for live-workspace secret protection: {report.Reason}");
        var requireConsent = executorFactory is null || request.EnforceLiveWorkspaceConsents;
        if (!requireConsent)
        {
            return new PreRunExecutorResult(true, false, verificationStatus, "test-bypass", null);
        }

        if (ConsentsStore.HasExecutorConsent(request.Artifacts.ConfigDirectory, executorName, report.DetectedVersion))
        {
            return new PreRunExecutorResult(true, false, verificationStatus,
                $"consented in .tokonomy/consents.yaml (version {report.DetectedVersion ?? "unknown"})", null);
        }

        var answered = (request.Resume?.Decisions ?? ledger.ListDecisions(request.RunId))
            .FirstOrDefault(r => r.Decision.Type == DecisionType.ExecutorConsent
                                 && r.Answer is not null
                                 && r.Decision.Context.Contains($"'{executorName}'", StringComparison.Ordinal));
        DecisionAnswer? answer = answered?.Answer;
        if (answer is null)
        {
            var seq = ledger.ListDecisions(request.RunId).Count + 1;
            var decision = new PendingDecision(
                string.Create(CultureInfo.InvariantCulture, $"dec_{request.RunId}_{seq}"),
                request.RunId,
                null,
                DecisionType.ExecutorConsent,
                $"Executor '{executorName}' ({report.DetectedVersion ?? "unknown version"}) has not passed live secret-deny verification ({report.Reason}). Allow running it in the live workspace for this repository?",
                [
                    new DecisionOption("approve", "Allow in this repository", "Record consent in .tokonomy/consents.yaml for this executor version and continue"),
                    new DecisionOption("abort", "Abort run", "Stop before running the worker in your repository"),
                ],
                DefaultOptionId: "abort",
                SecuritySensitive: true,
                _clock.UtcNow);
            answer = await RaisePreRunDecisionAsync(request, decision, ct);
            if (answer is null)
            {
                return new PreRunExecutorResult(false, true, verificationStatus, null,
                    $"executor consent required ({decision.Id}); answer with `tokonomy decide {decision.Id} approve`");
            }
        }

        if (answer.OptionId == "approve")
        {
            ConsentsStore.RecordExecutorConsent(request.Artifacts.ConfigDirectory, executorName, report.DetectedVersion, report.Reason);
            return new PreRunExecutorResult(true, false, verificationStatus,
                $"consented by {answer.Source.Display()} (version {report.DetectedVersion ?? "unknown"})", null);
        }

        return new PreRunExecutorResult(false, false, verificationStatus, null,
            $"aborted: executor '{executorName}' is unverified for live-workspace secret protection");
    }

    private async Task<PreRunDirtyResult> HandleDirtyWorkspaceAsync(RunRequest request, CancellationToken ct)
    {
        var dirty = await RunWorkspace.DirtyStatusAsync(_git, request.RepoRoot, ct);
        if (!dirty.IsDirty)
        {
            return new PreRunDirtyResult(true, false, "clean", null, request.BaseSha, null);
        }

        var existing = (request.Resume?.Decisions ?? ledger.ListDecisions(request.RunId))
            .FirstOrDefault(r => r.Decision.Type == DecisionType.DirtyWorkspace && r.Answer is not null);
        var answer = existing?.Answer;
        if (answer is null)
        {
            var seq = ledger.ListDecisions(request.RunId).Count + 1;
            var decision = new PendingDecision(
                string.Create(CultureInfo.InvariantCulture, $"dec_{request.RunId}_{seq}"),
                request.RunId,
                null,
                DecisionType.DirtyWorkspace,
                $"Working tree has uncommitted changes before starting live run: {dirty.Summary}. Choose how to handle them before creating branch tokonomy/{request.RunId}.",
                [
                    new DecisionOption("commit", "Commit changes", "Commit uncommitted changes on the current branch with a commit message"),
                    new DecisionOption("stash", "Stash changes (--include-untracked)", "Save changes to git stash and restore them after the run finishes"),
                    new DecisionOption("abort", "Abort", "Stop without modifying your working tree"),
                ],
                DefaultOptionId: "abort",
                SecuritySensitive: true,
                _clock.UtcNow);
            answer = await RaisePreRunDecisionAsync(request, decision, ct);
            if (answer is null)
            {
                return new PreRunDirtyResult(false, true, "pending", null, request.BaseSha,
                    $"dirty workspace requires a decision ({decision.Id}); answer with `tokonomy decide {decision.Id} <commit|stash|abort>`");
            }
        }

        switch (answer.OptionId)
        {
            case "commit":
            {
                var message = string.IsNullOrWhiteSpace(answer.Detail)
                    ? $"tokonomy({request.RunId}): uncommitted changes before run"
                    : answer.Detail.Trim();
                var newBaseSha = await RunWorkspace.CommitDirtyAsync(_git, request.RepoRoot, message, ct);
                return new PreRunDirtyResult(true, false, "commit", null, newBaseSha, null);
            }
            case "stash":
            {
                var stashRef = await RunWorkspace.StashDirtyAsync(_git, request.RepoRoot, request.RunId, ct);
                return new PreRunDirtyResult(true, false, "stash", stashRef, request.BaseSha, null);
            }
            default:
                return new PreRunDirtyResult(false, false, "abort", null, request.BaseSha,
                    $"aborted because working tree has uncommitted changes ({dirty.Summary})");
        }
    }

    private async Task<DecisionAnswer?> RaisePreRunDecisionAsync(RunRequest request, PendingDecision decision, CancellationToken ct)
    {
        var audit = new DecisionAuditLog(request.Artifacts.ConfigDirectory, request.RepoRoot, runner);
        ledger.RecordPendingDecision(decision);
        audit.RecordCreated(decision);
        ledger.RecordEvent(request.RunId, _clock.UtcNow, "decision_requested", JsonSerializer.Serialize(new
        {
            decision_id = decision.Id,
            unit_id = (string?)null,
            type = decision.Type.ToString(),
            security_sensitive = DecisionSecurity.IsSecuritySensitive(decision),
        }, RunArtifacts.JsonOptions));
        request.Artifacts.Append("decision_requested", new { decision.Id, type = decision.Type.ToString(), decision.Context });

        var answer = await _decisionGate.RequestAsync(decision, ct);
        if (answer is null)
        {
            request.Artifacts.SavePlanState(new Core.Planning.PlanManager(request.Contract).Snapshot());
            request.Artifacts.SaveRunState(new RunState
            {
                RunId = request.RunId,
                Phase = RunPhases.AwaitingDecision,
                PendingDecisionId = decision.Id,
                Updated = _clock.UtcNow,
            });
            return null;
        }

        ledger.RecordDecisionAnswer(answer);
        audit.RecordAnswered(decision, answer, "answered");
        ledger.RecordEvent(request.RunId, _clock.UtcNow, "decision_answered", JsonSerializer.Serialize(new
        {
            decision_id = decision.Id,
            option_id = answer.OptionId,
            source = answer.Source.Display(),
        }, RunArtifacts.JsonOptions));
        request.Artifacts.Append("decision_answered", new { decision.Id, answer.OptionId });
        return answer;
    }

    internal async Task<UserEditStep> CheckUserEditsAsync(
        RunContext ctx, string? unitId, string? unitStart, IReadOnlySet<string>? ignorePaths, CancellationToken ct)
    {
        var delta = await ctx.Watch.DetectUserEditsAsync(ct, ignorePaths);
        if (!delta.Any)
        {
            return new UserEditStep(UserEditOutcome.Continue);
        }

        var files = delta.AllFiles;
        var summary = string.Join(", ", files.Take(6)) + (files.Count > 6 ? $" (+{files.Count - 6} more)" : "");
        var decision = new PendingDecision(
            NextDecisionId(ctx),
            ctx.Request.RunId,
            unitId,
            DecisionType.UserEditDuringRun,
            $"You changed {summary} during the run.",
            [
                new DecisionOption("keep", "Keep your change(s)", "Keep your edits; the worker sees them and attempt resets preserve them"),
                new DecisionOption("discard", "Discard your change(s)", "Restore tracked files and delete untracked edits to match the run state"),
                new DecisionOption("stop", "Stop the run", "Stop cleanly without discarding your edits"),
            ],
            DefaultOptionId: "keep",
            SecuritySensitive: false,
            _clock.UtcNow);

        // Pass unitStart: null so RaiseDecisionAsync does NOT reset the user's own edits when deciding later.
        var answer = await RaiseDecisionAsync(ctx, decision, attemptPatch: null, unitId, unitStart: null, ct);
        if (answer is null)
        {
            return new UserEditStep(UserEditOutcome.Paused, $"paused for user edit decision ({decision.Id}) on {summary}");
        }

        switch (answer.OptionId)
        {
            case "keep":
                ctx.Workspace.KeepUntrackedPaths(delta.CreatedOrModifiedUntracked);
                await ctx.Watch.AcceptCurrentHashesAsync(ct);
                return new UserEditStep(UserEditOutcome.Kept, $"kept user edit(s): {summary}", files);
            case "discard":
                await ctx.Workspace.RestoreTrackedFilesAsync(delta.ModifiedOrDeletedTracked, ct);
                await ctx.Workspace.DeleteUntrackedFilesAsync(delta.CreatedOrModifiedUntracked, ct);
                await ctx.Watch.AcceptCurrentHashesAsync(ct);
                return new UserEditStep(UserEditOutcome.Discarded, $"discarded user edit(s): {summary}");
            default:
                return new UserEditStep(UserEditOutcome.Stopped, $"stopped due to user edit(s): {summary}");
        }
    }
}
