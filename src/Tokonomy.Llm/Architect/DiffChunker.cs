using System.Text;
using Tokonomy.Core.Model;

namespace Tokonomy.Llm.Architect;

/// <summary>Metadata and content of one file section parsed from a unified git diff.</summary>
public sealed record DiffFile(
    string Path,
    string Header,
    IReadOnlyList<string> Hunks,
    string FullText,
    int AddedLines,
    int RemovedLines,
    bool IsBinary)
{
    public int Chars => FullText.Length;
    public int ChangedLines => AddedLines + RemovedLines;
}

/// <summary>One self-contained diff chunk bounded by file or hunk boundaries.</summary>
public sealed record DiffChunk(
    int Index,
    int Total,
    IReadOnlyList<string> Files,
    int Hunks,
    int Chars,
    string Patch);

/// <summary>Result of chunking a unified diff for review.</summary>
public sealed record ChunkPlan(
    IReadOnlyList<DiffChunk> Chunks,
    IReadOnlyList<DiffFile> Files,
    IReadOnlyList<UnreviewedFile> PreExcluded)
{
    /// <summary>Builds accurate per-file coverage from the subset of files actually reviewed.</summary>
    public ReviewCoverage BuildCoverage(IReadOnlySet<string> reviewedPaths, string unreviewedReason)
    {
        var preExcluded = PreExcluded.ToDictionary(u => u.Path, u => u.Reason, StringComparer.Ordinal);
        var reviewed = new List<string>();
        var unreviewed = new List<UnreviewedFile>();
        foreach (var file in Files)
        {
            if (preExcluded.TryGetValue(file.Path, out var preReason))
            {
                unreviewed.Add(new UnreviewedFile(file.Path, preReason));
            }
            else if (reviewedPaths.Contains(file.Path))
            {
                reviewed.Add(file.Path);
            }
            else
            {
                unreviewed.Add(new UnreviewedFile(file.Path, unreviewedReason));
            }
        }

        foreach (var extra in PreExcluded.Where(p => Files.All(f => f.Path != p.Path)))
        {
            unreviewed.Add(extra);
        }

        return new ReviewCoverage(reviewed, unreviewed, Chunks.Count, unreviewed.Count > 0);
    }

    public ReviewCoverage UnreviewedAll(string reason) =>
        new(
            [],
            Files.Select(f => new UnreviewedFile(f.Path, reason))
                .Concat(PreExcluded)
                .DistinctBy(u => u.Path, StringComparer.Ordinal)
                .ToList(),
            Chunks.Count,
            Files.Count > 0 || PreExcluded.Count > 0);
}

/// <summary>Bounded diff output for supervision, accompanied by the complete changed-file list and any omitted paths.</summary>
public sealed record SupervisorDiff(
    string Body,
    IReadOnlyList<DiffFile> Files,
    IReadOnlyList<string> OmittedFiles,
    bool Truncated);

/// <summary>
/// Splits unified git diffs deterministically by file and hunk boundaries so reviews see every changed line
/// without tearing hunks apart or silently truncating files.
/// </summary>
public static class DiffChunker
{
    public static string NormalizeLineEndings(string patch) =>
        (patch ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    public static IReadOnlyList<DiffFile> Inspect(string patch)
    {
        var normalized = NormalizeLineEndings(patch).TrimEnd('\n');
        if (normalized.Length == 0)
        {
            return [];
        }

        var lines = normalized.Split('\n');
        var starts = new List<int>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("diff --git ", StringComparison.Ordinal))
            {
                starts.Add(i);
            }
        }

        if (starts.Count == 0)
        {
            return [];
        }

        var files = new List<DiffFile>(starts.Count);
        for (var s = 0; s < starts.Count; s++)
        {
            var from = starts[s];
            var to = s + 1 < starts.Count ? starts[s + 1] : lines.Length;
            while (to > from && lines[to - 1].Length == 0)
            {
                to--;
            }

            files.Add(ParseSection(lines[from..to]));
        }

