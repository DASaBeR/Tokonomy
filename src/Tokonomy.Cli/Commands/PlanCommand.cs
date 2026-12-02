using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Spectre.Console;
using Spectre.Console.Cli;
using Tokonomy.Cli.Infrastructure;
using Tokonomy.Core.Model;
using Tokonomy.Llm.Architect;
using Tokonomy.Llm.Providers;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Orchestration.Estimates;
using Tokonomy.Runtime.Process;

namespace Tokonomy.Cli.Commands;

public sealed class PlanSettings : CommonSettings
{
    [CommandArgument(0, "<TASK>")]
    [Description("Task description for the architect.")]
    public string Task { get; init; } = "";

    [CommandOption("-m|--mode <MODE>")]
    [Description("Execution mode: solo, review (default), or supervise.")]
    public string? Mode { get; init; }

    [CommandOption("-s|--strategy <ID>", IsHidden = true)]
    public string? Strategy { get; init; }

    [CommandOption("--no-questions")]
    [Description("Never let the architect ask clarifying questions; it plans with its own assumptions.")]
    public bool NoQuestions { get; init; }

    [CommandOption("--explain-estimate")]
    [Description("Show estimation assumptions and per-unit breakdown.")]
    public bool ExplainEstimate { get; init; }
}

public sealed partial class PlanCommand(IAnsiConsole console, IProcessRunner runner, Services services) : AsyncCommand<PlanSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, PlanSettings settings, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(settings.Strategy))
        {
            Output.Error(console, "--strategy has been removed; use --mode (solo, review, or supervise).");
            return ExitCodes.Usage;
        }

        var (config, exit) = await ConfigLocator.LoadOrSetupAsync(console, runner, settings, yes: false, cancellationToken);
        if (config is null)
        {
            return exit;
        }

        var (code, runId, planned) = await PlanCoreAsync(config, settings, cancellationToken);
        if (planned is null || settings.Json)
        {
            return code;
        }

        ShowPlan(config, runId!, planned);
        var (_, quit) = ResolveModeWithEstimateScreen(config, runId!, planned, settings);
        if (quit)
        {
            console.MarkupLine($"Plan saved. Choose a mode later with [bold]tokonomy run --plan {runId}[/]");
            return ExitCodes.Ok;
        }

        console.MarkupLine($"Next: [bold]tokonomy run[/] (or tokonomy run --plan {runId})");
        return ExitCodes.Ok;
    }

    internal (ExecutionMode? Mode, bool Quit) ResolveModeWithEstimateScreen(
        Tokonomy.Runtime.Config.TokonomyConfig config, string runId, PlannedTask planned, PlanSettings settings)
    {
        var prices = Services.LoadPrices(config);
        using var ledger = new SqliteLedger(config.LedgerPath);
        var estimate = RunEstimator.Estimate(planned.Contract, config.Policy, prices, ledger, config.RepoRoot, planned.ArchitectUsd);

        if (!string.IsNullOrWhiteSpace(settings.Mode))
        {
            var explicitMode = ExecutionModes.Parse(settings.Mode);
            if (settings.ExplainEstimate && !settings.Json)
            {
                Ui.EstimateScreen(console, estimate, planned.ArchitectUsd, planned.CostEstimated);
                Ui.ExplainEstimate(console, estimate);
            }

            return (explicitMode, false);
        }

        if (!settings.Json && !settings.NoQuestions && Ui.IsInteractive(console))
        {
            var picked = Ui.AskModeFromEstimate(console, estimate, planned.ArchitectUsd, planned.CostEstimated, settings.ExplainEstimate);
            if (picked is null)
            {
                return (null, true);
            }

            var artifacts = new RunArtifacts(config.ConfigDirectory, runId);
            if (File.Exists(artifacts.PlanPath))
            {
                var saved = RunArtifacts.LoadPlan(artifacts.PlanPath);
                artifacts.SavePlan(saved with { Mode = picked.Value.ToWire(), Strategy = picked.Value.ToWire() });
            }

            var (arch, archEffort) = EffortOverrides.EffectiveArchitect(config.Policy);
            var (workerModel, workerEffort) = picked.Value == ExecutionMode.Solo
                ? (arch, archEffort)
                : EffortOverrides.EffectiveWorker(config);
            ledger.SetRunContext(runId, picked.Value.ToWire(), arch, workerModel, config.Policy.ExtraTests, archEffort, workerEffort);
            return (picked, false);
        }

        if (settings.ExplainEstimate && !settings.Json)
        {
            Ui.EstimateScreen(console, estimate, planned.ArchitectUsd, planned.CostEstimated);
            Ui.ExplainEstimate(console, estimate);
        }

        return (ExecutionModes.Parse(config.Policy.DefaultMode), false);
    }

    internal void ShowPlan(Tokonomy.Runtime.Config.TokonomyConfig config, string runId, PlannedTask planned)
    {
        Ui.PlanView(console, runId, planned.Contract);
        Ui.PlanQualityView(console, planned);
        if (planned.ArchitectUsd > 0 || config.Policy.ArchitectProvider.Kind != Tokonomy.Core.Config.ArchitectProviderConfig.ApiKind)
        {
            var split = planned.CostByPurpose.Count > 1
                ? " (" + string.Join(", ", planned.CostByPurpose.Select(p => $"{p.Key} {Ui.Money(p.Value, planned.CostEstimated)}")) + ")"
                : "";
            Ui.Note(console, $"planning cost: {Ui.Money(planned.ArchitectUsd, planned.CostEstimated)}{split}");
        }

        Ui.Note(console, $"saved: {Path.GetRelativePath(config.RepoRoot, new RunArtifacts(config.ConfigDirectory, runId).PlanPath)}");
    }

    /// <summary>Makes sure git is ready, asks the architect for a plan and saves it. Returns the new run id and the plan.</summary>
    internal async Task<(int Exit, string? RunId, PlannedTask? Planned)> PlanCoreAsync(
        Tokonomy.Runtime.Config.TokonomyConfig config, PlanSettings settings, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(settings.Strategy))
        {
            Output.Error(console, "--strategy has been removed; use --mode (solo, review, or supervise).");
            return (ExitCodes.Usage, null, null);
        }

        ExecutionMode? chosenMode = null;
        ExecutionMode defaultMode;
        try
        {
            defaultMode = ExecutionModes.Parse(config.Policy.DefaultMode);
        }
        catch (ArgumentException ex)
        {
            Output.Error(console, ex.Message);
            return (ExitCodes.ConfigError, null, null);
        }

        if (!string.IsNullOrWhiteSpace(settings.Mode))
        {
            if (!ExecutionModes.TryParse(settings.Mode, out var parsedMode))
            {
                Output.Error(console, $"--mode must be 'solo', 'review', or 'supervise' (got '{settings.Mode}').");
                return (ExitCodes.Usage, null, null);
            }

            chosenMode = parsedMode;
        }
        else if (settings.Json || settings.NoQuestions || !Ui.IsInteractive(console))
        {
            chosenMode = defaultMode;
        }

        var effectiveMode = chosenMode ?? defaultMode;
        var workerIsStrong = Tokonomy.Runtime.Orchestration.Mode.For(effectiveMode).WorkerIsStrong;
        var models = config.Policy.Models;
        if (string.IsNullOrWhiteSpace(models.Architect) || (!workerIsStrong && string.IsNullOrWhiteSpace(models.Worker)))
        {
            Output.Error(console, "Set models.architect and models.worker in policy.yaml first (or run `tokonomy init --force` to redo the setup).");
            return (ExitCodes.ConfigError, null, null);
        }

        var git = new GitCli(runner);
        string baseSha;
        try
        {
            baseSha = await Ui.EnsureRepoAsync(console, git, config.RepoRoot, cancellationToken);
            if (!await git.IsCleanAsync(config.RepoRoot, cancellationToken))
            {
                Output.Warn(console, "Uncommitted changes are not part of the plan; the run starts from HEAD.");
            }
        }
        catch (GitException ex)
        {
            Output.Error(console, $"Could not prepare the git repository in {config.RepoRoot}: {ex.Message}");
            return (ExitCodes.Failed, null, null);
        }

        var prices = Services.LoadPrices(config);
        var (resolvedArchModel, archEffort) = EffortOverrides.EffectiveArchitect(config.Policy);
        var (resolvedWorkerModel, workerEffort) = EffortOverrides.EffectiveWorker(config);
        var runId = RunArtifacts.NewRunId(DateTimeOffset.UtcNow);
        using var ledger = new SqliteLedger(config.LedgerPath);
        ledger.StartRun(new RunRecord
        {
            Id = runId,
            Strategy = effectiveMode.ToWire(),
            Mode = chosenMode?.ToWire(),
            ArchitectModel = resolvedArchModel,
            ArchitectEffort = archEffort,
            WorkerModel = workerIsStrong ? resolvedArchModel : resolvedWorkerModel,
            WorkerEffort = workerIsStrong ? archEffort : workerEffort,
            ExtraTests = config.Policy.ExtraTests,
            TaskId = Slug(settings.Task),
            Repo = config.RepoRoot,
            BaseSha = baseSha,
            Status = RunStatus.Planned,
            Started = DateTimeOffset.UtcNow,
        });

        PlannedTask planned;
        try
        {
            var provider = services.ProviderFactory(config, prices);
            var canAsk = !settings.Json && !settings.NoQuestions && Ui.IsInteractive(console);
            var planningLabel = $"{Tokonomy.Core.Config.ThinkingEfforts.FormatModel(resolvedArchModel, archEffort)} is planning (a few minutes; a big project can take 10+)";
            if (canAsk)
            {
                // Questions are prompts, which cannot run inside a spinner, so each architect call spins on its own.
                var spinning = new SpinningProvider(provider, console, planningLabel);
                planned = await TaskPlanning.PlanAsync(true, settings.Task, config.RepoRoot, baseSha, runId, spinning, resolvedArchModel, ledger, git, cancellationToken,
                    config.Policy.Acceptance, ClarifyPrompt.For(console), config.Policy, stage => Ui.Note(console, stage));
            }
            else
            {
                planned = !settings.Json
                    ? await Ui.SpinAsync(console, planningLabel, () =>
                        TaskPlanning.PlanAsync(true, settings.Task, config.RepoRoot, baseSha, runId, provider, resolvedArchModel, ledger, git, cancellationToken, config.Policy.Acceptance,
                            policy: config.Policy))
                    : await TaskPlanning.PlanAsync(true, settings.Task, config.RepoRoot, baseSha, runId, provider, resolvedArchModel, ledger, git, cancellationToken, config.Policy.Acceptance,
                        policy: config.Policy);
            }
        }
        catch (Exception ex) when (ex is PlanningException or MissingApiKeyException or HttpRequestException or InvalidOperationException)
        {
            ledger.FinishRun(runId, RunStatus.Error, DateTimeOffset.UtcNow);
            Output.Error(console, ex.Message);
            return (ExitCodes.Failed, null, null);
        }

        var artifacts = new RunArtifacts(config.ConfigDirectory, runId);
        artifacts.SavePlan(new PlanFile
        {
            RunId = runId,
            Task = settings.Task,
            Strategy = effectiveMode.ToWire(),
            Mode = chosenMode?.ToWire(),
            BaseSha = baseSha,
            Created = DateTimeOffset.UtcNow,
            Contract = planned.Contract,
            Readiness = planned.Assessment.Readiness,
            Issues = planned.Assessment.Issues.Select(i => (i.Blocking ? "" : "(advice) ") + i).ToList(),
        });

        if (settings.Json)
        {
            var estimate = RunEstimator.Estimate(planned.Contract, config.Policy, prices, ledger, config.RepoRoot, planned.ArchitectUsd);
            Output.Json(console, new
            {
                run_id = runId,
                mode = chosenMode?.ToWire(),
                base_sha = baseSha,
                architect_usd = planned.ArchitectUsd,
                cost_by_purpose = planned.CostByPurpose,
                readiness = planned.Assessment.Readiness.ToString(),
                issues = planned.Assessment.Issues.Select(i => new { level = i.Level.ToString(), i.Code, unit = i.UnitId, i.Message, i.Blocking }),
                critique = planned.Critique,
                estimate,
                contract = planned.Contract,
            });
        }

        return (ExitCodes.Ok, runId, planned);
    }

    internal static string Slug(string task)
    {
        var slug = NonWord().Replace(task.ToLowerInvariant(), "-").Trim('-');
        return slug.Length <= 48 ? slug : slug[..48].TrimEnd('-');
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonWord();
}
