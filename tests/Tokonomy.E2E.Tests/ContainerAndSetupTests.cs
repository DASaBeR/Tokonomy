using Spectre.Console.Testing;
using Tokonomy.Cli;
using Tokonomy.Cli.Infrastructure;
using Tokonomy.Core.Config;
using Tokonomy.Core.Decisions;
using Tokonomy.Core.Model;
using Tokonomy.Core.Supervision;
using Tokonomy.Runtime.Config;
using Tokonomy.Runtime.Executors;
using Tokonomy.Runtime.Gates.Isolation;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Process;
using Tokonomy.Runtime.Setup;

namespace Tokonomy.E2E.Tests;

public sealed class ContainerAndSetupTests : IDisposable
{
    private readonly TestRepo _repo = new(("app.txt", "v1\n"), (".gitignore", ".tokonomy/\n"));
    private readonly string _config;
    private readonly SqliteLedger _ledger;

    public ContainerAndSetupTests()
    {
        _config = Path.Combine(_repo.Path, ".tokonomy");
        Directory.CreateDirectory(_config);
        _ledger = new SqliteLedger(Path.Combine(_config, "ledger.db"));
    }

    public void Dispose()
    {
        _ledger.Dispose();
        _repo.Dispose();
    }

    private sealed class ScriptedGate(Func<PendingDecision, DecisionAnswer?> pick) : IDecisionGate
    {
        public List<PendingDecision> Asked { get; } = [];
        public Task<DecisionAnswer?> RequestAsync(PendingDecision decision, CancellationToken ct)
        {
            Asked.Add(decision);
            return Task.FromResult(pick(decision));
        }
    }

    private sealed class FakeProbe(SetupEnvironmentProbe result) : ISystemProbe
    {
        public Task<SetupEnvironmentProbe> ProbeAsync(string workingDirectory, CancellationToken ct) => Task.FromResult(result);
    }

    [Fact]
    public async Task Host_unsafe_requires_HostGateConsent_once_per_repo_and_records_it()
    {
        var policy = new Policy
        {
            Models = { Architect = "strong", Worker = "cheap" },
            Gates = [new GateConfig { Name = "ok", Cmd = ["dotnet", "--version"] }],
            GateExecution = new GateExecutionConfig { Provider = GateExecutionConfig.HostUnsafeProvider },
        };
        var contract = new Contract { Task = "t", Units = [new WorkUnit { Id = "U1", Title = "u1", Spec = "s", Files = ["app.txt"] }] };
        var exec = new ExecutorDefinition { Cmd = ["fake"], Capabilities = { Headless = true, CanDenyRead = true, CanDenyWrite = true, VerifiedVersion = "1.0" } };

        _ledger.StartRun(new RunRecord { Id = "r-host-pause", Strategy = "review", TaskId = "t", Repo = _repo.Path, BaseSha = _repo.Head, Status = RunStatus.Planned, Started = DateTimeOffset.UtcNow });
        var pauseGate = new ScriptedGate(_ => null);
        var orch1 = new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => new FakeExecutor(), decisionGate: pauseGate);
        var res1 = await orch1.RunAsync(new RunRequest
        {
            RunId = "r-host-pause",
            Contract = contract,
            RepoRoot = _repo.Path,
            BaseSha = _repo.Head,
            Policy = policy,
            ExecutorName = "fake",
            Executor = exec,
            ExecutorDetectedVersion = "1.0",
            Artifacts = new RunArtifacts(_config, "r-host-pause"),
            EnforceLiveWorkspaceConsents = true,
        }, null, default);

        Assert.Equal(RunStatus.AwaitingDecision, res1.Status);
        Assert.Contains(pauseGate.Asked, d => d.Type == DecisionType.HostGateConsent);
        Assert.False(ConsentsStore.HasHostGateConsent(_config));