        return files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
    }

    public static ChunkPlan Chunk(string patch, int maxChunkChars = 40_000)
    {
        if (maxChunkChars <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunkChars), "maxChunkChars must be positive.");
        }

        var normalized = NormalizeLineEndings(patch).TrimEnd('\n');
        if (normalized.Length == 0)
        {
            return new ChunkPlan([], [], []);
        }

        var files = Inspect(normalized);
        if (files.Count == 0)
        {
            var rawHunks = normalized.Split('\n').Count(l => l.StartsWith("@@ ", StringComparison.Ordinal));
            if (normalized.Length <= maxChunkChars * 2)
            {
                return new ChunkPlan([new DiffChunk(1, 1, [], rawHunks, normalized.Length, normalized)], [], []);
            }

            return new ChunkPlan([], [], [new UnreviewedFile("(raw diff)", $"diff exceeds review chunk limit ({normalized.Length:N0} chars)")]);
        }

        var built = new List<(List<string> Files, int Hunks, StringBuilder Body)>();
        var excluded = new Dictionary<string, string>(StringComparer.Ordinal);
        var currentFiles = new List<string>();
        var currentHunks = 0;
        var currentBody = new StringBuilder();

        void FlushCurrent()
        {
            if (currentBody.Length == 0)
            {
                return;
            }

            built.Add((currentFiles.Distinct(StringComparer.Ordinal).ToList(), currentHunks, currentBody));
            currentFiles = [];
            currentHunks = 0;
            currentBody = new StringBuilder();
        }

        var singleHunkMax = maxChunkChars * 2;
        foreach (var file in files)
        {
            if (file.Chars <= maxChunkChars)
            {
                if (currentBody.Length > 0 && currentBody.Length + 1 + file.Chars > maxChunkChars)
                {
                    FlushCurrent();
                }

                if (currentBody.Length > 0)
                {
                    currentBody.Append('\n');
                }

                currentBody.Append(file.FullText);
                currentFiles.Add(file.Path);
                currentHunks += file.Hunks.Count;
                continue;
            }

            FlushCurrent();
            if (file.Hunks.Count == 0)
            {
                if (file.Chars <= singleHunkMax)
                {
                    built.Add(([file.Path], 0, new StringBuilder(file.FullText)));
                }
                else
                {
                    excluded.TryAdd(file.Path, $"file diff exceeds review chunk limit ({file.Chars:N0} chars)");
                }

                continue;
            }

            var subBody = new StringBuilder(file.Header);
            var subHunks = 0;
            foreach (var hunk in file.Hunks)
            {
                var singleCost = file.Header.Length + 1 + hunk.Length;
                if (singleCost > maxChunkChars)
                {
                    if (subHunks > 0)
                    {
                        built.Add(([file.Path], subHunks, subBody));
                        subBody = new StringBuilder(file.Header);
                        subHunks = 0;
                    }

                    if (singleCost <= singleHunkMax)
                    {
                        built.Add(([file.Path], 1, new StringBuilder(file.Header).Append('\n').Append(hunk)));
                    }
                    else
                    {
                        excluded.TryAdd(file.Path, $"single hunk exceeds review chunk limit ({hunk.Length:N0} chars)");
                    }

                    continue;
                }

                if (subHunks > 0 && subBody.Length + 1 + hunk.Length > maxChunkChars)
                {
                    built.Add(([file.Path], subHunks, subBody));
                    subBody = new StringBuilder(file.Header);
                    subHunks = 0;
                }

                subBody.Append('\n').Append(hunk);
                subHunks++;
            }

            if (subHunks > 0)
            {
                built.Add(([file.Path], subHunks, subBody));
            }
        }

        FlushCurrent();
        var total = built.Count;
        var chunks = built
            .Select((c, i) =>
            {
                var text = c.Body.ToString();
                return new DiffChunk(i + 1, total, c.Files, c.Hunks, text.Length, text);
            })
            .ToList();
        var unreviewed = excluded.Select(kv => new UnreviewedFile(kv.Key, kv.Value)).ToList();
        return new ChunkPlan(chunks, files, unreviewed);
    }

    public static SupervisorDiff FormatForSupervisor(string patch, int maxChars = 30_000)
    {
        if (maxChars <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChars), "maxChars must be positive.");
        }

        var normalized = NormalizeLineEndings(patch).TrimEnd('\n');
        if (normalized.Length == 0)
        {
            return new SupervisorDiff("", [], [], false);
        }

        var files = Inspect(normalized);
        if (files.Count == 0)
        {
            if (normalized.Length <= maxChars)
            {
                return new SupervisorDiff(normalized, [], [], false);
            }

            var cut = SliceLines(normalized, maxChars);
            return new SupervisorDiff(cut, [], ["(raw diff truncated)"], true);
        }

        var body = new StringBuilder();
        var omitted = new List<string>();
        var stopping = false;

        foreach (var file in files)
        {
            if (stopping)
            {
                omitted.Add(file.Path);
                continue;
            }

            var needed = (body.Length > 0 ? 1 : 0) + file.Chars;
            if (body.Length + needed <= maxChars)
            {
                if (body.Length > 0)
                {
                    body.Append('\n');
                }

                body.Append(file.FullText);
                continue;
            }

            if (body.Length == 0)
            {
                AppendPartialFirstFile(body, file, maxChars);
            }

            omitted.Add(file.Path);
            stopping = true;
        }

        return new SupervisorDiff(body.ToString(), files, omitted, omitted.Count > 0);
    }

    private static void AppendPartialFirstFile(StringBuilder body, DiffFile file, int maxChars)
    {
        if (file.Header.Length >= maxChars || file.Hunks.Count == 0)
        {
            body.Append(SliceLines(file.FullText, maxChars));
            return;
        }

        body.Append(file.Header);
        var addedAnyHunk = false;
        foreach (var hunk in file.Hunks)
        {
            if (body.Length + 1 + hunk.Length <= maxChars)
            {
                body.Append('\n').Append(hunk);
                addedAnyHunk = true;
            }
            else
            {
                if (!addedAnyHunk && maxChars - body.Length - 1 > 0)
                {
                    var slice = SliceLines(hunk, maxChars - body.Length - 1);
                    if (slice.Length > 0)
                    {
                        body.Append('\n').Append(slice);
                    }
                }

                break;
            }
        }
    }

    private static string SliceLines(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        var sb = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            var next = (sb.Length > 0 ? 1 : 0) + line.Length;
            if (sb.Length + next > maxChars)
            {
                break;
            }

            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(line);
        }

        return sb.Length > 0 ? sb.ToString() : text[..Math.Min(text.Length, maxChars)];
    }

    private static DiffFile ParseSection(string[] sectionLines)
    {
        var firstHunk = -1;
        for (var i = 0; i < sectionLines.Length; i++)
        {
            if (sectionLines[i].StartsWith("@@ ", StringComparison.Ordinal))
            {
                firstHunk = i;
                break;
            }
        }

        var headerEnd = firstHunk >= 0 ? firstHunk : sectionLines.Length;
        var headerLines = sectionLines[..headerEnd];
        var header = string.Join('\n', headerLines);
        var hunks = new List<string>();
        var added = 0;
        var removed = 0;

        if (firstHunk >= 0)
        {
            var cur = new List<string>();
            for (var i = firstHunk; i < sectionLines.Length; i++)
            {
                var line = sectionLines[i];
                if (line.StartsWith("@@ ", StringComparison.Ordinal) && cur.Count > 0)
                {
                    hunks.Add(string.Join('\n', cur));
                    cur.Clear();
                }

                cur.Add(line);
                if (line.StartsWith('+'))
                {
                    added++;
                }
                else if (line.StartsWith('-'))
                {
                    removed++;
                }
            }

            if (cur.Count > 0)
            {
                hunks.Add(string.Join('\n', cur));
            }
        }

        var isBinary = headerLines.Any(l =>
            l.StartsWith("Binary files ", StringComparison.Ordinal) ||
            l.Equals("GIT binary patch", StringComparison.Ordinal));
        var path = ResolvePath(headerLines);
        return new DiffFile(path, header, hunks, string.Join('\n', sectionLines), added, removed, isBinary);
    }

    private static string ResolvePath(string[] headerLines)
    {
        foreach (var line in headerLines)
        {
            if (line.StartsWith("rename to ", StringComparison.Ordinal))
            {
                return UnquoteGitPath(line["rename to ".Length..]);
            }
        }

        foreach (var line in headerLines)
        {
            if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var raw = UnquoteGitPath(line[4..]);
                if (raw != "/dev/null")
                {
                    return StripPrefix(raw, "b/");
                }
            }
        }

        foreach (var line in headerLines)
        {
            if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                var raw = UnquoteGitPath(line[4..]);
                if (raw != "/dev/null")
                {
                    return StripPrefix(raw, "a/");
                }
            }
        }

        if (headerLines.Length > 0 && headerLines[0].StartsWith("diff --git ", StringComparison.Ordinal))
        {
            return ParseDiffGitPath(headerLines[0]["diff --git ".Length..]);
        }

        return "(unknown)";
    }

    private static string ParseDiffGitPath(string rest)
    {
        rest = rest.Trim();
        if (rest.StartsWith('"'))
        {
            var firstEnd = FindClosingQuote(rest, 1);
            if (firstEnd > 0 && firstEnd + 1 < rest.Length)
            {
                return StripPrefix(UnquoteGitPath(rest[(firstEnd + 1)..].TrimStart()), "b/");
            }
        }

        // Standard "a/path b/path" when paths match: split exactly at midpoint if possible.
        if (rest.Length >= 5 && (rest.Length - 1) % 2 == 0)
        {
            var mid = rest.Length / 2;
            if (rest[mid] == ' ' && rest.StartsWith("a/", StringComparison.Ordinal) && rest[(mid + 1)..].StartsWith("b/", StringComparison.Ordinal))
            {
                var left = rest[2..mid];
                var right = rest[(mid + 3)..];
                if (string.Equals(left, right, StringComparison.Ordinal))
                {
                    return right;
                }
            }
        }

        var idx = rest.LastIndexOf(" b/", StringComparison.Ordinal);
        return idx >= 0 ? rest[(idx + 3)..] : StripPrefix(UnquoteGitPath(rest), "b/");
    }

    private static int FindClosingQuote(string text, int start)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '\\')
            {
                i++;
                continue;
            }

            if (text[i] == '"')
            {
                return i;
            }
        }

        return -1;
    }

    private static string StripPrefix(string path, string prefix) =>
        path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;

    private static string UnquoteGitPath(string raw)
    {
        raw = raw.Trim();
        if (raw.Length < 2 || raw[0] != '"' || raw[^1] != '"')
        {
            return raw;
        }

        var sb = new StringBuilder(raw.Length - 2);
        for (var i = 1; i < raw.Length - 1; i++)
        {
            if (raw[i] == '\\' && i + 1 < raw.Length - 1)
            {
                i++;
                sb.Append(raw[i] switch
                {
                    't' => '\t',
                    'n' => '\n',
                    'r' => '\r',
                    '\\' => '\\',
                    '"' => '"',
                    _ => raw[i],
                });
            }
            else
            {
                sb.Append(raw[i]);
            }
        }

        return sb.ToString();
    }
}
