using Tokonomy.Core.Config;
using Tokonomy.Core.Model;
using Tokonomy.Llm.Providers;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Orchestration.Estimates;

namespace Tokonomy.Runtime.Tests;

public sealed class EstimateTests
{
    private static PriceTable FixedPrices() => new(new Dictionary<string, ModelPrice>
    {
        ["strong"] = new() { Input = 3m, Output = 15m, CachedInput = 0.3m },
        ["cheap"] = new() { Input = 0.2m, Output = 1.0m, CachedInput = 0.02m },
    });

    private static Policy DefaultPolicy(string extraTests = "risky_units", decimal maxUsd = 3.00m) => new()
    {
        Models = { Architect = "strong", Worker = "cheap" },
        Gates = [new GateConfig { Name = "test", Cmd = ["dotnet", "test"] }],
        ExtraTests = extraTests,
        Budget = { MaxUsdPerTask = maxUsd },
    };

    private static WorkUnit SmallUnit(string id = "U1", string[]? files = null, string[]? riskTags = null) => new()
    {
        Id = id,
        Title = "Small unit",
        Spec = "Add a small helper.",
        Files = files ?? ["src/App.cs"],
        Steps = ["Implement helper", "Add unit test"],
        Acceptance = ["Helper works"],
        RiskTags = riskTags ?? [],
    };

    private static WorkUnit LargeUnit(string id = "U2", string[]? riskTags = null) => new()
    {
        Id = id,
        Title = "Large unit",
        Spec = new string('x', 1800),
        Files = ["src/A.cs", "src/B.cs", "src/C.cs", "src/D.cs", "src/E.cs", "src/F.cs"],
        Steps = Enumerable.Range(1, 10).Select(i => $"Step {i}").ToList(),
        Acceptance = ["Works end to end"],
        RiskTags = riskTags ?? [],
    };

    [Fact]
    public void UnitSizer_classifies_S_M_L_and_detects_language()
    {
        var small = UnitSizer.Classify(SmallUnit(files: ["src/Foo.cs", "tests/FooTests.cs"]));
        var medium = UnitSizer.Classify(new WorkUnit
        {
            Id = "U2",
            Title = "Medium",
            Spec = new string('a', 700),
            Files = ["src/a.py", "src/b.py", "tests/test_a.py"],
            Steps = ["1", "2", "3", "4", "5"],
        });
        var large = UnitSizer.Classify(LargeUnit());

        Assert.Equal(UnitSizeBucket.S, small.Bucket);
        Assert.Equal("C#", small.Language);
        Assert.Equal(UnitSizeBucket.M, medium.Bucket);
        Assert.Equal("Python", medium.Language);
        Assert.Equal(UnitSizeBucket.L, large.Bucket);
        Assert.True(large.EstimatedLines > medium.EstimatedLines);
        Assert.True(medium.EstimatedLines > small.EstimatedLines);
    }

    [Fact]
    public void RoughEstimator_computes_ranges_for_all_modes_with_fixed_prices()
    {
        var prices = FixedPrices();
        var policy = DefaultPolicy();
        var unit = SmallUnit(riskTags: ["money"]);
        var sizing = UnitSizer.Classify(unit);

        var solo = RoughEstimator.EstimateUnit(unit, sizing, ExecutionMode.Solo, policy, prices);
        var review = RoughEstimator.EstimateUnit(unit, sizing, ExecutionMode.Review, policy, prices);
        var supervise = RoughEstimator.EstimateUnit(unit, sizing, ExecutionMode.Supervise, policy, prices);

        Assert.False(solo.HasUnpricedModel);
        Assert.True(solo.LowUsd > review.LowUsd); // strong build costs more than cheap build + comment review
        Assert.True(supervise.HighUsd > supervise.LowUsd); // takeover range
        Assert.True(supervise.HighDuration > supervise.LowDuration);

        // Extra tests enabled on risky unit increases supervise cost vs none.
        var supNoExtra = RoughEstimator.EstimateUnit(unit, sizing, ExecutionMode.Supervise, DefaultPolicy(extraTests: "none"), prices);
        Assert.True(supervise.LowUsd > supNoExtra.LowUsd);
    }

