using System.Text.RegularExpressions;
using Spectre.Console;
using Spectre.Console.Cli;
using Tokonomy.Cli.Infrastructure;
using Tokonomy.Core.Config;
using Tokonomy.Llm.Providers;
using Tokonomy.Runtime.Config;
using Tokonomy.Runtime.Executors;
using Tokonomy.Runtime.Gates.Isolation;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Process;

namespace Tokonomy.Cli.Commands;

public sealed class DoctorSettings : CommonSettings
{
    [CommandOption("--remove-leftover-gate-environments")]
    [System.ComponentModel.Description("Stop Windows Sandbox environments left by crashed runs and delete their folders (including ones kept by cleanup_policy: keep-on-failure). Sandboxes Tokonomy did not start are never touched.")]
    public bool RemoveLeftoverGateEnvironments { get; init; }
}

public sealed partial class DoctorCommand(IAnsiConsole console, IProcessRunner runner) : AsyncCommand<DoctorSettings>
{
    private enum Level
    {
        Ok,
        Warn,
        Fail,
    }

    private sealed record Check(string Area, string Name, Level Level, string Detail);

    public override async Task<int> ExecuteAsync(CommandContext context, DoctorSettings settings, CancellationToken cancellationToken)
    {
        var checks = new List<Check>();
        var cwd = Directory.GetCurrentDirectory();

        checks.Add(await VersionCheck("tools", "git", ["git", "--version"], cwd, null, required: true, cancellationToken));

        checks.Add(Core.Net.ProxySettings.Current.IsActive
            ? new("network", "proxy", Level.Ok, "on: " + Core.Net.ProxySettings.Current.Display + " (tokonomy proxy test)")
            : new("network", "proxy", Level.Ok, "off (direct connections)"));

        var dir = settings.Config ?? ConfigLoader.FindConfigDirectory(cwd);
        if (dir is null)
        {
            checks.Add(new("config", TokonomyConfig.DirectoryName, Level.Fail, "not found; run `tokonomy init`"));
            return Render(checks, settings.Json);
        }

        var config = ConfigLoader.Load(dir);
        foreach (var issue in config.Issues)
        {
            checks.Add(new("config", Path.GetFileName(issue.File), issue.Severity == Severity.Error ? Level.Fail : Level.Warn,
                (issue.Line is { } l ? $"line {l}: " : "") + issue.Message));
        }

        if (config.HasErrors)
        {
            return Render(checks, settings.Json);
        }

        checks.Add(new("config", TokonomyConfig.DirectoryName, Level.Ok, config.ConfigDirectory));
        checks.AddRange(await ConfigChecksAsync(config, settings.RemoveLeftoverGateEnvironments, cancellationToken));
        return Render(checks, settings.Json);
    }

    /// <summary>
    /// The checks `tokonomy build` runs before it spends anything: every Fail (and every warning) as one readable line.
    /// </summary>
    internal async Task<(IReadOnlyList<string> Failures, IReadOnlyList<string> Warnings)> PreflightAsync(TokonomyConfig config, CancellationToken cancellationToken)
    {
        var checks = await ConfigChecksAsync(config, false, cancellationToken);
        static string Line(Check c) => $"{c.Area}: {c.Name} - {c.Detail}";
        return (checks.Where(c => c.Level == Level.Fail).Select(Line).ToList(), checks.Where(c => c.Level == Level.Warn).Select(Line).ToList());
    }