        // Now approve HostGateConsent
        _ledger.StartRun(new RunRecord { Id = "r-host-approve", Strategy = "review", TaskId = "t", Repo = _repo.Path, BaseSha = _repo.Head, Status = RunStatus.Planned, Started = DateTimeOffset.UtcNow });
        var approveGate = new ScriptedGate(d => new DecisionAnswer(d.Id, "approve", new DecisionSource(DecisionSourceKind.Interactive, "user"), null, DateTimeOffset.UtcNow));
        var orch2 = new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => new FakeExecutor(FakeExecutor.Write("app.txt", "v2\n")), decisionGate: approveGate);
        var res2 = await orch2.RunAsync(new RunRequest
        {
            RunId = "r-host-approve",
            Contract = contract,
            RepoRoot = _repo.Path,
            BaseSha = _repo.Head,
            Policy = policy,
            ExecutorName = "fake",
            Executor = exec,
            ExecutorDetectedVersion = "1.0",
            Artifacts = new RunArtifacts(_config, "r-host-approve"),
            EnforceLiveWorkspaceConsents = true,
        }, null, default);

        Assert.Equal(RunStatus.Pass, res2.Status);
        Assert.True(ConsentsStore.HasHostGateConsent(_config));
    }

    [Fact]
    public async Task Container_untrusted_base_and_lifecycle_require_per_repo_consent_keyed_by_config_hash()
    {
        Directory.CreateDirectory(Path.Combine(_repo.Path, ".devcontainer"));
        File.WriteAllText(Path.Combine(_repo.Path, ".devcontainer", "devcontainer.json"), """
            {
              "image": "untrusted.example.org/team/custom:1.0",
              "postCreateCommand": "echo hi"
            }
            """);
        _repo.Git("add", ".devcontainer/devcontainer.json");
        _repo.Git("-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "-q", "-m", "add devcontainer");

        var cfg = new GateExecutionConfig { Provider = GateExecutionConfig.ContainerProvider };
        var selected = ContainerImageSelector.Select(_repo.Path, cfg);
        var policy = new Policy
        {
            Models = { Architect = "strong", Worker = "cheap" },
            Gates = [new GateConfig { Name = "ok", Cmd = ["sh", "-c", "true"] }],
            GateExecution = cfg,
        };
        var contract = new Contract { Task = "t", Units = [new WorkUnit { Id = "U1", Title = "u1", Spec = "s", Files = ["app.txt"] }] };
        var exec = new ExecutorDefinition { Cmd = ["fake"], Capabilities = { Headless = true, CanDenyRead = true, CanDenyWrite = true, VerifiedVersion = "1.0" } };

        _ledger.StartRun(new RunRecord { Id = "r-ctr-consent", Strategy = "review", TaskId = "t", Repo = _repo.Path, BaseSha = _repo.Head, Status = RunStatus.Planned, Started = DateTimeOffset.UtcNow });
        var gate = new ScriptedGate(_ => null);
        var orch = new RunOrchestrator(
            new ProcessRunner(),
            _ledger,
            new Supervisor(),
            _ => new FakeExecutor(),
            gateProvider: new ContainerGateProvider(new ScriptedContainerRunner(), cfg, new GateEnvStore(Path.Combine(_repo.Path, "envs")), _repo.Path, selected),
            decisionGate: gate);

        var res = await orch.RunAsync(new RunRequest
        {
            RunId = "r-ctr-consent",
            Contract = contract,
            RepoRoot = _repo.Path,
            BaseSha = _repo.Head,
            Policy = policy,
            ExecutorName = "fake",
            Executor = exec,
            ExecutorDetectedVersion = "1.0",
            Artifacts = new RunArtifacts(_config, "r-ctr-consent"),
            EnforceLiveWorkspaceConsents = true,
        }, null, default);

        Assert.Equal(RunStatus.AwaitingDecision, res.Status);
        Assert.Contains(gate.Asked, d => d.Type == DecisionType.ContainerBaseConsent);
    }

    [Theory]
    [InlineData(HostOs.Windows, WindowsEditionKind.ProOrEnterprise, "windows-sandbox")]
    [InlineData(HostOs.Windows, WindowsEditionKind.Home, "windows-podman")]
    [InlineData(HostOs.Linux, WindowsEditionKind.None, "linux-podman")]
    [InlineData(HostOs.MacOs, WindowsEditionKind.None, "macos-podman")]
    public async Task Tokonomy_setup_dry_run_completes_plan_across_all_three_OSes(
        HostOs os, WindowsEditionKind winEdition, string expectedPlanId)
    {
        var probe = new SetupEnvironmentProbe
        {
            Os = os,
            Architecture = "x64",
            WindowsEdition = winEdition,
            VirtualizationSupported = true,
            WingetAvailable = os == HostOs.Windows,
            AptAvailable = os == HostOs.Linux,
            HomebrewAvailable = os == HostOs.MacOs,
        };
        var console = new TestConsole();
        var tmpState = Path.Combine(_repo.Path, ".tokonomy", "setup-state-dry-" + Guid.NewGuid().ToString("N")[..6] + ".json");
        var services = new Services
        {
            SystemProbeFactory = _ => new FakeProbe(probe),
            SetupStatePath = tmpState,
        };

        var exit = await TokonomyApp.RunAsync(["setup", "--dry-run", "--json"], console, new ProcessRunner(), services);
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains(expectedPlanId, console.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(services.SetupStatePath)); // dry-run writes nothing
    }

    [Fact]
    public async Task Tokonomy_setup_verify_catches_weakened_provider_and_passes_isolated_provider()
    {
        var tmpState = Path.Combine(_repo.Path, ".tokonomy", "setup-state-verify.json");
        var probe = new SetupEnvironmentProbe { Os = HostOs.Linux, Architecture = "x64", PodmanAvailable = true, PodmanRunning = true };

        var weakConsole = new TestConsole();
        var weakExit = await TokonomyApp.RunAsync(["setup", "--verify"], weakConsole, new ProcessRunner(), new Services
        {
            SystemProbeFactory = _ => new FakeProbe(probe),
            SelfTestProviderFactory = _ => new HostUnsafeGateProvider(new ProcessRunner(), []),
            SetupStatePath = tmpState,
        });
        Assert.Equal(ExitCodes.Failed, weakExit);
        Assert.False(SetupStateStore.Load(tmpState).SelfTestPassed);

        var okConsole = new TestConsole();
        var okExit = await TokonomyApp.RunAsync(["setup", "--verify"], okConsole, new ProcessRunner(), new Services
        {
            SystemProbeFactory = _ => new FakeProbe(probe),
            SelfTestProviderFactory = _ => new FakeIsolatedProvider(),
            SetupStatePath = tmpState,
        });
        Assert.Equal(ExitCodes.Ok, okExit);
        Assert.True(SetupStateStore.Load(tmpState).SelfTestPassed);
    }

    private sealed class FakeIsolatedProvider : IGateExecutionProvider
    {
        public string Name => GateExecutionConfig.ContainerProvider;
        public bool IsIsolated => true;
        public Task<ProviderStatus> CheckAsync(CancellationToken ct) => Task.FromResult(ProviderStatus.Ok("podman ready"));
        public Task<IGateEnvironment> CreateAsync(GateEnvironmentRequest request, CancellationToken ct) =>
            Task.FromResult<IGateEnvironment>(new FakeIsolatedEnv());

        private sealed class FakeIsolatedEnv : IGateEnvironment
        {
            public TimeSpan StartupTime => TimeSpan.Zero;
            public Task<GateCommandResult> RunAsync(GateCommand command, CancellationToken ct) =>
                Task.FromResult(new GateCommandResult { Termination = GateTermination.Completed, ExitCode = 1, Output = "denied" });
            public Task<string?> ExportDependenciesAsync(string destination, CancellationToken ct) => Task.FromResult<string?>(null);
            public Task<string?> DestroyAsync(bool failed = false) => Task.FromResult<string?>(null);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class ScriptedContainerRunner : IProcessRunner
    {
        public Task<ProcessOutcome> RunAsync(ProcessSpec spec, CancellationToken ct) =>
            Task.FromResult(new ProcessOutcome { ExitCode = 0, Stdout = "28.0.1\n", Stderr = "", TimedOut = false, Duration = TimeSpan.FromMilliseconds(1) });
    }
}
