using System.Globalization;
using System.Text;
using System.Text.Json;
using Tokonomy.Core.Config;
using Tokonomy.Core.Decisions;
using Tokonomy.Core.Model;
using Tokonomy.Core.Planning;
using Tokonomy.Runtime.Config;
using Tokonomy.Runtime.Ledger;

namespace Tokonomy.Runtime.Orchestration;

public sealed record UnitFailureFacts(
    string UnitId,
    string UnitTitle,
    int Attempts,
    string Reason,
    string BlockedBranch,
    string BlockedSha,
    IReadOnlyList<string> ChangedFiles,
    int AddedLines,
    int DeletedLines,
    decimal UnitUsd,
    IReadOnlyList<GateResult> LastGates);

public sealed record BugFindingEntry(
    string BugId,
    string UnitId,
    string File,
    int? Line,
    string Confidence,
    string Text,
    string Status,
    string? FixUnitId = null);

public sealed record ReviewSummaryReport(
    IReadOnlyList<BugFindingEntry> BugsFound,
    IReadOnlyList<BugFindingEntry> BugsFixed,
    IReadOnlyList<BugFindingEntry> BugsRemaining,
    IReadOnlyList<BugFindingEntry> ManualInvestigation);

public sealed record RunReportUnitEntry
{
    public required string UnitId { get; init; }
    public required string Title { get; init; }
    public required string Status { get; init; }
    public int Attempts { get; init; }
    public int Takeovers { get; init; }
    public string Reason { get; init; } = "";
    public string? BlockedBranch { get; init; }
    public string? BlockedSha { get; init; }
    public string? ReviewReport { get; init; }
    public string? FailureReport { get; init; }
    public string? ExtraTestsReport { get; init; }
}

public sealed record RunReportDecisionEntry(
    string DecisionId,
    string Type,
    string? UnitId,
    string? OptionId,
    string Actor,
    DateTimeOffset? At);

public sealed record RunReportCostEntry(
    decimal TotalUsd,
    decimal MeteredUsd,
    decimal EstimatedUsd,
    bool HasUnknownCost,
    IReadOnlyList<TierTotals> ByTier,
    IReadOnlyList<PurposeTotals> ByPurpose);

public sealed record RunSummaryDocument
{
    public string Schema { get; init; } = RunReports.RunSummarySchema;
    public required string RunId { get; init; }
    public required string Task { get; init; }
    public string? Mode { get; init; }
    public required string Strategy { get; init; }
    public string? ArchitectModel { get; init; }
    public string? ArchitectEffort { get; init; }
    public string? WorkerModel { get; init; }
    public string? WorkerEffort { get; init; }
    public required string Status { get; init; }
    public required int ExitCode { get; init; }
    public required string Branch { get; init; }
    public required string BaseSha { get; init; }
    public required string HeadSha { get; init; }
    public string DirtyWorkspaceChoice { get; init; } = "clean";
    public string? ExecutorVerification { get; init; }
    public string? ExecutorConsent { get; init; }
    public DateTimeOffset GeneratedAt { get; init; }
    public required RunReportCostEntry Costs { get; init; }
    public IReadOnlyList<RunReportUnitEntry> Units { get; init; } = [];
    public IReadOnlyList<RunReportDecisionEntry> Decisions { get; init; } = [];
    public ReviewSummaryReport? ReviewSummary { get; init; }
}

/// <summary>
/// Writes and reads Markdown + JSON run and unit reports under <c>&lt;reports&gt;/&lt;run-id&gt;/</c> (D-5).
/// Never overwrites existing files and respects the privacy setting (<c>reports.include_git_identity</c>).
/// </summary>
public sealed class RunReports(string reportsRoot, string runId, IReadOnlyList<string>? secrets = null)
{
    public const string RunSummarySchema = "tokonomy.run-summary/1";
    public const string UnitReviewSchema = "tokonomy.unit-review/1";
    public const string FailureReportSchema = "tokonomy.failure-report/1";
    public const string ExtraTestsSchema = "tokonomy.extra-tests/1";