    [Fact]
    public void RoughEstimator_flags_unpriced_models_instead_of_claiming_zero()
    {
        var partialPrices = new PriceTable(new Dictionary<string, ModelPrice>
        {
            ["strong"] = new() { Input = 3m, Output = 15m },
        });
        var unit = SmallUnit();
        var sizing = UnitSizer.Classify(unit);

        var review = RoughEstimator.EstimateUnit(unit, sizing, ExecutionMode.Review, DefaultPolicy(), partialPrices);

        Assert.True(review.HasUnpricedModel);
        Assert.Contains("cheap", review.UnpricedModels);
    }

    [Theory]
    [InlineData(0, EstimateMethod.Rough)]
    [InlineData(4, EstimateMethod.Rough)]
    [InlineData(5, EstimateMethod.Blended)]
    [InlineData(19, EstimateMethod.Blended)]
    [InlineData(20, EstimateMethod.History)]
    public void Blender_transitions_at_4_5_19_20_samples(int sampleCount, EstimateMethod expectedMethod)
    {
        var unit = SmallUnit();
        var sizing = UnitSizer.Classify(unit);
        var rough = RoughEstimator.EstimateUnit(unit, sizing, ExecutionMode.Review, DefaultPolicy(), FixedPrices());
        var history = new HistoryUnitStats(
            sampleCount, sampleCount, 0, 0, sampleCount, 0m, 0m,
            0.10m, 0.20m, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20));

        var blended = Blender.Blend(rough, history, ExecutionMode.Review);

        Assert.Equal(expectedMethod, blended.Method);
        Assert.Equal(sampleCount, blended.SampleCount);
        Assert.Equal(RoughEstimator.AlgorithmVersion, blended.AlgorithmVersion);

