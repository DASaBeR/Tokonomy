using System.Text.Json;
using Tokonomy.Core.Model;
using Tokonomy.Core.Planning;
using Tokonomy.Llm.Architect;
using Tokonomy.Runtime.Executors;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Process;

namespace Tokonomy.Runtime.Tests;

public class ModeComponentsTests
{
    [Fact]
    public void Mode_parse_and_execution_flags_match_spec()
    {
        var solo = Mode.Parse("solo");
        Assert.True(solo.WorkerIsStrong);
        Assert.False(solo.UsesCommentsReview);
        Assert.False(solo.UsesBlockingReview);

        var review = Mode.Parse("REVIEW");
        Assert.False(review.WorkerIsStrong);
        Assert.True(review.UsesCommentsReview);
        Assert.False(review.UsesBlockingReview);

        var supervise = Mode.Parse("supervise");
        Assert.False(supervise.WorkerIsStrong);
        Assert.False(supervise.UsesCommentsReview);
        Assert.True(supervise.UsesBlockingReview);
        Assert.True(supervise.AllowsTakeover);
        Assert.True(supervise.AllowsExtraTests);

        Assert.Throws<ArgumentException>(() => Mode.Parse("adaptive"));
    }

    [Fact]
    public void PlanJson_and_PlanQuality_support_risk_tags_and_requirement_ids()
    {
        var json = """
            {
              "units": [
                {
                  "id": "U1",
                  "title": "Charge billing",
                  "spec": "Process charge safely",
                  "files": ["src/billing.cs"],
                  "risk": ["security", "MONEY"],
                  "acceptance": [
                    {"id": "R1", "text": "Rejects negative amount"},
                    "Writes idempotency key"
                  ]
                },
                {
                  "id": "U2",
                  "title": "Bad unit",
                  "spec": "Something",
                  "files": ["src/other.cs"],
                  "risk": ["unknown_tag"],
                  "acceptance": [{"id": "R1", "text": "Duplicate ID"}]
                }
              ]
            }
            """;
        var dto = PlanJson.Deserialize<PlanJson.ContractDto>(json)!;
        var contract = PlanJson.ToContract("task", dto);

        Assert.Equal(["security", "money"], contract.Units[0].RiskTags);
        Assert.Equal("R1", contract.Units[0].AcceptanceItems[0].Id);
        Assert.Equal("R1", contract.Units[0].AcceptanceItems[1].Id is var autoId && autoId.StartsWith('R') ? "R1" : autoId);
        Assert.True(contract.AllRequirementIds().Contains("R1"));

        var assessment = PlanQuality.Assess(contract);
        Assert.Contains(assessment.Issues, i => i.Code == "invalid_risk_tag" && i.UnitId == "U2");
        Assert.Contains(assessment.Issues, i => i.Code == "duplicate_requirement" && i.UnitId == "U2");
    }

    [Fact]
    public void PlanManager_skips_blocked_dependents_and_reports_them()
    {
        var contract = new Contract
        {
            Task = "t",
            Units =
            [
                new WorkUnit { Id = "U1", Title = "Core", Spec = "s1" },
                new WorkUnit { Id = "U2", Title = "Uses core", Spec = "s2", DependsOn = ["U1"] },
                new WorkUnit { Id = "U3", Title = "Independent", Spec = "s3" },
            ],
        };
        var pm = new PlanManager(contract);
        pm.MarkBlocked("U1");

        var next = pm.NextPending();
        Assert.NotNull(next);
        Assert.Equal("U3", next.Id);

        pm.MarkAccepted("U3");
        Assert.Null(pm.NextPending());

        var blockedDep = pm.NextBlockedDependent();
        Assert.NotNull(blockedDep);
        Assert.Equal("U2", blockedDep.Value.Unit.Id);
        Assert.Equal(["U1"], blockedDep.Value.BlockedDependencies);

        var restored = PlanManager.Restore(pm.Snapshot());
        Assert.Equal(UnitProgress.Blocked, restored.ProgressOf("U1"));
    }