    private readonly IReadOnlyList<string> _secrets = secrets ?? [];

    public string ReportsRoot { get; } = Path.GetFullPath(reportsRoot);
    public string RunId { get; } = runId;
    public string RunDirectory { get; } = Path.Combine(Path.GetFullPath(reportsRoot), runId);

    public string? WriteUnitReview(ReviewCommentReport report, DateTimeOffset generatedAt)
    {
        ArgumentNullException.ThrowIfNull(report);
        var jsonPath = AllocatePath(Path.Combine(RunDirectory, report.Unit, "review.json"));
        var mdPath = CompanionMarkdownPath(jsonPath);

        var payload = new
        {
            schema = UnitReviewSchema,
            run_id = RunId,
            unit_id = report.Unit,
            model = report.Model,
            effort = report.Effort,
            unavailable = report.Unavailable,
            unavailable_reason = report.UnavailableReason,
            generated_at = generatedAt,
            comments = report.Comments,
            coverage = report.Coverage,
        };
        WriteText(jsonPath, JsonSerializer.Serialize(payload, RunArtifacts.JsonOptions));

        var md = new StringBuilder();
        md.AppendLine($"# Review — {report.Unit}");
        md.AppendLine();
        md.AppendLine($"- **Run:** [{RunId}](../run-summary.md)");
        md.AppendLine($"- **Model:** {ThinkingEfforts.FormatModel(report.Model, report.Effort)}");
        if (report.Unavailable)
        {
            md.AppendLine($"- **Status:** Unavailable ({report.UnavailableReason})");
        }
        else
        {
            md.AppendLine($"- **Comments:** {report.Comments.Count}");
        }

        if (report.Coverage is { } cov)
        {
            md.AppendLine($"- **Coverage:** {cov.ReviewedFiles.Count} file(s) reviewed across {cov.Chunks} chunk(s)");
            if (cov.UnreviewedFiles.Count > 0)
            {
                md.AppendLine();
                md.AppendLine("## Unreviewed files");
                foreach (var u in cov.UnreviewedFiles)
                {
                    md.AppendLine($"- `{u.Path}`: {u.Reason}");
                }
            }
        }

        md.AppendLine();
        md.AppendLine("## Comments");
        if (report.Comments.Count == 0)
        {
            md.AppendLine("_No review comments._");
        }
        else
        {
            foreach (var c in report.Comments)
            {
                var loc = string.IsNullOrWhiteSpace(c.File) ? "(general)" : c.Line is { } ln ? $"`{c.File}:{ln}`" : $"`{c.File}`";
                var req = string.IsNullOrWhiteSpace(c.Requirement) ? "" : $" ({c.Requirement})";
                md.AppendLine($"- **[{c.Severity} / {c.Confidence}]** {loc}{req}: {c.Text}");
            }
        }

        WriteText(mdPath, md.ToString());
        return RelativePath(mdPath);
    }

    public string WriteExtraTests(ExtraTestsReport report, DateTimeOffset generatedAt)
    {
        ArgumentNullException.ThrowIfNull(report);
        var jsonPath = AllocatePath(Path.Combine(RunDirectory, report.UnitId, "extra-tests.json"));
        var mdPath = CompanionMarkdownPath(jsonPath);

        var payload = new
        {
            schema = ExtraTestsSchema,
            run_id = RunId,
            unit_id = report.UnitId,
            policy = report.Mode,
            ran = report.Ran,
            model = report.Model,
            effort = report.Effort,
            generated_at = generatedAt,
            accepted = report.Accepted.Select(a => new { a.Name, a.Requirement, a.Behavior, a.Path }),
            dropped = report.Dropped,
            gates = report.GateResults.Select(g => new { g.Gate, status = g.Status.ToString(), g.NewFailures }),
        };
        WriteText(jsonPath, JsonSerializer.Serialize(payload, RunArtifacts.JsonOptions));

        var md = new StringBuilder();
        md.AppendLine($"# Extra Edge-Case Tests — {report.UnitId}");
        md.AppendLine();
        md.AppendLine($"- **Run:** [{RunId}](../run-summary.md)");
        md.AppendLine($"- **Policy:** `{report.Mode}`");
        md.AppendLine($"- **Model:** {ThinkingEfforts.FormatModel(report.Model, report.Effort)}");
        md.AppendLine();
        md.AppendLine($"## Accepted tests ({report.Accepted.Count})");
        if (report.Accepted.Count == 0)
        {
            md.AppendLine("_None._");
        }
        else
        {
            foreach (var a in report.Accepted)
            {
                md.AppendLine($"- `{a.Name}` (`{a.Path}`, requirement `{a.Requirement}`): {a.Behavior}");
            }
        }

        md.AppendLine();
        md.AppendLine($"## Dropped tests ({report.Dropped.Count})");
        if (report.Dropped.Count == 0)
        {
            md.AppendLine("_None._");
        }
        else
        {
            foreach (var d in report.Dropped)
            {
                md.AppendLine($"- `{d.Name}` (cited `{d.CitedRequirement ?? "(none)"}`): {d.Reason}");
            }
        }

        WriteText(mdPath, md.ToString());
        return RelativePath(mdPath);
    }

