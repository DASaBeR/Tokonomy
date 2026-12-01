using Tokonomy.Runtime.Executors;
using Tokonomy.Runtime.Git;

namespace Tokonomy.Runtime.Orchestration;

public sealed record UserEditDelta(
    IReadOnlyList<string> ModifiedOrDeletedTracked,
    IReadOnlyList<string> CreatedOrModifiedUntracked)
{
    public bool Any => ModifiedOrDeletedTracked.Count > 0 || CreatedOrModifiedUntracked.Count > 0;
    public IReadOnlyList<string> AllFiles => ModifiedOrDeletedTracked.Concat(CreatedOrModifiedUntracked).Distinct(StringComparer.Ordinal).ToList();
}

/// <summary>
/// Watches the live workspace for things a diff does not show and for concurrent user edits:
/// <list type="bullet">
/// <item><b>Links and <c>.git</c> tampering.</b> Escaping symlinks/junctions are denied and removed.</item>
/// <item><b>Ignored &amp; secret files.</b> Ignored entries, built-in secret patterns, and pre-existing untracked files
/// are marked <c>DenyRead: true</c> unless explicitly permitted via <c>isolation.worker_read_allow</c>.</item>
/// <item><b>User edits during a run.</b> Uses a deterministic SHA-256 snapshot of tracked and non-ignored untracked files
/// (with <see cref="FileSystemWatcher"/> only as an optional hint) to detect external edits while no worker is running.</item>
/// </list>
/// </summary>
internal sealed class WorkspaceWatch : IDisposable
{
    private readonly RunWorkspace _workspace;
    private readonly IReadOnlyList<string> _workerReadAllow;
    private readonly Dictionary<string, string?> _knownLinks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _expectedHashes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _preExistingUntracked = new(StringComparer.Ordinal);
    private IReadOnlyList<WorktreeLink> _escapingBaseline = [];
    private IReadOnlySet<string> _ignored = new HashSet<string>(StringComparer.Ordinal);
    private IReadOnlyList<string> _secretFiles = [];
    private FileSystemWatcher? _watcher;
    private volatile bool _watcherHintDirty;

    public WorkspaceWatch(RunWorkspace workspace, IReadOnlyList<string>? workerReadAllow = null)
    {
        _workspace = workspace;
        _workerReadAllow = workerReadAllow ?? [];
        TryStartWatcher();
    }

    public IReadOnlyCollection<string> KnownLinks => _knownLinks.Keys;

    public bool WatcherHintDirty => _watcherHintDirty;

    /// <summary>Records links and initial file hashes present after prepare. Returns escaping links.</summary>
    public IReadOnlyList<WorktreeLink> TakeBaseline()
    {
        var links = WorktreeGuard.FindLinks(_workspace.Path);
        _knownLinks.Clear();
        foreach (var link in links)
        {
            _knownLinks[link.RelativePath] = link.Target;
        }

        _escapingBaseline = links.Where(l => l.Escapes).ToList();
        return _escapingBaseline;
    }

    public async Task CaptureHashBaselineAsync(CancellationToken ct)
    {
        _expectedHashes.Clear();
        foreach (var (k, v) in await _workspace.CaptureContentHashesAsync(ct))
        {
            _expectedHashes[k] = v;
        }

        _preExistingUntracked.Clear();
        foreach (var u in await _workspace.UntrackedNonIgnoredAsync(ct))
        {
            _preExistingUntracked.Add(u);
        }

        _watcherHintDirty = false;
    }

    /// <summary>Snapshot of ignored content, secret files, and pre-existing untracked files before the worker runs.</summary>
    public async Task BeforeAttemptAsync(CancellationToken ct)
    {
        _ignored = await _workspace.IgnoredEntriesAsync(ct);
        _secretFiles = SecretPatterns.FindMatchingSecretFiles(_workspace.Path, _ignored);
        _preExistingUntracked.Clear();
        foreach (var u in await _workspace.UntrackedNonIgnoredAsync(ct))
        {
            _preExistingUntracked.Add(u);
        }
    }

