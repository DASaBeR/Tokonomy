using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Spectre.Console;
using Spectre.Console.Cli;
using Tokonomy.Core.Config;
using Tokonomy.Runtime.Config;

namespace Tokonomy.Cli.Infrastructure;

public static class ExitCodes
{
    public const int Ok = 0;
    public const int Failed = 1;
    public const int Usage = 2;
    public const int ConfigError = 3;
    public const int NotImplemented = 64;
}

/// <summary>Process exit codes returned by <c>run</c> and <c>build</c> executions.</summary>
public enum RunExitCode
{
    Completed = 0,
    Failed = 1,
    CompletedWithBlocked = 2,
    StoppedNeedsInput = 3,
}

/// <summary>Maps a <see cref="Tokonomy.Core.Model.RunStatus"/> to its <see cref="RunExitCode"/>.</summary>
public static class RunExitCodeMapper
{
    public static RunExitCode FromStatus(Tokonomy.Core.Model.RunStatus status) => status switch
    {
        Tokonomy.Core.Model.RunStatus.Pass => RunExitCode.Completed,
        Tokonomy.Core.Model.RunStatus.PassWithBlocked => RunExitCode.CompletedWithBlocked,
        Tokonomy.Core.Model.RunStatus.AwaitingDecision => RunExitCode.StoppedNeedsInput,
        _ => RunExitCode.Failed,
    };
}

/// <summary>Options shared by every command.</summary>
public class CommonSettings : CommandSettings
{
    [CommandOption("-c|--config <DIR>")]
    [Description("Path to the .tokonomy directory. Defaults to the nearest one at or above the current directory.")]
    public string? Config { get; init; }

    [CommandOption("-v|--verbose")]
    [Description("Show detailed output.")]
    public bool Verbose { get; init; }

    [CommandOption("--json")]
    [Description("Write machine-readable JSON to stdout.")]
    public bool Json { get; init; }
}

internal static class Output
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static void Json<T>(IAnsiConsole console, T value) =>
        console.Profile.Out.Writer.WriteLine(JsonSerializer.Serialize(value, JsonOptions));

    public static void Error(IAnsiConsole console, string message) =>
        console.MarkupLine($"[red]error:[/] {Markup.Escape(message)}");

    public static void Warn(IAnsiConsole console, string message) =>
        console.MarkupLine($"[yellow]warning:[/] {Markup.Escape(message)}");

    public static void Issues(IAnsiConsole console, IEnumerable<ConfigIssue> issues)
    {
        foreach (var issue in issues)
        {
            var color = issue.Severity == Severity.Error ? "red" : "yellow";
            console.MarkupLine($"[{color}]{Markup.Escape(issue.ToString())}[/]");
        }
    }
}

internal static class ConfigLocator
{
    /// <summary>Resolves and loads config, printing issues. Returns null (and sets an exit code) on failure.</summary>
    public static TokonomyConfig? LoadOrReport(IAnsiConsole console, CommonSettings settings, out int exitCode)
    {
        var dir = settings.Config ?? ConfigLoader.FindConfigDirectory(Directory.GetCurrentDirectory());
        if (dir is null || !Directory.Exists(dir))
        {
            Output.Error(console, $"No {TokonomyConfig.DirectoryName} directory found. Run `tokonomy init` in your repository first.");
            exitCode = ExitCodes.ConfigError;
            return null;
        }

        var config = ConfigLoader.Load(dir);
        if (config.HasErrors)
        {
            Output.Issues(console, config.Issues);
            exitCode = ExitCodes.ConfigError;
            return null;
        }

        if (settings.Verbose)
        {
            Output.Issues(console, config.Issues);
        }

        exitCode = ExitCodes.Ok;
        return config;
    }

    /// <summary>
    /// Like <see cref="LoadOrReport"/>, but a folder with no .tokonomy/ is set up on the spot (git repository, first commit,
    /// guided setup) instead of sending the user away to run commands and edit files first.
    /// </summary>
    public static async Task<(TokonomyConfig? Config, int Exit)> LoadOrSetupAsync(
        IAnsiConsole console, Tokonomy.Runtime.Process.IProcessRunner runner, CommonSettings settings, bool yes, CancellationToken ct, bool banner = true)
    {
        var found = settings.Config ?? ConfigLoader.FindConfigDirectory(Directory.GetCurrentDirectory());
        if (found is null || !Directory.Exists(found))
        {
            if (!yes && !Ui.IsInteractive(console))
            {
                Output.Error(console, $"No {TokonomyConfig.DirectoryName} directory found. Run `tokonomy init` first (add --yes to accept the defaults without questions).");
                return (null, ExitCodes.ConfigError);
            }

            var root = Directory.GetCurrentDirectory();
            if (banner)
            {
                Ui.Banner(console, "first-time setup for this folder");
            }

            Ui.Note(console, "First time in this folder: setting it up.");
            await Ui.EnsureRepoAsync(console, new Tokonomy.Runtime.Git.GitCli(runner), root, ct);
            if (await new SetupWizard(console, runner).RunAsync(root, new SetupOptions { Yes = yes }, ct) is null)
            {
                return (null, ExitCodes.Usage);
            }

            console.WriteLine();
        }

        var config = LoadOrReport(console, settings, out var exit);
        return (config, exit);
    }
}

