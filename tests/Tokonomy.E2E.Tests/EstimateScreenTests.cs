using Spectre.Console;
using Spectre.Console.Testing;
using Tokonomy.Cli;
using Tokonomy.Cli.Infrastructure;
using Tokonomy.Core.Abstractions;
using Tokonomy.Core.Config;
using Tokonomy.Core.Model;
using Tokonomy.Core.Supervision;
using Tokonomy.Llm.Providers;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Orchestration.Estimates;
using Tokonomy.Runtime.Process;

namespace Tokonomy.E2E.Tests;

public sealed class EstimateScreenTests : IDisposable
{
    private readonly TestRepo _repo = new(("src/app.py", "print('hi')\n"), ("pyproject.toml", ""));
    private string ConfigDir => Path.Combine(_repo.Path, ".tokonomy");

    public void Dispose() => _repo.Dispose();

    [Fact]
    public void EstimateScreen_and_ExplainEstimate_render_all_modes_ranges_and_wording_rules()
    {
        var contract = new Contract
        {
            Task = "Add billing quotas",
            Units =
            [
                new WorkUnit { Id = "U1", Title = "Schema", Spec = "Add quota table", Files = ["src/schema.py"], Steps = ["Create table"] },
                new WorkUnit { Id = "U2", Title = "API", Spec = "Expose quota endpoint", Files = ["src/api.py"], Steps = ["Add route"] },
                new WorkUnit { Id = "U3", Title = "Billing", Spec = "Enforce quota", Files = ["src/billing.py"], Steps = ["Charge", "Check"], RiskTags = ["money"] },
            ],
        };
        var policy = new Policy
        {
            Models = { Architect = "strong", Worker = "cheap" },
            Gates = [new GateConfig { Name = "pytest", Cmd = ["pytest"] }],
        };
        var prices = new PriceTable(new Dictionary<string, ModelPrice>
        {
            ["strong"] = new() { Input = 3m, Output = 15m },
            ["cheap"] = new() { Input = 0.2m, Output = 1.0m },
        });

        var estimate = RunEstimator.Estimate(contract, policy, prices, ledger: null, _repo.Path, alreadySpentUsd: 0.11m);

        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer),
            Interactive = InteractionSupport.No,
        });
        console.Profile.Width = 200;
        console.Profile.Capabilities.Ansi = false;

        Ui.EstimateScreen(console, estimate, measuredPlanningUsd: 0.11m, planningEstimated: false);
        Ui.ExplainEstimate(console, estimate);
        var text = System.Text.RegularExpressions.Regex.Replace(writer.ToString(), @"\x1B\[[0-9;]*[A-Za-z]", "");

        Assert.Contains("Plan: 3 unit(s), about", text, StringComparison.Ordinal);
        Assert.Contains("U3: money", text, StringComparison.Ordinal);
        Assert.Contains("solo", text, StringComparison.Ordinal);
        Assert.Contains("review", text, StringComparison.Ordinal);
        Assert.Contains("supervise", text, StringComparison.Ordinal);
        Assert.Contains("Rough estimate", text, StringComparison.Ordinal);
        Assert.Contains("Recommended: review", text, StringComparison.Ordinal);
        Assert.Contains("Solo plans first", text, StringComparison.Ordinal);
        Assert.Contains("direct", text, StringComparison.Ordinal);
        Assert.Contains("Planning cost so far (measured separately): $0.11", text, StringComparison.Ordinal);
        Assert.Contains("Estimate assumptions (algorithm est-v1)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("guarantee", text, StringComparison.OrdinalIgnoreCase);

        // Supervise must display a low - high range.
        var supLine = text.Split('\n').First(l => l.Contains("supervise", StringComparison.Ordinal));
        Assert.Contains(" - $", supLine, StringComparison.Ordinal);
    }

    [Fact]
    public void AskModeFromEstimate_supports_explain_then_choose_and_quit()
    {
        var contract = new Contract
        {
            Task = "Demo",
            Units = [new WorkUnit { Id = "U1", Title = "One", Spec = "Do it", Files = ["src/a.py"] }],
        };
        var policy = new Policy { Models = { Architect = "strong", Worker = "cheap" } };
        var prices = new PriceTable(new Dictionary<string, ModelPrice>
        {
            ["strong"] = new() { Input = 3m, Output = 15m },
            ["cheap"] = new() { Input = 0.2m, Output = 1.0m },
        });
        var estimate = RunEstimator.Estimate(contract, policy, prices, null, _repo.Path);

        // First test: press down to [?], Enter (explain), then select [p] supervise.
        var explainThenSupervise = new TestConsole().Interactive();
        explainThenSupervise.Profile.Width = 200;
        // Order in prompt (Recommended=Solo): [s], [r], [p], [?], [q]
        explainThenSupervise.Input.PushKey(ConsoleKey.DownArrow); // r
        explainThenSupervise.Input.PushKey(ConsoleKey.DownArrow); // p
        explainThenSupervise.Input.PushKey(ConsoleKey.DownArrow); // ?
        explainThenSupervise.Input.PushKey(ConsoleKey.Enter);     // explain
        explainThenSupervise.Input.PushKey(ConsoleKey.DownArrow); // r
        explainThenSupervise.Input.PushKey(ConsoleKey.DownArrow); // p
        explainThenSupervise.Input.PushKey(ConsoleKey.Enter);     // pick supervise

        var picked = Ui.AskModeFromEstimate(explainThenSupervise, estimate);
        Assert.Equal(ExecutionMode.Supervise, picked);
        Assert.Contains("Estimate assumptions", explainThenSupervise.Output, StringComparison.Ordinal);

        // Second test: pick [q] -> returns null.
        var quitConsole = new TestConsole().Interactive();
        quitConsole.Profile.Width = 200;
        quitConsole.Input.PushKey(ConsoleKey.DownArrow); // r
        quitConsole.Input.PushKey(ConsoleKey.DownArrow); // p
        quitConsole.Input.PushKey(ConsoleKey.DownArrow); // ?
        quitConsole.Input.PushKey(ConsoleKey.DownArrow); // q
        quitConsole.Input.PushKey(ConsoleKey.Enter);

        var quitResult = Ui.AskModeFromEstimate(quitConsole, estimate);
        Assert.Null(quitResult);
    }

    [Fact]
    public async Task Plan_command_with_explain_estimate_and_mode_skips_prompt_and_records_unit_estimates_on_run()
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(Path.Combine(ConfigDir, "policy.yaml"), $"""
            models:
              architect: strong-model
              worker: cheap-model
            executors:
              default: fake
            gate_execution:
              provider: host-unsafe
            gates:
              - {"{"} name: ok, cmd: {Shell.YamlArray(Shell.FileContains("src/app.py", "hi"))} {"}"}
            """);
        File.WriteAllText(Path.Combine(ConfigDir, "prices.yaml"), """
            models:
              strong-model: { input: 3, output: 15 }
              cheap-model: { input: 0.2, output: 1.0 }
            """);
        File.WriteAllText(Path.Combine(ConfigDir, "executors.yaml"), """
            executors:
              fake:
                cmd: ["fake"]
                capabilities: { headless: true, model_override: true }
            """);

        var planJson = """
            {
              "units": [
                {
                  "id": "U1",
                  "title": "Add helper",
                  "spec": "Update src/helper.py",
                  "files": ["src/helper.py"],
                  "risk": ["logic"],
                  "acceptance": ["R1: helper works"]
                }
              ]
            }
            """;
        var architect = new FakeArchitect(planJson, "{\"verdict\":\"approve\",\"summary\":\"ok\",\"comments\":[]}");
        var worker = new FakeExecutor(FakeExecutor.Write("src/helper.py", "def ok(): return True\n"));
        var services = new Services
        {
            ProviderFactory = (_, _) => architect,
            ExecutorFactory = _ => worker,
        };

        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer),
            Interactive = InteractionSupport.No,
        });
        console.Profile.Width = 220;
        console.Profile.Capabilities.Ansi = false;

        var planExit = await TokonomyApp.RunAsync(
            ["plan", "Add helper", "--mode", "review", "--explain-estimate", "--no-questions", "--config", ConfigDir],
            console,
            services: services);
        var planOut = System.Text.RegularExpressions.Regex.Replace(writer.ToString(), @"\x1B\[[0-9;]*[A-Za-z]", "");
        Assert.Equal(0, planExit);
        Assert.Contains("Rough estimate", planOut, StringComparison.Ordinal);
        Assert.Contains("Estimate assumptions", planOut, StringComparison.Ordinal);

        var runWriter = new StringWriter();
        var runConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(runWriter),
            Interactive = InteractionSupport.No,
        });
        runConsole.Profile.Width = 220;

        var runExit = await TokonomyApp.RunAsync(["run", "--config", ConfigDir], runConsole, services: services);
        Assert.Equal(0, runExit);

        using var ledger = new SqliteLedger(Path.Combine(ConfigDir, "ledger.db"));
        var runs = ledger.ListRuns(10);
        var run = Assert.Single(runs);
        Assert.Equal("review", run.Mode);
        Assert.Equal("strong-model", run.ArchitectModel);
        Assert.Equal("cheap-model", run.WorkerModel);
        var unitEst = ledger.GetUnitEstimate(run.Id, "U1");
        Assert.NotNull(unitEst);
        Assert.Equal("S", unitEst.SizeBucket);
        Assert.Equal("Python", unitEst.Language);
        Assert.Equal("rough", unitEst.EstimateMethod);
        Assert.Equal("est-v1", unitEst.AlgorithmVersion);
        Assert.True(unitEst.EstimateHighUsd >= unitEst.EstimateLowUsd);
    }

    [Fact]
    public async Task Interactive_plan_shows_estimate_screen_and_skips_when_mode_is_given()
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(Path.Combine(ConfigDir, "policy.yaml"), $"""
            models:
              architect: strong-model
              worker: cheap-model
            executors:
              default: fake
            gate_execution:
              provider: host-unsafe
            gates:
              - {"{"} name: ok, cmd: {Shell.YamlArray(Shell.FileContains("src/app.py", "hi"))} {"}"}
            """);
        File.WriteAllText(Path.Combine(ConfigDir, "prices.yaml"), """
            models:
              strong-model: { input: 3, output: 15 }
              cheap-model: { input: 0.2, output: 1.0 }
            """);
        File.WriteAllText(Path.Combine(ConfigDir, "executors.yaml"), """
            executors:
              fake:
                cmd: ["fake"]
                capabilities: { headless: true, model_override: true }
            """);

        var planJson = """
            {
              "units": [
                {
                  "id": "U1",
                  "title": "Add helper",
                  "spec": "Update src/helper.py",
                  "files": ["src/helper.py"],
                  "risk": ["money"],
                  "acceptance": ["R1: helper works"]
                }
              ]
            }
            """;

        // 1. Without --mode on interactive console: shows estimate screen & lets user pick Supervise ([p]).
        var interactivePrompt = new TestConsole().Interactive();
        interactivePrompt.Profile.Width = 220;
        // Recommended for 1 small unit with 1 risk tag is Review -> choices: [r], [p], [s], [?], [q]
        interactivePrompt.Input.PushKey(ConsoleKey.DownArrow); // [p] supervise
        interactivePrompt.Input.PushKey(ConsoleKey.Enter);
        var services2 = new Services { ProviderFactory = (_, _) => new FakeArchitect(planJson) };
        var exitPrompt = await TokonomyApp.RunAsync(
            ["plan", "Add helper interactive", "--config", ConfigDir],
            interactivePrompt,
            services: services2);
        Assert.Equal(0, exitPrompt);
        Assert.Contains("Recommended: review", interactivePrompt.Output, StringComparison.Ordinal);
        Assert.Contains("Choose [s / r / p]", interactivePrompt.Output, StringComparison.Ordinal);

        using (var ledger = new SqliteLedger(Path.Combine(ConfigDir, "ledger.db")))
        {
            var latest = ledger.ListRuns(1)[0];
            Assert.Equal("supervise", latest.Mode);
        }

        // 2. With --mode review on interactive console: skips the estimate screen completely.
        var skipped = new TestConsole().Interactive();
        skipped.Profile.Width = 220;
        var services3 = new Services { ProviderFactory = (_, _) => new FakeArchitect(planJson) };
        var exitSkipped = await TokonomyApp.RunAsync(
            ["plan", "Add helper with mode", "--mode", "review", "--config", ConfigDir],
            skipped,
            services: services3);
        Assert.Equal(0, exitSkipped);
        Assert.DoesNotContain("Choose [s / r / p]", skipped.Output, StringComparison.Ordinal);
    }
}
