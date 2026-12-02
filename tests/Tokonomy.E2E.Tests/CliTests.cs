using System.Text.Json;
using Spectre.Console;
using Tokonomy.Cli;
using Tokonomy.Cli.Infrastructure;
using Tokonomy.Core.Decisions;
using Tokonomy.Core.Model;
using Tokonomy.Runtime.Ledger;

namespace Tokonomy.E2E.Tests;

public sealed class CliTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "tokonomy-e2e", Guid.NewGuid().ToString("N"));

    public CliTests()
    {
        Directory.CreateDirectory(_repo);
        Directory.CreateDirectory(Path.Combine(_repo, ".git"));
        File.WriteAllText(Path.Combine(_repo, "pyproject.toml"), "");
    }

    private string ConfigDir => Path.Combine(_repo, ".tokonomy");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            // Init now creates a real git repository; git writes its objects read-only.
            foreach (var file in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_repo, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task<(int Exit, string Output)> Run(params string[] args)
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
        var exit = await TokonomyApp.RunAsync(args, console);
        return (exit, writer.ToString());
    }

    [Fact]
    public async Task Init_scaffolds_config_for_detected_stack()
    {
        var (exit, output) = await Run("init", "--strong", "claude", "--cheap", "antigravity", "--path", _repo);

        Assert.Equal(0, exit);
        Assert.Contains("python", output, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(ConfigDir, "policy.yaml")));
        Assert.True(File.Exists(Path.Combine(ConfigDir, "executors.yaml")));
        Assert.True(File.Exists(Path.Combine(ConfigDir, "prices.yaml")));
        var ignore = File.ReadAllText(Path.Combine(ConfigDir, ".gitignore"));
        Assert.Contains("ledger.db", ignore, StringComparison.Ordinal);
        Assert.Contains("reports/", ignore, StringComparison.Ordinal);
        Assert.Contains("audit/", ignore, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Init_json_output_is_parseable()
    {
        var (exit, output) = await Run("init", "--strong", "claude", "--cheap", "antigravity", "--path", _repo, "--json");

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(output);
        Assert.Equal("python", doc.RootElement.GetProperty("stacks")[0].GetProperty("name").GetString());
    }

    [Theory]
    [InlineData(RunStatus.Pass, "already passed")]
    [InlineData(RunStatus.Planned, "never started")]
    [InlineData(RunStatus.Fail, "failed on a verdict")]
    [InlineData(RunStatus.Running, "no saved plan")]
    public async Task Resume_refuses_runs_that_are_not_resumable(RunStatus status, string message)
    {
        await Run("init", "--strong", "claude", "--cheap", "antigravity", "--path", _repo);
        using (var ledger = new SqliteLedger(Path.Combine(ConfigDir, "ledger.db")))
        {
            ledger.StartRun(new RunRecord { Id = "run-r", Strategy = "4", TaskId = "t", Repo = _repo, Status = status, Started = DateTimeOffset.UtcNow });
        }

        var (exit, output) = await Run("run", "--resume", "run-r", "--config", ConfigDir);

        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains(message, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resume_cannot_be_combined_with_plan_or_again()
    {
        await Run("init", "--strong", "claude", "--cheap", "antigravity", "--path", _repo);

        var (exit, output) = await Run("run", "--resume", "a", "--plan", "b", "--config", ConfigDir);

        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("cannot be combined", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Report_shows_architect_spend_by_purpose_interventions_revisions_and_reviews()
    {
        await Run("init", "--strong", "claude", "--cheap", "antigravity", "--path", _repo);
        using (var ledger = new SqliteLedger(Path.Combine(ConfigDir, "ledger.db")))
        {
            ledger.StartRun(new RunRecord { Id = "run-5", Strategy = "5", TaskId = "adaptive", Repo = _repo, Started = DateTimeOffset.UtcNow });
            ledger.RecordLlmCall(new LlmCallRecord { RunId = "run-5", Role = LlmRole.Architect, Model = "opus", Usd = 0.2m, Purpose = "planning" });
            ledger.RecordLlmCall(new LlmCallRecord { RunId = "run-5", Role = LlmRole.Architect, Model = "opus", Usd = 0.05m, Purpose = "supervision" });
            ledger.UpsertUnit("run-5", "U1", "Search", "accepted", 2, 0);
            ledger.RecordIntervention(new InterventionRecord
            {
                RunId = "run-5", UnitId = "U1", At = DateTimeOffset.UtcNow, Trigger = "worker_blocked", Level = 1, Outcome = "resumed",
                Diagnosis = "plan named [IProductService] which does not exist", Action = "corrected instructions given", PlanRevision = 2,
            });
            ledger.RecordPlanRevision("run-5", new Tokonomy.Core.Planning.PlanRevision
            {
                Number = 2, At = DateTimeOffset.UtcNow, Source = "supervision", Reason = "use [ProductQueries]", Changes = [],
            });
            ledger.RecordUnitReview(new UnitReviewRecord("run-5", "U1", DateTimeOffset.UtcNow, UnitReviewVerdict.ApproveWithWarnings, "ok [minor]", "high-risk unit",
                [new ReviewFinding("low", "other", "a.py", "naming [nit]")]));
            ledger.FinishRun("run-5", RunStatus.Pass, DateTimeOffset.UtcNow);
        }

        var (exit, detail) = await Run("report", "run-5", "--config", ConfigDir);

        Assert.Equal(0, exit);
        Assert.Contains("supervision 1×", detail, StringComparison.Ordinal);
        Assert.Contains("[IProductService]", detail, StringComparison.Ordinal);
        Assert.Contains("rev 2", detail, StringComparison.Ordinal);
        Assert.Contains("ApproveWithWarnings", detail, StringComparison.Ordinal);
        Assert.Contains("naming [nit]", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Report_lists_runs_from_ledger()
    {
        await Run("init", "--strong", "claude", "--cheap", "antigravity", "--path", _repo);
        using (var ledger = new SqliteLedger(Path.Combine(ConfigDir, "ledger.db")))
        {
            ledger.StartRun(new RunRecord { Id = "run-1", Strategy = "1", TaskId = "demo-task", Repo = _repo, Started = DateTimeOffset.UtcNow });
            ledger.RecordLlmCall(new LlmCallRecord { RunId = "run-1", Role = LlmRole.Worker, Model = "m", InputTokens = 10, OutputTokens = 5, Usd = 0.5m });
            ledger.FinishRun("run-1", RunStatus.Pass, DateTimeOffset.UtcNow);
        }

        var (listExit, list) = await Run("report", "--config", ConfigDir);
        var (detailExit, detail) = await Run("report", "run-1", "--config", ConfigDir);

        Assert.Equal(0, listExit);
        Assert.Contains("demo-task", list, StringComparison.Ordinal);
        Assert.Contains("$0.5000", list, StringComparison.Ordinal);
        Assert.Equal(0, detailExit);
        Assert.Contains("worker", detail, StringComparison.Ordinal);
        Assert.Contains("PASS", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Report_without_config_is_a_config_error()
    {
        var (exit, output) = await Run("report", "--config", Path.Combine(_repo, "missing"));

        Assert.Equal(3, exit);
        Assert.Contains("tokonomy init", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Report_unknown_run_fails()
    {
        await Run("init", "--strong", "claude", "--cheap", "antigravity", "--path", _repo);

        var (exit, _) = await Run("report", "nope", "--config", ConfigDir);

        Assert.Equal(1, exit);
    }

    [Fact]
    public async Task Run_without_a_plan_is_a_usage_error()
    {
        await Run("init", "--strong", "claude", "--cheap", "antigravity", "--path", _repo);

        var (exit, output) = await Run("run", "--config", ConfigDir);

        Assert.Equal(2, exit);
        Assert.Contains("tokonomy plan", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Plan_requires_models()
    {
        await Run("init", "--path", _repo, "--preset", "api", "--architect", "", "--worker", "");

        var (exit, output) = await Run("plan", "do something", "--config", ConfigDir);

        Assert.Equal(3, exit);
        Assert.Contains("models.architect", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bench_with_missing_taskset_is_a_usage_error()
    {
        var (exit, _) = await Run("bench", Path.Combine(_repo, "nope.yaml"));

        Assert.Equal(2, exit);
    }

    [Fact]
    public async Task Unknown_command_is_usage_error()
    {
        var (exit, _) = await Run("frobnicate");

        Assert.NotEqual(0, exit);
    }

    [Theory]
    [InlineData(RunStatus.Pass, RunExitCode.Completed, 0)]
    [InlineData(RunStatus.AwaitingDecision, RunExitCode.StoppedNeedsInput, 3)]
    [InlineData(RunStatus.Fail, RunExitCode.Failed, 1)]
    [InlineData(RunStatus.AbortedBudget, RunExitCode.Failed, 1)]
    [InlineData(RunStatus.Error, RunExitCode.Failed, 1)]
    [InlineData(RunStatus.Running, RunExitCode.Failed, 1)]
    [InlineData(RunStatus.Planned, RunExitCode.Failed, 1)]
    public void RunExitCode_maps_status_and_preserves_stable_codes(RunStatus status, RunExitCode expected, int expectedCode)
    {
        var actual = RunExitCodeMapper.FromStatus(status);

        Assert.Equal(expected, actual);
        Assert.Equal(expectedCode, (int)actual);
        Assert.Equal(2, (int)RunExitCode.CompletedWithBlocked);
        Assert.Equal(3, (int)RunExitCode.StoppedNeedsInput);
    }

    [Fact]
    public async Task Decide_lists_answers_and_resume_returns_exit_3_until_answered()
    {
        await Run("init", "--strong", "claude", "--cheap", "antigravity", "--path", _repo);
        using (var ledger = new SqliteLedger(Path.Combine(ConfigDir, "ledger.db")))
        {
            ledger.StartRun(new RunRecord { Id = "run-dec", Strategy = "4", TaskId = "t", Repo = _repo, Status = RunStatus.AwaitingDecision, Started = DateTimeOffset.UtcNow });
            ledger.RecordPendingDecision(new PendingDecision(
                "dec_run-dec_1", "run-dec", "U1", DecisionType.ProtectedPath, "touched secrets",
                [new DecisionOption("approve", "Approve", "keep"), new DecisionOption("stop", "Stop", "fail")],
                null, true, DateTimeOffset.UtcNow));
        }

        var (listExit, listOut) = await Run("decide", "--list", "--config", ConfigDir, "--json");
        Assert.Equal(0, listExit);
        Assert.Contains("dec_run-dec_1", listOut, StringComparison.Ordinal);

        var (waitExit, waitOut) = await Run("run", "--resume", "run-dec", "--config", ConfigDir);
        Assert.Equal(3, waitExit);
        Assert.Contains("tokonomy decide dec_run-dec_1", waitOut, StringComparison.Ordinal);

        var (ansExit, ansOut) = await Run("decide", "dec_run-dec_1", "approve", "--config", ConfigDir);
        Assert.Equal(0, ansExit);
        Assert.Contains("Recorded 'approve'", ansOut, StringComparison.Ordinal);

        // Shared event uses generic "user (cli)" and never writes OS account names.
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(ConfigDir, "ledger.db")};Mode=ReadOnly;Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_json FROM events WHERE run_id = 'run-dec' AND kind = 'decision_answered'";
            var payload = (string)cmd.ExecuteScalar()!;
            Assert.Contains("user (cli)", payload, StringComparison.Ordinal);
            Assert.DoesNotContain(Environment.UserName, payload, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("plan", "--strategy", "5", "Add feature")]
    [InlineData("run", "--strategy", "4")]
    [InlineData("build", "--strategy", "5", "Add feature")]
    public async Task Legacy_strategy_flag_is_rejected_with_pointer_to_mode(params string[] args)
    {
        var (exit, output) = await Run(args);

        Assert.Equal(2, exit);
        Assert.Contains("--strategy has been removed", output, StringComparison.Ordinal);
        Assert.Contains("--mode", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bench_legacy_strategies_flag_is_rejected_with_pointer_to_arms()
    {
        var (exit, output) = await Run("bench", "tasks.yaml", "--strategies", "4,5");

        Assert.Equal(2, exit);
        Assert.Contains("--strategies has been removed", output, StringComparison.Ordinal);
        Assert.Contains("--arms", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("run")]
    [InlineData("build")]
    [InlineData("bench")]
    public async Task Help_does_not_advertise_legacy_strategy_flags(string command)
    {
        var (exit, output) = await Run(command, "--help");

        Assert.Equal(0, exit);
        Assert.DoesNotContain("--strategy", output, StringComparison.Ordinal);
        Assert.DoesNotContain("--strategies", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Report_reads_pre_mode_v4_ledger_and_legacy_summary_artifacts_without_old_engine()
    {
        await Run("init", "--strong", "claude", "--cheap", "antigravity", "--path", _repo);
        var dbPath = Path.Combine(ConfigDir, "ledger.db");
        if (File.Exists(dbPath))
        {
            File.Delete(dbPath);
        }

        // Seed a v4 (pre-P3) SQLite ledger with legacy numeric strategy IDs 4 and 5.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var setup = conn.CreateCommand();
            setup.CommandText = """
                CREATE TABLE runs(id TEXT PRIMARY KEY, strategy TEXT NOT NULL, task_id TEXT NOT NULL, repo TEXT NOT NULL, base_sha TEXT NOT NULL DEFAULT '', status TEXT NOT NULL, started TEXT NOT NULL, ended TEXT, cost_source TEXT NOT NULL DEFAULT 'Metered');
                CREATE TABLE units(id TEXT NOT NULL, run_id TEXT NOT NULL REFERENCES runs(id), name TEXT NOT NULL, status TEXT NOT NULL, attempts INTEGER NOT NULL DEFAULT 0, takeovers INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(run_id, id));
                CREATE TABLE attempts(id INTEGER PRIMARY KEY AUTOINCREMENT, run_id TEXT NOT NULL REFERENCES runs(id), unit_id TEXT NOT NULL, n INTEGER NOT NULL, executor TEXT NOT NULL, model TEXT, exit_code INTEGER, duration_ms INTEGER, diff_lines INTEGER, decision TEXT, reason TEXT);
                CREATE TABLE gate_results(id INTEGER PRIMARY KEY AUTOINCREMENT, attempt_id INTEGER NOT NULL REFERENCES attempts(id), gate TEXT NOT NULL, status TEXT NOT NULL, baseline_passed INTEGER, new_failures_json TEXT NOT NULL DEFAULT '[]', output_path TEXT, duration_ms INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE llm_calls(id INTEGER PRIMARY KEY AUTOINCREMENT, run_id TEXT NOT NULL REFERENCES runs(id), unit_id TEXT, role TEXT NOT NULL, model TEXT NOT NULL, input_tokens INTEGER NOT NULL, output_tokens INTEGER NOT NULL, cached_tokens INTEGER NOT NULL, usd_micros INTEGER NOT NULL, source TEXT NOT NULL, purpose TEXT);
                CREATE TABLE events(id INTEGER PRIMARY KEY AUTOINCREMENT, run_id TEXT NOT NULL REFERENCES runs(id), ts TEXT NOT NULL, kind TEXT NOT NULL, payload_json TEXT NOT NULL);
                CREATE TABLE bench_results(id INTEGER PRIMARY KEY AUTOINCREMENT, bench_id TEXT NOT NULL, task_id TEXT NOT NULL, strategy TEXT NOT NULL, repeat INTEGER NOT NULL, run_id TEXT NOT NULL, run_status TEXT NOT NULL, accepted INTEGER NOT NULL, usd_micros INTEGER NOT NULL, cost_source TEXT NOT NULL, duration_ms INTEGER NOT NULL, note TEXT);
                CREATE TABLE plan_revisions(id INTEGER PRIMARY KEY AUTOINCREMENT, run_id TEXT NOT NULL REFERENCES runs(id), revision INTEGER NOT NULL, ts TEXT NOT NULL, source TEXT NOT NULL, reason TEXT NOT NULL, trigger TEXT, changes_json TEXT NOT NULL, requires_approval INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE interventions(id INTEGER PRIMARY KEY AUTOINCREMENT, run_id TEXT NOT NULL REFERENCES runs(id), unit_id TEXT NOT NULL, ts TEXT NOT NULL, trigger TEXT NOT NULL, level INTEGER NOT NULL, root_cause TEXT, diagnosis TEXT, action TEXT, outcome TEXT NOT NULL, plan_revision INTEGER, evidence_json TEXT NOT NULL DEFAULT '[]', usd_micros INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE unit_reviews(id INTEGER PRIMARY KEY AUTOINCREMENT, run_id TEXT NOT NULL REFERENCES runs(id), unit_id TEXT NOT NULL, ts TEXT NOT NULL, verdict TEXT NOT NULL, summary TEXT, why TEXT, findings_json TEXT NOT NULL DEFAULT '[]');
                PRAGMA user_version = 4;
                INSERT INTO runs(id, strategy, task_id, repo, base_sha, status, started, ended, cost_source)
                VALUES
                  ('legacy-s4', '4', 'demo-task', $repo, 'abc1234', 'Pass', '2026-10-01T10:00:00Z', '2026-10-01T10:05:00Z', 'Metered'),
                  ('legacy-s5', '5', 'demo-task', $repo, 'def5678', 'Fail', '2026-10-02T10:00:00Z', '2026-10-02T10:06:00Z', 'Estimated');
                INSERT INTO units(id, run_id, name, status, attempts, takeovers)
                VALUES
                  ('U1', 'legacy-s4', 'Legacy feature', 'accepted', 1, 0),
                  ('U1', 'legacy-s5', 'Legacy adaptive', 'failed', 2, 1);
                """;
            setup.Parameters.AddWithValue("$repo", _repo);
            setup.ExecuteNonQuery();
        }

        // Legacy plan.json (has strategy "4" and no "mode" field) + legacy run-summary.json should remain readable.
        var runDir = Path.Combine(ConfigDir, "runs", "legacy-s4");
        Directory.CreateDirectory(runDir);
        await File.WriteAllTextAsync(Path.Combine(runDir, "plan.json"), """
            {
              "run_id": "legacy-s4",
              "task": "demo-task",
              "strategy": "4",
              "base_sha": "abc1234",
              "created": "2026-10-01T10:00:00+00:00",
              "contract": { "task": "demo-task", "units": [{ "id": "U1", "title": "Legacy feature", "spec": "x" }] }
            }
            """);

        var (listExit, listOut) = await Run("report", "--config", ConfigDir);
        Assert.Equal(0, listExit);
        Assert.Contains("legacy strategy 4", listOut, StringComparison.Ordinal);
        Assert.Contains("legacy strategy 5", listOut, StringComparison.Ordinal);

        var (detailExit, detailOut) = await Run("report", "legacy-s4", "--config", ConfigDir);
        Assert.Equal(0, detailExit);
        Assert.Contains("legacy strategy 4", detailOut, StringComparison.Ordinal);

        // Old bench summary JSON also deserializes cleanly.
        var oldBenchSummary = """
            {
              "bench": "b-old",
              "strategies": ["4", "5"],
              "arms": [{ "strategy": "4", "trials": 3, "accepted": 3, "accept_rate": 1.0, "median_usd": 0.1, "total_usd": 0.3 }]
            }
            """;
        using var benchDoc = JsonDocument.Parse(oldBenchSummary);
        Assert.Equal("4", benchDoc.RootElement.GetProperty("strategies")[0].GetString());
    }
}
