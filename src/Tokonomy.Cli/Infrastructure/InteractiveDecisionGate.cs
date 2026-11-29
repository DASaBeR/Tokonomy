using Spectre.Console;
using Tokonomy.Core.Decisions;

namespace Tokonomy.Cli.Infrastructure;

/// <summary>Interactive Spectre prompt for Pending Decisions; returning null pauses the run for later resumption.</summary>
internal sealed class InteractiveDecisionGate(IAnsiConsole console) : IDecisionGate
{
    public Task<DecisionAnswer?> RequestAsync(PendingDecision decision, CancellationToken ct) =>
        Task.FromResult(Ui.AskDecision(console, decision));
}
