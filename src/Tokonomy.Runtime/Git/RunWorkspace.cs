using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Tokonomy.Runtime.Git;

public sealed record UnitDiff(IReadOnlyList<string> ChangedPaths, int AddedLines, int DeletedLines, string Patch, DependencyDetector.Change Dependencies)
{
    public int TotalLines => AddedLines + DeletedLines;

    public bool AddedDependency => Dependencies.Any;
}

public sealed record DirtyEntry(string Status, string Path);

public sealed record DirtyStatus(bool IsDirty, IReadOnlyList<DirtyEntry> Entries)
{
    public string Summary => Entries.Count == 0
        ? "clean"
        : string.Join(", ", Entries.Take(10).Select(e => $"{e.Status}: {e.Path}"))
          + (Entries.Count > 10 ? $" (+{Entries.Count - 10} more)" : "");
}

public sealed class WorkspaceLockedException(string message) : IOException(message);

/// <summary>
/// In-place live workspace operating directly on <c>RepoRoot</c> on branch <c>tokonomy/&lt;run-id&gt;</c>
/// (one commit per accepted unit).
/// <para>
/// Every git command passes <c>--git-dir</c> and <c>--work-tree</c> explicitly, using the git dir recorded at start.
/// Attempts remain uncommitted; <see cref="ResetAsync"/> restores tracked files and removes only untracked
/// non-ignored files created since the attempt baseline, never touching git-ignored files or pre-existing user files.
/// </para>
/// </summary>
public sealed partial class RunWorkspace
{
    /// <summary>Paths Tokonomy itself writes inside the repository; never part of a unit's diff.</summary>
    public static readonly string[] ExcludedPathspecs = [":(exclude).tokonomy"];

    private static async Task<string[]> StagingPathspecsAsync(GitCli git, string repoRoot, string? gitDir, CancellationToken ct)
    {
        var prefix = gitDir is null ? Array.Empty<string>() : ["--git-dir=" + gitDir, "--work-tree=" + repoRoot];
        var tokonomyIgnored = !string.IsNullOrWhiteSpace(
            await git.RunAsync(repoRoot, [.. prefix, "check-ignore", "--no-index", "--", ".tokonomy"], ct, allowFailure: true));
        return tokonomyIgnored ? [] : ["--", ".", .. ExcludedPathspecs];
    }

    private async Task StageAllAsync(CancellationToken ct, bool allowFailure = false) =>
        await Git(["add", "-A", .. await StagingPathspecsAsync(_git, Path, _gitDir, ct)], ct, allowFailure);

    private readonly GitCli _git;
    private readonly string _gitDir;
    private readonly bool _gitIsDirectory;
    private readonly string? _gitLink;
    private readonly HashSet<string> _attemptUntrackedBaseline = new(StringComparer.Ordinal);

    private RunWorkspace(
        GitCli git,
        string repoRoot,
        string branch,
        string baseSha,
        string? originalBranch,
        string originalHead,
        string gitDir,
        bool gitIsDirectory,
        string? gitLink)
    {
        _git = git;
        RepoRoot = System.IO.Path.GetFullPath(repoRoot);
        Path = RepoRoot;
        Branch = branch;
        BaseSha = baseSha;
        OriginalBranch = originalBranch;
        OriginalHead = originalHead;
        _gitDir = gitDir;
        _gitIsDirectory = gitIsDirectory;
        _gitLink = gitLink;
    }

    public string RepoRoot { get; }
    public string Path { get; }
    public string Branch { get; }
    public string BaseSha { get; }
    public string? OriginalBranch { get; }
    public string OriginalHead { get; }

