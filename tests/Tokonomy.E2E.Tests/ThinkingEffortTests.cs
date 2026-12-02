using System.Text.Json;
using Microsoft.Data.Sqlite;
using Spectre.Console;
using Tokonomy.Bench;
using Tokonomy.Cli;
using Tokonomy.Cli.Infrastructure;
using Tokonomy.Core.Abstractions;
using Tokonomy.Core.Config;
using Tokonomy.Core.Model;
using Tokonomy.Core.Supervision;
using Tokonomy.Llm.Providers;
using Tokonomy.Runtime.Config;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Orchestration.Estimates;
using Tokonomy.Runtime.Process;
using Tokonomy.Runtime.Providers;

namespace Tokonomy.E2E.Tests;

public sealed class ThinkingEffortTests : IDisposable
{
    private readonly TestRepo _repo = new(("app.py", "def add(a, b):\n    return a + b\n"));

    public void Dispose() => _repo.Dispose();

    private string ConfigDir => Path.Combine(_repo.Path, ".tokonomy");

    private static async Task<(int Exit, string Output)> RunCli(Services? services, params string[] args)
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer),
            Interactive = InteractionSupport.No,
        });
        console.Profile.Width = 200;
        var exit = await TokonomyApp.RunAsync(args, console, services: services);
        return (exit, writer.ToString());
    }

    private void WriteClaudeAgyConfig(string? archEffort = "high", string? workerModel = "gemini-4-hydrogen-medium")
    {
        Scaffolder.Init(_repo.Path, force: true);
        File.WriteAllText(Path.Combine(ConfigDir, "policy.yaml"), $"""
            models:
              architect: claude-opus-5-5
              {(archEffort is null ? "" : $"architect_effort: {archEffort}")}
              worker: {workerModel}
            architect_provider:
              kind: claude-cli
            executors:
              default: antigravity
              strong: claude-code-sub
            gate_execution:
              provider: host-unsafe
            planning:
              blueprint: false
              critique: false
            gates:
              - {"{"} name: ok, cmd: {Shell.YamlArray(Shell.FileContains("app.py", "def add"))} {"}"}
            """);
        File.WriteAllText(Path.Combine(ConfigDir, "prices.yaml"), """
            models:
              claude-opus-5-5: { input: 5, output: 25 }
              gemini-4-hydrogen-medium: { input: 0.2, output: 1.0 }
              gemini-4-hydrogen-low: { input: 0.2, output: 1.0 }
            """);
    }

    [Fact]
    public void EstimateScreen_displays_models_and_efforts()
    {
        var contract = new Contract
        {
            Task = "Demo",
            Units = [new WorkUnit { Id = "U1", Title = "One", Spec = "Edit app.py", Files = ["app.py"] }],
        };
        var policy = new Policy
        {
            Models = { Architect = "claude-opus-5-5", ArchitectEffort = "medium", Worker = "gemini-4-hydrogen-medium" },
            ArchitectProvider = { Kind = ArchitectProviderConfig.ClaudeCliKind },
            Executors = { Default = "antigravity" },
        };
        var est = RunEstimator.Estimate(contract, policy, PriceTable.Empty, null, _repo.Path);

        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings { Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors, Out = new AnsiConsoleOutput(writer) });
        console.Profile.Width = 200;
        Ui.EstimateScreen(console, est);
        var text = writer.ToString();

        Assert.Contains("claude-opus-5-5 (medium)", text, StringComparison.Ordinal);
        Assert.Contains("gemini-4-hydrogen-medium (medium)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Build_cli_effort_override_takes_precedence_over_config_and_routes_to_architect_and_solo_executor()
    {
        WriteClaudeAgyConfig(archEffort: "high", workerModel: "gemini-4-hydrogen-medium");
        var planJson = """
            {"units":[{"id":"U1","title":"Update","spec":"Add sub","depends_on":[],"files":["app.py"],"acceptance":[{"id":"R1","text":"works"}]}]}
            """;
        var architect = new FakeArchitect(planJson, """{"verdict":"Approve","summary":"ok","issues":[]}""");
        var executor = new FakeExecutor(FakeExecutor.Write("app.py", "def add(a, b):\n    return a + b\n\ndef sub(a, b):\n    return a - b\n"));
        var services = new Services
        {
            ProviderFactory = (_, _) => architect,
            ExecutorFactory = _ => executor,
        };

        // Solo mode: CLI --strong-effort medium overrides config's high, and flows to planning + strong executor.
        var (exit, output) = await RunCli(services,
            "build", "Add helper", "--yes", "--mode", "solo", "--strong-effort", "medium", "--config", ConfigDir);

        Assert.True(exit == 0, output);
        Assert.All(architect.Requests, r => Assert.Equal("medium", r.Effort));
        var call = Assert.Single(executor.EffortCalls);
        Assert.Equal("claude-opus-5-5", call.Model);
        Assert.Equal("medium", call.Effort);
        Assert.Contains("claude-opus-5-5 (medium)", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_cli_overrides_worker_effort_for_agy_and_records_ledger_reports()
    {
        WriteClaudeAgyConfig(archEffort: "high", workerModel: "gemini-4-hydrogen-high");
        var planJson = """
            {"units":[{"id":"U1","title":"Update","spec":"Add sub","depends_on":[],"files":["app.py"],"acceptance":[{"id":"R1","text":"works"}]}]}
            """;
        var architect = new FakeArchitect(planJson, """{"verdict":"Approve","summary":"ok","issues":[]}""", """{"comments":[]}""");
        var executor = new FakeExecutor(FakeExecutor.Write("app.py", "def add(a, b):\n    return a + b\n\ndef sub(a, b):\n    return a - b\n"))
        {
            Usage = [new WorkerUsage("gemini-4-hydrogen-low", 1000, 200, 0, null)],
        };
        var services = new Services
        {
            ProviderFactory = (_, _) => architect,
            ExecutorFactory = _ => executor,
        };

        var (planExit, planOut) = await RunCli(services, "plan", "Add helper", "--mode", "review", "--no-questions", "--config", ConfigDir);
        Assert.True(planExit == 0, planOut);

        var (runExit, runOut) = await RunCli(services,
            "run", "--mode", "review", "--strong-effort", "medium", "--worker-effort", "low", "--config", ConfigDir);

        Assert.True(runExit == 0, runOut);
        Assert.Contains("gemini-4-hydrogen-low (low)", runOut, StringComparison.Ordinal);
        var workerCall = Assert.Single(executor.EffortCalls);
        Assert.Equal("gemini-4-hydrogen-low", workerCall.Model);
        Assert.Equal("low", workerCall.Effort);
        // Architect review call in run used --strong-effort medium (overriding config's high).
        Assert.Equal("medium", architect.Requests[^1].Effort);

        using var ledger = new SqliteLedger(Path.Combine(ConfigDir, "ledger.db"));
        var runRecord = ledger.ListRuns(1).Single();
        Assert.Equal("medium", runRecord.ArchitectEffort);
        Assert.Equal("low", runRecord.WorkerEffort);

        var (reportExit, reportOut) = await RunCli(services, "report", runRecord.Id, "--config", ConfigDir);
        Assert.Equal(0, reportExit);
        Assert.Contains("claude-opus-5-5 (medium)", reportOut, StringComparison.Ordinal);
        Assert.Contains("gemini-4-hydrogen-low (low)", reportOut, StringComparison.Ordinal);

        var summary = RunReports.TryReadLatestSummary(Path.Combine(ConfigDir, "reports"), runRecord.Id)!;
        Assert.Equal("medium", summary.ArchitectEffort);
        Assert.Equal("low", summary.WorkerEffort);
    }

    [Theory]
    [InlineData("run", "--strong-effort", "ultra")]
    [InlineData("build", "--strong-effort", "max")]
    [InlineData("run", "--worker-effort", "max")]
    public async Task Cli_rejects_invalid_or_unsupported_effort_before_running(string command, string flag, string value)
    {
        WriteClaudeAgyConfig(archEffort: "medium", workerModel: "gemini-4-hydrogen-medium");
        // For build --strong-effort max test, switch architect_provider to codex-cli which rejects max.
        if (flag == "--strong-effort" && value == "max")
        {
            File.WriteAllText(Path.Combine(ConfigDir, "policy.yaml"), """
                models:
                  architect: gpt-5.4
                  worker: gemini-4-hydrogen-medium
                architect_provider:
                  kind: codex-cli
                executors:
                  default: antigravity
                gate_execution:
                  provider: host-unsafe
                """);
        }

        var (exit, output) = command == "build"
            ? await RunCli(null, command, "task", "--yes", flag, value, "--config", ConfigDir)
            : await RunCli(null, command, flag, value, "--config", ConfigDir);

        Assert.NotEqual(0, exit);
        Assert.Contains("error:", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BenchManifest_and_BenchReport_include_model_and_effort()
    {
        WriteClaudeAgyConfig(archEffort: "medium", workerModel: "gemini-4-hydrogen-medium");
        var config = ConfigLoader.Load(ConfigDir);
        var tasksetDir = Path.Combine(_repo.Path, "bench-tasks");
        Directory.CreateDirectory(tasksetDir);
        var tasksetPath = Path.Combine(tasksetDir, "tasks.yaml");
        File.WriteAllText(tasksetPath, $"""
            config: {ConfigDir}
            tasks:
              - id: T1
                repo: {_repo.Path}
                prompt: demo
                acceptance:
                  cmd: {Shell.YamlArray(Shell.FileContains("app.py", "def add"))}
            """);
        var taskset = Taskset.Load(tasksetPath);

        using var ledger = new SqliteLedger(config.LedgerPath);
        var runner = new BenchRunner(
            new ProcessRunner(),
            ledger,
            new Supervisor(),
            new FakeArchitect("""{"units":[{"id":"U1","title":"One","spec":"Edit","depends_on":[],"files":["app.py"]}]}"""),
            _ => new FakeExecutor(FakeExecutor.Write("app.py", "def add(a, b):\n    return a + b\n"))
            {
                Usage = [new WorkerUsage("gemini-4-hydrogen-medium", 400, 100, 0, null)],
            });

        var benchId = await runner.RunAsync(taskset, config, new BenchOptions { Arms = [BenchArm.Review], Repeat = 1 },
            Services.LoadPrices(config), upstreamKey: null, observer: null, CancellationToken.None);

        var manifestPath = Path.Combine(ConfigDir, "runs", benchId + ".manifest.json");
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var models = manifest.RootElement.GetProperty("models");
        Assert.Equal("medium", models.GetProperty("architect_effort").GetString());
        Assert.Equal("claude-opus-5-5 (medium)", models.GetProperty("architect_display").GetString());
        Assert.Equal("medium", models.GetProperty("worker_effort").GetString());
        Assert.Equal("gemini-4-hydrogen-medium (medium)", models.GetProperty("worker_display").GetString());

        var md = BenchReport.Markdown(benchId, ledger.ListBenchResults(benchId));
        Assert.Contains("gemini-4-hydrogen-medium (medium)", md, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Init_defaults_strong_role_to_medium_effort_when_supported_and_leaves_api_unset()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "tk-init-effort-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var (exit, _) = await RunCli(null, "init", "--strong", "claude", "--cheap", "antigravity", "--path", tempDir, "--yes");
            Assert.Equal(0, exit);
            var loaded = ConfigLoader.Load(Path.Combine(tempDir, ".tokonomy"));
            Assert.False(loaded.HasErrors, string.Join("\n", loaded.Issues));
            Assert.Equal("medium", loaded.Policy.Models.ArchitectEffort);
            Assert.Null(loaded.Policy.Models.WorkerEffort);

            var (codexExit, codexOut) = await RunCli(null, "init", "--strong", "codex", "--architect", "gpt-5.4", "--cheap", "antigravity", "--worker", "gemini-4-hydrogen-medium", "--path", tempDir, "--force", "--yes");
            Assert.True(codexExit == 0, codexOut);
            var codexLoaded = ConfigLoader.Load(Path.Combine(tempDir, ".tokonomy"));
            Assert.False(codexLoaded.HasErrors, string.Join("\n", codexLoaded.Issues));
            Assert.Equal("medium", codexLoaded.Policy.Models.ArchitectEffort);

            var (apiExit, apiOut) = await RunCli(null, "init", "--strong", "openrouter", "--architect", "openai/gpt-5", "--cheap", "antigravity", "--worker", "gemini-4-hydrogen-medium", "--path", tempDir, "--force", "--yes");
            Assert.True(apiExit == 0, apiOut);
            var apiLoaded = ConfigLoader.Load(Path.Combine(tempDir, ".tokonomy"));
            Assert.False(apiLoaded.HasErrors, string.Join("\n", apiLoaded.Issues));
            Assert.Null(apiLoaded.Policy.Models.ArchitectEffort);
            Assert.Null(apiLoaded.Policy.Models.WorkerEffort);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Agy_cli_architect_with_suffixed_model_plans_and_records_effort_in_ledger()
    {
        Scaffolder.Init(_repo.Path, force: true);
        File.WriteAllText(Path.Combine(ConfigDir, "policy.yaml"), $"""
            models:
              architect: gemini-4-hydrogen-medium
              worker: gemini-4-hydrogen-low
            architect_provider:
              kind: agy-cli
            executors:
              default: antigravity
            gate_execution:
              provider: host-unsafe
            planning:
              blueprint: false
              critique: false
            gates:
              - {"{"} name: ok, cmd: {Shell.YamlArray(Shell.FileContains("app.py", "def add"))} {"}"}
            """);

        var planJson = """{"units":[{"id":"U1","title":"Update","spec":"Edit app.py","depends_on":[],"files":["app.py"],"acceptance":[{"id":"R1","text":"works"}]}]}""";
        var agyStream =
            "{\"event\":\"init\",\"conversation_id\":\"c1\",\"init\":{\"model\":\"gemini-4-hydrogen-medium\",\"cwd\":\"X\",\"tools\":[\"read_file\"],\"permission_mode\":\"request-review\"}}\n" +
            "{\"event\":\"result\",\"result\":{\"conversation_id\":\"c1\",\"status\":\"SUCCESS\",\"response\":" + JsonSerializer.Serialize(planJson) +
            ",\"duration_seconds\":1.0,\"num_turns\":1,\"usage\":{\"input_tokens\":100,\"output_tokens\":25,\"thinking_tokens\":0,\"cache_read_tokens\":0,\"total_tokens\":125}}}\n";

        var fakeRunner = new RecordingProcessRunner(agyStream);
        var scratchRoot = Path.Combine(Path.GetTempPath(), "tk-agy-plan-" + Guid.NewGuid().ToString("N"));
        var services = new Services
        {
            ProviderFactory = (_, _) => new AgyCliProvider(fakeRunner, command: Environment.ProcessPath!, scratchRoot: scratchRoot),
        };

        try
        {
            var (exit, output) = await RunCli(services, "plan", "Add helper", "--mode", "review", "--no-questions", "--config", ConfigDir);

            Assert.True(exit == 0, output);
            var spec = Assert.Single(fakeRunner.Specs);
            var args = spec.Args.ToList();
            var idx = args.IndexOf("--model");
            Assert.True(idx >= 0);
            Assert.Equal("gemini-4-hydrogen-medium", args[idx + 1]);
            Assert.DoesNotContain("--effort", args);

            SqliteConnection.ClearAllPools();
            using var conn = new SqliteConnection($"Data Source={Path.Combine(ConfigDir, "ledger.db")};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT model, effort FROM llm_calls WHERE role = 'Architect'";
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal("gemini-4-hydrogen-medium", reader.GetString(0));
            Assert.Equal("medium", reader.GetString(1));
        }
        finally
        {
            try { Directory.Delete(scratchRoot, recursive: true); } catch { }
        }
    }

    private sealed class RecordingProcessRunner(string stdout) : IProcessRunner
    {
        public List<ProcessSpec> Specs { get; } = [];

        public Task<ProcessOutcome> RunAsync(ProcessSpec spec, CancellationToken ct)
        {
            Specs.Add(spec);
            return Task.FromResult(new ProcessOutcome
            {
                ExitCode = 0,
                TimedOut = false,
                Duration = TimeSpan.Zero,
                Stdout = stdout,
                Stderr = "",
            });
        }
    }
}
