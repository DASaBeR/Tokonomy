using Tokonomy.Core.Model;
using Tokonomy.Core.Supervision;
using Tokonomy.Llm.Architect;

namespace Tokonomy.Runtime.Tests;

public class DiffChunkerTests
{
    private static string FileDiff(string path, params string[] hunks) =>
        $"diff --git a/{path} b/{path}\nindex 1111111..2222222 100644\n--- a/{path}\n+++ b/{path}\n{string.Join('\n', hunks)}";

    private static string Hunk(int startLine, int addedLines, string label)
    {
        var lines = Enumerable.Range(0, addedLines).Select(i => $"+// {label} line {i} padding-text-for-chunk-sizing");
        return $"@@ -1,1 +{startLine},{addedLines} @@\n {label} anchor\n{string.Join('\n', lines)}";
    }

    [Fact]
    public void Packs_whole_files_in_deterministic_path_order_without_splitting_hunks()
    {
        var patch = string.Join('\n',
            FileDiff("z.cs", Hunk(1, 5, "z")),
            FileDiff("a.cs", Hunk(1, 5, "a")),
            FileDiff("m.cs", Hunk(1, 5, "m")));

        var plan = DiffChunker.Chunk(patch, maxChunkChars: 900);

        Assert.Empty(plan.PreExcluded);
        Assert.Equal(["a.cs", "m.cs", "z.cs"], plan.Files.Select(f => f.Path).ToList());
        Assert.True(plan.Chunks.Count >= 2);
        // Every changed file appears in exactly one chunk when individual files fit maxChunkChars.
        var flattened = plan.Chunks.SelectMany(c => c.Files).ToList();
        Assert.Equal(["a.cs", "m.cs", "z.cs"], flattened);
        Assert.All(plan.Chunks, c => Assert.DoesNotContain("... (diff truncated)", c.Patch, StringComparison.Ordinal));
    }

    [Fact]
    public void Large_single_file_splits_at_hunk_boundaries_and_repeats_header()
    {
        var h1 = Hunk(1, 15, "first-hunk");
        var h2 = Hunk(100, 15, "second-hunk");
        var h3 = Hunk(200, 15, "third-hunk");
        var patch = FileDiff("big.cs", h1, h2, h3);

        var plan = DiffChunker.Chunk(patch, maxChunkChars: h1.Length + 200);

        Assert.Equal(3, plan.Chunks.Count);
        Assert.Empty(plan.PreExcluded);
        Assert.All(plan.Chunks, c =>
        {
            Assert.Equal(["big.cs"], c.Files);
            Assert.Equal(1, c.Hunks);
            Assert.Contains("diff --git a/big.cs b/big.cs", c.Patch, StringComparison.Ordinal);
        });
        Assert.Contains("first-hunk", plan.Chunks[0].Patch, StringComparison.Ordinal);
        Assert.Contains("second-hunk", plan.Chunks[1].Patch, StringComparison.Ordinal);
        Assert.Contains("third-hunk", plan.Chunks[2].Patch, StringComparison.Ordinal);
    }

    [Fact]
    public void Handles_binary_files_renames_with_spaces_and_crlf()
    {
        var crlfPatch = string.Join("\r\n",
            "diff --git a/logo.png b/logo.png",
            "new file mode 100644",
            "Binary files /dev/null and b/logo.png differ",
            "diff --git \"a/old name.txt\" \"b/new dir/new name.txt\"",
            "similarity index 100%",
            "rename from \"old name.txt\"",
            "rename to \"new dir/new name.txt\"",
            "diff --git a/code.py b/code.py",
            "--- a/code.py",
            "+++ b/code.py",
            "@@ -1 +1,2 @@",
            " x = 1",
            "+y = 2");

        var plan = DiffChunker.Chunk(crlfPatch, maxChunkChars: 10_000);

        var only = Assert.Single(plan.Chunks);
        Assert.DoesNotContain('\r', only.Patch);
        Assert.Equal(["code.py", "logo.png", "new dir/new name.txt"], only.Files);
        Assert.True(plan.Files.Single(f => f.Path == "logo.png").IsBinary);
    }

    [Fact]
    public void Single_hunk_beyond_double_ceiling_is_marked_pre_excluded()
    {
        var hugeHunk = Hunk(1, 200, "huge");
        var patch = FileDiff("huge.cs", hugeHunk) + "\n" + FileDiff("small.cs", Hunk(1, 2, "ok"));

        var plan = DiffChunker.Chunk(patch, maxChunkChars: 800);

        var chunk = Assert.Single(plan.Chunks);
        Assert.Equal(["small.cs"], chunk.Files);
        var excluded = Assert.Single(plan.PreExcluded);
        Assert.Equal("huge.cs", excluded.Path);

        var cov = plan.BuildCoverage(new HashSet<string>(["small.cs"], StringComparer.Ordinal), "other");
        Assert.Equal(["small.cs"], cov.ReviewedFiles);
        Assert.Equal(["huge.cs"], cov.UnreviewedFiles.Select(u => u.Path).ToList());
        Assert.True(cov.Truncated);
    }

    [Fact]
    public void Supervisor_prompt_shows_all_changed_files_and_lists_omitted_files_when_bounded()
    {
        var files = Enumerable.Range(1, 6).Select(i => FileDiff($"src/F{i}.cs", Hunk(1, 140, $"file{i}"))).ToList();
        var patch = string.Join('\n', files);
        var contract = new Contract { Task = "Big refactor", Units = [new WorkUnit { Id = "U1", Title = "Refactor", Spec = "s" }] };

        var prompt = SupervisorPrompt.Build(new SupervisionInput
        {
            Plan = contract,
            Revision = 1,
            Unit = contract.Units[0],
            Request = new SupervisionRequest(SupervisionTrigger.RepeatedFailure, "failed", [InterventionLevel.InstructionCorrection]),
            Attempts = 1,
            Diff = patch,
        });

        for (var i = 1; i <= 6; i++)
        {
            Assert.Contains($"src/F{i}.cs: +140 -0", prompt, StringComparison.Ordinal);
        }

        Assert.Contains("Files omitted or incomplete in diff body above", prompt, StringComparison.Ordinal);
        Assert.Contains("- src/F6.cs", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("(truncated)", prompt, StringComparison.Ordinal);
    }
}