    public string WriteFailureReport(FailureReportContent narrative, UnitFailureFacts facts, DateTimeOffset generatedAt)
    {
        ArgumentNullException.ThrowIfNull(narrative);
        ArgumentNullException.ThrowIfNull(facts);
        var jsonPath = AllocatePath(Path.Combine(RunDirectory, facts.UnitId, "failure-report.json"));
        var mdPath = CompanionMarkdownPath(jsonPath);

        var payload = new
        {
            schema = FailureReportSchema,
            run_id = RunId,
            unit_id = facts.UnitId,
            generated_at = generatedAt,
            narrative,
            facts = new
            {
                facts.UnitTitle,
                facts.Attempts,
                facts.Reason,
                facts.BlockedBranch,
                facts.BlockedSha,
                facts.ChangedFiles,
                facts.AddedLines,
                facts.DeletedLines,
                usd = facts.UnitUsd,
                gates = facts.LastGates.Select(g => new { g.Gate, status = g.Status.ToString(), g.NewFailures, g.Output }),
            },
        };
        WriteText(jsonPath, JsonSerializer.Serialize(payload, RunArtifacts.JsonOptions));

        var md = new StringBuilder();
        md.AppendLine($"# Failure Report — {facts.UnitId}: {facts.UnitTitle}");
        md.AppendLine();
        md.AppendLine($"- **Run:** [{RunId}](../run-summary.md)");
        md.AppendLine($"- **Narrative written by:** {narrative.WrittenBy}");
        md.AppendLine($"- **Preserved branch:** `{facts.BlockedBranch}` (`{facts.BlockedSha}`)");
        md.AppendLine($"- **Attempts:** {facts.Attempts}  ·  **Unit spend:** ${facts.UnitUsd.ToString("0.0000", CultureInfo.InvariantCulture)}");
        md.AppendLine();
        md.AppendLine("## Model Narrative");
        md.AppendLine($"- **Deliverable:** {narrative.Deliverable}");
        md.AppendLine($"- **Implemented:** {narrative.Implemented}");
        md.AppendLine($"- **Missing:** {narrative.Missing}");
        md.AppendLine($"- **Tried:** {narrative.Tried}");
        md.AppendLine($"- **Where:** {narrative.FailureLocation}");
        md.AppendLine($"- **Root cause:** {narrative.RootCause}");
        md.AppendLine($"- **Downstream consequences:** {narrative.DownstreamConsequences}");
        if (narrative.FailedGates.Count > 0)
        {
            md.AppendLine("- **Failed gates:** " + string.Join("; ", narrative.FailedGates));
        }

        if (narrative.RecommendedNextSteps.Count > 0)
        {
            md.AppendLine("- **Recommended next steps:**");
            foreach (var step in narrative.RecommendedNextSteps)
            {
                md.AppendLine($"  - {step}");
            }
        }

        md.AppendLine();
        md.AppendLine("## Tokonomy Recorded Facts");
        md.AppendLine($"- **Trigger reason:** {facts.Reason}");
        md.AppendLine($"- **Diff stats:** +{facts.AddedLines} / -{facts.DeletedLines} across {facts.ChangedFiles.Count} file(s)");
        foreach (var file in facts.ChangedFiles)
        {
            md.AppendLine($"  - `{file}`");
        }

        foreach (var g in facts.LastGates)
        {
            md.AppendLine($"- **Gate `{g.Gate}`:** {g.Status}");
            if (!string.IsNullOrWhiteSpace(g.Output))
            {
                var excerpt = g.Output.Length <= 1000 ? g.Output.Trim() : "..." + g.Output[^1000..].Trim();
                md.AppendLine("```");
                md.AppendLine(excerpt);
                md.AppendLine("```");
            }
        }

        WriteText(mdPath, md.ToString());
        return RelativePath(mdPath);
    }