    private async Task<List<Check>> ConfigChecksAsync(TokonomyConfig config, bool removeGateEnvs, CancellationToken cancellationToken)
    {
        var checks = new List<Check>();
        var repo = config.RepoRoot;
        var policy = config.Policy;

        // Executor.
        var execName = policy.Executors.Default;
        var exec = config.Executors.Executors[execName];
        if (exec.VersionCmd.Count > 0)
        {
            var check = await VersionCheck("executor", execName, exec.VersionCmd, repo, exec.TestedVersion, required: true, cancellationToken);
            checks.Add(check);
        }
        else
        {
            var found = ExecutableResolver.TryResolve(exec.Cmd[0], repo);
            checks.Add(new("executor", execName, found is null ? Level.Fail : Level.Ok, found ?? $"'{exec.Cmd[0]}' not on PATH"));
        }

        if (!string.IsNullOrWhiteSpace(policy.Executors.Strong) && policy.Executors.Strong != execName)
        {
            var strongExec = config.Executors.Executors[policy.Executors.Strong];
            var strongFound = ExecutableResolver.TryResolve(strongExec.Cmd[0], repo);
            checks.Add(new("executor", $"{policy.Executors.Strong} (strong model alone)", strongFound is null ? Level.Fail : Level.Ok,
                strongFound ?? $"'{strongExec.Cmd[0]}' not found"));
        }

        if (!exec.Capabilities.Headless)
        {
            checks.Add(new("executor", "headless", Level.Fail, $"{execName} does not declare headless support"));
        }

        if (Tokonomy.Runtime.Executors.ConfigExecutor.IsAgy(exec))
        {
            checks.AddRange(await AgyChecks(exec, policy, repo, cancellationToken));
        }

        if (!string.IsNullOrEmpty(policy.Models.Worker) && !exec.Capabilities.ModelOverride)
        {
            checks.Add(new("executor", "model override", Level.Warn,
                $"{execName} cannot take a model override; models.worker will be ignored"));
        }

        if (!exec.Capabilities.ProxyRoutable && !exec.Capabilities.ReportsTokens)
        {
            checks.Add(new("executor", "metering", Level.Warn, "worker cost will be recorded as estimated"));
        }

        // Architect (the strong model): a CLI login or an API key.
        var architectKind = policy.ArchitectProvider.Kind;
        var cliArchitect = architectKind is ArchitectProviderConfig.ClaudeCliKind or ArchitectProviderConfig.AgyCliKind or ArchitectProviderConfig.CodexCliKind;
        if (cliArchitect)
        {
            var cmd = policy.ArchitectProvider.CommandOrDefault;
            var found = ExecutableResolver.TryResolve(cmd, repo);
            var what = architectKind == ArchitectProviderConfig.AgyCliKind ? "Antigravity CLI" : architectKind == ArchitectProviderConfig.CodexCliKind ? "Codex CLI" : "Claude Code CLI";
            checks.Add(new("architect", cmd, found is null ? Level.Fail : Level.Ok,
                found is null ? $"'{cmd}' not found ({what} is not installed or not on PATH)" : $"{what} (cost recorded as estimated)"));
        }

        // Provider keys: report presence only, never the value. One per role that uses an API.
        var keyChecks = new List<(string Variable, string Role)>();
        if (!cliArchitect)
        {
            keyChecks.Add((policy.ArchitectProvider.EffectiveProvider(policy.Provider).ApiKeyEnv, "strong model"));
        }

        if (exec.Capabilities.ProxyRoutable)
        {
            keyChecks.Add((policy.Provider.ApiKeyEnv, "worker"));
        }

        foreach (var (variable, role) in keyChecks.DistinctBy(k => k.Variable, StringComparer.OrdinalIgnoreCase))
        {
            var set = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable));
            checks.Add(new("provider", variable, set ? Level.Ok : Level.Fail, set ? $"set ({role})" : $"not set ({role})"));
        }

        if (keyChecks.Count == 0)
        {
            checks.Add(new("provider", "API key", Level.Ok, "not needed: both roles use CLI logins"));
        }

        // Prices.
        var prices = PriceTable.Load(Path.Combine(config.ConfigDirectory, TokonomyConfig.PricesFile));
        var (archModel, _) = EffortOverrides.EffectiveArchitect(policy);
        var (workerModel, _) = EffortOverrides.EffectiveWorker(config);
        foreach (var (role, model) in new[] { ("architect", archModel), ("worker", workerModel) })
        {
            if (!string.IsNullOrEmpty(model))
            {
                checks.Add(new("prices", $"{role}: {model}", prices.Has(model) ? Level.Ok : Level.Warn,
                    prices.Has(model) ? "priced" : "no price in prices.yaml; cost will be estimated"));
            }
        }

        // Gate tools.
        foreach (var gate in policy.Gates.Where(g => g.Type == GateConfig.CommandType))
        {
            var found = ExecutableResolver.TryResolve(gate.Cmd[0], repo);
            checks.Add(new("gates", gate.DisplayName, found is null ? Level.Fail : Level.Ok, found ?? $"'{gate.Cmd[0]}' not on PATH"));
        }

        checks.AddRange(await LiveWorkspaceChecksAsync(config, execName, exec, cancellationToken));
        checks.AddRange(await GateExecutionChecks(policy, repo, removeGateEnvs, cancellationToken));

        // Ledger.
        try
        {
            using var ledger = new SqliteLedger(config.LedgerPath);
            checks.Add(new("ledger", TokonomyConfig.LedgerFile, Level.Ok, $"schema v{ledger.SchemaVersion}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            checks.Add(new("ledger", TokonomyConfig.LedgerFile, Level.Fail, ex.Message));
        }

        if (OperatingSystem.IsWindows())
        {
            checks.Add(await LongPathsCheck(repo, cancellationToken));
        }

        return checks;
    }

    /// <summary>Checks specific to the Antigravity worker: the requested model exists, and write isolation is in place.</summary>
    private async Task<List<Check>> AgyChecks(ExecutorDefinition exec, Policy policy, string repo, CancellationToken ct)
    {
        var checks = new List<Check>();
        var model = ThinkingEfforts.TryResolveExecutor("antigravity", exec, policy.Models.Worker, policy.Models.WorkerEffort, false, out var resolved, out _, out _)
            ? resolved
            : policy.Models.Worker;
        if (!string.IsNullOrWhiteSpace(model) && ExecutableResolver.TryResolve(exec.Cmd[0], repo) is not null)
        {
            try
            {
                var outcome = await runner.RunAsync(new ProcessSpec { Args = [exec.Cmd[0], "models"], WorkingDirectory = repo, Timeout = TimeSpan.FromSeconds(60) }, ct);
                var offered = outcome.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(l => l.Split('\t')[0].Trim())
                    .Where(id => id.Length > 0 && !id.Contains(' '))
                    .ToList();
                if (!outcome.Succeeded || offered.Count == 0)
                {
                    checks.Add(new("worker model", model, Level.Warn, $"could not list models (exit {outcome.ExitCode}); the model is verified per run instead"));
                }
                else
                {
                    var found = offered.Contains(model, StringComparer.OrdinalIgnoreCase);
                    checks.Add(new("worker model", model, found ? Level.Ok : Level.Fail,
                        found ? "offered by `agy models`" : $"not offered by `agy models` ({string.Join(", ", offered)})"));
                }
            }
            catch (Exception ex) when (ex is ExecutableNotFoundException or IOException or InvalidOperationException)
            {
                checks.Add(new("worker model", model, Level.Warn, ex.Message));
            }
        }

        if (exec.Permissions.AllowAllCommands)
        {
            checks.Add(new("isolation", "worker commands", Level.Warn,
                "ALL SHELL COMMANDS ARE ALLOWED for the worker (permissions.allow_all_commands): it can do anything your user account can, including reading credential files and using the network"));
            if (!Tokonomy.Runtime.Executors.AllCommandsMode.IsSupported(exec))
            {
                checks.Add(new("isolation", "all commands", Level.Warn,
                    "this executor is not a CLI Tokonomy knows (claude, codex, agy, opencode): add all_commands_args to switch it to its no-restriction mode, or the setting has no effect"));
            }
        }
        else if (exec.Permissions.AllowGateCommands || exec.Permissions.Commands.Count > 0)
        {
            checks.Add(new("isolation", "worker commands", Level.Warn,
                "the worker may run shell commands; a command that runs repository code (tests, builds) runs code the worker wrote, with your privileges"));
        }

        return checks;
    }

    /// <summary>Where gates run, whether that works on this machine, and environments left behind by crashed runs.</summary>
    private async Task<List<Check>> GateExecutionChecks(Policy policy, string repo, bool remove, CancellationToken ct)
    {
        var checks = new List<Check>();
        var commands = GateExecutionFactory.Commands(policy).ToList();
        if (policy.GateExecution is not { } gx)
        {
            checks.Add(new("gate isolation", "provider", commands.Count > 0 ? Level.Fail : Level.Ok,
                commands.Count > 0 ? GateExecutionFactory.MissingSection : "not configured (no gate or prepare commands)"));
            return checks;
        }

        IGateExecutionProvider provider;
        try
        {
            provider = GateExecutionFactory.Create(gx, runner, repo, commands, policy.KeyVariables);
        }
        catch (GateIsolationUnavailableException ex)
        {
            checks.Add(new("gate isolation", gx.Provider, Level.Fail, ex.Message));
            return checks;
        }

        var status = await provider.CheckAsync(ct);
        checks.Add(new("gate isolation", provider.Name,
            !status.Available ? Level.Fail : provider.IsIsolated ? Level.Ok : Level.Warn,
            provider.IsIsolated ? status.Detail : "NOT ISOLATED: gates and prepare steps run code the worker wrote on this machine with your privileges"));
        if (!provider.IsIsolated)
        {
            var consented = Tokonomy.Runtime.Executors.ConsentsStore.HasHostGateConsent(Path.Combine(repo, TokonomyConfig.DirectoryName));
            checks.Add(new("gate isolation", "host-unsafe consent", consented ? Level.Warn : Level.Warn,
                consented ? "per-repo consent recorded in .tokonomy/consents.yaml (gates still run with host privileges)" : "not yet consented; first run will require HostGateConsent"));
        }

        if (gx.NetworkPolicy == GateExecutionConfig.NetworkFull)
        {
            checks.Add(new("gate isolation", "network", Level.Warn, "network_policy: full lets code under test reach the internet, your LAN and this machine's network services"));
        }

        if (provider is ContainerGateProvider container)
        {
            checks.Add(new("gate isolation", "container image", Level.Ok, $"{container.SelectedImage.Image} ({container.SelectedImage.Source})"));
            if (container.SelectedImage.Inspection.StrippedSettings.Count > 0)
            {
                checks.Add(new("gate isolation", "repo container stripped", Level.Warn,
                    $"stripped unsafe settings: {string.Join(", ", container.SelectedImage.Inspection.StrippedSettings)}"));
            }

            if (remove)
            {
                foreach (var note in await container.RecoverAsync(includeKept: true, ct))
                {
                    checks.Add(new("gate isolation", "leftover container", note.EndsWith(": removed", StringComparison.Ordinal) ? Level.Ok : Level.Warn, note));
                }
            }

            return checks;
        }

        if (provider is not WindowsSandboxProvider sandbox)
        {
            return checks;
        }

        foreach (var toolchain in sandbox.Toolchains)
        {
            checks.Add(new("gate isolation", "toolchain", Level.Ok, $"{toolchain.HostPath} -> {toolchain.SandboxPath} (read-only)"));
        }

        if (remove)
        {
            foreach (var note in await sandbox.RecoverAsync(includeKept: true, ct))
            {
                checks.Add(new("gate isolation", "leftover environment", note.EndsWith(": removed", StringComparison.Ordinal) ? Level.Ok : Level.Warn, note));
            }
        }
        else
        {
            var store = new GateEnvStore(GateEnvStore.DefaultRoot()!);
            var leftovers = store.List().Where(GateEnvStore.IsOrphaned).ToList();
            if (leftovers.Count > 0)
            {
                checks.Add(new("gate isolation", "leftover environments", Level.Warn,
                    $"{leftovers.Count} environment(s) from earlier runs in {store.Root} (e.g. {leftovers[0].EnvId}); remove them with `tokonomy doctor --remove-leftover-gate-environments`"));
            }
        }

        return checks;
    }

    private async Task<List<Check>> LiveWorkspaceChecksAsync(TokonomyConfig config, string execName, ExecutorDefinition exec, CancellationToken ct)
    {
        var checks = new List<Check>();
        var policy = config.Policy;
        if (policy.Isolation.WorkerReadAllow.Count > 0)
        {
            checks.Add(new("isolation", "worker_read_allow", Level.Warn,
                $"worker_read_allow opens {policy.Isolation.WorkerReadAllow.Count} ignored path/glob(s) for reading in the live workspace: {string.Join(", ", policy.Isolation.WorkerReadAllow.Take(5))}"));
        }

        var detectedVersion = await Tokonomy.Runtime.Executors.ExecutorVersionProbe.DetectAsync(runner, exec, config.RepoRoot, ct);
        var report = ExecutorVerificationStore.Evaluate(execName, exec, detectedVersion);
        if (report.IsVerifiedForLiveWorkspace)
        {
            checks.Add(new("isolation", $"executor verify ({execName})", Level.Ok, report.Reason));
        }
        else
        {
            var consented = ConsentsStore.HasExecutorConsent(config.ConfigDirectory, execName, report.DetectedVersion);
            var missing = $"can_deny_read={report.CanDenyRead}, can_deny_write={report.CanDenyWrite}";
            checks.Add(new("isolation", $"executor verify ({execName})", Level.Warn,
                $"{report.Reason} ({missing}){(consented ? " [per-repo consent recorded]" : "")}"));
        }

        return checks;
    }

    private async Task<Check> VersionCheck(string area, string name, List<string> cmd, string cwd, string? tested, bool required, CancellationToken ct)
    {
        try
        {
            var outcome = await runner.RunAsync(new ProcessSpec { Args = cmd, WorkingDirectory = cwd, Timeout = TimeSpan.FromSeconds(20) }, ct);
            var text = (outcome.Stdout + outcome.Stderr).Trim();
            var version = VersionRegex().Match(text) is { Success: true } m ? m.Value : text.Split('\n')[0];
            if (!outcome.Succeeded)
            {
                return new(area, name, required ? Level.Fail : Level.Warn, $"exit {outcome.ExitCode}: {Truncate(text)}");
            }

            if (tested is not null && !string.Equals(version, tested, StringComparison.Ordinal))
            {
                return new(area, name, Level.Warn, $"{version} (adapter tested with {tested})");
            }

            return new(area, name, Level.Ok, tested is null && area == "executor" ? $"{version} (adapter version not pinned)" : version);
        }
        catch (ExecutableNotFoundException)
        {
            return new(area, name, required ? Level.Fail : Level.Warn, $"'{cmd[0]}' not on PATH");
        }
    }

    private async Task<Check> LongPathsCheck(string repo, CancellationToken ct)
    {
        try
        {
            var outcome = await runner.RunAsync(
                new ProcessSpec { Args = ["git", "config", "--get", "core.longpaths"], WorkingDirectory = repo, Timeout = TimeSpan.FromSeconds(10) }, ct);
            return outcome.Stdout.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)
                ? new("tools", "git core.longpaths", Level.Ok, "true")
                : new("tools", "git core.longpaths", Level.Warn, "not enabled; worktrees with deep paths may fail (git config --global core.longpaths true)");
        }
        catch (ExecutableNotFoundException)
        {
            return new("tools", "git core.longpaths", Level.Warn, "git not found");
        }
    }

    private int Render(List<Check> checks, bool json)
    {
        var failed = checks.Any(c => c.Level == Level.Fail);
        if (json)
        {
            Output.Json(console, new { ok = !failed, checks });
            return failed ? ExitCodes.Failed : ExitCodes.Ok;
        }

        var table = new Table().Border(TableBorder.Rounded).AddColumns("", "Area", "Check", "Detail");
        foreach (var c in checks)
        {
            var mark = c.Level switch { Level.Ok => "[green]ok[/]", Level.Warn => "[yellow]warn[/]", _ => "[red]FAIL[/]" };
            table.AddRow(mark, Markup.Escape(c.Area), Markup.Escape(c.Name), Markup.Escape(c.Detail));
        }

        console.Write(table);
        console.MarkupLine(failed ? "[red]Some checks failed.[/]" : "[green]All required checks passed.[/]");
        return failed ? ExitCodes.Failed : ExitCodes.Ok;
    }

    private static string Truncate(string s) => s.Length <= 120 ? s : s[..117] + "...";

    [GeneratedRegex(@"\d+\.\d+(\.\d+)?([-+][0-9A-Za-z.\-]+)?")]
    private static partial Regex VersionRegex();
}
