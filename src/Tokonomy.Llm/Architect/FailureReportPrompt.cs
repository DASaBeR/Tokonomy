using System.Text;
using Tokonomy.Core.Model;

namespace Tokonomy.Llm.Architect;

/// <summary>
/// Builds and parses the structured blocked-unit failure report (D-4.1). Tokonomy appends authoritative git, gate,
/// attempt, and cost facts on top of the model's narrative so the report never relies on model memory alone.
/// </summary>
public static class FailureReportPrompt
{
    public const int MaxDiffChars = 20_000;

    public static readonly string System = """
        You are summarizing why a work unit could not be completed so a human developer can inspect the partial branch
        and finish or unblock it cleanly. Be concrete: cite exact files, symbols, gate errors, and what you tried.

        Respond with ONLY a JSON object matching this exact template:
        {
          "deliverable": "what this unit was supposed to deliver",
          "implemented": "what was implemented so far",
          "missing": "what is still missing or broken",
          "failed_gates": ["gate name and key error message"],
          "tried": "what approaches were attempted and which worked or failed",
          "failure_location": "files, classes, or methods where the failure sits",
          "root_cause": "why you think this unit got stuck",
          "recommended_next_steps": ["concrete next step 1", "step 2"],
          "downstream_consequences": "impact on dependent or later units"
        }
        """;

    public static string Build(
        Contract plan, WorkUnit unit, int attempts, string reason, IReadOnlyList<GateResult> lastGates, string diffPatch)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(unit);
        var sb = new StringBuilder();
        sb.AppendLine($"# Unit {unit.Id}: {unit.Title}");
        sb.AppendLine(unit.Objective ?? unit.Spec);
        sb.AppendLine();
        sb.AppendLine($"# Failure summary after {attempts} attempt(s): {reason}");

        if (lastGates.Count > 0)
        {
            sb.AppendLine().AppendLine("# Last gate outputs");
            foreach (var g in lastGates)
            {
                sb.AppendLine($"- {g.Gate}: {g.Status}");
                if (!string.IsNullOrWhiteSpace(g.Output))
                {
                    var tail = g.Output.Length <= 2000 ? g.Output : "..." + g.Output[^2000..];
                    sb.AppendLine("```").AppendLine(tail.Trim()).AppendLine("```");
                }
            }
        }

        sb.AppendLine().AppendLine("# Current unit diff");
        var shown = diffPatch.Length <= MaxDiffChars ? diffPatch.TrimEnd() : diffPatch[..MaxDiffChars] + "\n... (diff truncated)";
        sb.AppendLine(string.IsNullOrWhiteSpace(shown) ? "(no diff)" : "```diff\n" + shown + "\n```");

        var dependents = plan.Units.Where(u => u.DependsOn.Contains(unit.Id, StringComparer.Ordinal)).Select(u => $"{u.Id} ({u.Title})").ToList();
        if (dependents.Count > 0)
        {
            sb.AppendLine().AppendLine("# Units that depend on this unit");
            foreach (var dep in dependents)
            {
                sb.AppendLine($"- {dep}");
            }
        }

        return sb.ToString();
    }

    public static FailureReportContent Parse(string text, string writtenBy, FailureReportContent fallback)
    {
        var dto = PlanJson.Deserialize<FailureReportDto>(PlanJson.ExtractJson(text ?? ""));
        if (dto is null)
        {
            return fallback with { WrittenBy = writtenBy };
        }

        return new FailureReportContent
        {
            WrittenBy = writtenBy,
            Deliverable = Or(dto.Deliverable, fallback.Deliverable),
            Implemented = Or(dto.Implemented, fallback.Implemented),
            Missing = Or(dto.Missing, fallback.Missing),
            FailedGates = dto.FailedGates is { Count: > 0 } g ? g.Where(s => !string.IsNullOrWhiteSpace(s)).ToList() : fallback.FailedGates,
            Tried = Or(dto.Tried, fallback.Tried),
            FailureLocation = Or(dto.FailureLocation, fallback.FailureLocation),
            RootCause = Or(dto.RootCause, fallback.RootCause),
            RecommendedNextSteps = dto.RecommendedNextSteps is { Count: > 0 } steps
                ? steps.Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                : fallback.RecommendedNextSteps,
            DownstreamConsequences = Or(dto.DownstreamConsequences, fallback.DownstreamConsequences),
        };
    }

    private static string Or(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private sealed class FailureReportDto
    {
        public string? Deliverable { get; set; }
        public string? Implemented { get; set; }
        public string? Missing { get; set; }
        public List<string>? FailedGates { get; set; }
        public string? Tried { get; set; }
        public string? FailureLocation { get; set; }
        public string? RootCause { get; set; }
        public List<string>? RecommendedNextSteps { get; set; }
        public string? DownstreamConsequences { get; set; }
    }
}
