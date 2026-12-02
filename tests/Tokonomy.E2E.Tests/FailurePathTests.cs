#pragma warning disable CA1861 // inline arrays describe scripted architect replies
using System.Text.Json;
using Tokonomy.Core.Abstractions;
using Tokonomy.Core.Config;
using Tokonomy.Core.Model;
using Tokonomy.Core.Supervision;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Process;

namespace Tokonomy.E2E.Tests;

/// <summary>Supervise mode failure paths when the architect times out or is unreachable during takeover or review.</summary>
public sealed class FailurePathTests : IDisposable
{
    private readonly TestRepo _repo = new(("app.txt", "feature v1\n"), ("README.md", "# demo\n"));
    private readonly SqliteLedger _ledger;
    private readonly string _config;

    public FailurePathTests()
    {
        _config = Path.Combine(_repo.Path, ".tokonomy");
        _ledger = new SqliteLedger(Path.Combine(_config, "ledger.db"));
        _ledger.StartRun(new RunRecord { Id = "run-1", Strategy = "supervise", Mode = "supervise", TaskId = "t", Repo = _repo.Path, Status = RunStatus.Planned, Started = DateTimeOffset.UtcNow });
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
        Escalation = { MaxRetriesPerUnit = 1 },
        Review = { Mode = ReviewConfig.Risk },
    };

    private static Contract Plan(UnitRisk risk = UnitRisk.Low) => new()
    {
        Task = "feature v2",
        SchemaVersion = 2,
        Units = [new WorkUnit { Id = "U1", Title = "Feature", Spec = "app.txt says feature v2", Modify = ["app.txt"], Files = ["app.txt"], Steps = ["edit"], Risk = risk }],
    };

    private Task<RunOutcome> Run(Policy policy, Contract plan, FakeExecutor executor, IProvider architect) =>
        new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => executor, architect: architect, decisionGate: new Tokonomy.Core.Decisions.PolicyDecisionGate(policy.Decisions)).RunAsync(new RunRequest
        {
            RunId = "run-1",
            Contract = plan,
            RepoRoot = _repo.Path,
            BaseSha = _repo.Head,
            Policy = policy,
            ExecutorName = "fake",
            Executor = new ExecutorDefinition { Cmd = ["fake"], Capabilities = { Headless = true, ReportsTokens = true } },
            Artifacts = new RunArtifacts(_config, "run-1"),
            Mode = ExecutionMode.Supervise,
            WorkerModel = "cheap",
        }, null, default);

    private sealed class Throwing(Func<Exception> make) : IProvider
    {
        public int Calls { get; private set; }

        public Task<ProviderResponse> CompleteAsync(ProviderRequest request, CancellationToken ct)
        {
            Calls++;
            throw make();
        }
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("outage")]
    public async Task An_unreachable_architect_during_takeover_ends_the_unit_cleanly(string kind)
    {
        var architect = new Throwing(() => kind == "timeout"
            ? new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 1800 seconds elapsing.")
            : new HttpRequestException("503 Service Unavailable"));
        var executor = new FakeExecutor(FakeExecutor.Write("app.txt", "nothing\n"));

        var outcome = await Run(PolicyWithGate(), Plan(), executor, architect);

        Assert.Equal(RunStatus.Fail, outcome.Status);
        Assert.Equal(1, architect.Calls);
        Assert.Equal(2, executor.Calls.Count);
        Assert.Equal(_repo.Head, outcome.HeadSha);
        Assert.Contains("the architect call failed", outcome.Error, StringComparison.Ordinal);
        Assert.Equal(RunStatus.Fail, _ledger.GetRun("run-1")!.Status);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("outage")]
    public async Task An_unreachable_architect_during_review_respects_on_unavailable_fail(string kind)
    {
        var policy = PolicyWithGate();
        policy.Review.Mode = ReviewConfig.Always;
        policy.Review.OnUnavailable = ReviewConfig.OnUnavailableFail;
        var architect = new Throwing(() => kind == "timeout"
            ? new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 1800 seconds elapsing.")
            : new HttpRequestException("503 Service Unavailable"));
        var executor = new FakeExecutor(FakeExecutor.Write("app.txt", "feature v2\n"));

        var outcome = await Run(policy, Plan(), executor, architect);

        Assert.Equal(RunStatus.Fail, outcome.Status);
        Assert.Equal(1, architect.Calls);
        Assert.Equal(_repo.Head, outcome.HeadSha);
    }
}
