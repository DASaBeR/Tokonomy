using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tokonomy.Core.Config;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Process;

namespace Tokonomy.Runtime.Gates.Isolation;

/// <summary>
/// Runs gates and prepare steps inside an isolated OCI container (<c>podman</c> or <c>docker</c>).
/// Enforces read-only source copy, single writable results folder, <c>--network none</c> by default,
/// <c>--cap-drop ALL</c>, <c>--security-opt no-new-privileges:true</c>, <c>--pids-limit</c>, and memory cap.
/// </summary>
public sealed class ContainerGateProvider(
    IProcessRunner runner,
    GateExecutionConfig config,
    GateEnvStore store,
    string repoRoot,
    SelectedContainerImage selectedImage,
    string? runtimeOverride = null) : IGateExecutionProvider
{
    public const string SetupHint =
        "Container gates need Podman or Docker installed and running. Run `tokonomy setup` to configure container isolation, " +
        "or set gate_execution.provider: windows-sandbox (Windows Pro/Edu/Ent) or host-unsafe (opt-in consent).";

    private static readonly TimeSpan ExportTimeout = TimeSpan.FromMinutes(30);
    private readonly TimeSpan _commandGrace = TimeSpan.FromSeconds(30);
    private readonly IProcessRunner _runner = runner;
    private readonly GateExecutionConfig _config = config;
    private readonly GateEnvStore _store = store;
    private readonly string _repoRoot = repoRoot;
    private readonly SelectedContainerImage _selectedImage = selectedImage;
    private string? _resolvedRuntime = runtimeOverride;
    private string? _resolvedDigest;

    public string Name => GateExecutionConfig.ContainerProvider;
    public bool IsIsolated => true;
    public SelectedContainerImage SelectedImage => _selectedImage;
    public string? ResolvedDigest => _resolvedDigest;

    public string ResolveRuntimeExecutable()
    {
        if (!string.IsNullOrWhiteSpace(_resolvedRuntime))
        {
            return _resolvedRuntime;
        }

        _resolvedRuntime = _config.Container.Runtime switch
        {
            ContainerGateConfig.RuntimePodman => "podman",
            ContainerGateConfig.RuntimeDocker => "docker",
            _ => ExecutableResolver.TryResolve("podman", _repoRoot) is not null ? "podman" : "docker",
        };
        return _resolvedRuntime;
    }

    public async Task<ProviderStatus> CheckAsync(CancellationToken ct)
    {
        var rt = ResolveRuntimeExecutable();
        try
        {
            var info = await RunRuntimeAsync(rt, ["info", "--format", "{{.ServerVersion}}"], TimeSpan.FromSeconds(20), ct);
            var ver = info.Stdout.Trim();
            if (!info.Succeeded || string.IsNullOrWhiteSpace(ver))
            {
                return ProviderStatus.Unavailable($"`{rt} info` failed (exit {info.ExitCode}): {Short(info)}. {SetupHint}");
            }

            return ProviderStatus.Ok($"{rt} {ver} · image {_selectedImage.Image} ({_selectedImage.Source})");
        }
        catch (ExecutableNotFoundException)
        {
            return ProviderStatus.Unavailable($"`{rt}` was not found. {SetupHint}");
        }
    }

    public async Task<IGateEnvironment> CreateAsync(GateEnvironmentRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var rt = ResolveRuntimeExecutable();
        var record = _store.Create(request.RunId, request.Label, Name);
        var env = new ContainerEnvironment(this, rt, record, request);
        try
        {
            await env.StartAsync(ct);
            return env;
        }
        catch
        {
            await env.DestroyAsync(failed: true);
            throw;
        }
    }

    public async Task<IReadOnlyList<string>> RecoverAsync(bool includeKept, CancellationToken ct)
    {
        var notes = new List<string>();
        var rt = ResolveRuntimeExecutable();
        foreach (var record in _store.List().Where(r => r.Provider == Name))
        {
            var kept = File.Exists(Path.Combine(record.Directory, "kept"));
            if (!GateEnvStore.IsOrphaned(record) || (kept && !includeKept))
            {
                continue;
            }

            if (record.SandboxId is { } cid)
            {
                await StopContainerAsync(rt, cid, ct);
            }

            var deleteErr = _store.Delete(record);
            notes.Add($"{record.EnvId}: {deleteErr ?? "removed"}");
        }

        return notes;
    }

    internal async Task<string?> StopContainerAsync(string rt, string containerId, CancellationToken ct)
    {
        try
        {
            var res = await RunRuntimeAsync(rt, ["rm", "-f", containerId], TimeSpan.FromSeconds(45), ct);
            return res.Succeeded || res.Stderr.Contains("No such container", StringComparison.OrdinalIgnoreCase)
                ? null
                : $"could not remove container {containerId}: {Short(res)}";
        }
        catch (ExecutableNotFoundException ex)
        {
            return ex.Message;
        }
    }

    private Task<ProcessOutcome> RunRuntimeAsync(string rt, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
        _runner.RunAsync(new ProcessSpec
        {
            Args = [rt, .. args],
            WorkingDirectory = _repoRoot,
            Timeout = timeout,
        }, ct);

    private static string Short(ProcessOutcome o)
    {
        var raw = (string.IsNullOrWhiteSpace(o.Stderr) ? o.Stdout : o.Stderr).Trim();
        var line = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "(no output)";
        return line.Length <= 200 ? line : line[..197] + "...";
    }

    private sealed class ContainerEnvironment(
        ContainerGateProvider owner,
        string runtime,
        GateEnvRecord initialRecord,
        GateEnvironmentRequest request) : IGateEnvironment
    {
        private readonly string _nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        private readonly string _src = Path.Combine(initialRecord.Directory, "src");
        private readonly string _ctl = Path.Combine(initialRecord.Directory, "ctl");
        private readonly string _out = Path.Combine(initialRecord.Directory, "out");
        private GateEnvRecord _record = initialRecord;
        private int _next;
        private bool _destroyed;
        private bool _needsRestart;

        public TimeSpan StartupTime { get; private set; }
        private GateArtifactLimits Limits => owner._config.ArtifactLimits;

        public async Task StartAsync(CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            Directory.CreateDirectory(_src);
            Directory.CreateDirectory(_ctl);
            Directory.CreateDirectory(_out);
            EnsureOutputWritableOnUnix(_out);

            var scriptPath = Path.Combine(_ctl, "runner.sh");
            File.WriteAllText(scriptPath, ContainerRunnerScript.Render(_nonce), new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            try
            {
                SourceSnapshot.Copy(request.Source, _src, Limits.MaxSnapshotMb * 1024L * 1024);
            }
            catch (WorktreeEscapeException ex)
            {
                throw new GateSecurityException($"cannot snapshot source for gate container: {ex.Message}");
            }

            await EnsureImagePreparedAsync(ct);
            await BootAsync(ct);
            StartupTime = sw.Elapsed;
        }

        private async Task EnsureImagePreparedAsync(CancellationToken ct)
        {
            if (owner._selectedImage.RequiresBuild && owner._selectedImage.Inspection.DockerfilePath is { } dfRel)
            {
                var ctxRel = owner._selectedImage.Inspection.BuildContextRelative ?? ".";
                // Build strictly inside the guarded SourceSnapshot (_src), never RepoRoot, so .git/.tokonomy/.env cannot be COPY'd.
                var ctxHost = ctxRel == "." ? Path.GetFullPath(_src) : Guarded(() => WorktreeGuard.ResolveInside(_src, ctxRel));
                var dfHost = Guarded(() => WorktreeGuard.ResolveInside(_src, dfRel));
                if (!File.Exists(dfHost))
                {
                    throw new GateSecurityException($"repository Dockerfile '{dfRel}' is not part of the guarded source snapshot");
                }
                var buildArgs = new List<string>
                {
                    "build",
                    "-t", owner._selectedImage.Image,
                    "-f", dfHost,
                };
                if (owner._config.PrepareNetwork == GateExecutionConfig.NetworkNone)
                {
                    buildArgs.Add("--network");
                    buildArgs.Add("none");
                }

                buildArgs.Add(ctxHost);
                var build = await owner.RunRuntimeAsync(runtime, buildArgs, TimeSpan.FromSeconds(owner._config.StartupTimeoutSeconds + 180), ct);
                if (!build.Succeeded)
                {
                    throw new GateEnvironmentException($"container image build failed (exit {build.ExitCode}): {Short(build)}");
                }
            }

            var inspect = await owner.RunRuntimeAsync(runtime, ["image", "inspect", "--format", "{{index .RepoDigests 0}}", owner._selectedImage.Image], TimeSpan.FromSeconds(20), ct);
            if (inspect.Succeeded && !string.IsNullOrWhiteSpace(inspect.Stdout))
            {
                owner._resolvedDigest = inspect.Stdout.Trim();
            }
        }

        private async Task BootAsync(CancellationToken ct)
        {
            var containerName = $"tokonomy-{_record.EnvId}".ToLowerInvariant();
            var args = new List<string>
            {
                "run", "-d", "--init",
                "--name", containerName,
                "--label", $"tokonomy.run={request.RunId}",
                "--network", request.Network == NetworkAccess.Full ? "bridge" : "none",
                "--cap-drop", "ALL",
                "--security-opt", "no-new-privileges:true",
                "--pids-limit", owner._config.Container.PidsLimit.ToString(CultureInfo.InvariantCulture),
                "--memory", $"{owner._config.ResourceLimits.MemoryMb}m",
                "--tmpfs", "/tmp:rw,nosuid,size=512m",
                "--tmpfs", "/work:rw,exec,mode=1777",
                "-e", "HOME=/tmp",
                "-v", $"{_src}:{ContainerRunnerScript.ContainerSource}:ro",
                "-v", $"{_ctl}:{ContainerRunnerScript.ContainerControl}:ro",
                "-v", $"{_out}:{ContainerRunnerScript.ContainerOutput}:rw",
            };

            if (request.Dependencies is { } deps)
            {
                var depsDir = Path.GetDirectoryName(Path.GetFullPath(deps))!;
                args.Add("-v");
                args.Add($"{depsDir}:{ContainerRunnerScript.ContainerDependencies}:ro");
            }

            if (!OperatingSystem.IsWindows())
            {
                args.Add("--user");
                args.Add("65534:65534");
            }

            args.Add("--entrypoint");
            args.Add("/bin/sh");
            args.Add(owner._selectedImage.Image);
            args.Add("-c");
            args.Add("trap 'exit 0' TERM INT; while :; do sleep 3600; done");

            var start = await owner.RunRuntimeAsync(runtime, args, TimeSpan.FromSeconds(owner._config.StartupTimeoutSeconds), ct);
            var cid = start.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (!start.Succeeded || string.IsNullOrWhiteSpace(cid))
            {
                throw new GateEnvironmentException($"container did not start (exit {start.ExitCode}): {Short(start)}");
            }

            _record = _record with { SandboxId = cid };
            owner._store.Save(_record);

            var setup = await ExecRunnerAsync(["setup"], TimeSpan.FromSeconds(owner._config.StartupTimeoutSeconds) + TimeSpan.FromMinutes(5), ct);
            if (!setup.Succeeded)
            {
                throw new GateEnvironmentException($"container workspace setup failed (exit {setup.ExitCode}): {ReadOut("setup.log") ?? Short(setup)}");
            }

            _needsRestart = false;
        }

        public async Task<GateCommandResult> RunAsync(GateCommand command, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(command);
            ObjectDisposedException.ThrowIf(_destroyed, this);
            if (_needsRestart)
            {
                await StopCurrentAsync(ct);
                await BootAsync(ct);
            }

            var index = _next++;
            var timeoutSec = Math.Max(1, (int)Math.Ceiling(command.Timeout.TotalSeconds));
            var maxLogBytes = Limits.MaxLogKb * 1024L;
            var maxReportBytes = Limits.MaxReportMb * 1024L * 1024L;
            var reportB64 = string.IsNullOrWhiteSpace(command.ReportPath)
                ? "-"
                : Convert.ToBase64String(Encoding.UTF8.GetBytes(command.ReportPath.Replace('\\', '/').TrimStart('/')));

            var runnerArgs = new List<string>
            {
                "run",
                index.ToString(CultureInfo.InvariantCulture),
                timeoutSec.ToString(CultureInfo.InvariantCulture),
                maxLogBytes.ToString(CultureInfo.InvariantCulture),
                maxReportBytes.ToString(CultureInfo.InvariantCulture),
                reportB64,
            };
            runnerArgs.AddRange(command.Args);

            var sw = Stopwatch.StartNew();
            ProcessOutcome exec;
            try
            {
                exec = await ExecRunnerAsync(runnerArgs, command.Timeout + owner._commandGrace, ct);
            }
            catch (OperationCanceledException)
            {
                await StopCurrentAsync(CancellationToken.None);
                _needsRestart = true;
                throw;
            }

            if (exec.TimedOut)
            {
                await StopCurrentAsync(ct);
                _needsRestart = true;
                return new GateCommandResult
                {
                    Termination = GateTermination.TimedOut,
                    Output = $"[tokonomy] '{command.Name}' did not finish within {command.Timeout.TotalSeconds:0}s; container destroyed",
                    Duration = sw.Elapsed,
                };
            }

            RejectLinksInOutput();
            var output = ReadOut($"{index}.log", maxLogBytes + 64 * 1024) ?? "";
            if (command.LogFile is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(command.LogFile))!);
                File.WriteAllText(command.LogFile, output);
            }

            string? report = null;
            if (command.ReportPath is not null && command.ReportDestination is not null)
            {
                if (File.Exists(command.ReportDestination))
                {
                    File.Delete(command.ReportDestination);
                }

                var copied = Guarded(() => WorktreeGuard.CopyFileOut(_out, $"{index}.report", command.ReportDestination, maxReportBytes));
                if (copied < 0)
                {
                    output += $"\n[tokonomy] the test report exceeds {Limits.MaxReportMb} MB and was ignored";
                }

                report = copied > 0 ? command.ReportDestination : null;
            }

            var status = ReadStatus(index);
            var termination = status switch
            {
                null => GateTermination.ProtocolViolation,
                { NotFound: true } => GateTermination.NotFound,
                { TimedOut: true } => GateTermination.TimedOut,
                _ => GateTermination.Completed,
            };

            var exit = status?.Exit;
            if (termination == GateTermination.Completed && exit == 0 && exec.ExitCode != 0)
            {
                termination = GateTermination.ProtocolViolation;
                output += $"\n[tokonomy] command reported success but container returned exit code {exec.ExitCode}; treated as a failure";
            }

            if (status is null)
            {
                output += $"\n[tokonomy] no valid status came back from the container (exit {exec.ExitCode}); treated as a failure. {ReadOut("runner-error.log") ?? Short(exec)}";
            }

            return new GateCommandResult
            {
                Termination = termination,
                ExitCode = exit,
                Output = output.Trim(),
                ReportFile = report,
                Duration = sw.Elapsed,
            };
        }

        public async Task<string?> ExportDependenciesAsync(string destination, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_destroyed, this);
            var exec = await ExecRunnerAsync(["export"], ExportTimeout, ct);
            RejectLinksInOutput();
            if (!exec.Succeeded)
            {
                throw new GateEnvironmentException($"archiving container dependencies failed (exit {exec.ExitCode}): {ReadOut("export.log") ?? Short(exec)}");
            }

            if (File.Exists(destination))
            {
                File.Delete(destination);
            }

            var copied = Guarded(() => WorktreeGuard.CopyFileOut(_out, ContainerRunnerScript.DependencyArchive, destination, Limits.MaxDependenciesMb * 1024L * 1024));
            return copied switch
            {
                null => throw new GateEnvironmentException("prepare produced no dependency archive"),
                < 0 => throw new GateSecurityException($"the dependency archive exceeds gate_execution.artifact_limits.max_dependencies_mb ({Limits.MaxDependenciesMb} MB)"),
                _ => destination,
            };
        }

        public async Task<string?> DestroyAsync(bool failed = false)
        {
            if (_destroyed)
            {
                return null;
            }

            _destroyed = true;
            var problem = await StopCurrentAsync(CancellationToken.None);
            if (problem is not null)
            {
                return problem;
            }

            if (failed && owner._config.CleanupPolicy == GateExecutionConfig.CleanupKeepOnFailure)
            {
                File.WriteAllText(Path.Combine(_record.Directory, "kept"), "kept for inspection (gate_execution.cleanup_policy: keep-on-failure)");
                return $"kept {_record.Directory} for inspection (keep-on-failure)";
            }

            return owner._store.Delete(_record);
        }

        public async ValueTask DisposeAsync() => await DestroyAsync();

        private Task<ProcessOutcome> ExecRunnerAsync(IReadOnlyList<string> runnerArgs, TimeSpan timeout, CancellationToken ct) =>
            owner.RunRuntimeAsync(runtime, ["exec", _record.SandboxId!, "/bin/sh", $"{ContainerRunnerScript.ContainerControl}/runner.sh", .. runnerArgs], timeout, ct);

        private async Task<string?> StopCurrentAsync(CancellationToken ct)
        {
            if (_record.SandboxId is not { } cid)
            {
                return null;
            }

            var problem = await owner.StopContainerAsync(runtime, cid, ct);
            if (problem is null)
            {
                _record = _record with { SandboxId = null };
                if (Directory.Exists(_record.Directory))
                {
                    owner._store.Save(_record);
                }
            }

            return problem;
        }

        private void RejectLinksInOutput()
        {
            var links = WorktreeGuard.FindLinks(_out);
            if (links.Count == 0)
            {
                return;
            }

            WorktreeGuard.Unlink(links);
            throw new GateSecurityException(
                $"the container created link(s) in its results folder ({string.Join(", ", links.Take(3).Select(l => $"{l.RelativePath} -> {l.Target}"))}); nothing from it is used");
        }

        private string? ReadOut(string name, long maxBytes = 64 * 1024) =>
            Guarded(() => WorktreeGuard.ReadAllText(_out, name, maxBytes));

        private Status? ReadStatus(int index)
        {
            try
            {
                var text = ReadOut($"{index}.status.json");
                var status = text is null ? null : JsonSerializer.Deserialize<Status>(text);
                return status is not null && status.Nonce == _nonce && status.Index == index ? status : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static T Guarded<T>(Func<T> read)
        {
            try
            {
                return read();
            }
            catch (WorktreeEscapeException ex)
            {
                throw new GateSecurityException($"unsafe file in container results: {ex.Message}");
            }
        }

        private static void EnsureOutputWritableOnUnix(string outDir)
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                File.SetUnixFileMode(outDir,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
            }
            catch (IOException)
            {
            }
        }

        private sealed record Status(
            [property: JsonPropertyName("nonce")] string Nonce,
            [property: JsonPropertyName("index")] int Index,
            [property: JsonPropertyName("exit")] int? Exit,
            [property: JsonPropertyName("timedOut")] bool TimedOut,
            [property: JsonPropertyName("notFound")] bool NotFound);
    }
}