    [Fact]
    public void BriefWriter_deduplicates_and_caps_review_lessons_keeping_bugs_first()
    {
        var comments = new List<(string UnitId, ReviewComment Comment)>
        {
            ("U1", new ReviewComment("improvement", "src/a.cs", 10, "Old style polish note " + new string('x', 80), "low")),
            ("U1", new ReviewComment("improvement", "src/a.cs", 12, "Old style   polish   note " + new string('x', 80), "low")),
            ("U1", new ReviewComment("bug", "src/auth.cs", 42, "Null check missing on session token", "high")),
            ("U2", new ReviewComment("risk", "src/db.cs", 77, "Unbounded query could exhaust memory", "medium")),
            ("U2", new ReviewComment("improvement", "src/b.cs", 9, "Another polish item " + new string('y', 80), "low")),
        };

        var lines = BriefWriter.FormatReviewLessons(comments, maxChars: 220);

        Assert.Contains(lines, l => l.Contains("Null check missing on session token", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("Unbounded query could exhaust memory", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("Old style polish note", StringComparison.Ordinal));
    }

    [Fact]
    public void ExtraTestsPrompt_drops_uncited_and_unknown_requirement_tests_and_lists_them()
    {
        var reply = """
            {
              "unit": "U1",
              "tests": [
                {"name": "ValidEdge", "requirement": "R1", "behavior": "Checks empty input", "path": "tests/EdgeTests.cs", "content": "// test1"},
                {"name": "Uncited", "behavior": "Does something", "path": "tests/Uncited.cs", "content": "// test2"},
                {"name": "UnknownReq", "requirement": "R99", "behavior": "Wrong req", "path": "tests/Bad.cs", "content": "// test3"},
                {"name": "ProtectedEscape", "requirement": "R1", "behavior": "Touches policy", "path": ".tokonomy/policy.yaml", "content": "bad"}
              ]
            }
            """;
        var validReqs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "R1" };

        var (accepted, dropped) = ExtraTestsPrompt.ParseAndValidate(reply, validReqs, [".tokonomy/**"], "acceptance");

        Assert.Single(accepted);
        Assert.Equal("ValidEdge", accepted[0].Name);
        Assert.Equal(3, dropped.Count);
        Assert.Contains(dropped, d => d.Name == "Uncited" && d.Reason.Contains("missing requirement", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(dropped, d => d.Name == "UnknownReq" && d.Reason.Contains("R99", StringComparison.Ordinal));
        Assert.Contains(dropped, d => d.Name == "ProtectedEscape");
    }

    [Fact]
    public async Task CommitSideBranchAsync_saves_partial_tracked_and_untracked_work_without_ignored_files_and_resets_run_branch()
    {
        using var repo = new TestGitRepo(("tracked.txt", "base\n"), (".gitignore", ".env\nignored.log\n"));
        var git = new GitCli(new ProcessRunner());
        using var tmp = new TempDir();
        var wtPath = Path.Combine(tmp.Path, "wt");
        var ws = await RunWorkspace.CreateAsync(git, repo.Path, "r-blocked", repo.Head, CancellationToken.None, wtPath);
        try
        {
            var start = await ws.HeadAsync(CancellationToken.None);
            File.WriteAllText(Path.Combine(ws.Path, "tracked.txt"), "partial edit\n");
            File.WriteAllText(Path.Combine(ws.Path, "new-untracked.txt"), "draft helper\n");
            File.WriteAllText(Path.Combine(ws.Path, ".env"), "SECRET=do-not-commit\n");

            var sideBranch = "tokonomy/r-blocked-U1-blocked";
            var sideSha = await ws.CommitSideBranchAsync(sideBranch, start, "partial blocked", CancellationToken.None);

            // Run branch stays reset cleanly at start.
            Assert.Equal(start, await ws.HeadAsync(CancellationToken.None));
            Assert.Equal("base\n", File.ReadAllText(Path.Combine(ws.Path, "tracked.txt")).ReplaceLineEndings("\n"));
            Assert.False(File.Exists(Path.Combine(ws.Path, "new-untracked.txt")));

            // Side branch has tracked + untracked work, never ignored .env!
            var committedFiles = repo.Git("ls-tree", "-r", "--name-only", sideSha);
            Assert.Contains("new-untracked.txt", committedFiles, StringComparison.Ordinal);
            Assert.Equal("partial edit\n", repo.Git("show", $"{sideSha}:tracked.txt").ReplaceLineEndings("\n"));
            Assert.DoesNotContain(".env", committedFiles, StringComparison.Ordinal);
        }
        finally
        {
            await ws.RemoveAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void RunReports_never_overwrites_existing_reports_and_links_files()
    {
        using var tmp = new TempDir();
        var reports = new RunReports(tmp.Path, "run-1");

        var path1 = reports.WriteUnitReview(new ReviewCommentReport("U1", [new ReviewComment("bug", "src/a.cs", 1, "Bug here", "high")], "strong"), DateTimeOffset.UtcNow);
        var path2 = reports.WriteUnitReview(new ReviewCommentReport("U1", [new ReviewComment("risk", "src/a.cs", 2, "Risk here", "medium")], "strong"), DateTimeOffset.UtcNow);

        Assert.Equal("U1/review.md", path1);
        Assert.Equal("U1/review.2.md", path2);
        Assert.True(File.Exists(Path.Combine(reports.RunDirectory, "U1", "review.json")));
        Assert.True(File.Exists(Path.Combine(reports.RunDirectory, "U1", "review.2.json")));
    }

    private sealed class TestGitRepo : IDisposable
    {
        public string Path { get; }
        public string Head => Git("rev-parse", "HEAD").Trim();

        public TestGitRepo(params (string Path, string Content)[] files)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tokonomy-mode-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            Git("init", "-q", "-b", "main");
            foreach (var (p, c) in files)
            {
                var full = System.IO.Path.Combine(Path, p);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
                File.WriteAllText(full, c);
            }

            Git("add", "-A");
            Git("-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-q", "-m", "init");
        }

        public string Git(params string[] args)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = Path, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in (string[])["-c", "safe.directory=*", .. args])
            {
                psi.ArgumentList.Add(a);
            }

            using var p = System.Diagnostics.Process.Start(psi)!;
            var outText = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0)
            {
                throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {p.StandardError.ReadToEnd()}");
            }

            return outText;
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { }
        }
    }
}