    /// <summary>
    /// Compares current tracked + non-ignored untracked file hashes against the expected baseline.
    /// <paramref name="ignorePaths"/> lets a caller exclude files the worker/gate itself legitimately wrote in the just-finished step.
    /// </summary>
    public async Task<UserEditDelta> DetectUserEditsAsync(CancellationToken ct, IReadOnlySet<string>? ignorePaths = null)
    {
        var current = await _workspace.CaptureContentHashesAsync(ct);
        var untrackedNow = (await _workspace.UntrackedNonIgnoredAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var trackedChanged = new List<string>();
        var untrackedChanged = new List<string>();

        foreach (var (path, oldHash) in _expectedHashes)
        {
            if (ignorePaths?.Contains(path) == true)
            {
                continue;
            }

            if (!current.TryGetValue(path, out var newHash) || !string.Equals(oldHash, newHash, StringComparison.Ordinal))
            {
                if (untrackedNow.Contains(path) || _preExistingUntracked.Contains(path))
                {
                    untrackedChanged.Add(path);
                }
                else
                {
                    trackedChanged.Add(path);
                }
            }
        }

        foreach (var (path, _) in current)
        {
            if (ignorePaths?.Contains(path) == true || _expectedHashes.ContainsKey(path))
            {
                continue;
            }

            if (untrackedNow.Contains(path))
            {
                untrackedChanged.Add(path);
            }
            else
            {
                trackedChanged.Add(path);
            }
        }

        return new UserEditDelta(trackedChanged, untrackedChanged);
    }

    public async Task AcceptCurrentHashesAsync(CancellationToken ct) => await CaptureHashBaselineAsync(ct);

    /// <summary>What the next attempt may not touch (links + git-ignored secrets + built-in secret files + pre-existing untracked).</summary>
    public IReadOnlyList<PathRestriction> Restrictions()
    {
        var byPath = new Dictionary<string, PathRestriction>(StringComparer.OrdinalIgnoreCase);

        void AddRestriction(PathRestriction item)
        {
            var key = item.RelativePath.TrimEnd('/');
            if (byPath.TryGetValue(key, out var existing))
            {
                byPath[key] = existing with { DenyRead = existing.DenyRead || item.DenyRead };
            }
            else
            {
                byPath[key] = item;
            }
        }

        foreach (var l in _escapingBaseline)
        {
            AddRestriction(new PathRestriction(l.RelativePath, DenyRead: true, $"link to {l.Target}"));
        }

        foreach (var p in _ignored)
        {
            var allowRead = SecretPatterns.IsAllowed(p, _workerReadAllow);
            AddRestriction(new PathRestriction(p, DenyRead: !allowRead, allowRead ? "ignored by git (read allowed by policy)" : "ignored by git"));
        }

        foreach (var s in _secretFiles)
        {
            if (!SecretPatterns.IsAllowed(s, _workerReadAllow))
            {
                AddRestriction(new PathRestriction(s, DenyRead: true, "secret file pattern"));
            }
        }

        foreach (var u in _preExistingUntracked)
        {
            if (!SecretPatterns.IsAllowed(u, _workerReadAllow))
            {
                AddRestriction(new PathRestriction(u, DenyRead: true, "pre-existing untracked file"));
            }
        }

        return [.. byPath.Values];
    }

    public string? CheckLinks(string when)
    {
        var problems = new List<string>();
        var fresh = new List<WorktreeLink>();
        foreach (var link in WorktreeGuard.FindLinks(_workspace.Path))
        {
            var known = _knownLinks.TryGetValue(link.RelativePath, out var target);
            if (known && string.Equals(target, link.Target, StringComparison.Ordinal))
            {
                continue;
            }

            if (link.Escapes || known)
            {
                fresh.Add(link);
            }
            else
            {
                _knownLinks[link.RelativePath] = link.Target;
            }
        }

        if (fresh.Count > 0)
        {
            foreach (var link in fresh)
            {
                _knownLinks.Remove(link.RelativePath);
            }

            var stuck = WorktreeGuard.Unlink(fresh);
            problems.Add($"{when}: new link(s) in the workspace: " + string.Join(", ", fresh.Take(10).Select(l => $"{l.RelativePath} -> {l.Target ?? "(unknown reparse point)"}")) +
                         (stuck.Count > 0 ? $" ({stuck.Count} could not be removed)" : " (removed)"));
        }

        if (_workspace.VerifyGitLink() is { } tampered)
        {
            problems.Add($"{when}: {tampered}");
        }

        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    /// <summary>Ignored files or directories created since <see cref="BeforeAttemptAsync"/>; deleted. Null when none.</summary>
    public async Task<string?> CheckIgnoredAsync(CancellationToken ct)
    {
        var now = await _workspace.IgnoredEntriesAsync(ct);
        var fresh = now.Where(p => !_ignored.Contains(p) && !_ignored.Any(old => old.EndsWith('/') && p.StartsWith(old, StringComparison.Ordinal))).ToList();
        if (fresh.Count == 0)
        {
            return null;
        }

        foreach (var entry in fresh)
        {
            try
            {
                var relative = entry.TrimEnd('/');
                var full = WorktreeGuard.ResolveInside(_workspace.Path, relative);
                if (Directory.Exists(full) && !WorktreeGuard.IsLink(full))
                {
                    if (WorktreeGuard.FindLinks(full).Count == 0)
                    {
                        Directory.Delete(full, recursive: true);
                    }
                }
                else
                {
                    WorktreeGuard.DeleteFile(_workspace.Path, relative);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return "wrote files that git ignores, which never appear in the diff: " + string.Join(", ", fresh.Take(10)) +
               " (deleted). Only make changes that show up in git status.";
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    private void TryStartWatcher()
    {
        try
        {
            if (!Directory.Exists(_workspace.Path))
            {
                return;
            }

            var watcher = new FileSystemWatcher(_workspace.Path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            FileSystemEventHandler onChanged = (_, e) =>
            {
                var rel = Path.GetRelativePath(_workspace.Path, e.FullPath).Replace('\\', '/');
                if (!rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)
                    && !rel.StartsWith(".tokonomy/", StringComparison.OrdinalIgnoreCase)
                    && !rel.Equals(".git", StringComparison.OrdinalIgnoreCase))
                {
                    _watcherHintDirty = true;
                }
            };
            watcher.Changed += onChanged;
            watcher.Created += onChanged;
            watcher.Deleted += onChanged;
            watcher.Renamed += (s, e) => onChanged(s, e);
            _watcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }
    }
}
