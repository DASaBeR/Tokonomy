using System.ComponentModel;
using System.Text.Json;
using Spectre.Console;
using Spectre.Console.Cli;
using Tokonomy.Cli.Infrastructure;
using Tokonomy.Core.Decisions;
using Tokonomy.Runtime.Decisions;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Process;

namespace Tokonomy.Cli.Commands;

public sealed class DecideSettings : CommonSettings
{
    [CommandArgument(0, "[DECISION_ID]")]
    [Description("Identifier of the pending decision (e.g. dec_20261129-120000-abc123_1).")]
    public string? DecisionId { get; init; }

    [CommandArgument(1, "[OPTION]")]
    [Description("Option id to record for the decision.")]
    public string? Option { get; init; }

    [CommandOption("--list")]
    [Description("List pending decisions awaiting an answer.")]
    public bool List { get; init; }

    [CommandOption("--run <RUN_ID>")]
    [Description("With --list: filter decisions to a single run.")]
    public string? RunId { get; init; }

    [CommandOption("--detail <TEXT>")]
    [Description("Optional note recorded alongside your choice.")]
    public string? Detail { get; init; }
}

/// <summary><c>tokonomy decide</c>: inspect and answer persisted Pending Decisions from another terminal or CI script.</summary>
public sealed class DecideCommand(IAnsiConsole console, IProcessRunner runner) : Command<DecideSettings>
{
    public override int Execute(CommandContext context, DecideSettings settings, CancellationToken cancellationToken)
    {
        var config = ConfigLocator.LoadOrReport(console, settings, out var exit);
        if (config is null)
        {
            return exit;
        }

        using var ledger = new SqliteLedger(config.LedgerPath);
        if (settings.List || string.IsNullOrWhiteSpace(settings.DecisionId))
        {
            var rows = ledger.ListDecisions(settings.RunId, pendingOnly: string.IsNullOrWhiteSpace(settings.RunId));
            if (settings.Json)
            {
                Output.Json(console, rows.Select(r => new
                {
                    id = r.Decision.Id,
                    run_id = r.Decision.RunId,
                    unit_id = r.Decision.UnitId,
                    type = r.Decision.Type.ToString(),
                    security_sensitive = DecisionSecurity.IsSecuritySensitive(r.Decision),
                    context = r.Decision.Context,
                    options = r.Decision.Options.Select(o => new { o.Id, o.Label, o.Consequence, o.EstimatedUsd }),
                    answered_option = r.Answer?.OptionId,
                }));
                return ExitCodes.Ok;
            }

            if (rows.Count == 0)
            {
                Ui.Done(console, "No pending decisions.");
                return ExitCodes.Ok;
            }

            var table = new Table().Border(TableBorder.Rounded).AddColumns("Decision ID", "Run", "Unit", "Type", "Status", "Options");
            foreach (var r in rows)
            {
                var status = r.Answer is null ? "[yellow]pending[/]" : $"[green]answered: {Markup.Escape(r.Answer.OptionId)}[/]";
                var opts = string.Join(", ", r.Decision.Options.Select(o => o.Id));
                table.AddRow(
                    Markup.Escape(r.Decision.Id),
                    Markup.Escape(r.Decision.RunId),
                    Markup.Escape(r.Decision.UnitId ?? "-"),
                    Markup.Escape(r.Decision.Type.ToString()),
                    status,
                    Markup.Escape(opts));
            }

            console.Write(table);
            return ExitCodes.Ok;
        }

        var record = ledger.GetDecision(settings.DecisionId);
        if (record is null)
        {
            Output.Error(console, $"Decision '{settings.DecisionId}' not found.");
            return ExitCodes.Usage;
        }

        if (record.Answer is not null)
        {
            Output.Error(console, $"Decision '{record.Decision.Id}' is already answered ('{record.Answer.OptionId}'). Resume with: tokonomy run --resume {record.Decision.RunId}");
            return ExitCodes.Usage;
        }

        DecisionAnswer? answer;
        if (string.IsNullOrWhiteSpace(settings.Option))
        {
            if (!Ui.IsInteractive(console))
            {
                var valid = string.Join(", ", record.Decision.Options.Select(o => o.Id));
                Output.Error(console, $"Missing <OPTION> for decision '{record.Decision.Id}'. Valid options: {valid}");
                return ExitCodes.Usage;
            }

            answer = Ui.AskDecision(console, record.Decision);
            if (answer is null)
            {
                Ui.Note(console, $"Decision '{record.Decision.Id}' left pending.");
                return (int)RunExitCode.StoppedNeedsInput;
            }

            if (!string.IsNullOrWhiteSpace(settings.Detail))
            {
                answer = answer with { Detail = settings.Detail };
            }
        }
        else
        {
            var match = record.Decision.Options.FirstOrDefault(o => string.Equals(o.Id, settings.Option.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                var valid = string.Join(", ", record.Decision.Options.Select(o => o.Id));
                Output.Error(console, $"Unknown option '{settings.Option}' for decision '{record.Decision.Id}'. Valid options: {valid}");
                return ExitCodes.Usage;
            }

            answer = new DecisionAnswer(
                record.Decision.Id,
                match.Id,
                new DecisionSource(DecisionSourceKind.Cli, "decide"),
                string.IsNullOrWhiteSpace(settings.Detail) ? null : settings.Detail.Trim(),
                DateTimeOffset.UtcNow);
        }

        ledger.RecordDecisionAnswer(answer);
        var audit = new DecisionAuditLog(config.ConfigDirectory, config.RepoRoot, runner);
        var (gitName, gitEmail) = config.Policy.Reports.IncludeGitIdentity ? audit.ReadGitIdentityClaim() : (null, null);
        var identity = string.Join(" ", new[] { gitName, gitEmail is null ? null : $"<{gitEmail}>" }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var sourceDisplay = answer.Source.Display(config.Policy.Reports.IncludeGitIdentity, identity);
        audit.RecordAnswered(record.Decision, answer, "cli");
        ledger.RecordEvent(record.Decision.RunId, answer.Answered, "decision_answered", JsonSerializer.Serialize(new
        {
            decision_id = record.Decision.Id,
            option_id = answer.OptionId,
            source = sourceDisplay,
        }, RunArtifacts.JsonOptions));

        if (settings.Json)
        {
            Output.Json(console, new
            {
                decision_id = record.Decision.Id,
                run_id = record.Decision.RunId,
                option_id = answer.OptionId,
                source = sourceDisplay,
            });
            return ExitCodes.Ok;
        }

        Ui.Done(console, $"Recorded '{answer.OptionId}' for {record.Decision.Id}.");
        console.MarkupLine($"Resume the run with: [bold]tokonomy run --resume {Markup.Escape(record.Decision.RunId)}[/]");
        return ExitCodes.Ok;
    }
}