    public (string JsonPath, string MarkdownPath) WriteRunSummary(RunSummaryDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var jsonPath = AllocatePath(Path.Combine(RunDirectory, "run-summary.json"));
        var mdPath = CompanionMarkdownPath(jsonPath);

        WriteText(jsonPath, JsonSerializer.Serialize(doc, RunArtifacts.JsonOptions));
        WriteText(mdPath, RenderRunSummaryMarkdown(doc));
        return (jsonPath, mdPath);
    }

    public static RunSummaryDocument? TryReadLatestSummary(string reportsRoot, string runId)
    {
        var dir = Path.Combine(Path.GetFullPath(reportsRoot), runId);
        if (!Directory.Exists(dir))
        {
            return null;
        }

        var files = Directory.GetFiles(dir, "run-summary*.json")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ThenByDescending(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (files.Count == 0)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RunSummaryDocument>(File.ReadAllText(files[0]), RunArtifacts.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string FormatModeOrStrategy(string? mode, string? strategy)
    {
        if (!string.IsNullOrWhiteSpace(mode))
        {
            return mode;
        }

        if (ExecutionModes.TryParse(strategy, out var parsedMode))
        {
            return parsedMode.ToWire();
        }

        if (string.Equals(strategy, "direct", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(strategy, "cheap-alone", StringComparison.OrdinalIgnoreCase))
        {
            return strategy!;
        }

        return string.IsNullOrWhiteSpace(strategy) ? "-" : $"legacy strategy {strategy}";
    }

    public static string MapMachineStatus(RunStatus status) => status switch
    {
        RunStatus.Pass => "completed",
        RunStatus.PassWithBlocked => "completed_with_blocked_units",
        RunStatus.AwaitingDecision => "stopped_needs_input",
        _ => "failed",
    };

    private static string RenderRunSummaryMarkdown(RunSummaryDocument doc)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Tokonomy Run Summary — {doc.RunId}");
        sb.AppendLine();
        sb.AppendLine($"- **Task:** {doc.Task}");
        sb.AppendLine($"- **Mode:** {FormatModeOrStrategy(doc.Mode, doc.Strategy)}");
        if (!string.IsNullOrWhiteSpace(doc.ArchitectModel) || !string.IsNullOrWhiteSpace(doc.WorkerModel))
        {
            sb.AppendLine($"- **Models:** architect `{ThinkingEfforts.FormatModel(doc.ArchitectModel, doc.ArchitectEffort)}`, worker `{ThinkingEfforts.FormatModel(doc.WorkerModel, doc.WorkerEffort)}`");
        }
        sb.AppendLine($"- **Status:** `{doc.Status}` (exit code {doc.ExitCode})");
        sb.AppendLine($"- **Branch:** `{doc.Branch}` (base `{doc.BaseSha}`, head `{doc.HeadSha}`)");
        sb.AppendLine($"- **Dirty workspace choice:** `{doc.DirtyWorkspaceChoice}`");
        if (!string.IsNullOrWhiteSpace(doc.ExecutorVerification))
        {
            sb.AppendLine($"- **Executor verification:** {doc.ExecutorVerification}");
        }

        if (!string.IsNullOrWhiteSpace(doc.ExecutorConsent))
        {
            sb.AppendLine($"- **Executor consent:** {doc.ExecutorConsent}");
        }
        sb.AppendLine($"- **Total cost:** ${doc.Costs.TotalUsd.ToString("0.0000", CultureInfo.InvariantCulture)} (metered ${doc.Costs.MeteredUsd.ToString("0.0000", CultureInfo.InvariantCulture)}, estimated ${doc.Costs.EstimatedUsd.ToString("0.0000", CultureInfo.InvariantCulture)}{(doc.Costs.HasUnknownCost ? ", includes unpriced calls" : "")})");
        sb.AppendLine();
        sb.AppendLine("## Units");
        sb.AppendLine("| Unit | Status | Attempts | Branch / Reports | Note |");
        sb.AppendLine("|---|---|---:|---|---|");
        foreach (var u in doc.Units)
        {
            var links = new List<string>();
            if (u.BlockedBranch is not null)
            {
                links.Add($"`{u.BlockedBranch}`");
            }

            if (u.ReviewReport is not null)
            {
                links.Add($"[review]({u.ReviewReport})");
            }

            if (u.ExtraTestsReport is not null)
            {
                links.Add($"[extra-tests]({u.ExtraTestsReport})");
            }

            if (u.FailureReport is not null)
            {
                links.Add($"[failure-report]({u.FailureReport})");
            }

            var linked = links.Count == 0 ? "-" : string.Join(", ", links);
            sb.AppendLine($"| {u.UnitId}: {EscapePipe(u.Title)} | `{u.Status}` | {u.Attempts} | {linked} | {EscapePipe(u.Reason)} |");
        }

        if (doc.Decisions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Decisions");
            foreach (var d in doc.Decisions)
            {
                sb.AppendLine($"- `{d.DecisionId}` ({d.Type}{(d.UnitId is null ? "" : " on " + d.UnitId)}): `{d.OptionId ?? "pending"}` by {d.Actor}");
            }
        }

        if (doc.ReviewSummary is { } rs)
        {
            sb.AppendLine();
            sb.AppendLine("## Review Findings Summary");
            sb.AppendLine($"- **Confirmed bugs found:** {rs.BugsFound.Count}");
            sb.AppendLine($"- **Bugs fixed:** {rs.BugsFixed.Count}");
            sb.AppendLine($"- **Bugs remaining:** {rs.BugsRemaining.Count}");
            sb.AppendLine($"- **Findings needing manual investigation:** {rs.ManualInvestigation.Count}");
            foreach (var b in rs.BugsRemaining)
            {
                sb.AppendLine($"  - `{b.BugId}` ({b.UnitId} `{b.File}`): {b.Text} [{b.Status}]");
            }
        }

        return sb.ToString();
    }

    private static string EscapePipe(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ');

    private string RelativePath(string fullPath) =>
        Path.GetRelativePath(RunDirectory, fullPath).Replace('\\', '/');

    private static string CompanionMarkdownPath(string jsonPath) =>
        Path.ChangeExtension(jsonPath, ".md");

    /// <summary>Allocates a unique non-overwriting file path (never clobbers an existing report file).</summary>
    private static string AllocatePath(string desiredPath)
    {
        var dir = Path.GetDirectoryName(desiredPath)!;
        Directory.CreateDirectory(dir);
        if (!File.Exists(desiredPath) && !File.Exists(CompanionMarkdownPath(desiredPath)))
        {
            return desiredPath;
        }

        var stem = Path.GetFileNameWithoutExtension(desiredPath);
        var ext = Path.GetExtension(desiredPath);
        for (var n = 2; ; n++)
        {
            var candidate = Path.Combine(dir, $"{stem}.{n}{ext}");
            if (!File.Exists(candidate) && !File.Exists(CompanionMarkdownPath(candidate)))
            {
                return candidate;
            }
        }
    }

    private void WriteText(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Redactor.Redact(content, _secrets), new UTF8Encoding(false));
    }
}
