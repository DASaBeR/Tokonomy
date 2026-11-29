using System.Text.Json;
using Spectre.Console;
using Tokonomy.Cli;
using Tokonomy.Cli.Infrastructure;
using Tokonomy.Core.Abstractions;
using Tokonomy.Core.Config;
using Tokonomy.Core.Decisions;
using Tokonomy.Core.Model;
using Tokonomy.Core.Supervision;
using Tokonomy.Llm.Providers;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Process;

namespace Tokonomy.E2E.Tests;

public sealed class ModeOrchestratorTests : IDisposable
{
    private readonly TestRepo _repo = new(("app.txt", "feature v1\n"), ("README.md", "# demo\n"));
    private readonly string _config;
    private readonly SqliteLedger _ledger;

    public ModeOrchestratorTests()
    {
        _config = Path.Combine(_repo.Path, ".tokonomy");
        _ledger = new SqliteLedger(Path.Combine(_config, "ledger.db"));
    }

    public void Dispose()
    {
        _ledger.Dispose();
        _repo.Dispose();
    }

    private static Policy PolicyWithGate(string onFailure = DecisionsConfig.OnUnitFailureStop, string extraTests = "risky_units") => new()
    {
        Models = { Architect = "strong", Worker = "cheap" },
        GateExecution = new GateExecutionConfig { Provider = GateExecutionConfig.HostUnsafeProvider },
        Gates = [new GateConfig { Name = "has-feature", Cmd = Shell.FileContains("app.txt", "feature") }],
        Decisions = new DecisionsConfig { OnUnitFailure = onFailure, MaxEscalationUsd = 1.00m },
        ExtraTests = extraTests,
    };

    private static Contract ThreeUnitContract(string[]? riskTagsU1 = null) => new()
    {
        Task = "Implement 3 units",
        Units =
        [
            new WorkUnit
            {
                Id = "U1",
                Title = "First unit",
                Spec = "Update u1.txt",
                RiskTags = riskTagsU1 ?? [],
                AcceptanceItems = [new AcceptanceCriterion("R1", "U1 passes")],
            },
            new WorkUnit { Id = "U2", Title = "Second unit", Spec = "Update u2.txt", DependsOn = ["U1"] },
            new WorkUnit { Id = "U3", Title = "Third unit", Spec = "Update u3.txt", DependsOn = ["U2"] },
        ],
    };

    private RunRequest Request(string runId, Contract contract, Policy policy, ExecutionMode mode, ResumeRequest? resume = null) => new()
    {
        RunId = runId,
        Contract = contract,
        RepoRoot = _repo.Path,
        BaseSha = _repo.Head,
        Policy = policy,
        ExecutorName = "fake",
        Executor = new ExecutorDefinition { Cmd = ["fake"], Capabilities = new() { Headless = true, ModelOverride = true } },
        Artifacts = new RunArtifacts(_config, runId),
        Mode = mode,
        Prices = new PriceTable(new Dictionary<string, ModelPrice>
        {
            ["strong"] = new() { Input = 2m, Output = 10m },
            ["cheap"] = new() { Input = 0.1m, Output = 0.5m },
        }),
        Resume = resume,
    };