        if (sampleCount == 5)
        {
            Assert.Equal((0.75m * rough.LowUsd) + (0.25m * 0.10m), blended.LowUsd);
        }
        else if (sampleCount == 19)
        {
            Assert.Equal((0.05m * rough.LowUsd) + (0.95m * 0.10m), blended.LowUsd);
        }
        else if (sampleCount == 20)
        {
            Assert.Equal(0.10m, blended.LowUsd);
            Assert.Equal(0.20m, blended.HighUsd);
        }
    }

    [Fact]
    public void HistoryEstimator_excludes_anomalies_and_failed_runs_from_averages_while_keeping_retry_rate()
    {
        using var tmp = new TempDir();
        using var ledger = new SqliteLedger(Path.Combine(tmp.Path, "ledger.db"));
        var repo = Path.Combine(tmp.Path, "repo");
        var policy = DefaultPolicy();
        var sizing = new UnitSizing(UnitSizeBucket.S, "C#", 70, 2800);

        // 4 normal accepted units + 1 extreme anomaly ($2.50) + 1 failed run (kept for retry rate, excluded from avg).
        decimal[] normalCosts = [0.04m, 0.05m, 0.05m, 0.06m];
        for (var i = 0; i < normalCosts.Length; i++)
        {
            SeedHistoricalUnit(ledger, $"r-ok-{i}", repo, "review", "strong", "cheap", "risky_units", "S", "C#",
                "accepted", RunStatus.Pass, attempts: 1, takeovers: 0, usd: normalCosts[i], durationSec: 20);
        }

        SeedHistoricalUnit(ledger, "r-anom", repo, "review", "strong", "cheap", "risky_units", "S", "C#",
            "accepted", RunStatus.Pass, attempts: 1, takeovers: 0, usd: 2.50m, durationSec: 200);
        SeedHistoricalUnit(ledger, "r-fail", repo, "review", "strong", "cheap", "risky_units", "S", "C#",
            "failed", RunStatus.Fail, attempts: 3, takeovers: 0, usd: 0.80m, durationSec: 120);

        var stats = HistoryEstimator.Evaluate(ExecutionMode.Review, sizing, policy, repo, ledger);

        Assert.Equal(4, stats.ValidSampleCount);
        Assert.Equal(1, stats.ExcludedAnomalyCount);
        Assert.Equal(6, stats.TotalMatchingSamples);
        Assert.True(stats.HighUsd <= 0.06m); // $2.50 anomaly and $0.80 failed run excluded
        Assert.Equal(1m / 6m, stats.RetryRate); // failed run counted in retry/non-accept rate
    }

    [Fact]
    public void HistoryEstimator_prefers_project_history_once_project_has_5_samples()
    {
        using var tmp = new TempDir();
        using var ledger = new SqliteLedger(Path.Combine(tmp.Path, "ledger.db"));
        var projectRepo = Path.Combine(tmp.Path, "proj-a");
        var otherRepo = Path.Combine(tmp.Path, "proj-b");
        var policy = DefaultPolicy();
        var sizing = new UnitSizing(UnitSizeBucket.S, "C#", 70, 2800);

        // Cross-repo has 6 cheap samples ($0.02); project has 3 samples ($0.10) -> pooled (<5 in project).
        for (var i = 0; i < 6; i++)
        {
            SeedHistoricalUnit(ledger, $"other-{i}", otherRepo, "review", "strong", "cheap", "risky_units", "S", "C#",
                "accepted", RunStatus.Pass, 1, 0, 0.02m, 10);
        }

        for (var i = 0; i < 3; i++)
        {
            SeedHistoricalUnit(ledger, $"proj-{i}", projectRepo, "review", "strong", "cheap", "risky_units", "S", "C#",
                "accepted", RunStatus.Pass, 1, 0, 0.10m, 20);
        }

        var pooled = HistoryEstimator.Evaluate(ExecutionMode.Review, sizing, policy, projectRepo, ledger);
        Assert.Equal(3, pooled.ProjectSampleCount);
        Assert.Equal(6, pooled.CrossRepoSampleCount);

        // Add 2 more project samples -> 5 in project -> project-only history used.
        for (var i = 3; i < 5; i++)
        {
            SeedHistoricalUnit(ledger, $"proj-{i}", projectRepo, "review", "strong", "cheap", "risky_units", "S", "C#",
                "accepted", RunStatus.Pass, 1, 0, 0.10m, 20);
        }

        var projectOnly = HistoryEstimator.Evaluate(ExecutionMode.Review, sizing, policy, projectRepo, ledger);
        Assert.Equal(5, projectOnly.ProjectSampleCount);
        Assert.Equal(0, projectOnly.CrossRepoSampleCount);
        Assert.Equal(0.10m, projectOnly.LowUsd);
    }

    [Fact]
    public void RunEstimator_recommends_by_risk_and_caps_supervise_by_budget()
    {
        var singleSmall = new Contract { Task = "tiny", Units = [SmallUnit("U1")] };
        var multiWithOneRisk = new Contract
        {
            Task = "medium",
            Units = [SmallUnit("U1"), SmallUnit("U2"), SmallUnit("U3", riskTags: ["money"])],
        };
        var multiRisky = new Contract
        {
            Task = "risky",
            Units = [SmallUnit("U1", riskTags: ["security"]), LargeUnit("U2", riskTags: ["money"])],
        };

        var eSmall = RunEstimator.Estimate(singleSmall, DefaultPolicy(), FixedPrices(), null, ".");
        var eOneRisk = RunEstimator.Estimate(multiWithOneRisk, DefaultPolicy(), FixedPrices(), null, ".");
        var eMultiRisk = RunEstimator.Estimate(multiRisky, DefaultPolicy(maxUsd: 0.40m), FixedPrices(), null, ".");

        Assert.Equal(ExecutionMode.Solo, eSmall.RecommendedMode);
        Assert.Contains("direct", eSmall.RecommendationReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ExecutionMode.Review, eOneRisk.RecommendedMode);
        Assert.Equal(ExecutionMode.Supervise, eMultiRisk.RecommendedMode);
        Assert.True(eMultiRisk.Modes[ExecutionMode.Supervise].BudgetCapped);
        Assert.True(eMultiRisk.Modes[ExecutionMode.Supervise].HighUsd <= 0.40m);
    }

    [Fact]
    public void HistoryEstimator_groups_by_model_and_effort_separately()
    {
        using var tmp = new TempDir();
        using var ledger = new SqliteLedger(Path.Combine(tmp.Path, "ledger.db"));
        var repo = Path.Combine(tmp.Path, "repo");
        var sizing = new UnitSizing(UnitSizeBucket.S, "C#", 70, 2800);

        for (var i = 0; i < 5; i++)
        {
            SeedHistoricalUnit(ledger, $"med-{i}", repo, "review", "strong", "cheap", "risky_units", "S", "C#",
                "accepted", RunStatus.Pass, 1, 0, 0.12m, 20, architectEffort: "medium", workerEffort: "medium");
            SeedHistoricalUnit(ledger, $"low-{i}", repo, "review", "strong", "cheap", "risky_units", "S", "C#",
                "accepted", RunStatus.Pass, 1, 0, 0.03m, 10, architectEffort: "low", workerEffort: "low");
            SeedHistoricalUnit(ledger, $"def-{i}", repo, "review", "strong", "cheap", "risky_units", "S", "C#",
                "accepted", RunStatus.Pass, 1, 0, 0.25m, 30, architectEffort: null, workerEffort: null);
        }

        var medPolicy = DefaultPolicy();
        medPolicy.Models.ArchitectEffort = "medium";
        medPolicy.Models.WorkerEffort = "medium";
        var medStats = HistoryEstimator.Evaluate(ExecutionMode.Review, sizing, medPolicy, repo, ledger);
        Assert.Equal(5, medStats.ValidSampleCount);
        Assert.Equal(0.12m, medStats.LowUsd);

        var lowPolicy = DefaultPolicy();
        lowPolicy.Models.ArchitectEffort = "low";
        lowPolicy.Models.WorkerEffort = "low";
        var lowStats = HistoryEstimator.Evaluate(ExecutionMode.Review, sizing, lowPolicy, repo, ledger);
        Assert.Equal(5, lowStats.ValidSampleCount);
        Assert.Equal(0.03m, lowStats.LowUsd);

        var defStats = HistoryEstimator.Evaluate(ExecutionMode.Review, sizing, DefaultPolicy(), repo, ledger);
        Assert.Equal(5, defStats.ValidSampleCount);
        Assert.Equal(0.25m, defStats.LowUsd);
    }

    private static void SeedHistoricalUnit(
        SqliteLedger ledger,
        string runId,
        string repo,
        string mode,
        string architectModel,
        string workerModel,
        string extraTests,
        string sizeBucket,
        string language,
        string unitStatus,
        RunStatus runStatus,
        int attempts,
        int takeovers,
        decimal usd,
        int durationSec,
        string? architectEffort = null,
        string? workerEffort = null)
    {
        ledger.StartRun(new RunRecord
        {
            Id = runId,
            Strategy = mode,
            Mode = mode,
            ArchitectModel = architectModel,
            ArchitectEffort = architectEffort,
            WorkerModel = workerModel,
            WorkerEffort = workerEffort,
            ExtraTests = extraTests,
            TaskId = "hist",
            Repo = repo,
            BaseSha = "sha",
            Status = runStatus,
            Started = DateTimeOffset.UtcNow,
        });
        ledger.RecordUnitEstimate(runId, "U1", "Historical unit", new UnitEstimateRecord(sizeBucket, language, 0.05m, 0.10m, "rough", "est-v1"));
        ledger.UpsertUnit(runId, "U1", "Historical unit", unitStatus, attempts, takeovers);
        ledger.RecordLlmCall(new LlmCallRecord
        {
            RunId = runId,
            UnitId = "U1",
            Role = LlmRole.Worker,
            Model = workerModel,
            Usd = usd,
        });
        ledger.RecordAttempt(new AttemptRecord
        {
            RunId = runId,
            UnitId = "U1",
            Number = 1,
            Executor = "fake",
            Duration = TimeSpan.FromSeconds(durationSec),
            Decision = unitStatus == "accepted" ? DecisionKind.Accept : DecisionKind.Fail,
            Reason = unitStatus,
        });
    }
}