    public static async Task<DirtyStatus> DirtyStatusAsync(GitCli git, string repoRoot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(git);
        var raw = await git.RunAsync(repoRoot, ["status", "--porcelain=v2", "--untracked-files=all", "-z"], ct);
        var entries = new List<DirtyEntry>();
        var tokens = raw.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var t = tokens[i];
            if (t.StartsWith("? ", StringComparison.Ordinal))
            {
                var p = t[2..];
                if (!IsTokonomyPath(p))
                {
                    entries.Add(new DirtyEntry("untracked", p));
                }
            }
            else if (t.StartsWith("1 ", StringComparison.Ordinal))
            {
                var parts = t.Split(' ', 9);
                if (parts.Length >= 9 && !IsTokonomyPath(parts[8]))
                {
                    entries.Add(new DirtyEntry(DescribeStatus(parts[1]), parts[8]));
                }
            }
            else if (t.StartsWith("2 ", StringComparison.Ordinal))
            {
                var parts = t.Split(' ', 10);
                if (parts.Length >= 10 && !IsTokonomyPath(parts[9]))
                {
                    entries.Add(new DirtyEntry("renamed", parts[9]));
                }

                if (i + 1 < tokens.Length)
                {
                    i++; // porcelain v2 rename/copy includes an extra NUL-separated origPath
                }
            }
            else if (t.StartsWith("u ", StringComparison.Ordinal))
            {
                var parts = t.Split(' ', 11);
                if (parts.Length >= 11 && !IsTokonomyPath(parts[10]))
                {
                    entries.Add(new DirtyEntry("unmerged", parts[10]));
                }
            }
        }

