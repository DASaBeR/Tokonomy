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

    [CommandOption("-s|--strategy <ID>")]
    [Description("Legacy strategy id (1, 1b, 2, 3, 4, 5) for benchmarks; prefer --mode.")]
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
        if (!string.IsNullOrWhiteSpace(settings.Strategy))
        {
            return (null, false);
        }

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

            var arch = config.Policy.Models.Architect;
            var worker = picked.Value == ExecutionMode.Solo ? arch : config.Policy.Models.Worker;
            ledger.SetRunContext(runId, picked.Value.ToWire(), arch, worker, config.Policy.ExtraTests);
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
        ExecutionMode? chosenMode = null;
        ExecutionMode defaultMode = ExecutionMode.Review;
        Strategy strategy;
        if (!string.IsNullOrWhiteSpace(settings.Strategy))
        {
            try
            {
                strategy = Strategy.Parse(settings.Strategy);
            }
            catch (ArgumentException ex)
            {
                Output.Error(console, ex.Message);
                return (ExitCodes.Usage, null, null);
            }
        }
        else
        {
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

            strategy = Strategy.Default;
        }

        var workerIsStrong = chosenMode is { } cm
            ? Tokonomy.Runtime.Orchestration.Mode.For(cm).WorkerIsStrong
            : !string.IsNullOrWhiteSpace(settings.Strategy) ? strategy.WorkerIsStrong : Tokonomy.Runtime.Orchestration.Mode.For(defaultMode).WorkerIsStrong;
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
        var runId = RunArtifacts.NewRunId(DateTimeOffset.UtcNow);
        using var ledger = new SqliteLedger(config.LedgerPath);
        ledger.StartRun(new RunRecord
        {
            Id = runId,
            Strategy = chosenMode?.ToWire() ?? (!string.IsNullOrWhiteSpace(settings.Strategy) ? strategy.Id : defaultMode.ToWire()),
            Mode = chosenMode?.ToWire(),
            ArchitectModel = models.Architect,
            WorkerModel = workerIsStrong ? models.Architect : models.Worker,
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
            var provider = strategy.UsesArchitectPlan ? services.ProviderFactory(config, prices) : null;
            var canAsk = strategy.UsesArchitectPlan && !settings.Json && !settings.NoQuestions && Ui.IsInteractive(console);
            if (canAsk)
            {
                // Questions are prompts, which cannot run inside a spinner, so each architect call spins on its own.
                var spinning = new SpinningProvider(provider!, console, $"{models.Architect} is planning (a few minutes; a big project can take 10+)");
                planned = await TaskPlanning.PlanAsync(strategy, settings.Task, config.RepoRoot, baseSha, runId, spinning, models.Architect, ledger, git, cancellationToken,
                    config.Policy.Acceptance, ClarifyPrompt.For(console), config.Policy, stage => Ui.Note(console, stage));
            }
            else
            {
                planned = strategy.UsesArchitectPlan && !settings.Json
                    ? await Ui.SpinAsync(console, $"{models.Architect} is planning (a few minutes; a big project can take 10+)", () =>
                        TaskPlanning.PlanAsync(strategy, settings.Task, config.RepoRoot, baseSha, runId, provider, models.Architect, ledger, git, cancellationToken, config.Policy.Acceptance,
                            policy: config.Policy))
                    : await TaskPlanning.PlanAsync(strategy, settings.Task, config.RepoRoot, baseSha, runId, provider, models.Architect, ledger, git, cancellationToken, config.Policy.Acceptance,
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
            Strategy = chosenMode?.ToWire() ?? (!string.IsNullOrWhiteSpace(settings.Strategy) ? strategy.Id : defaultMode.ToWire()),
            Mode = chosenMode?.ToWire(),
            BaseSha = baseSha,
            Created = DateTimeOffset.UtcNow,
            Contract = planned.Contract,
            Readiness = strategy.UsesArchitectPlan ? planned.Assessment.Readiness : null,
            Issues = planned.Assessment.Issues.Select(i => (i.Blocking ? "" : "(advice) ") + i).ToList(),
        });

        if (settings.Json)
        {
            var estimate = string.IsNullOrWhiteSpace(settings.Strategy)
                ? RunEstimator.Estimate(planned.Contract, config.Policy, prices, ledger, config.RepoRoot, planned.ArchitectUsd)
                : null;
            Output.Json(console, new
            {
                run_id = runId,
                mode = chosenMode?.ToWire(),
                strategy = chosenMode?.ToWire() ?? strategy.Id,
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
