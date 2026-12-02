#pragma warning disable CA1861 // inline arrays describe scripted architect replies
using System.Text.Json;
using Tokonomy.Core.Abstractions;
using Tokonomy.Core.Config;
using Tokonomy.Core.Model;
using Tokonomy.Core.Planning;
using Tokonomy.Core.Supervision;
using Tokonomy.Llm.Architect;
using Tokonomy.Core.Takeover;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Process;

namespace Tokonomy.E2E.Tests;

/// <summary>
/// Strategy 5 end to end with real git, real gates (host-unsafe) and the real ledger; only the worker and the architect
/// are scripted. The base commit passes the gate ("feature" must be in app.txt), so a regression blocks.
/// </summary>
public sealed class AdaptiveOrchestratorTests : IDisposable
{
    private readonly TestRepo _repo = new(("app.txt", "feature v1\n"), ("README.md", "# demo\n"));
    private readonly string _config;
    private readonly SqliteLedger _ledger;

    public AdaptiveOrchestratorTests()
    {
        _config = Path.Combine(_repo.Path, ".tokonomy");
        _ledger = new SqliteLedger(Path.Combine(_config, "ledger.db"));
    }

    private RunArtifacts Artifacts => new(_config, "run-1");

    public void Dispose()
    {
        _ledger.Dispose();
        _repo.Dispose();
    }

    private static Policy PolicyWithGate(string review = ReviewConfig.Off) => new()
    {
        Models = { Architect = "strong", Worker = "cheap" },
        GateExecution = new GateExecutionConfig { Provider = GateExecutionConfig.HostUnsafeProvider },
        Gates = [new GateConfig { Name = "has-feature", Cmd = Shell.FileContains("app.txt", "feature") }],
        Review = { Mode = review },
    };

    private static WorkUnit Feature(UnitRisk risk = UnitRisk.Low) => new()
    {
        Id = "U1",
        Title = "Feature",
        Spec = "Change app.txt to feature v2",
        Objective = "app.txt describes feature v2",
        Modify = ["app.txt"],
        Files = ["app.txt"],
        Steps = ["Replace the content of app.txt with 'feature v2'"],
        Acceptance = ["app.txt says feature v2"],
        Risk = risk,
    };

    private static WorkUnit Docs() => new()
    {
        Id = "U2",
        Title = "Docs",
        Spec = "Document the feature in DOCS.md",
        Create = ["DOCS.md"],
        Files = ["DOCS.md"],
        Steps = ["Write DOCS.md"],
        Acceptance = ["DOCS.md exists"],
        DependsOn = ["U1"],
    };

    private static Contract Plan(params WorkUnit[] units) => new() { Task = "Ship feature v2 with docs", SchemaVersion = 2, Units = units };

