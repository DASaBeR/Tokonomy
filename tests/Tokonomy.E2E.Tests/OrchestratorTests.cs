using Tokonomy.Bench;
using Tokonomy.Core.Config;
using Tokonomy.Core.Model;
using Tokonomy.Core.Supervision;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Process;

namespace Tokonomy.E2E.Tests;

public sealed class OrchestratorTests : IDisposable
{
    // The base commit passes the gate, so a regression on it blocks (a gate red at baseline would be pre-existing).
    private readonly TestRepo _repo = new(("app.txt", "feature v1\n"), ("README.md", "# demo\n"));
    private readonly string _config;
    private readonly SqliteLedger _ledger;

    public OrchestratorTests()
    {
        _config = Path.Combine(_repo.Path, ".tokonomy");
        _ledger = new SqliteLedger(Path.Combine(_config, "ledger.db"));
    }

    public void Dispose()
    {
        _ledger.Dispose();
        _repo.Dispose();
    }

    private static Policy PolicyWithGate() => new()
    {
        Models = { Architect = "strong", Worker = "cheap" },
        GateExecution = new GateExecutionConfig { Provider = GateExecutionConfig.HostUnsafeProvider },
        Gates = [new GateConfig { Name = "has-feature", Cmd = Shell.FileContains("app.txt", "feature") }],
    };

    private static Contract TwoUnits() => new()
    {
        Task = "Add the feature and docs",
        Units =
        [
            new WorkUnit { Id = "U1", Title = "Feature", Spec = "Add 'feature' to app.txt" },
            new WorkUnit { Id = "U2", Title = "Docs", Spec = "Document it", DependsOn = ["U1"] },
        ],
        Rules = [new Rule("R1", "keep it small")],
    };

