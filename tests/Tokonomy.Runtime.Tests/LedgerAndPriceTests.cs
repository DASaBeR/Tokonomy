using Microsoft.Data.Sqlite;
using Tokonomy.Core.Decisions;
using Tokonomy.Core.Model;
using Tokonomy.Llm.Providers;
using Tokonomy.Runtime.Decisions;
using Tokonomy.Runtime.Ledger;

namespace Tokonomy.Runtime.Tests;

public class SqliteLedgerTests
{
    private static RunRecord Run(string id, DateTimeOffset started) => new()
    {
        Id = id,
        Strategy = "4",
        TaskId = "rate-limit-login",
        Repo = "demo",
        Started = started,
    };

    [Fact]
    public void Migrates_to_latest_schema()
    {
        using var tmp = new TempDir();
        using var ledger = new SqliteLedger(Path.Combine(tmp.Path, "ledger.db"));

        Assert.Equal(8, ledger.SchemaVersion);
    }

    [Fact]
    public void Migrates_v4_database_with_existing_data_to_v5()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "ledger.db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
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
                INSERT INTO runs(id, strategy, task_id, repo, base_sha, status, started, cost_source) VALUES('legacy-run', '4', 'old-task', '.', 'abc', 'Pass', '2026-11-01T10:00:00Z', 'Metered');
                PRAGMA user_version = 4;
                """;
            cmd.ExecuteNonQuery();
        }

        using var ledger = new SqliteLedger(path);
        Assert.Equal(8, ledger.SchemaVersion);
        Assert.Equal("old-task", ledger.GetRun("legacy-run")!.TaskId);
        Assert.Null(ledger.GetRun("legacy-run")!.Mode);

        var dec = new PendingDecision(
            "dec_legacy-run_1", "legacy-run", "U1", DecisionType.ProtectedPath, "touched x",
            [new DecisionOption("approve", "Approve", "ok")], null, SecuritySensitive: true, DateTimeOffset.UtcNow);
        ledger.RecordPendingDecision(dec);
        Assert.Single(ledger.ListDecisions("legacy-run", pendingOnly: true));
    }

    [Fact]
    public void Migrates_v5_database_with_existing_data_to_v6()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "ledger.db");
        var migrations = (string[])typeof(SqliteLedger).GetField("Migrations", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = migrations[0] + migrations[1] + migrations[2] + migrations[3] + migrations[4] + """
                INSERT INTO runs(id, strategy, task_id, repo, base_sha, status, started, cost_source)
                VALUES('v5-run', '4', 'legacy-v5', '.', 'sha1', 'Pass', '2026-11-10T10:00:00Z', 'Metered');
                INSERT INTO units(id, run_id, name, status, attempts, takeovers) VALUES('U1', 'v5-run', 'Old unit', 'accepted', 1, 0);
                PRAGMA user_version = 5;
                """;
            cmd.ExecuteNonQuery();
        }

        using var ledger = new SqliteLedger(path);
        Assert.Equal(8, ledger.SchemaVersion);
        var oldRun = ledger.GetRun("v5-run")!;
        Assert.Equal("4", oldRun.Strategy);
        Assert.Null(oldRun.Mode);

        ledger.StartRun(new RunRecord
        {
            Id = "v6-run",
            Strategy = "review",
            Mode = "review",
            TaskId = "new-mode-task",
            Repo = ".",
            BaseSha = "sha2",
            Status = RunStatus.PassWithBlocked,
            Started = DateTimeOffset.UtcNow,
        });
        ledger.UpsertUnit("v6-run", "U1", "Accepted", "accepted", 1, 0);
        ledger.UpsertUnit("v6-run", "U2", "Blocked", "blocked", 2, 0);
        ledger.RecordLlmCall(new LlmCallRecord
        {
            RunId = "v6-run",
            UnitId = "U2",
            Role = LlmRole.Architect,
            Model = "strong",
            InputTokens = 100,
            OutputTokens = 50,
            Usd = 0.015m,
            Purpose = CallPurposes.FailureReport,
        });

        var summary = ledger.GetSummary("v6-run")!;
        Assert.Equal("review", summary.Run.Mode);
        Assert.Equal(RunStatus.PassWithBlocked, summary.Run.Status);
        Assert.Equal(1, summary.Stats.UnitsAccepted);
        Assert.Equal(1, summary.Stats.UnitsBlocked);
        Assert.Equal(0.015m, ledger.GetUnitSpend("v6-run", "U2"));
    }

    [Fact]
    public void Migrates_v6_database_with_existing_data_to_v7_and_preserves_unit_estimates()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "ledger.db");
        var migrations = (string[])typeof(SqliteLedger).GetField("Migrations", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = migrations[0] + migrations[1] + migrations[2] + migrations[3] + migrations[4] + migrations[5] + """
                INSERT INTO runs(id, strategy, mode, task_id, repo, base_sha, status, started, cost_source)
                VALUES('v6-existing', 'review', 'review', 'old-review', '.', 'sha0', 'Pass', '2026-11-29T10:00:00Z', 'Metered');
                INSERT INTO units(id, run_id, name, status, attempts, takeovers) VALUES('U1', 'v6-existing', 'Old unit', 'accepted', 1, 0);
                PRAGMA user_version = 6;
                """;
            cmd.ExecuteNonQuery();
        }

        using var ledger = new SqliteLedger(path);
        Assert.Equal(8, ledger.SchemaVersion);
        var existing = ledger.GetRun("v6-existing")!;
        Assert.Equal("review", existing.Mode);
        Assert.Null(existing.ArchitectModel);
        Assert.Null(ledger.GetUnitEstimate("v6-existing", "U1"));

        ledger.StartRun(new RunRecord
        {
            Id = "v7-run",
            Strategy = "review",
            Mode = "review",
            ArchitectModel = "strong",
            WorkerModel = "cheap",
            ExtraTests = "risky_units",
            TaskId = "est-task",
            Repo = tmp.Path,
            BaseSha = "sha1",
            Status = RunStatus.Pass,
            Started = DateTimeOffset.UtcNow,
        });
        var est = new UnitEstimateRecord("M", "C#", 0.04m, 0.09m, "rough", "est-v1");
        ledger.RecordUnitEstimate("v7-run", "U1", "Build feature", est);
        ledger.UpsertUnit("v7-run", "U1", "Build feature", "accepted", 2, 0);

        // Multiple calls + multiple attempts must not multiply sums in ListHistoricalUnitSamples.
        ledger.RecordLlmCall(new LlmCallRecord { RunId = "v7-run", UnitId = "U1", Role = LlmRole.Worker, Model = "cheap", Usd = 0.02m });
        ledger.RecordLlmCall(new LlmCallRecord { RunId = "v7-run", UnitId = "U1", Role = LlmRole.Architect, Model = "strong", Usd = 0.05m, Purpose = CallPurposes.UnitReviewComments });
        var a1 = ledger.RecordAttempt(new AttemptRecord { RunId = "v7-run", UnitId = "U1", Number = 1, Executor = "fake", Duration = TimeSpan.FromSeconds(10), Decision = DecisionKind.Retry, Reason = "fail" });
        var a2 = ledger.RecordAttempt(new AttemptRecord { RunId = "v7-run", UnitId = "U1", Number = 2, Executor = "fake", Duration = TimeSpan.FromSeconds(15), Decision = DecisionKind.Accept, Reason = "ok" });
        ledger.RecordGateResult(a1, new GateResult { Gate = "test", Status = GateStatus.Failed, BaselinePassed = true, NewFailures = ["t1"], Duration = TimeSpan.FromSeconds(3) }, null);
        ledger.RecordGateResult(a2, new GateResult { Gate = "test", Status = GateStatus.Passed, BaselinePassed = true, NewFailures = [], Duration = TimeSpan.FromSeconds(4) }, null);

        var loadedEst = ledger.GetUnitEstimate("v7-run", "U1");
        Assert.Equal(est, loadedEst);

        var samples = ledger.ListHistoricalUnitSamples("review", "M", "C#");
        var sample = Assert.Single(samples);
        Assert.Equal(0.07m, sample.Usd);
        Assert.Equal(32_000, sample.DurationMs);
        Assert.Equal("strong", sample.ArchitectModel);
        Assert.Equal("cheap", sample.WorkerModel);
    }

    [Fact]
    public void Migrates_v7_database_with_existing_data_to_v8_and_persists_effort()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "ledger.db");
        var migrations = (string[])typeof(SqliteLedger).GetField("Migrations", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = string.Concat(migrations.Take(7)) + """
                INSERT INTO runs(id, strategy, mode, architect_model, worker_model, extra_tests, task_id, repo, base_sha, status, started, cost_source)
                VALUES('v7-existing', 'review', 'review', 'claude-opus-5-5', 'gemini-4-hydrogen-medium', 'risky_units', 'legacy-v7', '.', 'sha0', 'Pass', '2026-12-01T10:00:00Z', 'Estimated');
                INSERT INTO units(id, run_id, name, status, attempts, takeovers, size_bucket, language, estimate_low_micros, estimate_high_micros, estimate_method, algorithm_version)
                VALUES('U1', 'v7-existing', 'Old unit', 'accepted', 1, 0, 'M', 'Python', 40000, 90000, 'rough', 'est-v1');
                INSERT INTO llm_calls(run_id, unit_id, role, model, input_tokens, output_tokens, cached_tokens, usd_micros, source, purpose)
                VALUES('v7-existing', 'U1', 'Architect', 'claude-opus-5-5', 1000, 200, 0, 15000, 'Estimated', 'planning');
                INSERT INTO bench_results(bench_id, task_id, strategy, repeat, run_id, run_status, accepted, usd_micros, cost_source, duration_ms, note)
                VALUES('bench-old', 'T1', 'review', 1, 'v7-existing', 'Pass', 1, 15000, 'Estimated', 5000, NULL);
                PRAGMA user_version = 7;
                """;
            cmd.ExecuteNonQuery();
        }

        using var ledger = new SqliteLedger(path);
        Assert.Equal(8, ledger.SchemaVersion);

        var oldRun = ledger.GetRun("v7-existing")!;
        Assert.Equal("claude-opus-5-5", oldRun.ArchitectModel);
        Assert.Null(oldRun.ArchitectEffort);
        Assert.Null(oldRun.WorkerEffort);
        Assert.Single(ledger.ListHistoricalUnitSamples("review", "M", "Python"));
        var oldBench = Assert.Single(ledger.ListBenchResults("bench-old"));
        Assert.Null(Assert.Single(oldBench.Models).Effort);

        // New v8 runs and calls store effort per run and per call, and bench ModelUsage groups by (model, effort).
        ledger.StartRun(new RunRecord
        {
            Id = "v8-run",
            Strategy = "review",
            Mode = "review",
            ArchitectModel = "claude-opus-5-5",
            ArchitectEffort = "medium",
            WorkerModel = "gemini-4-hydrogen-medium",
            WorkerEffort = "medium",
            ExtraTests = "risky_units",
            TaskId = "t8",
            Repo = tmp.Path,
            BaseSha = "sha1",
            Status = RunStatus.Pass,
            Started = DateTimeOffset.UtcNow,
        });
        ledger.RecordLlmCall(new LlmCallRecord
        {
            RunId = "v8-run",
            UnitId = "U1",
            Role = LlmRole.Architect,
            Model = "claude-opus-5-5",
            Effort = "medium",
            InputTokens = 500,
            OutputTokens = 100,
            Usd = 0.01m,
            Source = CostSource.Estimated,
            Purpose = CallPurposes.UnitReviewComments,
        });
        ledger.RecordLlmCall(new LlmCallRecord
        {
            RunId = "v8-run",
            UnitId = "U1",
            Role = LlmRole.Architect,
            Model = "claude-opus-5-5",
            Effort = "high",
            InputTokens = 700,
            OutputTokens = 200,
            Usd = 0.02m,
            Source = CostSource.Estimated,
            Purpose = CallPurposes.FinalReview,
        });
        ledger.RecordBenchResult(new BenchResultRecord
        {
            BenchId = "bench-v8",
            TaskId = "T1",
            Strategy = "review",
            Repeat = 1,
            RunId = "v8-run",
            RunStatus = RunStatus.Pass,
            Accepted = true,
            Usd = 0.03m,
            CostSource = CostSource.Estimated,
            Duration = TimeSpan.FromSeconds(10),
        });

        var v8Run = ledger.GetRun("v8-run")!;
        Assert.Equal("medium", v8Run.ArchitectEffort);
        Assert.Equal("medium", v8Run.WorkerEffort);
        var benchRow = Assert.Single(ledger.ListBenchResults("bench-v8"));
        Assert.Equal(2, benchRow.Models.Count);
        Assert.Contains(benchRow.Models, m => m.Model == "claude-opus-5-5" && m.Effort == "medium" && m.InputTokens == 500);
        Assert.Contains(benchRow.Models, m => m.Model == "claude-opus-5-5" && m.Effort == "high" && m.InputTokens == 700);
    }

    [Fact]
    public void Decision_audit_log_records_local_identity_outside_shared_reports()
    {
        using var tmp = new TempDir();
        var cfg = Path.Combine(tmp.Path, ".tokonomy");
        var audit = new DecisionAuditLog(cfg);
        var dec = new PendingDecision(
            "dec_r1_1", "r1", "U1", DecisionType.ShellApproval, "cmd",
            [new DecisionOption("approve", "Approve", "ok")], null, true, DateTimeOffset.UtcNow);
        var ans = new DecisionAnswer(dec.Id, "approve", new DecisionSource(DecisionSourceKind.Cli, "decide"), null, DateTimeOffset.UtcNow);

        audit.RecordCreated(dec);
        audit.RecordAnswered(dec, ans, "cli");

        var text = File.ReadAllText(Path.Combine(cfg, "audit", "decisions.jsonl"));
        Assert.Contains(Environment.UserName, text, StringComparison.Ordinal);
        Assert.Equal("user (cli)", ans.Source.Display(includeGitIdentity: false, "Alice <a@example.com>"));
    }

    [Fact]
    public void Summarizes_cost_per_tier()
    {
        using var tmp = new TempDir();
        using var ledger = new SqliteLedger(Path.Combine(tmp.Path, "ledger.db"));
        ledger.StartRun(Run("r1", DateTimeOffset.UtcNow));
        ledger.RecordLlmCall(new() { RunId = "r1", Role = LlmRole.Architect, Model = "strong", InputTokens = 1000, OutputTokens = 200, Usd = 0.012m });
        ledger.RecordLlmCall(new() { RunId = "r1", Role = LlmRole.Worker, Model = "cheap", InputTokens = 5000, OutputTokens = 800, Usd = 0.0021m });
        ledger.RecordLlmCall(new() { RunId = "r1", Role = LlmRole.Worker, Model = "cheap", InputTokens = 3000, OutputTokens = 400, Usd = 0.0011m });
        ledger.FinishRun("r1", RunStatus.Pass, DateTimeOffset.UtcNow);

        var summary = ledger.GetSummary("r1")!;

        Assert.Equal(RunStatus.Pass, summary.Run.Status);
        Assert.Equal(0.0152m, summary.Run.TotalUsd);
        var worker = summary.Tiers.Single(t => t.Role == LlmRole.Worker);
        Assert.Equal(2, worker.Calls);
        Assert.Equal(8000, worker.InputTokens);
        Assert.Equal(0.0032m, worker.Usd);
        Assert.False(worker.AnyEstimated);
        Assert.Equal(CostSource.Metered, summary.Run.CostSource);
    }

    [Fact]
    public void Estimated_call_marks_run_estimated()
    {
        using var tmp = new TempDir();
        using var ledger = new SqliteLedger(Path.Combine(tmp.Path, "ledger.db"));
        ledger.StartRun(Run("r1", DateTimeOffset.UtcNow));
        ledger.RecordLlmCall(new() { RunId = "r1", Role = LlmRole.Worker, Model = "cheap", Source = CostSource.Estimated });

        Assert.Equal(CostSource.Estimated, ledger.GetRun("r1")!.CostSource);
        Assert.True(ledger.GetSummary("r1")!.Tiers.Single().AnyEstimated);
    }

    [Fact]
    public void Lists_runs_newest_first_and_survives_reopen()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "ledger.db");
        var t0 = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
        using (var ledger = new SqliteLedger(path))
        {
            ledger.StartRun(Run("old", t0));
            ledger.StartRun(Run("new", t0.AddHours(1)));
        }

        using var reopened = new SqliteLedger(path);
        var runs = reopened.ListRuns(10);

        Assert.Equal(["new", "old"], runs.Select(r => r.Id));
        Assert.Equal(t0, runs[1].Started);
        Assert.Null(reopened.GetSummary("missing"));
    }

    [Theory]
    [InlineData("0.0000005", 1)]
    [InlineData("0.0000004", 0)]
    [InlineData("1.25", 1_250_000)]
    public void Money_is_stored_as_micros(string usd, long micros) =>
        Assert.Equal(micros, SqliteLedger.ToMicros(decimal.Parse(usd, System.Globalization.CultureInfo.InvariantCulture)));
}

public class PriceTableTests
{
    private static readonly PriceTable Table = new(new Dictionary<string, ModelPrice>
    {
        ["vendor/strong"] = new() { Input = 3m, Output = 15m, CachedInput = 0.3m },
        ["vendor/cheap"] = new() { Input = 0.2m, Output = 0.8m },
    });

    [Fact]
    public void Costs_uncached_cached_and_output_tokens()
    {
        // 600k uncached * $3 + 400k cached * $0.30 + 100k out * $15 = 1.8 + 0.12 + 1.5
        Assert.Equal(3.42m, Table.Cost("vendor/strong", 1_000_000, 100_000, 400_000));
    }

    [Fact]
    public void Cached_price_defaults_to_input_price() =>
        Assert.Equal(0.2m + 0.8m, Table.Cost("vendor/cheap", 1_000_000, 1_000_000, 500_000));

    // claude-haiku-5-5 on AvalAI, as published (USD per million tokens).
    private const string HaikuYaml = """
        models:
          claude-haiku-5-5:
            input: 0.1
            cached_input: 0.01
            cache_write: 0.2
            output: 0.5
            above_input_tokens: 100000
            above:
              input: 0.5
              cached_input: 0.05
              cache_write: 1
              output: 2.5
        """;

    [Fact]
    public void Long_context_requests_use_the_above_rates_for_the_whole_request()
    {
        using var tmp = new TempDir();
        var table = PriceTable.Load(tmp.File("prices.yaml", HaikuYaml));

        // At the threshold: base rates. 100k * 0.1 + 1k * 0.5 = 10.5 per million → 0.0105
        Assert.Equal(0.0105m, table.Cost("claude-haiku-5-5", 100_000, 1_000, 0));
        // One token over: every token is repriced. 100,001 * 0.5 + 1k * 2.5, per million.
        Assert.Equal((100_001m * 0.5m + 1_000m * 2.5m) / 1_000_000m, table.Cost("claude-haiku-5-5", 100_001, 1_000, 0));
    }

    [Fact]
    public void Cache_writes_have_their_own_rate_and_default_to_input()
    {
        using var tmp = new TempDir();
        var table = PriceTable.Load(tmp.File("prices.yaml", HaikuYaml));

        // 50k uncached * 0.1 + 30k cached * 0.01 + 20k write * 0.2 + 1k out * 0.5 = 5000 + 300 + 4000 + 500 per million
        Assert.Equal(0.0098m, table.Cost("claude-haiku-5-5", 100_000, 1_000, 30_000, 20_000));
        // A model with no cache_write rate bills writes like normal input.
        Assert.Equal(0.2m + 0.8m, Table.Cost("vendor/cheap", 1_000_000, 1_000_000, 0, cacheWriteTokens: 500_000));
    }

    [Theory]
    [InlineData("above_input_tokens: 1000")]
    [InlineData("above: { input: 1, output: 1 }")]
    [InlineData("above_input_tokens: 0\n    above: { input: 1, output: 1 }")]
    [InlineData("cache_write: -1")]
    public void Invalid_tier_or_negative_prices_are_rejected(string extra)
    {
        using var tmp = new TempDir();
        var path = tmp.File("prices.yaml", $"models:\n  m:\n    input: 1\n    output: 1\n    {extra}\n");

        Assert.Throws<InvalidDataException>(() => PriceTable.Load(path));
    }

    [Fact]
    public void Unknown_model_has_no_cost() => Assert.Null(Table.Cost("vendor/unknown", 10, 10, 0));

    [Fact]
    public void Lookup_is_case_insensitive() => Assert.True(Table.Has("VENDOR/Strong"));

    [Fact]
    public void Loads_yaml_file()
    {
        using var tmp = new TempDir();
        var path = tmp.File("prices.yaml", "models:\n  \"a/b\":\n    input: 1.5\n    output: 2\n    cached_input: 0.5\n");

        var table = PriceTable.Load(path);

        Assert.Equal(1.5m + 2m, table.Cost("a/b", 1_000_000, 1_000_000, 0));
    }

    [Fact]
    public void Missing_file_is_empty_table() => Assert.Empty(PriceTable.Load("does-not-exist.yaml").Models);
}
