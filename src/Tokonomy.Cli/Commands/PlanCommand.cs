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
        console.MarkupLine($"Next: [bold]tokonomy run[/] (or tokonomy run --plan {runId})");
        return ExitCodes.Ok;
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
            else if (!settings.Json && !settings.NoQuestions && Ui.IsInteractive(console))
            {
                chosenMode = Ui.AskMode(console, defaultMode);
            }
            else
            {
                chosenMode = defaultMode;
            }

            strategy = Strategy.Default;
        }

        var workerIsStrong = chosenMode is { } cm ? Tokonomy.Runtime.Orchestration.Mode.For(cm).WorkerIsStrong : strategy.WorkerIsStrong;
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
            Strategy = chosenMode?.ToWire() ?? strategy.Id,
            Mode = chosenMode?.ToWire(),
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
            Strategy = chosenMode?.ToWire() ?? strategy.Id,
            Mode = chosenMode?.ToWire(),
            BaseSha = baseSha,
            Created = DateTimeOffset.UtcNow,
            Contract = planned.Contract,
            Readiness = strategy.UsesArchitectPlan ? planned.Assessment.Readiness : null,
            Issues = planned.Assessment.Issues.Select(i => (i.Blocking ? "" : "(advice) ") + i).ToList(),
        });

        if (settings.Json)
        {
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
