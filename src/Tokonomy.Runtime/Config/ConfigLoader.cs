using Tokonomy.Core.Config;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Tokonomy.Runtime.Config;

public enum Severity
{
    Warning,
    Error,
}

public sealed record ConfigIssue(Severity Severity, string File, int? Line, string Message)
{
    public override string ToString() =>
        $"{(Severity == Severity.Error ? "error" : "warning")}: {Path.GetFileName(File)}{(Line is { } l ? $":{l}" : "")}: {Message}";
}

/// <summary>Loaded and validated <c>.tokonomy/</c> configuration.</summary>
public sealed class TokonomyConfig
{
    public const string DirectoryName = ".tokonomy";
    public const string PolicyFile = "policy.yaml";
    public const string ExecutorsFileName = "executors.yaml";
    public const string PricesFile = "prices.yaml";
    public const string LedgerFile = "ledger.db";

    public required string ConfigDirectory { get; init; }
    public required Policy Policy { get; init; }
    public required ExecutorsFile Executors { get; init; }
    public required IReadOnlyList<ConfigIssue> Issues { get; init; }

    /// <summary>The repository root (parent of <c>.tokonomy/</c>).</summary>
    public string RepoRoot => Path.GetDirectoryName(Path.GetFullPath(ConfigDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))!;

    public string LedgerPath => Path.Combine(ConfigDirectory, LedgerFile);

    public bool HasErrors => Issues.Any(i => i.Severity == Severity.Error);
}

