using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Spectre.Console;
using Spectre.Console.Cli;
using Tokonomy.Cli.Infrastructure;
using Tokonomy.Core.Abstractions;
using Tokonomy.Core.Config;
using Tokonomy.Core.Decisions;
using Tokonomy.Core.Model;
using Tokonomy.Core.Supervision;
using Tokonomy.Llm.Providers;
using Tokonomy.Runtime.Decisions;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Orchestration.Estimates;
using Tokonomy.Runtime.Process;

namespace Tokonomy.Cli.Commands;

public sealed class RunSettings : CommonSettings
{
    [CommandOption("--plan <RUN_ID>")]
    [Description("Execute a previously generated plan. Defaults to the most recent unexecuted plan.")]
    public string? Plan { get; init; }

    [CommandOption("--again")]
    [Description("With --plan: run a plan that was already executed (for example after a failed run) as a new run, without planning again.")]
    public bool Again { get; init; }

    [CommandOption("--resume <RUN_ID>")]
    [Description("Continue an interrupted run (crash, Ctrl+C, closed terminal) on its own branch: completed units are kept and checked, the interrupted unit restarts from its last verified commit.")]
    public string? Resume { get; init; }

    [CommandOption("-m|--mode <MODE>")]
    [Description("Execution mode override: solo, review, or supervise.")]
    public string? Mode { get; init; }

    [CommandOption("-s|--strategy <ID>", IsHidden = true)]
    public string? Strategy { get; init; }

    [CommandOption("--extra-tests <POLICY>")]
    [Description("Extra edge-case tests in supervise mode: every_unit, risky_units, or none.")]
    public string? ExtraTests { get; init; }

    [CommandOption("--reports-dir <DIR>")]
    [Description("Directory where run reports are written (overrides policy.yaml).")]
    public string? ReportsDir { get; init; }

    [CommandOption("--on-unit-failure <POLICY>")]
    [Description("Non-interactive failure policy override: stop or skip.")]
    public string? OnUnitFailure { get; init; }

    [CommandOption("--allow-escalation")]
    [Description("Permit non-interactive escalation up to decisions.max_escalation_usd.")]
    public bool AllowEscalation { get; init; }

    [CommandOption("--explain-estimate")]
    [Description("Show estimation assumptions and per-unit breakdown before running.")]
    public bool ExplainEstimate { get; init; }

    [CommandOption("--merge")]
    [Description("Merge the run branch into your original branch when the run passes, without asking.")]
    public bool Merge { get; init; }

    [CommandOption("--strong-effort <LEVEL>")]
    [Description("Override models.architect_effort for this run: low, medium, high, xhigh, or max.")]
    public string? StrongEffort { get; init; }

    [CommandOption("--worker-effort <LEVEL>")]
    [Description("Override models.worker_effort for this run: low, medium, high, xhigh, or max.")]
    public string? WorkerEffort { get; init; }
}