        return new DirtyStatus(entries.Count > 0, entries);
    }

    public static async Task<string> CommitDirtyAsync(GitCli git, string repoRoot, string message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(git);
        await git.RunAsync(repoRoot, ["add", "-A", .. await StagingPathspecsAsync(git, repoRoot, null, ct)], ct);
        var hasIdentity = !string.IsNullOrWhiteSpace(await git.RunAsync(repoRoot, ["config", "user.email"], ct, allowFailure: true));
        List<string> args = hasIdentity ? [] : ["-c", "user.name=Tokonomy", "-c", "user.email=tokonomy@localhost"];
        await git.RunAsync(repoRoot, [.. args, "commit", "--quiet", "--no-verify", "-m", message], ct);
        return (await git.RunAsync(repoRoot, ["rev-parse", "HEAD"], ct)).Trim();
    }

    public static async Task<string?> StashDirtyAsync(GitCli git, string repoRoot, string runId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(git);
        var before = (await git.RunAsync(repoRoot, ["rev-parse", "--verify", "--quiet", "refs/stash"], ct, allowFailure: true)).Trim();
        await git.RunAsync(repoRoot, ["stash", "push", "--include-untracked", "-m", $"tokonomy({runId}): pre-run stash", .. await StagingPathspecsAsync(git, repoRoot, null, ct)], ct);
        var after = (await git.RunAsync(repoRoot, ["rev-parse", "--verify", "--quiet", "refs/stash"], ct, allowFailure: true)).Trim();
        return after.Length > 0 && !string.Equals(after, before, StringComparison.Ordinal) ? after : after.Length > 0 ? after : null;
    }

    public static async Task<(bool Restored, string? Error)> RestoreStashAsync(GitCli git, string repoRoot, string stashRef, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(git);
        if (string.IsNullOrWhiteSpace(stashRef))
        {
            return (true, null);
        }

        var list = await git.RunAsync(repoRoot, ["stash", "list", "--format=%H %gd"], ct, allowFailure: true);
        string? selector = null;
        foreach (var line in list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 2);
            if (parts.Length == 2 && string.Equals(parts[0], stashRef, StringComparison.OrdinalIgnoreCase))
            {
                selector = parts[1];
                break;
            }
        }

        var target = selector ?? stashRef;
        try
        {
            await git.RunAsync(repoRoot, ["stash", "apply", "--index", target], ct);
            if (selector is not null)
            {
                await git.RunAsync(repoRoot, ["stash", "drop", selector], ct, allowFailure: true);
            }

            return (true, null);
        }
        catch (GitException ex)
        {
            return (false, $"could not restore stash {target} cleanly (stash kept): {ex.Message}");
        }
    }

    public static async Task<RunWorkspace> CreateAsync(GitCli git, string repoRoot, string runId, string baseSha, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(git);
        var fullRoot = System.IO.Path.GetFullPath(repoRoot);
        var branch = $"tokonomy/{runId}";

        var origBranch = (await git.RunAsync(fullRoot, ["symbolic-ref", "--quiet", "--short", "HEAD"], ct, allowFailure: true)).Trim();
        var origHead = (await git.RunAsync(fullRoot, ["rev-parse", "HEAD"], ct)).Trim();

        await git.RunAsync(fullRoot, ["checkout", "--quiet", "-b", branch, baseSha], ct);

        var (gitDir, isDir, gitLink) = await ReadGitIdentityAsync(git, fullRoot, ct);
        var ws = new RunWorkspace(git, fullRoot, branch, baseSha, origBranch.Length > 0 ? origBranch : null, origHead, gitDir, isDir, gitLink);
        await ws.SnapshotUntrackedBaselineAsync(ct);
        return ws;
    }

    /// <summary>
    /// Resumes in place on <c>RepoRoot</c> by verifying and checking out <c>tokonomy/&lt;run-id&gt;</c>. Any uncommitted
    /// non-ignored changes left by an interrupted attempt are salvaged to <paramref name="salvageDirectory"/> first,
    /// then reset cleanly back to the branch tip without touching ignored files.
    /// </summary>
    public static async Task<(RunWorkspace Workspace, string? Salvaged)> ReattachAsync(
        GitCli git,
        string repoRoot,
        string runId,
        string baseSha,
        string salvageDirectory,
        CancellationToken ct,
        string? originalBranch = null,
        string? originalHead = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        var fullRoot = System.IO.Path.GetFullPath(repoRoot);
        var branch = $"tokonomy/{runId}";
        if ((await git.RunAsync(fullRoot, ["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"], ct, allowFailure: true)).Trim().Length == 0)
        {
            throw new GitException($"the run branch {branch} does not exist; nothing to resume");
        }

        var currentBranch = (await git.RunAsync(fullRoot, ["symbolic-ref", "--quiet", "--short", "HEAD"], ct, allowFailure: true)).Trim();
        var recBranch = originalBranch ?? (currentBranch.Length > 0 && currentBranch != branch ? currentBranch : null);
        var recHead = originalHead ?? baseSha;

        var (gitDir, isDir, gitLink) = await ReadGitIdentityAsync(git, fullRoot, ct);
        var ws = new RunWorkspace(git, fullRoot, branch, baseSha, recBranch, recHead, gitDir, isDir, gitLink);

        string? salvaged = null;
        var dirty = await DirtyStatusAsync(git, fullRoot, ct);
        if (dirty.IsDirty)
        {
            await ws.StageAllAsync(ct, allowFailure: true);
            var patch = await ws.Git(["diff", "--cached", "--binary", "HEAD"], ct, allowFailure: true);
            if (patch.Trim().Length > 0)
            {
                Directory.CreateDirectory(salvageDirectory);
                salvaged = System.IO.Path.Combine(salvageDirectory, $"interrupted-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.patch");
                await File.WriteAllTextAsync(salvaged, patch, ct);
            }

            var tip = (await ws.Git(["rev-parse", "HEAD"], ct)).Trim();
            await ws.ResetAsync(tip, ct);
        }

        if (!string.Equals(currentBranch, branch, StringComparison.Ordinal))
        {
            await ws.Git(["checkout", "--quiet", branch], ct);
        }

        await ws.SnapshotUntrackedBaselineAsync(ct);
        return (ws, salvaged);
    }

    public async Task SnapshotUntrackedBaselineAsync(CancellationToken ct)
    {
        _attemptUntrackedBaseline.Clear();
        foreach (var path in await UntrackedNonIgnoredAsync(ct))
        {
            _attemptUntrackedBaseline.Add(path);
        }
    }

    public void KeepUntrackedPaths(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            _attemptUntrackedBaseline.Add(p);
        }
    }

    public async Task<IReadOnlyList<string>> UntrackedNonIgnoredAsync(CancellationToken ct) =>
        ParseFileList(await Git(["ls-files", "-z", "--others", "--exclude-standard"], ct));

    /// <summary>The run branch's commits after <paramref name="since"/>, oldest first, as (sha, subject).</summary>
    public async Task<IReadOnlyList<(string Sha, string Subject)>> CommitsSinceAsync(string since, CancellationToken ct) =>
        (await Git(["log", "--reverse", "--format=%H%x09%s", $"{since}..HEAD"], ct))
        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.TrimEnd('\r').Split('\t', 2))
        .Select(p => (p[0], p.Length > 1 ? p[1] : ""))
        .ToList();

    /// <summary>Checks out <paramref name="sha"/> detached (the branch pointer does not move); <see cref="ReturnToBranchAsync"/> goes back.</summary>
    public Task CheckoutDetachedAsync(string sha, CancellationToken ct) => Git(["checkout", "--quiet", "--force", "--detach", sha], ct);

    public async Task ReturnToBranchAsync(CancellationToken ct)
    {
        await Git(["checkout", "--quiet", "--force", Branch], ct);
        await CleanNewUntrackedAsync(ct);
    }

    /// <summary>Runs git against this repository only, using the recorded git dir and work tree.</summary>
    private Task<string> Git(IEnumerable<string> args, CancellationToken ct, bool allowFailure = false) =>
        _git.RunAsync(Path, ["--git-dir=" + _gitDir, "--work-tree=" + Path, .. args], ct, allowFailure);

    public async Task<string> HeadAsync(CancellationToken ct) => (await Git(["rev-parse", "HEAD"], ct)).Trim();

    /// <summary>
    /// Verifies that <c>.git</c> in the workspace was not replaced by a link or tampered with.
    /// In an in-place repository <c>.git</c> is a directory; in an external worktree it is a pointer file.
    /// </summary>
    public string? VerifyGitLink()
    {
        var full = System.IO.Path.Combine(Path, ".git");
        string? problem = null;
        try
        {
            if (WorktreeGuard.IsLink(full))
            {
                problem = ".git was replaced by a link";
                WorktreeGuard.DeleteFile(Path, ".git");
            }
            else if (_gitIsDirectory)
            {
                if (!Directory.Exists(full))
                {
                    problem = ".git directory is missing or was replaced";
                }
            }
            else if (Directory.Exists(full))
            {
                problem = ".git was replaced by a directory";
                Directory.Move(full, full + ".tampered-" + Guid.NewGuid().ToString("N")[..8]);
            }
            else if (WorktreeGuard.ReadAllText(Path, ".git") is var current && current != _gitLink)
            {
                problem = current is null ? ".git was deleted" : ".git was rewritten";
            }

            if (problem is not null && !_gitIsDirectory && _gitLink is not null)
            {
                WorktreeGuard.WriteAllText(Path, ".git", _gitLink);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem ??= $".git could not be verified: {ex.Message}";
        }

        return problem;
    }

    /// <summary>Stages everything (except Tokonomy's own paths) and diffs against <paramref name="since"/>.</summary>
    public async Task<UnitDiff> DiffAsync(string since, CancellationToken ct)
    {
        await StageAllAsync(ct);
        var numstat = await Git(["diff", "--cached", "--numstat", "--no-renames", since], ct);
        var paths = new List<string>();
        int added = 0, deleted = 0;
        foreach (var line in numstat.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t', 3);
            if (parts.Length != 3)
            {
                continue;
            }

            added += parts[0] == "-" ? 1 : int.Parse(parts[0], CultureInfo.InvariantCulture);
            deleted += parts[1] == "-" ? 0 : int.Parse(parts[1], CultureInfo.InvariantCulture);
            paths.Add(parts[2].Trim());
        }

        var patch = paths.Count == 0 ? "" : await Git(["diff", "--cached", "--no-renames", since], ct);
        var dependencies = await DependencyDetector.FindAsync(paths, patch, p => ShowAsync(since, p, ct), p => ReadWorktreeFile(p));
        return new UnitDiff(paths, added, deleted, patch, dependencies);
    }

    public async Task<string> CommitAsync(string message, CancellationToken ct)
    {
        await StageAllAsync(ct);
        var hasIdentity = !string.IsNullOrWhiteSpace(await Git(["config", "user.email"], ct, allowFailure: true));
        List<string> args = hasIdentity ? [] : ["-c", "user.name=Tokonomy", "-c", "user.email=tokonomy@localhost"];
        await Git([.. args, "commit", "--quiet", "--no-verify", "--allow-empty", "-m", message], ct);
        await SnapshotUntrackedBaselineAsync(ct);
        return await HeadAsync(ct);
    }

    /// <summary>
    /// Saves the workspace's current non-ignored partial changes (tracked + untracked, never git-ignored secrets)
    /// onto <paramref name="sideBranch"/> branched from <paramref name="resetToSha"/>, then checks back out
    /// <see cref="Branch"/> and resets cleanly to <paramref name="resetToSha"/>.
    /// </summary>
    public async Task<string> CommitSideBranchAsync(
        string sideBranch, string resetToSha, string message, CancellationToken ct, IReadOnlyCollection<string>? keepLinks = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sideBranch);
        ArgumentException.ThrowIfNullOrWhiteSpace(resetToSha);

        var keep = new HashSet<string>(keepLinks ?? [], StringComparer.OrdinalIgnoreCase);
        WorktreeGuard.Unlink(WorktreeGuard.FindLinks(Path).Where(l => l.Escapes && !keep.Contains(l.RelativePath)));
        VerifyGitLink();

        await Git(["checkout", "--quiet", "-B", sideBranch], ct);
        try
        {
            await StageAllAsync(ct);
            var hasIdentity = !string.IsNullOrWhiteSpace(await Git(["config", "user.email"], ct, allowFailure: true));
            List<string> args = hasIdentity ? [] : ["-c", "user.name=Tokonomy", "-c", "user.email=tokonomy@localhost"];
            await Git([.. args, "commit", "--quiet", "--no-verify", "--allow-empty", "-m", message], ct);
            return await HeadAsync(ct);
        }
        finally
        {
            await Git(["checkout", "--quiet", Branch], ct);
            await ResetAsync(resetToSha, ct, keepLinks);
        }
    }

    /// <summary>Applies a previously captured unified diff patch into the workspace (no-op when empty).</summary>
    public async Task ApplyPatchAsync(string patchFile, CancellationToken ct)
    {
        if (!File.Exists(patchFile) || new FileInfo(patchFile).Length == 0)
        {
            return;
        }

        await Git(["apply", "--whitespace=nowarn", patchFile], ct);
    }

    /// <summary>
    /// Restores tracked files to <paramref name="sha"/> and deletes only untracked non-ignored files created after
    /// the current attempt baseline. Never runs a blanket <c>git clean</c>, and never touches ignored or pre-existing files.
    /// Retries on transient Windows file locks before raising <see cref="WorkspaceLockedException"/>.
    /// </summary>
    public async Task ResetAsync(string sha, CancellationToken ct, IReadOnlyCollection<string>? keepLinks = null)
    {
        var keep = new HashSet<string>(keepLinks ?? [], StringComparer.OrdinalIgnoreCase);
        WorktreeGuard.Unlink(WorktreeGuard.FindLinks(Path).Where(l => l.Escapes && !keep.Contains(l.RelativePath)));
        VerifyGitLink();

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Git(["reset", "--quiet", "--hard", sha], ct);
                break;
            }
            catch (GitException) when (attempt < 4)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(150 * attempt), ct);
            }
        }

        await CleanNewUntrackedAsync(ct);
    }

    public async Task RestoreTrackedFilesAsync(IEnumerable<string> relativePaths, CancellationToken ct)
    {
        var paths = relativePaths.Where(p => !IsTokonomyPath(p)).ToList();
        if (paths.Count == 0)
        {
            return;
        }

        await Git(["checkout", "--", .. paths], ct);
    }

    public async Task DeleteUntrackedFilesAsync(IEnumerable<string> relativePaths, CancellationToken ct)
    {
        foreach (var rel in relativePaths.Where(p => !IsTokonomyPath(p)))
        {
            await DeleteFileWithBackoffAsync(rel, ct);
        }
    }

    public async Task<(bool Ok, string? Error)> SwitchToOriginalBranchAsync(CancellationToken ct)
    {
        var dirty = await DirtyStatusAsync(_git, Path, ct);
        if (dirty.IsDirty)
        {
            return (false, $"working tree has uncommitted changes ({dirty.Summary}); commit or stash them before switching branches");
        }

        var target = OriginalBranch ?? OriginalHead;
        await Git(["checkout", "--quiet", target], ct);
        return (true, null);
    }

    public async Task<(bool Merged, string? HeadSha, string? Error)> MergeIntoOriginalBranchAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(OriginalBranch))
        {
            return (false, null, "HEAD was detached when the run started; merge manually with `git merge " + Branch + "`");
        }

        var dirty = await DirtyStatusAsync(_git, Path, ct);
        if (dirty.IsDirty)
        {
            return (false, null, $"working tree has uncommitted changes ({dirty.Summary}); commit or stash them before merging");
        }

        await Git(["checkout", "--quiet", OriginalBranch], ct);
        try
        {
            var hasIdentity = !string.IsNullOrWhiteSpace(await Git(["config", "user.email"], ct, allowFailure: true));
            List<string> mergePrefix = hasIdentity ? [] : ["-c", "user.name=Tokonomy", "-c", "user.email=tokonomy@localhost"];
            await Git([.. mergePrefix, "merge", "--no-edit", Branch], ct);
            var sha = await HeadAsync(ct);
            return (true, sha, null);
        }
        catch (GitException ex)
        {
            await Git(["merge", "--abort"], ct, allowFailure: true);
            await Git(["checkout", "--quiet", Branch], ct, allowFailure: true);
            return (false, null, $"merge conflict merging {Branch} into {OriginalBranch} (both branches preserved): {ex.Message}");
        }
    }

    /// <summary>In-place workspaces live directly on <see cref="RepoRoot"/> and are never deleted on run completion.</summary>
    public static Task<string?> RemoveAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// Untracked files git ignores, with fully ignored directories collapsed to one entry ending in <c>/</c>.
    /// </summary>
    public async Task<IReadOnlySet<string>> IgnoredEntriesAsync(CancellationToken ct)
    {
        var output = await Git(["ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z"], ct);
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(p => !IsTokonomyPath(p)))
        {
            await AddIgnoredAsync(entry, result, ct);
        }

        return result;
    }

    private async Task AddIgnoredAsync(string entry, HashSet<string> result, CancellationToken ct)
    {
        if (!entry.EndsWith('/'))
        {
            result.Add(entry);
            return;
        }

        var relative = entry.TrimEnd('/');
        var full = System.IO.Path.Combine(Path, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
        var info = new DirectoryInfo(full);
        if (!info.Exists || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            !string.IsNullOrWhiteSpace(await Git(["check-ignore", "--no-index", "--", relative], ct, allowFailure: true)))
        {
            result.Add(entry);
            return;
        }

        foreach (var child in info.EnumerateFileSystemInfos())
        {
            var childRelative = relative + "/" + child.Name + (child is DirectoryInfo ? "/" : "");
            await AddIgnoredAsync(childRelative, result, ct);
        }
    }

    /// <summary>
    /// The files a gate environment receives: tracked plus new non-ignored files on the live branch.
    /// Ignored files and <c>.tokonomy/</c> are excluded.
    /// </summary>
    public async Task<IReadOnlyList<string>> SourceFilesAsync(CancellationToken ct) =>
        ParseFileList(await Git(["ls-files", "-z", "--cached", "--others", "--exclude-standard"], ct));

    /// <summary>The same list for a plain clone (bench acceptance), where the repository's own <c>.git</c> is Tokonomy's.</summary>
    public static async Task<IReadOnlyList<string>> SourceFilesAsync(GitCli git, string repo, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(git);
        return ParseFileList(await git.RunAsync(repo, ["ls-files", "-z", "--cached", "--others", "--exclude-standard"], ct));
    }

    /// <summary>Computes SHA-256 hashes of tracked and non-ignored untracked files for user-edit detection.</summary>
    public async Task<Dictionary<string, string>> CaptureContentHashesAsync(CancellationToken ct)
    {
        var files = await SourceFilesAsync(ct);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rel in files)
        {
            try
            {
                var full = WorktreeGuard.ResolveInside(Path, rel);
                if (!File.Exists(full) || WorktreeGuard.IsLink(full))
                {
                    continue;
                }

                var bytes = WorktreeGuard.ReadAllText(Path, rel, maxBytes: 8 * 1024 * 1024);
                if (bytes is null)
                {
                    // Large file: hash raw bytes if safe
                    var len = new FileInfo(full).Length;
                    hashes[rel] = $"size:{len}";
                    continue;
                }

                hashes[rel] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(bytes)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return hashes;
    }

    private async Task CleanNewUntrackedAsync(CancellationToken ct)
    {
        var current = await UntrackedNonIgnoredAsync(ct);
        foreach (var rel in current)
        {
            if (_attemptUntrackedBaseline.Contains(rel))
            {
                continue;
            }

            await DeleteFileWithBackoffAsync(rel, ct);
        }
    }

    private async Task DeleteFileWithBackoffAsync(string rel, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                WorktreeGuard.DeleteFile(Path, rel);
                CleanupEmptyParents(rel);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 4)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(150 * attempt), ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new WorkspaceLockedException($"file '{rel}' is locked by another process: {ex.Message}");
            }
        }
    }

    private void CleanupEmptyParents(string relative)
    {
        var dir = System.IO.Path.GetDirectoryName(relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
        while (!string.IsNullOrEmpty(dir))
        {
            var full = System.IO.Path.Combine(Path, dir);
            if (!Directory.Exists(full) || WorktreeGuard.IsLink(full) || Directory.EnumerateFileSystemEntries(full).Any())
            {
                break;
            }

            try
            {
                Directory.Delete(full, recursive: false);
            }
            catch (IOException)
            {
                break;
            }

            dir = System.IO.Path.GetDirectoryName(dir);
        }
    }

    private static async Task<(string GitDir, bool IsDirectory, string? GitLink)> ReadGitIdentityAsync(GitCli git, string repoRoot, CancellationToken ct)
    {
        var gitDir = System.IO.Path.GetFullPath((await git.RunAsync(repoRoot, ["rev-parse", "--absolute-git-dir"], ct)).Trim());
        var dotGit = System.IO.Path.Combine(repoRoot, ".git");
        if (WorktreeGuard.IsLink(dotGit))
        {
            throw new WorktreeEscapeException(".git cannot be a symbolic link or junction");
        }

        var isDir = Directory.Exists(dotGit);
        string? gitLink = isDir ? null : await File.ReadAllTextAsync(dotGit, ct);
        return (gitDir, isDir, gitLink);
    }

    private static List<string> ParseFileList(string output) =>
        output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !IsTokonomyPath(p))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static bool IsTokonomyPath(string path) =>
        path.Equals(".tokonomy", StringComparison.Ordinal) || path.StartsWith(".tokonomy/", StringComparison.Ordinal);

    private static string DescribeStatus(string xy)
    {
        if (xy.Contains('D', StringComparison.Ordinal))
        {
            return "deleted";
        }

        if (xy.Contains('A', StringComparison.Ordinal))
        {
            return "added";
        }

        return "modified";
    }

    private async Task<string?> ShowAsync(string rev, string path, CancellationToken ct)
    {
        var text = await Git(["show", $"{rev}:{path}"], ct, allowFailure: true);
        return text.Length == 0 ? null : text;
    }

    private string? ReadWorktreeFile(string relative)
    {
        try
        {
            return WorktreeGuard.ReadAllText(Path, relative);
        }
        catch (IOException)
        {
            return null;
        }
    }
}