public static class ConfigLoader
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .Build();

    /// <summary>Finds <c>.tokonomy/</c> in <paramref name="startDirectory"/> or any parent.</summary>
    public static string? FindConfigDirectory(string startDirectory)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(startDirectory)); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, TokonomyConfig.DirectoryName);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public static TokonomyConfig Load(string configDirectory)
    {
        // Always absolute: run artifacts live under it, and a worker runs with the worktree as its working directory, so
        // a path like examples/.tokonomy/runs/... would not exist for it.
        configDirectory = Path.GetFullPath(configDirectory);
        var issues = new List<ConfigIssue>();
        var policyPath = Path.Combine(configDirectory, TokonomyConfig.PolicyFile);
        var executorsPath = Path.Combine(configDirectory, TokonomyConfig.ExecutorsFileName);

        var policy = Parse<Policy>(policyPath, issues) ?? new Policy();
        var executors = Parse<ExecutorsFile>(executorsPath, issues) ?? new ExecutorsFile();

        if (!issues.Any(i => i.Severity == Severity.Error))
        {
            issues.AddRange(Validate(policy, policyPath));
            issues.AddRange(Validate(executors, executorsPath));
            if (!string.IsNullOrWhiteSpace(policy.Executors.Strong) && !executors.Executors.ContainsKey(policy.Executors.Strong))
            {
                issues.Add(new ConfigIssue(Severity.Error, executorsPath, null,
                    $"executors.strong '{policy.Executors.Strong}' is not defined in {TokonomyConfig.ExecutorsFileName}."));
            }

            if (!executors.Executors.ContainsKey(policy.Executors.Default))
            {
                issues.Add(new(Severity.Error, policyPath, null,
                    $"executors.default '{policy.Executors.Default}' is not defined in {TokonomyConfig.ExecutorsFileName}."));
            }

            issues.AddRange(ValidateEffortsAgainstConnections(policy, executors, policyPath));
        }

        return new TokonomyConfig { ConfigDirectory = configDirectory, Policy = policy, Executors = executors, Issues = issues };
    }

    internal static T? Parse<T>(string path, List<ConfigIssue> issues)
        where T : class
    {
        if (!File.Exists(path))
        {
            issues.Add(new(Severity.Error, path, null, "file not found (run `tokonomy init`)."));
            return null;
        }

        try
        {
            return Deserializer.Deserialize<T>(File.ReadAllText(path)) ?? Activator.CreateInstance<T>();
        }
        catch (YamlException ex)
        {
            var message = ex.InnerException?.Message ?? ex.Message;
            if (message.Contains("Property 'worktree_root'", StringComparison.Ordinal))
            {
                message = "isolation.worktree_root was removed: Tokonomy now edits in place on branch tokonomy/<run-id>. Remove this key from policy.yaml.";
            }
            else if (message.Contains("Property 'keep_worktree'", StringComparison.Ordinal))
            {
                message = "isolation.keep_worktree was removed: Tokonomy now edits in place on branch tokonomy/<run-id>. Remove this key from policy.yaml.";
            }

            issues.Add(new(Severity.Error, path, (int)ex.Start.Line, StripMark(message)));
            return null;
        }
    }

    public static IEnumerable<ConfigIssue> Validate(Policy policy, string file)
    {
        ArgumentNullException.ThrowIfNull(policy);

        if (string.IsNullOrWhiteSpace(policy.Models.Architect))
        {
            yield return new(Severity.Warning, file, null, "models.architect is not set; `plan` and `run` will refuse to start.");
        }

        if (string.IsNullOrWhiteSpace(policy.Models.Worker))
        {
            yield return new(Severity.Warning, file, null, "models.worker is not set; `run` will refuse to start.");
        }

        if (!ThinkingEfforts.TryParse(policy.Models.ArchitectEffort, out _))
        {
            yield return new(Severity.Error, file, null,
                $"models.architect_effort '{policy.Models.ArchitectEffort}' must be low, medium, high, xhigh, or max.");
        }

        if (!ThinkingEfforts.TryParse(policy.Models.WorkerEffort, out _))
        {
            yield return new(Severity.Error, file, null,
                $"models.worker_effort '{policy.Models.WorkerEffort}' must be low, medium, high, xhigh, or max.");
        }

        if (!Uri.TryCreate(policy.Provider.BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
        {
            yield return new(Severity.Error, file, null, $"provider.base_url '{policy.Provider.BaseUrl}' is not an http(s) URL.");
        }

        if (string.IsNullOrWhiteSpace(policy.Provider.ApiKeyEnv))
        {
            yield return new(Severity.Error, file, null, "provider.api_key_env must name an environment variable.");
        }
        else if (LooksLikeSecret(policy.Provider.ApiKeyEnv))
        {
            yield return new(Severity.Error, file, null,
                "provider.api_key_env looks like an API key. Put the *name* of an environment variable here, never the key.");
        }

        if (policy.ArchitectProvider.Kind is not (ArchitectProviderConfig.ApiKind or ArchitectProviderConfig.ClaudeCliKind or ArchitectProviderConfig.AgyCliKind or ArchitectProviderConfig.CodexCliKind))
        {
            yield return new(Severity.Error, file, null,
                $"architect_provider.kind '{policy.ArchitectProvider.Kind}' is not supported; use '{ArchitectProviderConfig.ApiKind}', '{ArchitectProviderConfig.ClaudeCliKind}', '{ArchitectProviderConfig.AgyCliKind}' or '{ArchitectProviderConfig.CodexCliKind}'.");
        }

        if (!string.IsNullOrWhiteSpace(policy.ArchitectProvider.BaseUrl) &&
            (!Uri.TryCreate(policy.ArchitectProvider.BaseUrl, UriKind.Absolute, out var architectUri) || (architectUri.Scheme != "https" && architectUri.Scheme != "http")))
        {
            yield return new(Severity.Error, file, null, $"architect_provider.base_url '{policy.ArchitectProvider.BaseUrl}' is not an http(s) URL.");
        }

        if (policy.ArchitectProvider.ApiKeyEnv is { Length: > 0 } architectKey && LooksLikeSecret(architectKey))
        {
            yield return new(Severity.Error, file, null,
                "architect_provider.api_key_env looks like an API key. Put the *name* of an environment variable here, never the key.");
        }

        if (policy.Acceptance.Enabled)
        {
            if (Tokonomy.Core.Planning.AcceptancePaths.Normalize(policy.Acceptance.Dir, policy.Acceptance.Dir + "/x") is null)
            {
                yield return new(Severity.Error, file, null, "acceptance.dir must be a relative directory inside the repository (for example 'acceptance').");
            }

            if (policy.Acceptance.TimeoutSeconds <= 0)
            {
                yield return new(Severity.Error, file, null, "acceptance.timeout_seconds must be positive.");
            }
        }

        for (var i = 0; i < policy.Gates.Count; i++)
        {
            var gate = policy.Gates[i];
            switch (gate.Type)
            {
                case GateConfig.CommandType when gate.Cmd.Count == 0 || string.IsNullOrWhiteSpace(gate.Cmd[0]):
                    yield return new(Severity.Error, file, null, $"gates[{i}]: command gate needs a non-empty cmd array.");
                    break;
                case GateConfig.CommandType when gate.Cmd.Count == 1 && gate.Cmd[0].Contains(' '):
                    yield return new(Severity.Warning, file, null,
                        $"gates[{i}]: cmd '{gate.Cmd[0]}' looks like a shell string. Use an argument array, e.g. [\"ruff\", \"check\", \".\"].");
                    break;
                case GateConfig.CommandType or GateConfig.LockedRegionsType:
                    break;
                default:
                    yield return new(Severity.Error, file, null, $"gates[{i}]: unknown type '{gate.Type}' (expected command or locked_regions).");
                    break;
            }

            if (gate.TimeoutSeconds <= 0)
            {
                yield return new(Severity.Error, file, null, $"gates[{i}]: timeout_seconds must be positive.");
            }
        }

        foreach (var allow in policy.Isolation.WorkerReadAllow)
        {
            if (string.IsNullOrWhiteSpace(allow) || Path.IsPathRooted(allow) || allow.Contains("..", StringComparison.Ordinal))
            {
                yield return new(Severity.Error, file, null, $"isolation.worker_read_allow entry '{allow}' must be a relative path or glob inside the repository.");
            }
            else if (allow.Replace('\\', '/').TrimStart('/') is var norm &&
                     (norm.StartsWith(".git", StringComparison.OrdinalIgnoreCase) || norm.StartsWith(".tokonomy", StringComparison.OrdinalIgnoreCase)))
            {
                yield return new(Severity.Error, file, null, $"isolation.worker_read_allow entry '{allow}' cannot open .git or .tokonomy.");
            }
        }

        foreach (var issue in ValidateGateExecution(policy, file))
        {
            yield return issue;
        }

        var e = policy.Escalation;
        if (e.MaxRetriesPerUnit < 0)
        {
            yield return new(Severity.Error, file, null, "escalation.max_retries_per_unit must be >= 0.");
        }

        if (e.MaxTakeoversPerUnit < 0)
        {
            yield return new(Severity.Error, file, null, "escalation.max_takeovers_per_unit must be >= 0.");
        }

        if (e.MaxDiffLines <= 0)
        {
            yield return new(Severity.Error, file, null, "escalation.max_diff_lines must be positive.");
        }

        if (e.WorkerTimeoutSeconds <= 0)
        {
            yield return new(Severity.Error, file, null, "escalation.worker_timeout_seconds must be positive.");
        }

        var p = policy.Planning;
        if (p.MaxRevisionRounds is < 0 or > 3)
        {
            yield return new(Severity.Error, file, null, "planning.max_revision_rounds must be between 0 and 3.");
        }

        if (p.MaxInspectFiles is < 0 or > 40)
        {
            yield return new(Severity.Error, file, null, "planning.max_inspect_files must be between 0 and 40.");
        }

        if (p.MaxContextChars < 5_000)
        {
            yield return new(Severity.Error, file, null, "planning.max_context_chars must be at least 5000.");
        }

        var s = policy.Supervision;
        foreach (var (key, value) in new[]
                 {
                     ("max_interventions_per_unit", s.MaxInterventionsPerUnit), ("max_interventions_per_run", s.MaxInterventionsPerRun),
                     ("max_splits_per_run", s.MaxSplitsPerRun), ("max_plan_revisions", s.MaxPlanRevisions),
                 }.Where(x => x.Item2 < 0))
        {
            yield return new(Severity.Error, file, null, $"supervision.{key} must be >= 0.");
        }

        var r = policy.Review;
        if (r.Mode is not (ReviewConfig.Off or ReviewConfig.Risk or ReviewConfig.Always))
        {
            yield return new(Severity.Error, file, null, $"review.mode '{r.Mode}' must be off, risk or always.");
        }

        if (r.ArchitectChanges is not (ReviewConfig.Off or ReviewConfig.Risk or ReviewConfig.Always))
        {
            yield return new(Severity.Error, file, null, $"review.architect_changes '{r.ArchitectChanges}' must be off, risk or always.");
        }

        if (r.OnUnavailable is not (ReviewConfig.OnUnavailableAccept or ReviewConfig.OnUnavailableFail))
        {
            yield return new(Severity.Error, file, null, $"review.on_unavailable '{r.OnUnavailable}' must be accept or fail.");
        }

        if (r.MaxChangeRequestsPerUnit < 0 || r.MediumRiskDiffLines <= 0)
        {
            yield return new(Severity.Error, file, null, "review.max_change_requests_per_unit must be >= 0 and review.medium_risk_diff_lines positive.");
        }

        if (r.MaxChunkChars <= 0 || r.MaxChunksPerReview <= 0)
        {
            yield return new(Severity.Error, file, null, "review.max_chunk_chars and review.max_chunks_per_review must be positive.");
        }

        var d = policy.Decisions;
        if (d.OnUnitFailure is not (DecisionsConfig.OnUnitFailureStop or DecisionsConfig.OnUnitFailureSkip))
        {
            yield return new(Severity.Error, file, null, $"decisions.on_unit_failure '{d.OnUnitFailure}' must be 'stop' or 'skip'.");
        }

        if (d.MaxEscalationUsd < 0)
        {
            yield return new(Severity.Error, file, null, "decisions.max_escalation_usd must be >= 0.");
        }

        if (d.OnReviewFindings is not (DecisionsConfig.OnReviewFindingsDefer or DecisionsConfig.OnReviewFindingsIgnore))
        {
            yield return new(Severity.Error, file, null, $"decisions.on_review_findings '{d.OnReviewFindings}' must be 'defer' or 'ignore'.");
        }

        if (d.OnDirtyWorkspace != DecisionsConfig.OnDirtyAbort)
        {
            yield return new(Severity.Error, file, null, "decisions.on_dirty_workspace must be 'abort' in non-interactive runs.");
        }

        var b = policy.Budget;
        if (b.MaxUsdPerTask <= 0)
        {
            yield return new(Severity.Error, file, null, "budget.max_usd_per_task must be positive.");
        }

        if (b.MaxUsdPerRun is <= 0)
        {
            yield return new(Severity.Error, file, null, "budget.max_usd_per_run must be positive when set.");
        }

        if (b.MaxArchitectTokenShare is <= 0 or > 1)
        {
            yield return new(Severity.Error, file, null, "budget.max_architect_token_share must be in (0, 1].");
        }

        if (b.OnArchitectTokenShare is not (BudgetConfig.ShareWarn or BudgetConfig.ShareSkipArchitect or BudgetConfig.ShareStopRun))
        {
            yield return new(Severity.Error, file, null,
                $"budget.on_architect_token_share must be {BudgetConfig.ShareWarn}, {BudgetConfig.ShareSkipArchitect} or {BudgetConfig.ShareStopRun} (got '{b.OnArchitectTokenShare}').");
        }

        if (!Tokonomy.Core.Model.ExecutionModes.TryParse(policy.DefaultMode, out _))
        {
            yield return new(Severity.Error, file, null, $"default_mode '{policy.DefaultMode}' must be 'solo', 'review', or 'supervise'.");
        }

        if (!Tokonomy.Core.Model.ExtraTestsPolicies.TryParse(policy.ExtraTests, out _))
        {
            yield return new(Severity.Error, file, null, $"extra_tests '{policy.ExtraTests}' must be 'every_unit', 'risky_units', or 'none'.");
        }

        if (policy.Reports.Dir is { } reportsDir)
        {
            if (string.IsNullOrWhiteSpace(reportsDir))
            {
                yield return new(Severity.Error, file, null, "reports.dir cannot be blank when set.");
            }
            else if (!HasValidPathSyntax(reportsDir))
            {
                yield return new(Severity.Error, file, null, $"reports.dir '{reportsDir}' is not a valid path.");
            }
        }
    }

    private static IEnumerable<ConfigIssue> ValidateEffortsAgainstConnections(Policy policy, ExecutorsFile executors, string policyPath)
    {
        if (ThinkingEfforts.TryParse(policy.Models.ArchitectEffort, out var archEffort) && archEffort is not null)
        {
            var archModel = string.IsNullOrWhiteSpace(policy.Models.Architect) ? "model" : policy.Models.Architect;
            if (!ThinkingEfforts.TryResolveArchitectProvider(policy.ArchitectProvider, archModel, archEffort, allowRewriteAgySuffix: false, out _, out _, out var archErr))
            {
                yield return new(Severity.Error, policyPath, null, $"models.architect_effort: {archErr}");
            }

            if (!string.IsNullOrWhiteSpace(policy.Executors.Strong) &&
                executors.Executors.TryGetValue(policy.Executors.Strong, out var strongDef) &&
                !ThinkingEfforts.TryResolveExecutor(policy.Executors.Strong, strongDef, archModel, archEffort, allowRewriteAgySuffix: false, out _, out _, out var strongErr))
            {
                yield return new(Severity.Error, policyPath, null, $"models.architect_effort: {strongErr}");
            }
            else if (string.IsNullOrWhiteSpace(policy.Executors.Strong) &&
                string.Equals(policy.DefaultMode, "solo", StringComparison.OrdinalIgnoreCase) &&
                executors.Executors.TryGetValue(policy.Executors.Default, out var soloDef) &&
                !ThinkingEfforts.TryResolveExecutor(policy.Executors.Default, soloDef, archModel, archEffort, allowRewriteAgySuffix: false, out _, out _, out var soloErr))
            {
                yield return new(Severity.Error, policyPath, null, $"models.architect_effort: {soloErr}");
            }
        }

        if (ThinkingEfforts.TryParse(policy.Models.WorkerEffort, out var workerEffort) && workerEffort is not null &&
            executors.Executors.TryGetValue(policy.Executors.Default, out var workerDef))
        {
            var workerModel = string.IsNullOrWhiteSpace(policy.Models.Worker) ? "model" : policy.Models.Worker;
            if (!ThinkingEfforts.TryResolveExecutor(policy.Executors.Default, workerDef, workerModel, workerEffort, allowRewriteAgySuffix: false, out _, out _, out var workerErr))
            {
                yield return new(Severity.Error, policyPath, null, $"models.worker_effort: {workerErr}");
            }
        }
    }

    private static bool HasValidPathSyntax(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path.Trim());
        if (expanded.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return false;
        }

        try
        {
            _ = Path.GetFullPath(expanded);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static IEnumerable<ConfigIssue> ValidateGateExecution(Policy policy, string file)
    {
        var runsCommands = policy.Prepare.Count > 0 || policy.Acceptance.Enabled || policy.Gates.Any(g => g.Type == GateConfig.CommandType);
        if (policy.GateExecution is not { } g)
        {
            if (runsCommands)
            {
                yield return new(Severity.Warning, file, null,
                    "gate_execution is not set; `run` and `bench` refuse to execute gates and prepare steps until gate_execution.provider is windows-sandbox or host-unsafe.");
            }

            yield break;
        }

        switch (g.Provider)
        {
            case GateExecutionConfig.WindowsSandboxProvider:
            case GateExecutionConfig.ContainerProvider:
                break;
            case GateExecutionConfig.HostUnsafeProvider:
                yield return new(Severity.Warning, file, null,
                    "gate_execution.provider is host-unsafe: gates run code the worker wrote on this machine with your privileges (development and trusted tasks only).");
                break;
            case "":
                yield return new(Severity.Error, file, null, "gate_execution.provider is required: windows-sandbox, container, or host-unsafe.");
                break;
            default:
                yield return new(Severity.Error, file, null,
                    $"gate_execution.provider '{g.Provider}' is not supported; use '{GateExecutionConfig.WindowsSandboxProvider}', '{GateExecutionConfig.ContainerProvider}', or '{GateExecutionConfig.HostUnsafeProvider}'.");
                break;
        }

        foreach (var (key, value) in new[] { ("network_policy", g.NetworkPolicy), ("prepare_network", g.PrepareNetwork) })
        {
            if (value is not (GateExecutionConfig.NetworkNone or GateExecutionConfig.NetworkFull))
            {
                yield return new(Severity.Error, file, null, $"gate_execution.{key} '{value}' must be 'none' or 'full'.");
            }
        }

        if (g.NetworkPolicy == GateExecutionConfig.NetworkFull)
        {
            yield return new(Severity.Warning, file, null,
                "gate_execution.network_policy is full: code under test can reach the internet, your LAN and services on this machine's network.");
        }

        if (g.CleanupPolicy is not (GateExecutionConfig.CleanupAlways or GateExecutionConfig.CleanupKeepOnFailure))
        {
            yield return new(Severity.Error, file, null, $"gate_execution.cleanup_policy '{g.CleanupPolicy}' must be 'always' or 'keep-on-failure'.");
        }

        var limits = new (string Key, int Value)[]
        {
            ("startup_timeout_seconds", g.StartupTimeoutSeconds),
            ("resource_limits.memory_mb", g.ResourceLimits.MemoryMb),
            ("artifact_limits.max_snapshot_mb", g.ArtifactLimits.MaxSnapshotMb),
            ("artifact_limits.max_dependencies_mb", g.ArtifactLimits.MaxDependenciesMb),
            ("artifact_limits.max_log_kb", g.ArtifactLimits.MaxLogKb),
            ("artifact_limits.max_report_mb", g.ArtifactLimits.MaxReportMb),
        };
        foreach (var (key, value) in limits.Where(l => l.Value <= 0))
        {
            yield return new(Severity.Error, file, null, $"gate_execution.{key} must be positive.");
        }

        if (g.ResourceLimits.MemoryMb is > 0 and < 1024 && g.Provider == GateExecutionConfig.WindowsSandboxProvider)
        {
            yield return new(Severity.Warning, file, null, "gate_execution.resource_limits.memory_mb below 1024 is unlikely to boot Windows Sandbox.");
        }

        if (g.Container.Runtime is not (ContainerGateConfig.RuntimeAuto or ContainerGateConfig.RuntimePodman or ContainerGateConfig.RuntimeDocker))
        {
            yield return new(Severity.Error, file, null,
                $"gate_execution.container.runtime '{g.Container.Runtime}' must be 'auto', 'podman', or 'docker'.");
        }

        if (g.Container.PidsLimit <= 0)
        {
            yield return new(Severity.Error, file, null, "gate_execution.container.pids_limit must be positive.");
        }

        if (!string.IsNullOrWhiteSpace(g.Container.Image))
        {
            var img = g.Container.Image.Trim();
            if (img.EndsWith(":latest", StringComparison.OrdinalIgnoreCase) && !img.Contains("@sha256:", StringComparison.OrdinalIgnoreCase))
            {
                yield return new(Severity.Error, file, null,
                    "gate_execution.container.image cannot use a floating ':latest' tag; pin a specific version or '@sha256:...' digest.");
            }
        }

        foreach (var (key, relPath) in new[] { ("dockerfile", g.Container.Dockerfile), ("devcontainer", g.Container.Devcontainer) })
        {
            if (relPath is null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(relPath) || Path.IsPathRooted(relPath) || relPath.Contains("..", StringComparison.Ordinal))
            {
                yield return new(Severity.Error, file, null, $"gate_execution.container.{key} '{relPath}' must be a relative path inside the repository.");
            }
        }

        foreach (var toolchain in g.Toolchains.Where(t => !Path.IsPathFullyQualified(Environment.ExpandEnvironmentVariables(t))))
        {
            yield return new(Severity.Error, file, null, $"gate_execution.toolchains: '{toolchain}' must be an absolute path.");
        }
    }

    public static IEnumerable<ConfigIssue> Validate(ExecutorsFile executors, string file)
    {
        ArgumentNullException.ThrowIfNull(executors);

        if (executors.Executors.Count == 0)
        {
            yield return new(Severity.Error, file, null, "no executors defined.");
        }

        foreach (var (name, def) in executors.Executors)
        {
            if (def.Cmd.Count == 0)
            {
                yield return new(Severity.Error, file, null, $"executors.{name}: cmd must be a non-empty argument array.");
            }

            if (string.IsNullOrWhiteSpace(def.BriefFile) || Path.IsPathRooted(def.BriefFile) || def.BriefFile.Contains(".."))
            {
                yield return new(Severity.Error, file, null, $"executors.{name}: brief_file must be a relative path inside the repo.");
            }

            if (def.ModelArgs.Count > 0 && !def.Capabilities.ModelOverride)
            {
                yield return new(Severity.Warning, file, null, $"executors.{name}: model_args set but capabilities.model_override is false.");
            }

            foreach (var (key, value) in def.Env)
            {
                if (LooksLikeSecret(value))
                {
                    yield return new(Severity.Error, file, null,
                        $"executors.{name}.env.{key} looks like a literal secret. Workers only receive the per-run proxy token.");
                }
            }
        }
    }

    internal static bool LooksLikeSecret(string value) =>
        value.StartsWith("sk-", StringComparison.Ordinal) ||
        value.StartsWith("sk_", StringComparison.Ordinal) ||
        value.StartsWith("AIza", StringComparison.Ordinal) ||
        (value.Length >= 32 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && value.Any(char.IsDigit) && value.Any(char.IsLetter));

    private static string StripMark(string message)
    {
        // YamlDotNet prefixes "(Line: x, Col: y, Idx: z) - (Line: ...): "; the line is reported separately.
        var idx = message.LastIndexOf("): ", StringComparison.Ordinal);
        return idx >= 0 && message.StartsWith('(') ? message[(idx + 3)..] : message;
    }
}