public sealed class RunCommand(IAnsiConsole console, IProcessRunner runner, Services services) : AsyncCommand<RunSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, RunSettings settings, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(settings.Strategy))
        {
            Output.Error(console, "--strategy has been removed; use --mode (solo, review, or supervise).");
            return ExitCodes.Usage;
        }

        var config = ConfigLocator.LoadOrReport(console, settings, out var exit);
        if (config is null)
        {
            return exit;
        }

        var (code, _) = await RunPlanAsync(config, settings, quietHeader: false, cancellationToken);
        return code;
    }

    /// <summary>A new, not yet executed run that carries the saved plan (contract, tests and base commit) of <paramref name="source"/>.</summary>
    private static string CopyPlanToNewRun(Tokonomy.Runtime.Config.TokonomyConfig config, SqliteLedger ledger, RunRecord source)
    {
        var plan = RunArtifacts.LoadPlan(new RunArtifacts(config.ConfigDirectory, source.Id).PlanPath);
        var newId = RunArtifacts.NewRunId(DateTimeOffset.UtcNow);
        ledger.StartRun(new RunRecord
        {
            Id = newId,
            // The strategy that will actually run is the one in the saved plan; the source row's label can differ (a reused plan).
            Strategy = plan.Strategy,
            Mode = plan.Mode,
            TaskId = source.TaskId,
            Repo = source.Repo,
            BaseSha = plan.BaseSha,
            Status = RunStatus.Planned,
            Started = DateTimeOffset.UtcNow,
        });
        new RunArtifacts(config.ConfigDirectory, newId).SavePlan(plan with { RunId = newId, Created = DateTimeOffset.UtcNow });
        return newId;
    }

    /// <summary>
    /// Checks that a run is resumable and loads its saved state, keeping load errors (a corrupt or truncated file) for
    /// the orchestrator's reconciliation to judge rather than failing here. Returns an error message or the request.
    /// </summary>
    internal static (string? Problem, ResumeRequest? Request) PrepareResume(Tokonomy.Runtime.Config.TokonomyConfig config, SqliteLedger ledger, string runId)
    {
        var record = ledger.GetRun(runId);
        if (record is null)
        {
            return ($"Run '{runId}' not found.", null);
        }

        switch (record.Status)
        {
            case RunStatus.Planned:
                return ($"Run '{runId}' never started; run it with `tokonomy run --plan {runId}`.", null);
            case RunStatus.Pass:
                return ($"Run '{runId}' already passed; there is nothing to resume.", null);
            case RunStatus.Fail:
                return ($"Run '{runId}' failed on a verdict (a unit failed its gates or its escalation), not an interruption. Run the plan again with `tokonomy run --plan {runId} --again`.", null);
            case RunStatus.AbortedBudget when record.TotalUsd >= config.Policy.Budget.MaxUsdPerTask:
                return ($"Run '{runId}' stopped at its budget (${record.TotalUsd:0.00} spent of budget.max_usd_per_task ${config.Policy.Budget.MaxUsdPerTask:0.00}). Raise the budget first if you want to resume it.", null);
            case RunStatus.AwaitingDecision:
                var pendingList = ledger.ListDecisions(runId, pendingOnly: true);
                if (pendingList.Count > 0)
                {
                    var pending = pendingList[0];
                    return ($"Run '{runId}' is waiting for decision '{pending.Decision.Id}' ({pending.Decision.Type}). Answer it with `tokonomy decide {pending.Decision.Id} <option>`.", null);
                }

                break;
        }

        var artifacts = new RunArtifacts(config.ConfigDirectory, runId);
        if (!File.Exists(artifacts.PlanPath))
        {
            return ($"Run '{runId}' has no saved plan ({artifacts.PlanPath}).", null);
        }

        Tokonomy.Core.Planning.PlanState? planState = null;
        string? planError = null;
        try
        {
            planState = artifacts.LoadPlanState();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or NotSupportedException)
        {
            planError = ex.Message;
        }

        RunState? runState = null;
        string? runError = null;
        try
        {
            runState = artifacts.LoadRunState();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or NotSupportedException)
        {
            runError = ex.Message;
        }

        return (null, new ResumeRequest
        {
            PlanState = planState,
            PlanStateError = planError,
            RunState = runState,
            RunStateError = runError,
            Decisions = ledger.ListDecisions(runId),
        });
    }

    /// <summary>Executes a saved plan. Returns the exit code and the outcome (null when the run could not start).</summary>
    internal Task<(int Exit, RunOutcome? Outcome)> RunPlanAsync(
        Tokonomy.Runtime.Config.TokonomyConfig config, RunSettings settings, bool quietHeader, CancellationToken cancellationToken) =>
        RunPlanAsync(config, settings, quietHeader, askEndOfRunBranch: true, cancellationToken);

    internal async Task<(int Exit, RunOutcome? Outcome)> RunPlanAsync(
        Tokonomy.Runtime.Config.TokonomyConfig config, RunSettings settings, bool quietHeader, bool askEndOfRunBranch, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(settings.Strategy))
        {
            Output.Error(console, "--strategy has been removed; use --mode (solo, review, or supervise).");
            return (ExitCodes.Usage, null);
        }

        using var ledger = new SqliteLedger(config.LedgerPath);
        if (settings.Resume is not null && (settings.Plan is not null || settings.Again))
        {
            Output.Error(console, "--resume cannot be combined with --plan or --again.");
            return (ExitCodes.Usage, null);
        }

        ResumeRequest? resume = null;
        if (settings.Resume is { } resumeId)
        {
            var (problem, request) = PrepareResume(config, ledger, resumeId);
            if (problem is not null)
            {
                if (ledger.GetRun(resumeId)?.Status == RunStatus.AwaitingDecision)
                {
                    if (Ui.IsInteractive(console))
                    {
                        var audit = new DecisionAuditLog(config.ConfigDirectory, config.RepoRoot, runner);
                        foreach (var pending in ledger.ListDecisions(resumeId, pendingOnly: true))
                        {
                            var ans = Ui.AskDecision(console, pending.Decision);
                            if (ans is null)
                            {
                                Ui.Note(console, $"Decision '{pending.Decision.Id}' still pending. Answer with: tokonomy decide {pending.Decision.Id} <option>");
                                return ((int)RunExitCode.StoppedNeedsInput, null);
                            }

                            ledger.RecordDecisionAnswer(ans);
                            audit.RecordAnswered(pending.Decision, ans, "interactive-resume");
                        }

                        (problem, request) = PrepareResume(config, ledger, resumeId);
                        if (problem is not null)
                        {
                            Output.Error(console, problem);
                            return ((int)RunExitCode.StoppedNeedsInput, null);
                        }
                    }
                    else
                    {
                        Output.Error(console, problem);
                        return ((int)RunExitCode.StoppedNeedsInput, null);
                    }
                }
                else
                {
                    Output.Error(console, problem);
                    return (ExitCodes.Usage, null);
                }
            }

            resume = request;
        }

        var runId = settings.Resume ?? settings.Plan ?? ledger.ListRuns(100).FirstOrDefault(r => r.Status == RunStatus.Planned)?.Id;
        if (runId is null)
        {
            Output.Error(console, "No unexecuted plan found. Run `tokonomy plan \"<task>\"` first.");
            return (ExitCodes.Usage, null);
        }

        var record = ledger.GetRun(runId);
        if (record is null)
        {
            Output.Error(console, $"Run '{runId}' not found.");
            return (ExitCodes.Usage, null);
        }

        if (record.Status != RunStatus.Planned && resume is null)
        {
            if (!settings.Again)
            {
                Output.Error(console, $"Run '{runId}' was already executed ({record.Status}). Create a new plan, or run the same plan again with `tokonomy run --plan {runId} --again` (no new planning cost).");
                return (ExitCodes.Usage, null);
            }

            // A run is a one-off record (its branch, worktree and ledger rows), so "again" is a fresh run of the same plan.
            var again = CopyPlanToNewRun(config, ledger, record);
            Ui.Note(console, $"Running the plan of {runId} again as {again}. Planning cost stays with the original run.");
            runId = again;
            record = ledger.GetRun(runId)!;
        }

        var policy = config.Policy;
        if (!string.IsNullOrWhiteSpace(settings.OnUnitFailure))
        {
            var val = settings.OnUnitFailure.Trim().ToLowerInvariant();
            if (val is not (DecisionsConfig.OnUnitFailureStop or DecisionsConfig.OnUnitFailureSkip))
            {
                Output.Error(console, $"--on-unit-failure must be 'stop' or 'skip' (got '{settings.OnUnitFailure}').");
                return (ExitCodes.Usage, null);
            }

            policy.Decisions.OnUnitFailure = val;
        }

        if (settings.AllowEscalation)
        {
            policy.Decisions.AllowEscalation = true;
        }

        var key = services.GetEnvironmentVariable(policy.Provider.ApiKeyEnv);
        var artifacts = new RunArtifacts(config.ConfigDirectory, runId, string.IsNullOrEmpty(key) ? [] : [key]);
        var plan = RunArtifacts.LoadPlan(artifacts.PlanPath);

        ExecutionMode modeKind;
        if (!string.IsNullOrWhiteSpace(settings.Mode))
        {
            if (!ExecutionModes.TryParse(settings.Mode, out var parsedMode))
            {
                Output.Error(console, $"--mode must be 'solo', 'review', or 'supervise' (got '{settings.Mode}').");
                return (ExitCodes.Usage, null);
            }

            modeKind = parsedMode;
        }
        else if (!string.IsNullOrWhiteSpace(plan.Mode) && ExecutionModes.TryParse(plan.Mode, out var savedMode))
        {
            modeKind = savedMode;
        }
        else if (ExecutionModes.TryParse(plan.Strategy, out var stratAsMode))
        {
            modeKind = stratAsMode;
        }
        else
        {
            Output.Error(console, $"Plan '{runId}' uses legacy strategy '{plan.Strategy}', which has been removed. Re-plan with `tokonomy plan`, or run it with `--mode solo|review|supervise`.");
            return (ExitCodes.Usage, null);
        }

        ExtraTestsPolicy? extraTestsOverride = null;
        if (!string.IsNullOrWhiteSpace(settings.ExtraTests))
        {
            if (!ExtraTestsPolicies.TryParse(settings.ExtraTests, out var parsedExtra))
            {
                Output.Error(console, $"--extra-tests must be 'every_unit', 'risky_units', or 'none' (got '{settings.ExtraTests}').");
                return (ExitCodes.Usage, null);
            }

            extraTestsOverride = parsedExtra;
        }

        var mode = Mode.For(modeKind);
        if (!EffortOverrides.ApplyAndValidate(
            config,
            settings.StrongEffort,
            settings.WorkerEffort,
            strongModelOverriddenOnCli: false,
            workerModelOverriddenOnCli: false,
            willRunStrongExecutor: mode.WorkerIsStrong || !string.IsNullOrWhiteSpace(policy.Executors.Strong),
            willRunCheapWorker: !mode.WorkerIsStrong,
            out var effortErr))
        {
            Output.Error(console, effortErr!);
            return (ExitCodes.Usage, null);
        }

        var loadedPrices = Services.LoadPrices(config);

        // If a saved plan has no locked-in mode yet (e.g. user quit from `plan` estimate screen) and we are interactive
        // without `--mode`, let the estimate screen pick the mode before starting.
        if (resume is null && string.IsNullOrWhiteSpace(settings.Mode) && string.IsNullOrWhiteSpace(plan.Mode)
            && Ui.IsInteractive(console) && !settings.Json)
        {
            var est = RunEstimator.Estimate(plan.Contract, policy, loadedPrices, ledger, config.RepoRoot, record.TotalUsd, extraTestsOverride);
            var picked = Ui.AskModeFromEstimate(console, est, record.TotalUsd, record.CostSource != CostSource.Metered, settings.ExplainEstimate);
            if (picked is null)
            {
                console.MarkupLine($"Plan saved. Run it later with [bold]tokonomy run --plan {runId}[/]");
                return (ExitCodes.Ok, null);
            }

            modeKind = picked.Value;
            mode = Mode.For(picked.Value);
            if (!EffortOverrides.ApplyAndValidate(
                config,
                settings.StrongEffort,
                settings.WorkerEffort,
                strongModelOverriddenOnCli: false,
                workerModelOverriddenOnCli: false,
                willRunStrongExecutor: mode.WorkerIsStrong || !string.IsNullOrWhiteSpace(policy.Executors.Strong),
                willRunCheapWorker: !mode.WorkerIsStrong,
                out var pickedEffortErr))
            {
                Output.Error(console, pickedEffortErr!);
                return (ExitCodes.Usage, null);
            }

            artifacts.SavePlan(plan with { Mode = picked.Value.ToWire(), Strategy = picked.Value.ToWire() });
        }
        else if (settings.ExplainEstimate && !settings.Json)
        {
            var est = RunEstimator.Estimate(plan.Contract, policy, loadedPrices, ledger, config.RepoRoot, record.TotalUsd, extraTestsOverride);
            Ui.EstimateScreen(console, est, record.TotalUsd, record.CostSource != CostSource.Metered);
            Ui.ExplainEstimate(console, est);
        }

        // Snapshot of the prices this run is costed with, so its estimated figures can be reproduced after prices.yaml changes.
        var pricesFile = Path.Combine(config.ConfigDirectory, Tokonomy.Runtime.Config.TokonomyConfig.PricesFile);
        if (File.Exists(pricesFile))
        {
            artifacts.WriteFile($"prices-{DateTimeOffset.UtcNow:yyyyMMdd'T'HHmmss'Z'}.yaml", File.ReadAllText(pricesFile));
        }

        var workerIsStrong = mode.WorkerIsStrong;
        var executorName = policy.Executors.For(workerIsStrong);
        var executor = config.Executors.Executors[executorName];
        var strongExecutorName = policy.Executors.For(strongModelDoesTheWork: true);
        config.Executors.Executors.TryGetValue(strongExecutorName, out var strongExecutor);

        if (!quietHeader)
        {
            Ui.Banner(console, $"run {runId}");
        }

        var (effectiveArchEffort, effectiveWorkerEffort) = EffortOverrides.EffectiveEfforts(config);
        var displayWorkerModel = mode.WorkerIsStrong ? policy.Models.Architect : policy.Models.Worker;
        var displayWorkerEffort = mode.WorkerIsStrong ? effectiveArchEffort : effectiveWorkerEffort;
        Ui.Note(console, $"mode {mode.DisplayName} ({mode.Id}) · executor {executorName} · worker {ThinkingEfforts.FormatModel(displayWorkerModel, displayWorkerEffort)}");

        if (plan.Readiness is { } readiness && readiness != Tokonomy.Core.Planning.PlanReadiness.Ready)
        {
            Output.Warn(console, $"This plan was {Ui.Readiness(readiness)} when it was made ({plan.Issues.Count(i => !i.StartsWith("(advice)", StringComparison.Ordinal))} issue(s)); the gates still decide every unit.");
        }

        IProvider? architect = null;
        try
        {
            architect = services.ProviderFactory(config, Services.LoadPrices(config));
        }
        catch (MissingApiKeyException ex)
        {
            Output.Warn(console, $"{ex.Message} Takeover / review is disabled for this run.");
        }

        var executorDetectedVersion = services.ExecutorFactory is null
            ? await Tokonomy.Runtime.Executors.ExecutorVersionProbe.DetectAsync(runner, executor, config.RepoRoot, cancellationToken)
            : null;
        var strongExecutorDetectedVersion = services.ExecutorFactory is null && strongExecutor is not null
            ? (string.Equals(strongExecutorName, executorName, StringComparison.OrdinalIgnoreCase)
                ? executorDetectedVersion
                : await Tokonomy.Runtime.Executors.ExecutorVersionProbe.DetectAsync(runner, strongExecutor, config.RepoRoot, cancellationToken))
            : null;

        IDecisionGate decisionGate = Ui.IsInteractive(console)
            ? new InteractiveDecisionGate(console)
            : new PolicyDecisionGate(policy.Decisions);
        var orchestrator = new RunOrchestrator(runner, ledger, new Supervisor(), services.ExecutorFactory, architect: architect, decisionGate: decisionGate);
        RunOutcome outcome;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var observer = new ConsoleObserver(console, plan.Contract);
        try
        {
            outcome = await orchestrator.RunAsync(new RunRequest
            {
                RunId = runId,
                Contract = plan.Contract,
                RepoRoot = config.RepoRoot,
                BaseSha = plan.BaseSha,
                Policy = policy,
                ExecutorName = executorName,
                Executor = executor,
                StrongExecutorName = strongExecutorName,
                StrongExecutor = strongExecutor,
                ExecutorDetectedVersion = executorDetectedVersion,
                StrongExecutorDetectedVersion = strongExecutorDetectedVersion,
                Mode = modeKind,
                ExtraTests = extraTestsOverride,
                ReportsDir = settings.ReportsDir,
                Artifacts = artifacts,
                WorkerModel = workerIsStrong ? policy.Models.Architect : policy.Models.Worker,
                WorkerEffort = workerIsStrong ? effectiveArchEffort : effectiveWorkerEffort,
                ArchitectEffort = effectiveArchEffort,
                UseGates = true,
                AllowEscalation = true,
                Prices = Services.LoadPrices(config),
                UpstreamKey = key,
                AlreadySpentUsd = record.TotalUsd,
                EnforceLiveWorkspaceConsents = services.ExecutorFactory is null,
                DeferStashRestore = true,
                Resume = resume,
            }, observer, cancellationToken);
        }
        catch (GitException ex)
        {
            ledger.FinishRun(runId, RunStatus.Error, DateTimeOffset.UtcNow);
            Output.Error(console, ex.Message);
            return ((int)RunExitCode.Failed, null);
        }

        observer.Dispose();
        if (settings.Json)
        {
            Output.Json(console, outcome);
            return ((int)RunExitCodeMapper.FromStatus(outcome.Status), outcome);
        }

        var costSource = ledger.GetRun(runId)?.CostSource ?? CostSource.Metered;
        Ui.RunSummary(console, outcome, runId, costSource != CostSource.Metered, clock.Elapsed);
        if (costSource == CostSource.Unknown)
        {
            Output.Warn(console, Ui.UnpricedNote);
        }

        if (outcome.ReportSummaryPath is not null)
        {
            Ui.Note(console, $"report: {Path.GetRelativePath(config.RepoRoot, outcome.ReportSummaryPath)}");
        }

        if (outcome.Interventions > 0 || outcome.PlanRevision > 1)
        {
            Ui.Note(console, $"architect interventions: {outcome.Interventions} · plan revision {outcome.PlanRevision} · lessons {outcome.Lessons}  (details: tokonomy report {runId})");
        }

        if (outcome.Review is { } review)
        {
            var reviewColor = review.Verdict == Tokonomy.Core.Model.ReviewVerdict.Approve ? "green" : "yellow";
            console.MarkupLine($"Architect review (advisory): [{reviewColor}]{review.Verdict}[/] {Markup.Escape(review.Summary)}");
            foreach (var concern in review.Concerns)
            {
                console.MarkupLine($"  - {Markup.Escape(concern)}");
            }
        }

        if (outcome.Status is RunStatus.Pass or RunStatus.PassWithBlocked)
        {
            await HandleEndOfRunBranchAsync(config, ledger, runId, outcome, settings.Merge, askUser: askEndOfRunBranch, cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(outcome.PreRunStashRef))
        {
            await RestorePreRunStashAsync(config.RepoRoot, outcome.PreRunStashRef, cancellationToken);
        }

        if (!quietHeader)
        {
            console.MarkupLine($"Details: tokonomy report {runId}");
        }

        return ((int)RunExitCodeMapper.FromStatus(outcome.Status), outcome);
    }

    internal async Task HandleEndOfRunBranchAsync(
        Tokonomy.Runtime.Config.TokonomyConfig config,
        SqliteLedger ledger,
        string runId,
        RunOutcome outcome,
        bool mergeFlag,
        bool askUser,
        CancellationToken cancellationToken)
    {
        var git = new GitCli(runner);
        var originalBranch = outcome.OriginalBranch;
        var runBranch = outcome.Branch;
        string choice = "stay";

        if (mergeFlag)
        {
            choice = "merge";
        }
        else if (askUser && Ui.IsInteractive(console) && !string.IsNullOrWhiteSpace(originalBranch)
            && !string.Equals(originalBranch, runBranch, StringComparison.Ordinal))
        {
            var blockedNote = outcome.Status == RunStatus.PassWithBlocked
                ? " Blocked units stay on their side branches and are not included in the run branch."
                : "";
            var dec = new PendingDecision(
                $"dec_{runId}_branch",
                runId,
                null,
                DecisionType.EndOfRunBranch,
                $"Run finished on branch '{runBranch}' (started from '{originalBranch}').{blockedNote} Choose which branch to end on:",
                [
                    new DecisionOption("stay", $"Stay on {runBranch}", "Keep working on the run branch and review/merge later"),
                    new DecisionOption("switch", $"Switch back to {originalBranch}", $"Check out {originalBranch}; keep {runBranch} and its commits intact"),
                    new DecisionOption("merge", $"Merge {runBranch} into {originalBranch}", $"Switch to {originalBranch} and merge --no-edit {runBranch}"),
                ],
                DefaultOptionId: "stay",
                SecuritySensitive: false,
                DateTimeOffset.UtcNow);
            ledger.RecordPendingDecision(dec);
            var audit = new DecisionAuditLog(config.ConfigDirectory, config.RepoRoot, runner);
            audit.RecordCreated(dec);
            var ans = Ui.AskDecision(console, dec);
            if (ans is not null)
            {
                ledger.RecordDecisionAnswer(ans);
                audit.RecordAnswered(dec, ans, "end-of-run-branch");
                choice = ans.OptionId;
            }
        }

        if (choice == "merge" && !string.IsNullOrWhiteSpace(originalBranch))
        {
            var dirty = await RunWorkspace.DirtyStatusAsync(git, config.RepoRoot, cancellationToken);
            if (dirty.IsDirty)
            {
                Output.Warn(console, $"Cannot merge cleanly because working tree has uncommitted changes ({dirty.Summary}). Staying on {runBranch}.");
                console.MarkupLine($"Merge manually later: [bold]git checkout {Markup.Escape(originalBranch)} && git merge {Markup.Escape(runBranch)}[/]");
            }
            else
            {
                await git.RunAsync(config.RepoRoot, ["checkout", "--quiet", originalBranch], cancellationToken);
                try
                {
                    var before = await git.HeadAsync(config.RepoRoot, cancellationToken);
                    var hasIdentity = !string.IsNullOrWhiteSpace(await git.RunAsync(config.RepoRoot, ["config", "user.email"], cancellationToken, allowFailure: true));
                    List<string> mergePrefix = hasIdentity ? [] : ["-c", "user.name=Tokonomy", "-c", "user.email=tokonomy@localhost"];
                    await git.RunAsync(config.RepoRoot, [.. mergePrefix, "merge", "--no-edit", runBranch], cancellationToken);
                    var after = await git.HeadAsync(config.RepoRoot, cancellationToken);
                    Ui.Done(console, $"Merged {runBranch} into {originalBranch} ({after[..Math.Min(8, after.Length)]}).");
                    var changed = (await git.RunAsync(config.RepoRoot, ["diff", "--name-only", before, after], cancellationToken))
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(f => !f.StartsWith("acceptance/", StringComparison.Ordinal))
                        .ToList();
                    foreach (var file in changed.Take(12))
                    {
                        Ui.Note(console, file);
                    }
                }
                catch (GitException ex)
                {
                    await git.RunAsync(config.RepoRoot, ["merge", "--abort"], cancellationToken, allowFailure: true);
                    await git.RunAsync(config.RepoRoot, ["checkout", "--quiet", runBranch], cancellationToken, allowFailure: true);
                    Ui.Problem(console, $"Merge conflict merging {runBranch} into {originalBranch}; both branches were kept intact.");
                    Ui.Note(console, ex.Message);
                    console.MarkupLine($"Resolve manually: [bold]git checkout {Markup.Escape(originalBranch)} && git merge {Markup.Escape(runBranch)}[/]");
                }
            }
        }
        else if (choice == "switch" && !string.IsNullOrWhiteSpace(originalBranch))
        {
            var dirty = await RunWorkspace.DirtyStatusAsync(git, config.RepoRoot, cancellationToken);
            if (dirty.IsDirty)
            {
                Output.Warn(console, $"Working tree has uncommitted changes ({dirty.Summary}); staying on {runBranch}.");
            }
            else
            {
                await git.RunAsync(config.RepoRoot, ["checkout", "--quiet", originalBranch], cancellationToken);
                Ui.Done(console, $"Switched back to {originalBranch}. Run branch {runBranch} is kept.");
            }
        }
        else if (runBranch.Length > 0)
        {
            console.MarkupLine($"On branch [bold]{Markup.Escape(runBranch)}[/]. Review with [bold]git diff {Markup.Escape(originalBranch ?? outcome.HeadSha)}..{Markup.Escape(runBranch)}[/] or merge with [bold]git merge {Markup.Escape(runBranch)}[/].");
        }

        if (!string.IsNullOrWhiteSpace(outcome.PreRunStashRef))
        {
            await RestorePreRunStashAsync(config.RepoRoot, outcome.PreRunStashRef, cancellationToken);
        }
    }

    private async Task RestorePreRunStashAsync(string repoRoot, string stashRef, CancellationToken cancellationToken)
    {
        var (restored, err) = await RunWorkspace.RestoreStashAsync(new GitCli(runner), repoRoot, stashRef, cancellationToken);
        if (restored)
        {
            Ui.Done(console, "Restored pre-run stashed changes.");
        }
        else if (err is not null)
        {
            Output.Warn(console, err);
            Ui.Note(console, "Recover manually with `git stash list` and `git stash apply --index <stash>`.");
        }
    }
}
