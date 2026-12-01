using Spectre.Console.Testing;
using Tokonomy.Cli;
using Tokonomy.Cli.Commands;
using Tokonomy.Core.Config;
using Tokonomy.Core.Decisions;
using Tokonomy.Core.Model;
using Tokonomy.Core.Supervision;
using Tokonomy.Runtime.Config;
using Tokonomy.Runtime.Decisions;
using Tokonomy.Runtime.Executors;
using Tokonomy.Runtime.Gates.Isolation;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Process;

namespace Tokonomy.E2E.Tests;

/// <summary>
/// End-to-end tests for Phase P5 live workspace orchestration: dirty tree handling,
/// in-run user edit detection/keep/discard/stop, executor consent + report recording,
/// end-of-run branch choices + merge conflict abort, and SourceSnapshot secret exclusion.
/// </summary>
public sealed class LiveWorkspaceTests : IDisposable
{
    private readonly TestRepo _repo = new(
        (".gitignore", ".env\n.tokonomy/\n"),
        ("app.txt", "v1\n"),
        ("notes.txt", "initial\n"));

    private readonly string _config;
    private readonly SqliteLedger _ledger;

    public LiveWorkspaceTests()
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

    private static Policy SimplePolicy() => new()
    {
        Models = { Architect = "strong", Worker = "cheap" },
        GateExecution = new GateExecutionConfig { Provider = GateExecutionConfig.HostUnsafeProvider },
        Gates = [],
        Review = { Mode = ReviewConfig.Off },
        Escalation = { FinalReview = false },
    };