    private async Task<RunOutcome> Run(Contract contract, Policy policy, FakeExecutor executor, IProvider? architect, ExecutionMode mode = ExecutionMode.Supervise)
    {
        var modeId = mode.ToString().ToLowerInvariant();
        _ledger.StartRun(new RunRecord { Id = "run-1", Strategy = modeId, Mode = modeId, TaskId = "t", Repo = _repo.Path, Status = RunStatus.Planned, Started = DateTimeOffset.UtcNow });
        var orchestrator = new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => executor, architect: architect);
        return await orchestrator.RunAsync(new RunRequest
        {
            RunId = "run-1",
            Contract = contract,
            RepoRoot = _repo.Path,
            BaseSha = _repo.Head,
            Policy = policy,
            ExecutorName = "fake",
            Executor = new ExecutorDefinition { Cmd = ["fake"], Capabilities = { Headless = true, ReportsTokens = true } },
            Artifacts = Artifacts,
            Mode = mode,
            WorkerModel = policy.Models.Worker,
            UseGates = true,
            AllowEscalation = true,
            MaxAttempts = 2,
        }, null, default);
    }

    private static Action<Brief, string> Do(params (string File, string Content)[] writes) => (_, dir) =>
    {
        foreach (var (file, content) in writes)
        {
            var full = Path.Combine(dir, file);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
    };

    private static (string, string) Report(string status, string reason = "", string description = "", params string[] evidence) =>
        (WorkerReports.FileName, JsonSerializer.Serialize(new { status, reason, description, evidence, decision_required = status == "blocked" }));

    /// <summary>A supervision reply: the JSON decision in a fence, then optional edit blocks.</summary>
    private static string Decide(object decision, string edits = "") =>
        "```json\n" + JsonSerializer.Serialize(decision) + "\n```\n" + edits;

    private static string Approve(string summary = "follows the plan") => JsonSerializer.Serialize(new { verdict = "approve", summary, findings = Array.Empty<object>() });

    // ---------------------------------------------------------------- decomposition

    [Fact]
    public async Task An_oversized_unit_is_split_into_smaller_units_that_inherit_its_acceptance()
    {
        var policy = PolicyWithGate();
        policy.Escalation.MaxDiffLines = 5;
        var big = string.Concat(Enumerable.Range(0, 12).Select(i => $"line {i}\n"));
        var executor = new FakeExecutor(
            Do(("app.txt", big)),                                   // oversized and the gate fails
            (brief, dir) =>
            {
                Assert.Equal("feature v1\n", File.ReadAllText(Path.Combine(dir, "app.txt")).ReplaceLineEndings("\n")); // reset to the unit start
                File.WriteAllText(Path.Combine(dir, "part1.txt"), "one\n");
            },
            Do(("app.txt", "feature v2\n")));
        var architect = new FakeArchitect(
            JsonSerializer.Serialize(new
            {
                reason = "two independent changes",
                parts = new object[]
                {
                    new { id = "U1a", title = "Part one", spec = "write part1.txt", steps = new[] { "write part1.txt" }, files = new { create = new[] { "part1.txt" } } },
                    new { id = "U1b", title = "Part two", spec = "update app.txt", steps = new[] { "write feature v2" }, files = new { modify = new[] { "app.txt" } } },
                },
            }),
            Approve(),
            Approve());

        var outcome = await Run(Plan(Feature()), policy, executor, architect);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        Assert.Equal([("U1", "split"), ("U1a", "accepted"), ("U1b", "accepted")], outcome.Units.Select(u => (u.UnitId, u.Status)));
        Assert.Equal(DecomposePrompt.System, architect.Requests[0].System);
        Assert.Contains("app.txt says feature v2", executor.Calls[2].Brief.Body, StringComparison.Ordinal); // the original acceptance moved to the last part
        var state = Artifacts.LoadPlanState()!;
        Assert.Equal(UnitProgress.Superseded, state.Progress["U1"]);
        Assert.Equal("split", _ledger.GetSummary("run-1")!.Interventions.Single().Outcome);
    }

    // ---------------------------------------------------------------- architectural review

    [Fact]
    public async Task A_review_that_requests_changes_sends_the_unit_back_with_its_findings()
    {
        var executor = new FakeExecutor(Do(("app.txt", "feature v2\n"), ("hack.txt", "global state\n")), Do(("app.txt", "feature v2\n")));
        var architect = new FakeArchitect(
            JsonSerializer.Serialize(new
            {
                verdict = "request_changes",
                summary = "unplanned file",
                findings = new object[] { new { severity = "high", category = "unrelated_change", file = "hack.txt", description = "hack.txt is not part of the plan", recommendation = "remove it" } },
            }),
            Approve());

        var outcome = await Run(Plan(Feature()), PolicyWithGate(ReviewConfig.Always), executor, architect);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        Assert.Contains("hack.txt is not part of the plan", executor.Calls[1].Brief.Body, StringComparison.Ordinal);
        Assert.Equal(1, _ledger.GetStats("run-1").ReviewChangeRequests);
        Assert.Equal(1, _ledger.GetStats("run-1").ArchitecturalViolations);
    }

    [Fact]
    public async Task A_review_that_blocks_fails_the_unit_even_though_the_gates_passed()
    {
        var executor = new FakeExecutor(Do(("app.txt", "feature v2\n")));
        var architect = new FakeArchitect(JsonSerializer.Serialize(new { verdict = "blocked", summary = "violates ADR-1", findings = Array.Empty<object>() }));

        var outcome = await Run(Plan(Feature()), PolicyWithGate(ReviewConfig.Always), executor, architect);

        Assert.Equal(RunStatus.Fail, outcome.Status);
        Assert.Contains("review blocked unit: violates ADR-1", outcome.Error, StringComparison.Ordinal);
        Assert.Equal(_repo.Head, outcome.HeadSha);
    }

    [Theory]
    [InlineData(ReviewConfig.OnUnavailableAccept, RunStatus.Pass)]
    [InlineData(ReviewConfig.OnUnavailableFail, RunStatus.Fail)]
    public async Task An_unavailable_review_follows_policy(string onUnavailable, RunStatus expected)
    {
        var policy = PolicyWithGate(ReviewConfig.Always);
        policy.Review.OnUnavailable = onUnavailable;
        var executor = new FakeExecutor(Do(("app.txt", "feature v2\n")));

        var outcome = await Run(Plan(Feature()), policy, executor, new UnreachableArchitect());

        Assert.Equal(expected, outcome.Status);
        Assert.Equal(UnitReviewVerdict.Unavailable, _ledger.GetSummary("run-1")!.Reviews.Single().Verdict);
    }

    [Fact]
    public async Task A_review_never_runs_when_the_gates_failed()
    {
        var policy = PolicyWithGate(ReviewConfig.Always);
        var executor = new FakeExecutor(
            Do(("app.txt", "nothing\n")),     // attempt 1: gates fail -> no review
            Do(("app.txt", "feature v2\n"))); // attempt 2: gates pass -> single review
        var architect = new FakeArchitect(Approve());

        var outcome = await Run(Plan(Feature()), policy, executor, architect);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        Assert.Single(architect.Requests);
        Assert.Contains("feature v2", architect.Requests[0].User, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Small_diff_review_makes_a_single_architect_call_and_records_coverage()
    {
        var executor = new FakeExecutor(Do(("app.txt", "feature v2\n")));
        var architect = new FakeArchitect(Approve());

        var outcome = await Run(Plan(Feature()), PolicyWithGate(ReviewConfig.Always), executor, architect);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        var req = Assert.Single(architect.Requests);
        Assert.DoesNotContain("... (diff truncated)", req.User, StringComparison.Ordinal);
        var covPayload = ReadCoverageEvent("review_coverage", "unit_review");
        Assert.Equal(1, covPayload.GetProperty("coverage").GetProperty("chunks").GetInt32());
        Assert.False(covPayload.GetProperty("coverage").GetProperty("truncated").GetBoolean());
        Assert.Empty(covPayload.GetProperty("coverage").GetProperty("unreviewed_files").EnumerateArray().ToList());
    }

    [Fact]
    public async Task Large_diff_chunks_per_file_merges_without_diff_and_covers_every_file()
    {
        var files = new[] { ("a.txt", "app.txt"), ("src/P1.cs", new string('1', 600) + "\n"), ("src/P2.cs", new string('2', 600) + "\n"), ("src/P3.cs", new string('3', 600) + "\n") };
        var policy = PolicyWithGate(ReviewConfig.Always);
        policy.Review.MaxChunkChars = 900;
        policy.Review.MaxChunksPerReview = 8;
        var executor = new FakeExecutor(Do(("app.txt", "feature v2\n"), ("src/P1.cs", files[1].Item2), ("src/P2.cs", files[2].Item2), ("src/P3.cs", files[3].Item2)));
        var architect = new FakeArchitect(Approve());

        var outcome = await Run(Plan(Feature()), policy, executor, architect);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        Assert.True(architect.Requests.Count >= 3); // chunk calls + 1 merge call
        var chunkCalls = architect.Requests[..^1];
        var mergeCall = architect.Requests[^1];
        Assert.Contains("Per-chunk review results", mergeCall.User, StringComparison.Ordinal);
        Assert.DoesNotContain("diff --git", mergeCall.User, StringComparison.Ordinal);
        var seenChunks = string.Join("\n", chunkCalls.Select(c => c.User));
        Assert.Contains("src/P1.cs", seenChunks, StringComparison.Ordinal);
        Assert.Contains("src/P2.cs", seenChunks, StringComparison.Ordinal);
        Assert.Contains("src/P3.cs", seenChunks, StringComparison.Ordinal);
        var covPayload = ReadCoverageEvent("review_coverage", "unit_review");
        Assert.False(covPayload.GetProperty("coverage").GetProperty("truncated").GetBoolean());
        Assert.Contains("src/P3.cs", covPayload.GetProperty("coverage").GetProperty("reviewed_files").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Diff_over_chunk_ceiling_skips_partial_review_returns_split_recommended_and_lists_unreviewed_files()
    {
        var policy = PolicyWithGate(ReviewConfig.Always);
        policy.Review.MaxChunkChars = 400;
        policy.Review.MaxChunksPerReview = 1;
        policy.Supervision.MaxSplitsPerRun = 0; // force fallback instead of decomposing
        var executor = new FakeExecutor(Do(
            ("app.txt", "feature v2\n"),
            ("src/Big1.cs", string.Join("\n", Enumerable.Range(0, 30).Select(n => $"// big1 line {n}"))),
            ("src/Big2.cs", string.Join("\n", Enumerable.Range(0, 30).Select(n => $"// big2 line {n}")))));
        var architect = new FakeArchitect(Approve());

        var outcome = await Run(Plan(Feature()), policy, executor, architect);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        Assert.Empty(architect.Requests); // never partially reviews over-ceiling diffs
        Assert.Equal(UnitReviewVerdict.SplitRecommended, _ledger.GetSummary("run-1")!.Reviews.Single().Verdict);
        var covPayload = ReadCoverageEvent("review_coverage", "unit_review");
        Assert.True(covPayload.GetProperty("coverage").GetProperty("truncated").GetBoolean());
        var unreviewed = covPayload.GetProperty("coverage").GetProperty("unreviewed_files").EnumerateArray().Select(e => e.GetProperty("path").GetString()).ToList();
        Assert.Contains("src/Big1.cs", unreviewed);
        Assert.Contains("src/Big2.cs", unreviewed);
    }

    private JsonElement ReadCoverageEvent(string eventKind, string reviewKind)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_config, "ledger.db")};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json FROM events WHERE run_id = 'run-1' AND kind = $k ORDER BY id DESC";
        cmd.Parameters.AddWithValue("$k", eventKind);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            using var doc = JsonDocument.Parse(r.GetString(0));
            if (doc.RootElement.TryGetProperty("kind", out var k) && k.GetString() == reviewKind)
            {
                return doc.RootElement.Clone();
            }
        }

        throw new InvalidOperationException($"No {reviewKind} event found.");
    }

    /// <summary>An architect whose every call fails, like a provider outage.</summary>
    private sealed class UnreachableArchitect : IProvider
    {
        public Task<ProviderResponse> CompleteAsync(ProviderRequest request, CancellationToken ct) =>
            throw new HttpRequestException("connection refused");
    }
}
