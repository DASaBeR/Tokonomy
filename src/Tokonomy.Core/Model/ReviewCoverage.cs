namespace Tokonomy.Core.Model;

/// <summary>One changed file that a review did not cover (chunk ceiling, oversized hunk, or interrupted review).</summary>
public sealed record UnreviewedFile(string Path, string Reason);

/// <summary>Explicit file coverage reported alongside unit, final, and benchmark reviews.</summary>
public sealed record ReviewCoverage(
    IReadOnlyList<string> ReviewedFiles,
    IReadOnlyList<UnreviewedFile> UnreviewedFiles,
    int Chunks,
    bool Truncated)
{
    public static readonly ReviewCoverage Empty = new([], [], 0, false);
}