internal static class EffortOverrides
{
    /// <summary>
    /// Validates and applies CLI <c>--strong-effort</c> / <c>--worker-effort</c> overrides on top of
    /// <paramref name="config"/>.<see cref="TokonomyConfig.Policy"/>. Precedence: CLI &gt; config &gt; provider default.
    /// </summary>
    public static bool ApplyAndValidate(
        TokonomyConfig config,
        string? strongEffortFlag,
        string? workerEffortFlag,
        bool strongModelOverriddenOnCli,
        bool workerModelOverriddenOnCli,
        bool willRunStrongExecutor,
        bool willRunCheapWorker,
        out string? error)
    {
        error = null;
        var policy = config.Policy;

        if (!ThinkingEfforts.TryParse(strongEffortFlag, out var cliStrongEffort))
        {
            error = $"--strong-effort must be low, medium, high, xhigh, or max (got '{strongEffortFlag}').";
            return false;
        }

        if (!ThinkingEfforts.TryParse(workerEffortFlag, out var cliWorkerEffort))
        {
            error = $"--worker-effort must be low, medium, high, xhigh, or max (got '{workerEffortFlag}').";
            return false;
        }

        // Strong role.
        var rawStrong = cliStrongEffort ?? policy.Models.ArchitectEffort;
        var allowRewriteStrongAgy = cliStrongEffort is not null && !strongModelOverriddenOnCli;
        if (!ThinkingEfforts.TryResolveArchitectProvider(
            policy.ArchitectProvider,
            policy.Models.Architect,
            rawStrong,
            allowRewriteStrongAgy,
            out var resolvedArchModel,
            out var effectiveArchEffort,
            out var archErr))
        {
            error = $"--strong-effort / models.architect_effort: {archErr}";
            return false;
        }

        if (willRunStrongExecutor)
        {
            var strongExecName = policy.Executors.For(strongModelDoesTheWork: true);
            if (config.Executors.Executors.TryGetValue(strongExecName, out var strongExecDef))
            {
                if (!ThinkingEfforts.TryResolveExecutor(
                    strongExecName,
                    strongExecDef,
                    policy.Models.Architect,
                    rawStrong,
                    allowRewriteStrongAgy,
                    out var resolvedStrongExecModel,
                    out var effectiveStrongExecEffort,
                    out var strongExecErr))
                {
                    error = $"--strong-effort / models.architect_effort: {strongExecErr}";
                    return false;
                }

                if (ThinkingEfforts.IsAgyExecutor(strongExecDef))
                {
                    resolvedArchModel = resolvedStrongExecModel;
                    effectiveArchEffort = effectiveStrongExecEffort;
                }
            }
        }

        if (policy.ArchitectProvider.Kind == ArchitectProviderConfig.AgyCliKind ||
            (willRunStrongExecutor && config.Executors.Executors.TryGetValue(policy.Executors.For(true), out var se) && ThinkingEfforts.IsAgyExecutor(se)))
        {
            policy.Models.Architect = resolvedArchModel;
            policy.Models.ArchitectEffort = null;
        }
        else
        {
            policy.Models.ArchitectEffort = effectiveArchEffort;
        }

        // Cheap worker role. Validate whenever cheap worker will run OR when --worker-effort was passed explicitly.
        if (willRunCheapWorker || cliWorkerEffort is not null)
        {
            var rawWorker = cliWorkerEffort ?? policy.Models.WorkerEffort;
            var allowRewriteWorkerAgy = cliWorkerEffort is not null && !workerModelOverriddenOnCli;
            var cheapExecName = policy.Executors.Default;
            if (config.Executors.Executors.TryGetValue(cheapExecName, out var cheapExecDef))
            {
                if (!ThinkingEfforts.TryResolveExecutor(
                    cheapExecName,
                    cheapExecDef,
                    policy.Models.Worker,
                    rawWorker,
                    allowRewriteWorkerAgy,
                    out var resolvedWorkerModel,
                    out var effectiveWorkerEffort,
                    out var workerErr))
                {
                    error = $"--worker-effort / models.worker_effort: {workerErr}";
                    return false;
                }

                if (ThinkingEfforts.IsAgyExecutor(cheapExecDef))
                {
                    policy.Models.Worker = resolvedWorkerModel;
                    policy.Models.WorkerEffort = null;
                }
                else
                {
                    policy.Models.WorkerEffort = effectiveWorkerEffort;
                }
            }
        }

        return true;
    }

    public static (string? ArchitectEffort, string? WorkerEffort) EffectiveEfforts(TokonomyConfig config)
    {
        var policy = config.Policy;
        var (_, archEffort) = EffectiveArchitect(policy);
        var (_, workerEffort) = EffectiveWorker(config);
        return (archEffort, workerEffort);
    }

    public static (string Model, string? Effort) EffectiveArchitect(Policy policy)
    {
        if (ThinkingEfforts.TryResolveArchitectProvider(
            policy.ArchitectProvider,
            policy.Models.Architect,
            policy.Models.ArchitectEffort,
            allowRewriteAgySuffix: true,
            out var model,
            out var effort,
            out _))
        {
            return (model, effort);
        }

        return (policy.Models.Architect, policy.Models.ArchitectEffort);
    }

    public static (string Model, string? Effort) EffectiveWorker(TokonomyConfig config)
    {
        var policy = config.Policy;
        if (config.Executors.Executors.TryGetValue(policy.Executors.Default, out var execDef) &&
            ThinkingEfforts.TryResolveExecutor(
                policy.Executors.Default,
                execDef,
                policy.Models.Worker,
                policy.Models.WorkerEffort,
                allowRewriteAgySuffix: true,
                out var model,
                out var effort,
                out _))
        {
            return (model, effort);
        }

        return (policy.Models.Worker, policy.Models.WorkerEffort);
    }
}