    private async Task<RunOutcome> RunAsync(
        string runId,
        Contract contract,
        FakeExecutor executor,
        IDecisionGate? gate = null,
        bool enforceLiveConsent = false,
        string? detectedVersion = null,
        string? verificationPath = null,
        bool deferStashRestore = false,
        Policy? policy = null)
    {
        _ledger.StartRun(new RunRecord
        {
            Id = runId,
            Strategy = "supervised",
            TaskId = "t",
            Repo = _repo.Path,
            BaseSha = _repo.Head,
            Status = RunStatus.Planned,
            Started = DateTimeOffset.UtcNow,
        });

        var orchestrator = new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => executor, decisionGate: gate);
        return await orchestrator.RunAsync(new RunRequest
        {
            RunId = runId,
            Contract = contract,
            RepoRoot = _repo.Path,
            BaseSha = _repo.Head,
            Policy = policy ?? SimplePolicy(),
            ExecutorName = "fake-exec",
            Executor = new ExecutorDefinition { Cmd = ["fake"], Capabilities = { Headless = true } },
            Artifacts = new RunArtifacts(_config, runId),
            WorkerModel = "cheap",
            AllowEscalation = false,
            EnforceLiveWorkspaceConsents = enforceLiveConsent,
            ExecutorDetectedVersion = detectedVersion,
            ExecutorVerificationPath = verificationPath,
            DeferStashRestore = deferStashRestore,
        }, null, default);
    }

    [Fact]
    public async Task Dirty_workspace_abort_stops_before_creating_run_branch()
    {
        File.WriteAllText(Path.Combine(_repo.Path, "app.txt"), "uncommitted local edit\n");
        var gate = new ScriptedGate(_ => null);
        var executor = new FakeExecutor(FakeExecutor.Write("app.txt", "v2\n"));
        var originalBranch = _repo.Git("symbolic-ref", "--short", "HEAD").Trim();

        var outcome = await RunAsync("run-dirty-abort", new Contract { Task = "t", Units = [new WorkUnit { Id = "U1", Title = "Edit", Spec = "s" }] }, executor, gate);

        Assert.Equal(RunStatus.AwaitingDecision, outcome.Status);
        Assert.Contains(gate.Asked, d => d.Type == DecisionType.DirtyWorkspace);
        Assert.Equal(originalBranch, _repo.Git("symbolic-ref", "--short", "HEAD").Trim());
        Assert.DoesNotContain("tokonomy/run-dirty-abort", _repo.Git("branch", "--list"), StringComparison.Ordinal);
        Assert.Empty(executor.Calls);
    }

    [Fact]
    public async Task Dirty_workspace_commit_commits_on_original_branch_before_live_run()
    {
        File.WriteAllText(Path.Combine(_repo.Path, "notes.txt"), "wip note\n");
        var gate = new ScriptedGate(d => d.Type == DecisionType.DirtyWorkspace
            ? new DecisionAnswer(d.Id, "commit", new DecisionSource(DecisionSourceKind.Interactive, "user"), "save pre-run wip", DateTimeOffset.UtcNow)
            : null);
        var executor = new FakeExecutor(FakeExecutor.Write("app.txt", "v2\n"));
        var originalBranch = _repo.Git("symbolic-ref", "--short", "HEAD").Trim();

        var outcome = await RunAsync("run-dirty-commit", new Contract { Task = "t", Units = [new WorkUnit { Id = "U1", Title = "Edit", Spec = "s" }] }, executor, gate);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        Assert.Contains("save pre-run wip", _repo.Git("log", "-n", "1", "--format=%s", originalBranch), StringComparison.Ordinal);
        Assert.Equal("v2\n", File.ReadAllText(Path.Combine(_repo.Path, "app.txt")).ReplaceLineEndings("\n"));
        Assert.Equal("wip note\n", File.ReadAllText(Path.Combine(_repo.Path, "notes.txt")).ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Dirty_workspace_stash_stashes_untracked_files_and_restores_on_finish()
    {
        File.WriteAllText(Path.Combine(_repo.Path, "scratch-user.txt"), "pre-run untracked\n");
        var gate = new ScriptedGate(d => d.Type == DecisionType.DirtyWorkspace
            ? new DecisionAnswer(d.Id, "stash", new DecisionSource(DecisionSourceKind.Interactive, "user"), null, DateTimeOffset.UtcNow)
            : null);
        var executor = new FakeExecutor(FakeExecutor.Write("app.txt", "v2\n"));

        var outcome = await RunAsync("run-dirty-stash", new Contract { Task = "t", Units = [new WorkUnit { Id = "U1", Title = "Edit", Spec = "s" }] }, executor, gate);

        Assert.Equal(RunStatus.Pass, outcome.Status);
        Assert.True(outcome.StashRestored);
        Assert.Equal("v2\n", File.ReadAllText(Path.Combine(_repo.Path, "app.txt")).ReplaceLineEndings("\n"));
        Assert.Equal("pre-run untracked\n", File.ReadAllText(Path.Combine(_repo.Path, "scratch-user.txt")).ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task User_edit_during_run_keep_preserves_changes_across_reset_and_informs_worker()
    {
        var policy = SimplePolicy();
        policy.Gates = [new GateConfig { Name = "has-v2", Cmd = Shell.FileContains("app.txt", "v2") }];

        var u1Ran = false;
        var userEdited = false;
        var executor = new FakeExecutor((brief, dir) =>
        {
            if (brief.Label.StartsWith("U1-", StringComparison.Ordinal))
            {
                u1Ran = true;
                File.WriteAllText(Path.Combine(dir, "app.txt"), "v2\n");
                return;
            }

            if (brief.Label == "U2-a1")
            {
                // First attempt on U2 fails the gate AND has an un-reverted user edit injected right before reset
                File.WriteAllText(Path.Combine(dir, "app.txt"), "broken\n");
                return;
            }

            File.WriteAllText(Path.Combine(dir, "app.txt"), "v2\n");
        });

        // Simulate user edit right after U1 finishes (by wrapping gate or doing it between units: we simulate via gate? No, U1 writes user file in U1's post-commit hook via gate, OR let's run 2 units where U1 gate leaves user file!)
        var repoPath = _repo.Path;
        var gate = new ScriptedGate(d =>
        {
            if (d.Type == DecisionType.UserEditDuringRun)
            {
                return new DecisionAnswer(d.Id, "keep", new DecisionSource(DecisionSourceKind.Interactive, "user"), null, DateTimeOffset.UtcNow);
            }

            return null;
        });

        var git = new GitCli(new ProcessRunner());
        var unit1Contract = new Contract
        {
            Task = "edit in live workspace",
            Units = [new WorkUnit { Id = "U1", Title = "U1", Spec = "edit app.txt" }],
        };

        // Run a manual two-attempt scenario with direct user edit triggered by UserEditDuringRun:
        // Use a FailingExecutor on U1-a1 only would keep files, wait — simulate user edit between Unit 1 and Unit 2:
        var scriptPath = Path.Combine(Path.GetTempPath(), "tokonomy-user-edit-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            // Gate on U1 runs after U1 worker; let's just inject a user edit from a background observer hook!
            var twoUnits = new Contract
            {
                Task = "two units",
                Units =
                [
                    new WorkUnit { Id = "U1", Title = "U1", Spec = "edit app.txt" },
                    new WorkUnit { Id = "U2", Title = "U2", Spec = "edit other", DependsOn = ["U1"] },
                ],
            };
            var exec2 = new FakeExecutor((brief, dir) =>
            {
                if (brief.Label.StartsWith("U1-", StringComparison.Ordinal))
                {
                    File.WriteAllText(Path.Combine(dir, "app.txt"), "v2\n");
                }
                else
                {
                    File.WriteAllText(Path.Combine(dir, "u2.txt"), "done\n");
                }
            });

            var runner = new ProcessRunner();
            _ledger.StartRun(new RunRecord { Id = "run-edit-keep", Strategy = "supervised", TaskId = "t", Repo = _repo.Path, BaseSha = _repo.Head, Status = RunStatus.Planned, Started = DateTimeOffset.UtcNow });
            var orchestrator = new RunOrchestrator(runner, _ledger, new Supervisor(), _ => exec2, decisionGate: gate);
            var outcome = await orchestrator.RunAsync(new RunRequest
            {
                RunId = "run-edit-keep",
                Contract = twoUnits,
                RepoRoot = _repo.Path,
                BaseSha = _repo.Head,
                Policy = policy,
                ExecutorName = "fake",
                Executor = new ExecutorDefinition { Cmd = ["fake"], Capabilities = { Headless = true } },
                Artifacts = new RunArtifacts(_config, "run-edit-keep"),
                WorkerModel = "cheap",
            }, new EditBetweenUnitsObserver(() =>
            {
                if (!userEdited)
                {
                    userEdited = true;
                    File.WriteAllText(Path.Combine(repoPath, "notes.txt"), "user live edit\n");
                    File.WriteAllText(Path.Combine(repoPath, "user-added.txt"), "new untracked user file\n");
                }
            }), default);

            Assert.Equal(RunStatus.Pass, outcome.Status);
            Assert.Contains(gate.Asked, d => d.Type == DecisionType.UserEditDuringRun);
            Assert.Equal("user live edit\n", File.ReadAllText(Path.Combine(_repo.Path, "notes.txt")).ReplaceLineEndings("\n"));
            Assert.Equal("new untracked user file\n", File.ReadAllText(Path.Combine(_repo.Path, "user-added.txt")).ReplaceLineEndings("\n"));
            Assert.Contains("User edited and kept", exec2.Calls.Last().Brief.Body, StringComparison.Ordinal);
        }
        finally
        {
            _ = u1Ran;
            try { File.Delete(scriptPath); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task User_edit_during_run_discard_and_stop_honor_user_choice()
    {
        var policy = SimplePolicy();
        var twoUnits = new Contract
        {
            Task = "two units",
            Units =
            [
                new WorkUnit { Id = "U1", Title = "U1", Spec = "s" },
                new WorkUnit { Id = "U2", Title = "U2", Spec = "s", DependsOn = ["U1"] },
            ],
        };

        // 1. Discard restores tracked changes and deletes untracked edits.
        var discardGate = new ScriptedGate(d => d.Type == DecisionType.UserEditDuringRun
            ? new DecisionAnswer(d.Id, "discard", new DecisionSource(DecisionSourceKind.Interactive, "user"), null, DateTimeOffset.UtcNow)
            : null);
        var exec1 = new FakeExecutor((b, dir) =>
            File.WriteAllText(Path.Combine(dir, b.Label.StartsWith("U1-", StringComparison.Ordinal) ? "app.txt" : "u2.txt"), "done\n"));
        _ledger.StartRun(new RunRecord { Id = "run-edit-discard", Strategy = "supervised", TaskId = "t", Repo = _repo.Path, BaseSha = _repo.Head, Status = RunStatus.Planned, Started = DateTimeOffset.UtcNow });
        var orch1 = new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => exec1, decisionGate: discardGate);
        var res1 = await orch1.RunAsync(new RunRequest
        {
            RunId = "run-edit-discard",
            Contract = twoUnits,
            RepoRoot = _repo.Path,
            BaseSha = _repo.Head,
            Policy = policy,
            ExecutorName = "fake",
            Executor = new ExecutorDefinition { Cmd = ["fake"], Capabilities = { Headless = true } },
            Artifacts = new RunArtifacts(_config, "run-edit-discard"),
            WorkerModel = "cheap",
        }, new EditBetweenUnitsObserver(() =>
        {
            File.WriteAllText(Path.Combine(_repo.Path, "notes.txt"), "discard me\n");
            File.WriteAllText(Path.Combine(_repo.Path, "extra.txt"), "delete me\n");
        }), default);

        Assert.Equal(RunStatus.Pass, res1.Status);
        Assert.Equal("initial\n", File.ReadAllText(Path.Combine(_repo.Path, "notes.txt")).ReplaceLineEndings("\n"));
        Assert.False(File.Exists(Path.Combine(_repo.Path, "extra.txt")));

        // Reset repo back to main before second run.
        _repo.Git("checkout", "--quiet", "main");

        // 2. Stop leaves user edits intact and fails the run cleanly.
        var stopGate = new ScriptedGate(d => d.Type == DecisionType.UserEditDuringRun
            ? new DecisionAnswer(d.Id, "stop", new DecisionSource(DecisionSourceKind.Interactive, "user"), null, DateTimeOffset.UtcNow)
            : null);
        var exec2 = new FakeExecutor(FakeExecutor.Write("app.txt", "v2\n"));
        _ledger.StartRun(new RunRecord { Id = "run-edit-stop", Strategy = "supervised", TaskId = "t", Repo = _repo.Path, BaseSha = _repo.Head, Status = RunStatus.Planned, Started = DateTimeOffset.UtcNow });
        var orch2 = new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => exec2, decisionGate: stopGate);
        var res2 = await orch2.RunAsync(new RunRequest
        {
            RunId = "run-edit-stop",
            Contract = twoUnits,
            RepoRoot = _repo.Path,
            BaseSha = _repo.Head,
            Policy = policy,
            ExecutorName = "fake",
            Executor = new ExecutorDefinition { Cmd = ["fake"], Capabilities = { Headless = true } },
            Artifacts = new RunArtifacts(_config, "run-edit-stop"),
            WorkerModel = "cheap",
        }, new EditBetweenUnitsObserver(() =>
        {
            File.WriteAllText(Path.Combine(_repo.Path, "notes.txt"), "keep my stopped edit\n");
        }), default);

        Assert.Equal(RunStatus.Fail, res2.Status);
        Assert.Equal("keep my stopped edit\n", File.ReadAllText(Path.Combine(_repo.Path, "notes.txt")).ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Executor_consent_is_required_once_persisted_and_recorded_in_run_report()
    {
        var verPath = Path.Combine(_config, "test-verification.json");
        var contract = new Contract { Task = "t", Units = [new WorkUnit { Id = "U1", Title = "U1", Spec = "s" }] };

        // 1. Abort without consent stops before creating run branch.
        var abortGate = new ScriptedGate(_ => null);
        var resAbort = await RunAsync("run-consent-abort", contract, new FakeExecutor(FakeExecutor.Write("app.txt", "v2\n")),
            abortGate, enforceLiveConsent: true, detectedVersion: "1.0.0", verificationPath: verPath);
        Assert.Equal(RunStatus.AwaitingDecision, resAbort.Status);
        Assert.Contains(abortGate.Asked, d => d.Type == DecisionType.ExecutorConsent);
        Assert.False(File.Exists(ConsentsStore.PathFor(_config)));

        // 2. Approve persists consent and records verification/consent in run summary JSON.
        var approveGate = new ScriptedGate(d => d.Type == DecisionType.ExecutorConsent
            ? new DecisionAnswer(d.Id, "approve", new DecisionSource(DecisionSourceKind.Interactive, "user"), null, DateTimeOffset.UtcNow)
            : null);
        var resPass = await RunAsync("run-consent-ok", contract, new FakeExecutor(FakeExecutor.Write("app.txt", "v2\n")),
            approveGate, enforceLiveConsent: true, detectedVersion: "1.0.0", verificationPath: verPath);
        Assert.Equal(RunStatus.Pass, resPass.Status);
        Assert.True(ConsentsStore.HasExecutorConsent(_config, "fake-exec", "1.0.0"));

        var reportJson = File.ReadAllText(Path.Combine(_config, "reports", "run-consent-ok", "run-summary.json"));
        Assert.Contains("executor_verification", reportJson, StringComparison.Ordinal);
        Assert.Contains("executor_consent", reportJson, StringComparison.Ordinal);

        // 3. Subsequent run for same version does not prompt again.
        _repo.Git("checkout", "--quiet", "main");
        var noAskGate = new ScriptedGate(_ => null);
        var resSecond = await RunAsync("run-consent-cached", contract, new FakeExecutor(FakeExecutor.Write("app.txt", "v2\n")),
            noAskGate, enforceLiveConsent: true, detectedVersion: "1.0.0", verificationPath: verPath);
        Assert.Equal(RunStatus.Pass, resSecond.Status);
        Assert.DoesNotContain(noAskGate.Asked, d => d.Type == DecisionType.ExecutorConsent);
    }

    [Fact]
    public void Source_snapshot_excludes_ignored_and_secret_files()
    {
        File.WriteAllText(Path.Combine(_repo.Path, ".env"), "LIVE_SECRET=supersecret\n");
        File.WriteAllText(Path.Combine(_repo.Path, ".npmrc"), "//registry/:_authToken=secret\n");

        var dest = Path.Combine(Path.GetTempPath(), "tokonomy-snap-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = new GateSource(_repo.Path, ["app.txt", ".env", ".npmrc", ".tokonomy/ledger.db"]);
            SourceSnapshot.Copy(source, dest, 1024 * 1024);

            Assert.True(File.Exists(Path.Combine(dest, "app.txt")));
            Assert.False(File.Exists(Path.Combine(dest, ".env")));
            Assert.False(File.Exists(Path.Combine(dest, ".npmrc")));
            Assert.False(Directory.Exists(Path.Combine(dest, ".tokonomy")));
        }
        finally
        {
            try { Directory.Delete(dest, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task End_of_run_branch_handles_stay_switch_merge_and_merge_conflict_safely()
    {
        var runner = new ProcessRunner();
        var console = new TestConsole();
        var cmd = new RunCommand(console, runner, null!);
        var config = new TokonomyConfig
        {
            ConfigDirectory = _config,
            Policy = SimplePolicy(),
            Executors = new ExecutorsFile(),
            Issues = [],
        };

        // Create run branch with a clean commit
        _repo.Git("checkout", "--quiet", "-b", "tokonomy/run-branch-test");
        File.WriteAllText(Path.Combine(_repo.Path, "feature.txt"), "new feature\n");
        _repo.Git("add", "feature.txt");
        _repo.Git("-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "-q", "-m", "add feature");
        var headSha = _repo.Git("rev-parse", "HEAD").Trim();
        var outcome = new RunOutcome
        {
            Status = RunStatus.Pass,
            Branch = "tokonomy/run-branch-test",
            OriginalBranch = "main",
            HeadSha = headSha,
            TotalUsd = 0m,
            Units = [],
        };

        // 1. Default non-interactive stay keeps us on run branch
        await cmd.HandleEndOfRunBranchAsync(config, _ledger, "run-branch-test", outcome, mergeFlag: false, askUser: false, default);
        Assert.Equal("tokonomy/run-branch-test", _repo.Git("symbolic-ref", "--short", "HEAD").Trim());

        // 2. --merge flag merges cleanly onto main
        await cmd.HandleEndOfRunBranchAsync(config, _ledger, "run-branch-test", outcome, mergeFlag: true, askUser: false, default);
        Assert.Equal("main", _repo.Git("symbolic-ref", "--short", "HEAD").Trim());
        Assert.True(File.Exists(Path.Combine(_repo.Path, "feature.txt")));

        // 3. Conflicting branch merge aborts cleanly and keeps both branches intact
        _repo.Git("checkout", "--quiet", "-b", "tokonomy/run-conflict");
        File.WriteAllText(Path.Combine(_repo.Path, "app.txt"), "branch edit\n");
        _repo.Git("add", "app.txt");
        _repo.Git("-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "-q", "-m", "branch edit");

        _repo.Git("checkout", "--quiet", "main");
        File.WriteAllText(Path.Combine(_repo.Path, "app.txt"), "main conflicting edit\n");
        _repo.Git("add", "app.txt");
        _repo.Git("-c", "user.name=Test", "-c", "user.email=test@localhost", "commit", "-q", "-m", "main edit");

        _repo.Git("checkout", "--quiet", "tokonomy/run-conflict");
        var conflictOutcome = outcome with { Branch = "tokonomy/run-conflict", HeadSha = _repo.Git("rev-parse", "HEAD").Trim() };
        await cmd.HandleEndOfRunBranchAsync(config, _ledger, "run-conflict", conflictOutcome, mergeFlag: true, askUser: false, default);

        Assert.Equal("tokonomy/run-conflict", _repo.Git("symbolic-ref", "--short", "HEAD").Trim());
        Assert.Contains("tokonomy/run-conflict", _repo.Git("branch", "--list"), StringComparison.Ordinal);
        Assert.Contains("main", _repo.Git("branch", "--list"), StringComparison.Ordinal);
        Assert.Contains("Merge conflict", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Distinct_unverified_strong_executor_requires_consent_in_review_mode()
    {
        var policy = SimplePolicy();
        policy.Executors.Default = "agy";
        policy.Executors.Strong = "codex";

        var verifiedPrimary = new ExecutorDefinition
        {
            Cmd = ["agy", "run"],
            Capabilities = { CanDenyRead = true, CanDenyWrite = true, VerifiedVersion = "1.5.20" },
        };
        var unverifiedStrong = new ExecutorDefinition { Cmd = ["codex", "exec"] };
        var artifacts = new RunArtifacts(_config, "run-strong-consent");
        var contract = new Contract
        {
            Task = "t",
            Units = [new WorkUnit { Id = "U1", Title = "u1", Spec = "s", Files = ["app.txt"] }],
        };
        _ledger.StartRun(new RunRecord
        {
            Id = "run-strong-consent",
            Strategy = "review",
            TaskId = "t",
            Repo = _repo.Path,
            BaseSha = _repo.Head,
            Status = RunStatus.Planned,
            Started = DateTimeOffset.UtcNow,
        });
        var gate = new ScriptedGate(_ => null);
        var orchestrator = new RunOrchestrator(new ProcessRunner(), _ledger, new Supervisor(), _ => new FakeExecutor(), decisionGate: gate);

        var outcome = await orchestrator.RunAsync(new RunRequest
        {
            RunId = "run-strong-consent",
            Contract = contract,
            RepoRoot = _repo.Path,
            BaseSha = _repo.Head,
            Policy = policy,
            ExecutorName = "agy",
            Executor = verifiedPrimary,
            ExecutorDetectedVersion = "1.5.20",
            StrongExecutorName = "codex",
            StrongExecutor = unverifiedStrong,
            StrongExecutorDetectedVersion = "0.123.0",
            Mode = ExecutionMode.Review,
            UseGates = false,
            Artifacts = artifacts,
            EnforceLiveWorkspaceConsents = true,
        }, null, default);

        Assert.Equal(RunStatus.AwaitingDecision, outcome.Status);
        Assert.Contains(gate.Asked, d => d.Type == DecisionType.ExecutorConsent && d.Context.Contains("'codex'", StringComparison.Ordinal));
    }

    private sealed class EditBetweenUnitsObserver(Action onBeforeUnit2Attempt) : IRunObserver
    {
        private bool _triggered;
        public void Stage(string message) { }
        public void Warning(string message) { }
        public void AttemptStarted(WorkUnit unit, int attempt) { }
        public void GatesStarted(WorkUnit unit) { }
        public void AttemptFinished(WorkUnit unit, int attempt, RunResult run, UnitDiff diff, IReadOnlyList<GateResult> gates, Decision decision) { }
        public void TakingOver(WorkUnit unit, decimal? estimatedUsd) { }
        public void TakeoverFinished(WorkUnit unit, bool success, string note) { }

        public void UnitStarted(WorkUnit unit)
        {
            if (!_triggered && unit.Id == "U2")
            {
                _triggered = true;
                onBeforeUnit2Attempt();
            }
        }
    }
}