    private async Task<RunOutcome> Run(
        Contract contract,
        Policy policy,
        FakeExecutor executor,
        string strategyId = "4",
        string runId = "run-1",
        Tokonomy.Llm.Providers.PriceTable? prices = null,
        bool workerIsStrong = false,
        bool useGates = true,
        bool allowEscalation = true,
        int? maxAttempts = null,
        bool rawPrompt = false)
    {
        _ledger.StartRun(new RunRecord { Id = runId, Strategy = strategyId, TaskId = "t", Repo = _repo.Path, Status = RunStatus.Planned, Started = DateTimeOffset.UtcNow });
        var orchestrator = new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => executor);
        return await orchestrator.RunAsync(new RunRequest
        {
            RunId = runId,
            Contract = contract,
            RepoRoot = _repo.Path,
            BaseSha = _repo.Head,
            Policy = policy,
            ExecutorName = "fake",
            Executor = new ExecutorDefinition { Cmd = ["fake"], Capabilities = { Headless = true, ReportsTokens = true } },
            Artifacts = new RunArtifacts(_config, runId),
            WorkerModel = workerIsStrong ? policy.Models.Architect : policy.Models.Worker,
            UseGates = useGates,
            AllowEscalation = allowEscalation,
            MaxAttempts = maxAttempts,
            RawPrompt = rawPrompt,
            Prices = prices ?? Tokonomy.Llm.Providers.PriceTable.Empty,
        }, null, default);
    }

    [Fact]
    public async Task Direct_arm_sends_the_raw_task_with_no_brief_no_gates_and_the_strong_model()
    {
        var executor = new FakeExecutor(FakeExecutor.Write("app.txt", "direct\n"));
        var arm = BenchArm.Direct;

        var outcome = await Run(Contract.SingleUnit("Add a feature to app.txt"), PolicyWithGate(), executor, arm.Id,
            workerIsStrong: arm.WorkerIsStrong, useGates: arm.UseGates, allowEscalation: arm.AllowEscalation, maxAttempts: arm.MaxAttempts, rawPrompt: arm.RawPrompt);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        var (brief, model) = Assert.Single(executor.Calls);
        Assert.Equal("strong", model);
        Assert.Equal("Add a feature to app.txt", brief.Prompt);
        Assert.Equal("", brief.Body);
        Assert.False(arm.UsesArchitectPlan || arm.UseGates || arm.AllowEscalation);
        Assert.Equal(1, arm.MaxAttempts);
        Assert.Same(BenchArm.Direct, BenchArm.Parse("direct"));
    }

    [Fact]
    public async Task Tokens_without_a_reported_cost_are_priced_from_the_price_table_instead_of_counting_as_free()
    {
        var executor = new FakeExecutor(FakeExecutor.Write("app.txt", "feature v2\n"))
        {
            Usage = [new WorkerUsage("flash", 1_000_000, 100_000, 0, null)],
        };
        var prices = new Tokonomy.Llm.Providers.PriceTable(new Dictionary<string, Tokonomy.Llm.Providers.ModelPrice>
        {
            ["flash"] = new() { Input = 1m, Output = 10m },
        });
        var contract = new Contract { Task = "t", Units = [new WorkUnit { Id = "U1", Title = "Feature", Spec = "Add 'feature' to app.txt" }] };

        var outcome = await Run(contract, PolicyWithGate(), executor, prices: prices);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        var run = _ledger.GetRun("run-1")!;
        Assert.Equal(2.0m, run.TotalUsd);
        Assert.Equal(CostSource.Estimated, run.CostSource);
    }

    [Fact]
    public async Task Cache_reads_reported_separately_are_priced_at_the_cached_rate_not_the_fresh_rate()
    {
        var executor = new FakeExecutor(FakeExecutor.Write("app.txt", "feature v2\n"))
        {
            Usage = [new WorkerUsage("flash", 100_000, 10_000, 1_000_000, null)],
        };
        var prices = new Tokonomy.Llm.Providers.PriceTable(new Dictionary<string, Tokonomy.Llm.Providers.ModelPrice>
        {
            ["flash"] = new() { Input = 1m, CachedInput = 0.1m, Output = 10m },
        });
        var contract = new Contract { Task = "t", Units = [new WorkUnit { Id = "U1", Title = "Feature", Spec = "Add 'feature' to app.txt" }] };

        await Run(contract, PolicyWithGate(), executor, prices: prices);

        // 100k fresh at $1 + 1M cached at $0.10 + 10k output at $10 per million = 0.1 + 0.1 + 0.1
        Assert.Equal(0.3m, _ledger.GetRun("run-1")!.TotalUsd);
    }

    [Fact]
    public async Task Usage_reported_by_the_executor_is_recorded_as_estimated_worker_cost()
    {
        var executor = new FakeExecutor(FakeExecutor.Write("app.txt", "feature v2\n"))
        {
            Usage = [new WorkerUsage("claude-haiku-5-5", 1000, 200, 500, 0.01m)],
        };
        var contract = new Contract
        {
            Task = "Add the feature",
            Units = [new WorkUnit { Id = "U1", Title = "Feature", Spec = "Add 'feature' to app.txt" }],
        };

        var outcome = await Run(contract, PolicyWithGate(), executor);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        var run = _ledger.GetRun("run-1")!;
        Assert.Equal(CostSource.Estimated, run.CostSource);
        Assert.Equal(0.01m, run.TotalUsd);
    }

    [Fact]
    public async Task Supervised_run_retries_with_gate_feedback_then_commits_each_unit()
    {
        var executor = new FakeExecutor(
            FakeExecutor.Write("app.txt", "version 2\n"),            // U1 attempt 1: gate fails
            FakeExecutor.Write("app.txt", "version 2 feature\n"),    // U1 attempt 2: passes
            FakeExecutor.Write("DOCS.md", "feature docs\n"));         // U2: passes

        var outcome = await Run(TwoUnits(), PolicyWithGate(), executor);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        Assert.Equal(["accepted", "accepted"], outcome.Units.Select(u => u.Status));
        Assert.Equal(2, outcome.Units[0].Attempts);

        // Second attempt's brief carries the gate failure; U2's brief lists U1 as done.
        Assert.Contains("missing feature", executor.Calls[1].Brief.Body, StringComparison.Ordinal);
        Assert.Contains("U1: Feature", executor.Calls[2].Brief.Body, StringComparison.Ordinal);
        Assert.All(executor.Calls, c => Assert.Equal("cheap", c.Model));

        var log = _repo.Git("log", "--format=%s", outcome.Branch);
        Assert.StartsWith("tokonomy(U2): Docs\ntokonomy(U1): Feature\ninitial", log, StringComparison.Ordinal);
        Assert.Equal("version 2 feature\n", _repo.Git("show", $"{outcome.Branch}:app.txt"));
        Assert.Single(_repo.Git("worktree", "list", "--porcelain").Split('\n'), l => l.StartsWith("worktree ", StringComparison.Ordinal));
        Assert.Equal(RunStatus.Pass, _ledger.GetRun("run-1")!.Status);
        Assert.True(File.Exists(Path.Combine(_config, "runs", "run-1", "transcript.jsonl")));
    }

    [Fact]
    public async Task Repeated_gate_failure_fails_the_unit_and_leaves_no_commit()
    {
        var executor = new FakeExecutor(FakeExecutor.Write("app.txt", "still wrong\n"));

        var outcome = await Run(TwoUnits(), PolicyWithGate(), executor);

        Assert.Equal(RunStatus.Fail, outcome.Status);
        Assert.Equal(2, executor.Calls.Count);
        Assert.Contains("takeover unavailable (no architect provider)", outcome.Error, StringComparison.Ordinal);
        Assert.Equal(_repo.Head, outcome.HeadSha);
    }

    [Fact]
    public async Task Gate_failing_on_base_commit_does_not_block()
    {
        var policy = PolicyWithGate();
        policy.Gates.Add(new GateConfig { Name = "always-red", Cmd = Shell.Cmd("exit 1", "exit 1") });
        var executor = new FakeExecutor(FakeExecutor.Write("app.txt", "feature\n"));
        var contract = new Contract { Task = "t", Units = [new WorkUnit { Id = "U1", Title = "F", Spec = "s" }] };

        var outcome = await Run(contract, policy, executor);

        Assert.Equal(RunStatus.Pass, outcome.Status);
    }

    [Fact]
    public async Task Single_shot_arm_ignores_gates_and_uses_strong_model()
    {
        var executor = new FakeExecutor(FakeExecutor.Write("app.txt", "nothing\n"));

        var outcome = await Run(Contract.SingleUnit("do it"), PolicyWithGate(), executor, "direct",
            workerIsStrong: true, useGates: false, allowEscalation: false, maxAttempts: 1, rawPrompt: true);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        Assert.Equal("strong", Assert.Single(executor.Calls).Model);
    }

    [Fact]
    public async Task Protected_path_fails_when_run_has_no_escalation()
    {
        var policy = PolicyWithGate();
        policy.Escalation.ProtectedPaths = ["secrets/**"];
        var executor = new FakeExecutor((_, dir) =>
        {
            Directory.CreateDirectory(Path.Combine(dir, "secrets"));
            File.WriteAllText(Path.Combine(dir, "secrets", "k.txt"), "x");
            File.WriteAllText(Path.Combine(dir, "app.txt"), "feature\n");
        });

        var outcome = await Run(Contract.SingleUnit("t"), policy, executor, "strong-gates",
            workerIsStrong: true, useGates: true, allowEscalation: false);

        Assert.Equal(RunStatus.AwaitingDecision, outcome.Status);
        Assert.Contains("needs a human decision", outcome.Error, StringComparison.Ordinal);
    }
}
