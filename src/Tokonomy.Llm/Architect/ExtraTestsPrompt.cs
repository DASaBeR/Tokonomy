using System.Text;
using Tokonomy.Core.Model;
using Tokonomy.Core.Planning;

namespace Tokonomy.Llm.Architect;

/// <summary>
/// Supervise-mode strong-model prompt that writes additional edge-case tests citing plan requirements.
/// Tests without a valid cited requirement are deterministically dropped and listed (D-10.2).
/// </summary>
public static class ExtraTestsPrompt
{
    public const int MaxDiffChars = 25_000;

    public static readonly string System = """
        You are the principal engineer writing targeted edge-case tests in Delegate + Supervise mode after the worker's
        implementation passed initial gates and review.
        Rules:
        - Target meaningful uncovered edge cases, boundary inputs, concurrency/state invariants, or error paths.
        - Do NOT duplicate existing tests. Existing tests are listed below.
        - Every generated test MUST cite the exact requirement id (e.g. R1 or REQ-1) from the plan/unit that it checks,
          and state the concrete behavior being tested. Any test without a valid requirement citation will be dropped.
        - Write complete, self-contained repository test files at safe repository-relative paths matching the project's
          existing test conventions. Never touch .git/, .tokonomy/, or protected acceptance test directories.

        Respond with ONLY a JSON object:
        {
          "unit": "U1",
          "tests": [
            {
              "name": "TestName",
              "requirement": "R1",
              "behavior": "one sentence describing the edge case checked",
              "path": "tests/SomeTests.cs",
              "content": "<full test file contents>"
            }
          ]
        }
        If existing tests already cover all meaningful edge cases for this unit, return {"unit":"U1","tests":[]}.
        """;

    public static string Build(Contract plan, WorkUnit unit, string diffPatch, IReadOnlyList<string> existingTestFiles)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(unit);
        var sb = new StringBuilder();
        sb.AppendLine("# Overall task").AppendLine(plan.Task.Trim()).AppendLine();
        sb.AppendLine($"# Unit: {unit.Id} - {unit.Title}");
        sb.AppendLine(unit.Objective ?? unit.Spec);

        var reqIds = CollectUnitRequirements(plan, unit);
        sb.AppendLine().AppendLine("# Requirements this unit covers (cite an exact ID for every test)");
        if (reqIds.Count == 0)
        {
            sb.AppendLine("(none listed)");
        }
        else
        {
            foreach (var (id, text) in reqIds)
            {
                sb.AppendLine($"- {id}: {text}");
            }
        }

        sb.AppendLine().AppendLine("# Existing tests in the repository (do not duplicate)");
        if (existingTestFiles.Count == 0 && unit.Tests.Count == 0)
        {
            sb.AppendLine("(none discovered)");
        }
        else
        {
            foreach (var p in existingTestFiles.Take(40))
            {
                sb.AppendLine($"- {p}");
            }

            foreach (var t in unit.Tests)
            {
                sb.AppendLine($"- {t.Path} (unit acceptance test)");
            }
        }

        sb.AppendLine().AppendLine("# Diff of this unit");
        var shown = diffPatch.Length <= MaxDiffChars ? diffPatch.TrimEnd() : diffPatch[..MaxDiffChars] + "\n... (diff truncated)";
        sb.AppendLine(string.IsNullOrWhiteSpace(shown) ? "(empty)" : "```diff\n" + shown + "\n```");
        return sb.ToString();
    }

    public static (IReadOnlyList<GeneratedExtraTest> Accepted, IReadOnlyList<DroppedExtraTest> Dropped) ParseAndValidate(
        string text,
        IReadOnlySet<string> validRequirements,
        IReadOnlyList<string> protectedPaths,
        string? acceptanceDir = null)
    {
        var dto = PlanJson.Deserialize<ExtraTestsDto>(PlanJson.ExtractJson(text ?? ""));
        if (dto?.Tests is null)
        {
            return ([], []);
        }

        var accepted = new List<GeneratedExtraTest>();
        var dropped = new List<DroppedExtraTest>();
        foreach (var t in dto.Tests)
        {
            var name = string.IsNullOrWhiteSpace(t.Name) ? "(unnamed)" : t.Name.Trim();
            var behavior = t.Behavior?.Trim() ?? "";
            var req = string.IsNullOrWhiteSpace(t.Requirement) ? null : t.Requirement.Trim();
            if (req is null || !validRequirements.Contains(req))
            {
                var reason = req is null
                    ? "missing requirement citation (D-10.2)"
                    : $"requirement '{req}' is not declared in the plan";
                dropped.Add(new DroppedExtraTest(name, behavior, req, reason));
                continue;
            }

            var path = PlanPaths.Normalize(t.Path);
            if (path is null)
            {
                dropped.Add(new DroppedExtraTest(name, behavior, req, $"invalid repository path '{t.Path}'"));
                continue;
            }

            if (path.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(".tokonomy/", StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(acceptanceDir) && path.StartsWith(acceptanceDir.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)) ||
                Core.Supervision.Glob.AnyMatch(protectedPaths, path))
            {
                dropped.Add(new DroppedExtraTest(name, behavior, req, $"protected path '{path}' cannot be written by extra tests"));
                continue;
            }

            if (string.IsNullOrWhiteSpace(t.Content))
            {
                dropped.Add(new DroppedExtraTest(name, behavior, req, "empty test content"));
                continue;
            }

            accepted.Add(new GeneratedExtraTest(name, req, behavior, path, t.Content));
        }

        return (accepted, dropped);
    }

    private static List<(string Id, string Text)> CollectUnitRequirements(Contract plan, WorkUnit unit)
    {
        var result = new List<(string Id, string Text)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byId = (plan.Analysis?.Requirements ?? []).ToDictionary(r => r.Id, r => r.Text, StringComparer.OrdinalIgnoreCase);

        foreach (var item in unit.AcceptanceItems)
        {
            if (!string.IsNullOrWhiteSpace(item.Id) && seen.Add(item.Id))
            {
                result.Add((item.Id, item.Text));
            }
        }

        foreach (var id in unit.Requirements)
        {
            if (!string.IsNullOrWhiteSpace(id) && seen.Add(id))
            {
                result.Add((id, byId.GetValueOrDefault(id, "(see plan)")));
            }
        }

        // Also surface all plan requirement IDs if unit didn't list them explicitly.
        if (result.Count == 0)
        {
            foreach (var r in plan.Analysis?.Requirements ?? [])
            {
                if (seen.Add(r.Id))
                {
                    result.Add((r.Id, r.Text));
                }
            }
        }

        return result;
    }

    private sealed class ExtraTestsDto
    {
        public string? Unit { get; set; }
        public List<ExtraTestDto>? Tests { get; set; }
    }

    private sealed class ExtraTestDto
    {
        public string? Name { get; set; }
        public string? Requirement { get; set; }
        public string? Behavior { get; set; }
        public string? Path { get; set; }
        public string? Content { get; set; }
    }
}