    [Fact]
    public async Task Solo_mode_runs_three_units_with_strong_model_and_no_review()
    {
        const string runId = "solo-3";
        var contract = ThreeUnitContract();
        var policy = PolicyWithGate();
        _ledger.StartRun(new RunRecord { Id = runId, Strategy = "solo", Mode = "solo", TaskId = "t", Repo = _repo.Path, BaseSha = _repo.Head, Started = DateTimeOffset.UtcNow });

        var worker = new FakeExecutor(
            FakeExecutor.Write("u1.txt", "1\n"),
            FakeExecutor.Write("u2.txt", "2\n"),
            FakeExecutor.Write("u3.txt", "3\n"));
        var architect = new FakeArchitect("should never be called for review");

        var orchestrator = new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => worker, architect: architect);
        var outcome = await orchestrator.RunAsync(Request(runId, contract, policy, ExecutionMode.Solo), observer: null, CancellationToken.None);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        Assert.Equal(3, outcome.Units.Count);
        Assert.All(outcome.Units, u => Assert.Equal(UnitOutcome.Accepted, u.Status));
        Assert.Equal(3, worker.Calls.Count);
        Assert.All(worker.Calls, c => Assert.Equal("strong", c.Model));
        Assert.Empty(architect.Requests);
        Assert.NotNull(outcome.ReportSummaryPath);
        Assert.True(File.Exists(outcome.ReportSummaryPath));
        Assert.Equal("solo", _ledger.GetRun(runId)!.Mode);
    }

    [Fact]
    public async Task Review_mode_injects_comments_into_next_unit_brief_never_blocks_and_skips_bug_offer_when_clean()
    {
        const string runId = "review-clean";
        var contract = ThreeUnitContract();
        var policy = PolicyWithGate();
        _ledger.StartRun(new RunRecord { Id = runId, Strategy = "review", Mode = "review", TaskId = "t", Repo = _repo.Path, BaseSha = _repo.Head, Started = DateTimeOffset.UtcNow });

        var worker = new FakeExecutor(
            FakeExecutor.Write("u1.txt", "1\n"),
            FakeExecutor.Write("u2.txt", "2\n"),
            FakeExecutor.Write("u3.txt", "3\n"));
        var architect = new FakeArchitect(
            """{"unit":"U1","comments":[{"severity":"improvement","file":"u1.txt","line":1,"text":"Always validate inputs cleanly","confidence":"medium"}]}""",
            """{"unit":"U2","comments":[]}""",
            """{"unit":"U3","comments":[]}""");

        var observer = new RecordingObserver();
        var orchestrator = new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => worker, architect: architect);
        var outcome = await orchestrator.RunAsync(Request(runId, contract, policy, ExecutionMode.Review), observer, CancellationToken.None);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        Assert.All(worker.Calls, c => Assert.Equal("cheap", c.Model));
        Assert.Contains("## Lessons from earlier reviews", worker.Calls[1].Brief.Body, StringComparison.Ordinal);
        Assert.Contains("Always validate inputs cleanly", worker.Calls[1].Brief.Body, StringComparison.Ordinal);
        Assert.Contains(CallPurposes.UnitReviewComments, _ledger.GetSummary(runId)!.Purposes.Select(p => p.Purpose));
        Assert.Equal(3, observer.ReviewCommentCount);
        Assert.True(File.Exists(Path.Combine(outcome.ReportDirectory!, "U1", "review.json")));
        Assert.True(File.Exists(Path.Combine(outcome.ReportDirectory!, "U1", "review.md")));
        Assert.Empty(_ledger.ListDecisions(runId));
    }

    [Fact]
    public async Task Review_mode_offers_and_executes_strong_bug_fixes_when_confirmed_bugs_exist()
    {
        const string runId = "review-bugs";
        var contract = new Contract
        {
            Task = "Feature",
            Units = [new WorkUnit { Id = "U1", Title = "Build u1", Spec = "Write u1.txt" }],
        };
        var policy = PolicyWithGate();
        _ledger.StartRun(new RunRecord { Id = runId, Strategy = "review", Mode = "review", TaskId = "t", Repo = _repo.Path, BaseSha = _repo.Head, Started = DateTimeOffset.UtcNow });

        var worker = new FakeExecutor(
            FakeExecutor.Write("u1.txt", "buggy\n"),
            FakeExecutor.Write("u1.txt", "fixed!\n"));
        var architect = new FakeArchitect(
            """{"unit":"U1","comments":[{"severity":"bug","file":"u1.txt","line":1,"text":"Null crash on empty token","confidence":"high"},{"severity":"risk","file":"u1.txt","line":2,"text":"Check edge retry","confidence":"medium"}]}""",
            """{"unit":"F1","comments":[]}""");

        var gate = new ScriptedGate(d =>
            d.Type == DecisionType.ReviewFindings
                ? new DecisionAnswer(d.Id, "fix_all", new DecisionSource(DecisionSourceKind.Interactive, "test"), null, DateTimeOffset.UtcNow)
                : null);

        var orchestrator = new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => worker, architect: architect, decisionGate: gate);
        var outcome = await orchestrator.RunAsync(Request(runId, contract, policy, ExecutionMode.Review), observer: null, CancellationToken.None);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        Assert.Equal("cheap", worker.Calls[0].Model);
        Assert.Equal("strong", worker.Calls[1].Model);
        Assert.NotNull(outcome.ReviewSummary);
        Assert.Single(outcome.ReviewSummary!.BugsFound);
        Assert.Single(outcome.ReviewSummary.BugsFixed);
        Assert.Empty(outcome.ReviewSummary.BugsRemaining);
        Assert.Single(outcome.ReviewSummary.ManualInvestigation);
        Assert.Contains("tokonomy(F1):", _repo.Git("log", "--oneline", outcome.Branch));
    }

    [Fact]
    public async Task Supervise_mode_shared_failure_counter_triggers_takeover_at_two_and_extra_tests_drop_uncited()
    {
        const string runId = "supervise-flow";
        var contract = new Contract
        {
            Task = "Auth",
            Units =
            [
                new WorkUnit
                {
                    Id = "U1",
                    Title = "Auth unit",
                    Spec = "Edit app.txt safely",
                    RiskTags = ["security"],
                    AcceptanceItems = [new AcceptanceCriterion("R1", "Must keep feature")],
                },
            ],
        };
        var policy = PolicyWithGate();
        _ledger.StartRun(new RunRecord { Id = runId, Strategy = "supervise", Mode = "supervise", TaskId = "t", Repo = _repo.Path, BaseSha = _repo.Head, Started = DateTimeOffset.UtcNow });

        // Attempt 1 breaks app.txt gate (shared counter = 1); Attempt 2 fixes app.txt so gates pass -> review rejects (counter = 2 -> takeover!).
        var worker = new FakeExecutor(
            FakeExecutor.Write("app.txt", "broken\n"),
            FakeExecutor.Write("app.txt", "feature v2\n"));
        var architect = new FakeArchitect(
            // 1. Supervise review rejects attempt 2 (counter reaches 2!)
            """{"verdict":"request_changes","summary":"Missing check","findings":[{"severity":"high","category":"edge_case","file":"app.txt","description":"Needs guard","recommendation":"Add guard"}]}""",
            // 2. Takeover search/replace edit on app.txt
            FakeArchitect.Edit("app.txt", "feature v2", "feature v2 guarded"),
            // 3. Extra tests generation: 1 valid citing R1, 1 missing requirement -> dropped and listed!
            """{"unit":"U1","tests":[{"name":"ChecksGuard","requirement":"R1","behavior":"App keeps feature guard","path":"tests/guard_extra.txt","content":"extra test ok\n"},{"name":"NoCitationTest","behavior":"Uncited edge test","path":"tests/uncited.txt","content":"should be dropped\n"}]}""");

        var observer = new RecordingObserver();
        var orchestrator = new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => worker, architect: architect);
        var outcome = await orchestrator.RunAsync(Request(runId, contract, policy, ExecutionMode.Supervise), observer, CancellationToken.None);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        Assert.Equal(1, observer.TakingOverCalls);
        Assert.Equal(CallPurposes.Takeover, _ledger.GetSummary(runId)!.Purposes.FirstOrDefault(p => p.Purpose == CallPurposes.Takeover)?.Purpose);
        Assert.Equal(CallPurposes.ExtraTests, _ledger.GetSummary(runId)!.Purposes.FirstOrDefault(p => p.Purpose == CallPurposes.ExtraTests)?.Purpose);

        var extraReportPath = Path.Combine(outcome.ReportDirectory!, "U1", "extra-tests.json");
        Assert.True(File.Exists(extraReportPath));
        var extraText = File.ReadAllText(extraReportPath);
        Assert.Contains("ChecksGuard", extraText, StringComparison.Ordinal);
        Assert.Contains("NoCitationTest", extraText, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_repo.Path, "tests", "uncited.txt")));
        Assert.Equal("feature v2 guarded\n", _repo.Git("show", $"{outcome.Branch}:app.txt"));
    }

    [Fact]
    public async Task Supervise_takeover_failure_offers_try_strong_once_more_in_pause_menu()
    {
        const string runId = "supervise-takeover-fail";
        var contract = new Contract
        {
            Task = "Single",
            Units = [new WorkUnit { Id = "U1", Title = "Failing", Spec = "Write" }],
        };
        var policy = PolicyWithGate();
        _ledger.StartRun(new RunRecord { Id = runId, Strategy = "supervise", Mode = "supervise", TaskId = "t", Repo = _repo.Path, BaseSha = _repo.Head, Started = DateTimeOffset.UtcNow });

        // Both worker attempts fail gate -> shared counter reaches 2 -> takeover edit fails gate -> UnitFailure raised!
        var worker = new FakeExecutor(FakeExecutor.Write("app.txt", "broken\n"));
        var architect = new FakeArchitect(FakeArchitect.Edit("app.txt", "broken", "still_broken"));
        PendingDecision? capturedDecision = null;
        var gate = new ScriptedGate(d =>
        {
            capturedDecision = d;
            return null; // Pause cleanly
        });

        var orchestrator = new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => worker, architect: architect, decisionGate: gate);
        var outcome = await orchestrator.RunAsync(Request(runId, contract, policy, ExecutionMode.Supervise), observer: null, CancellationToken.None);

        Assert.Equal(RunStatus.AwaitingDecision, outcome.Status);
        Assert.NotNull(capturedDecision);
        Assert.Equal(DecisionType.UnitFailure, capturedDecision!.Type);
        Assert.Contains(capturedDecision.Options, o => o.Id == "escalate" && o.Label == "Try the strong model once more");
    }

    [Fact]
    public async Task Skip_creates_blocked_branch_resets_workspace_pauses_dependent_returns_PassWithBlocked_exit2_and_resumes_cleanly()
    {
        WriteCliConfig(onUnitFailure: DecisionsConfig.OnUnitFailureSkip);
        var artifactsDir = Path.Combine(_repo.Path, ".tokonomy", "runs");
        Directory.CreateDirectory(artifactsDir);

        // Plan manually saved so U1 fails, U2 depends on U1 (BlockedDependency -> skipped by policy), U3 independent passes.
        const string runId = "skip-e2e";
        var contract = new Contract
        {
            Task = "Mixed skip",
            Units =
            [
                new WorkUnit { Id = "U1", Title = "Failing unit", Spec = "Try writing u1.txt" },
                new WorkUnit { Id = "U2", Title = "Dependent", Spec = "Depends on U1", DependsOn = ["U1"] },
                new WorkUnit { Id = "U3", Title = "Independent", Spec = "Writes u3.txt" },
            ],
        };
        var baseSha = _repo.Head;
        using (var ledger = new SqliteLedger(Path.Combine(_config, "ledger.db")))
        {
            ledger.StartRun(new RunRecord { Id = runId, Strategy = "review", Mode = "review", TaskId = "mixed", Repo = _repo.Path, BaseSha = baseSha, Status = RunStatus.Planned, Started = DateTimeOffset.UtcNow });
        }

        new RunArtifacts(_config, runId).SavePlan(new PlanFile
        {
            RunId = runId,
            Task = contract.Task,
            Strategy = "review",
            Mode = "review",
            BaseSha = baseSha,
            Created = DateTimeOffset.UtcNow,
            Contract = contract,
        });

        // U1 attempts fail gate (`app.txt` without "feature"), while creating `partial.txt`; U3 succeeds without touching `app.txt`!
        var worker = new FakeExecutor(
            (_, dir) => { File.WriteAllText(Path.Combine(dir, "app.txt"), "broken\n"); File.WriteAllText(Path.Combine(dir, "partial.txt"), "wip\n"); },
            (_, dir) => { File.WriteAllText(Path.Combine(dir, "app.txt"), "broken2\n"); File.WriteAllText(Path.Combine(dir, "partial.txt"), "wip2\n"); },
            (_, dir) => File.WriteAllText(Path.Combine(dir, "u3.txt"), "independent ok\n"));
        var architect = new FakeArchitect(
            """{"deliverable":"U1 deliverable","implemented":"partial.txt","missing":"feature fix","failed_gates":["has-feature"],"tried":"2 attempts","failure_location":"app.txt","root_cause":"removed feature keyword","recommended_next_steps":["restore feature"],"downstream_consequences":"U2 blocked"}""",
            """{"unit":"U3","comments":[]}""");

        var services = new Services
        {
            ExecutorFactory = _ => worker,
            ProviderFactory = (_, _) => architect,
        };

        var (exitCode, output) = await Cli(services, "run", "--plan", runId, "--on-unit-failure", "skip", "--config", _config);

        Assert.Equal(2, exitCode); // PassWithBlocked -> exit code 2!
        Assert.Contains("report:", output, StringComparison.Ordinal);

        // Verify blocked branch exists with partial work, and run branch does NOT have partial.txt or broken app.txt!
        var blockedBranch = $"tokonomy/{runId}-U1-blocked";
        Assert.Equal("wip2\n", _repo.Git("show", $"{blockedBranch}:partial.txt"));
        Assert.Equal("feature v1\n", _repo.Git("show", $"tokonomy/{runId}:app.txt"));
        Assert.Equal("independent ok\n", _repo.Git("show", $"tokonomy/{runId}:u3.txt"));

        // Verify failure report written with model narrative + Tokonomy facts and linked in run summary
        var failureJson = Path.Combine(_repo.Path, ".tokonomy", "reports", runId, "U1", "failure-report.json");
        Assert.True(File.Exists(failureJson));
        var failureText = File.ReadAllText(failureJson);
        Assert.Contains("removed feature keyword", failureText, StringComparison.Ordinal);
        Assert.Contains(blockedBranch, failureText, StringComparison.Ordinal);

        // `tokonomy report <run-id>` reads the saved report files
        var (repExit, repOut) = await Cli(services, "report", runId, "--config", _config);
        Assert.Equal(0, repExit);
        Assert.Contains("Saved report:", repOut, StringComparison.Ordinal);
        Assert.Contains(blockedBranch, repOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pause_on_UnitFailure_then_decide_skip_and_resume_does_not_rerun_blocked_unit()
    {
        WriteCliConfig(onUnitFailure: DecisionsConfig.OnUnitFailureStop);
        const string runId = "pause-skip-resume";
        var contract = new Contract
        {
            Task = "Pause then skip",
            Units =
            [
                new WorkUnit { Id = "U1", Title = "Failing unit", Spec = "Write app" },
                new WorkUnit { Id = "U2", Title = "Next", Spec = "Write u2" },
            ],
        };
        var baseSha = _repo.Head;
        using (var ledger = new SqliteLedger(Path.Combine(_config, "ledger.db")))
        {
            ledger.StartRun(new RunRecord { Id = runId, Strategy = "solo", Mode = "solo", TaskId = "t", Repo = _repo.Path, BaseSha = baseSha, Status = RunStatus.Planned, Started = DateTimeOffset.UtcNow });
        }

        new RunArtifacts(_config, runId).SavePlan(new PlanFile
        {
            RunId = runId,
            Task = contract.Task,
            Strategy = "solo",
            Mode = "solo",
            BaseSha = baseSha,
            Created = DateTimeOffset.UtcNow,
            Contract = contract,
        });

        // Wait: non-interactive default on_unit_failure=stop answers UnitFailure automatically; use RunOrchestrator directly with PausingDecisionGate for step 1 pause!
        var failWorker = new FakeExecutor(FakeExecutor.Write("app.txt", "broken\n"));
        using (var ledger = new SqliteLedger(Path.Combine(_config, "ledger.db")))
        {
            var orch1 = new RunOrchestrator(new ProcessRunner(), ledger, new Supervisor(), _ => failWorker, architect: null, decisionGate: new PausingDecisionGate());
            var r1 = await orch1.RunAsync(Request(runId, contract, PolicyWithGate(), ExecutionMode.Solo), null, CancellationToken.None);
            Assert.Equal(RunStatus.AwaitingDecision, r1.Status);
        }

        var decId = $"dec_{runId}_1";
        var (decExit, _) = await Cli(new Services(), "decide", decId, "skip", "--config", _config);
        Assert.Equal(0, decExit);

        var resumeWorker = new FakeExecutor(FakeExecutor.Write("u2.txt", "u2 done\n"));
        var (resExit, resOut) = await Cli(new Services { ExecutorFactory = _ => resumeWorker }, "run", "--resume", runId, "--config", _config);

        Assert.Equal(2, resExit);
        Assert.Contains("u2.txt", _repo.Git("ls-tree", "-r", "--name-only", $"tokonomy/{runId}"), StringComparison.Ordinal);
        // Only U2 executed on resume; U1 was NOT re-run!
        Assert.Single(resumeWorker.Calls);
        Assert.Contains("U2", resumeWorker.Calls[0].Brief.Label, StringComparison.Ordinal);
        Assert.Contains("report:", resOut, StringComparison.Ordinal);
    }

    private void WriteCliConfig(string onUnitFailure)
    {
        Directory.CreateDirectory(_config);
        File.WriteAllText(Path.Combine(_config, "policy.yaml"), $"""
            models:
              architect: strong
              worker: cheap
            executors:
              default: fake
            gate_execution:
              provider: host-unsafe
            gates:
              - {"{"} name: has-feature, cmd: {Shell.YamlArray(Shell.FileContains("app.txt", "feature"))} {"}"}
            decisions:
              on_unit_failure: {onUnitFailure}
            """);
        File.WriteAllText(Path.Combine(_config, "executors.yaml"), """
            executors:
              fake:
                cmd: ["fake"]
                capabilities: { headless: true, model_override: true }
            """);
    }

    private static async Task<(int Exit, string Output)> Cli(Services services, params string[] args)
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer),
            Interactive = InteractionSupport.No,
        });
        console.Profile.Width = 220;
        var exit = await TokonomyApp.RunAsync(args, console, services: services);
        return (exit, writer.ToString());
    }

    private sealed class RecordingObserver : IRunObserver
    {
        public int ReviewCommentCount { get; private set; }
        public int TakingOverCalls { get; private set; }

        public void ReviewCommentsRecorded(WorkUnit unit, ReviewCommentReport report, string? reportPath) => ReviewCommentCount++;
        public void TakingOver(WorkUnit unit, decimal? estimatedUsd) => TakingOverCalls++;
    }

    private sealed class ScriptedGate(Func<PendingDecision, DecisionAnswer?> pick) : IDecisionGate
    {
        public Task<DecisionAnswer?> RequestAsync(PendingDecision decision, CancellationToken ct) =>
            Task.FromResult(pick(decision));
    }
}
