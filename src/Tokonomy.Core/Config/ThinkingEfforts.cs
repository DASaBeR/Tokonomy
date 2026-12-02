namespace Tokonomy.Core.Config;

/// <summary>
/// Thinking/reasoning effort levels (<c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c>, <c>max</c>) and per-connection
/// resolution/formatting rules. Unset (<c>null</c>) means the provider's own default (displayed as <c>default</c>).
/// </summary>
public static class ThinkingEfforts
{
    public const string Low = "low";
    public const string Medium = "medium";
    public const string High = "high";
    public const string XHigh = "xhigh";
    public const string Max = "max";
    public const string DefaultDisplay = "default";

    public static IReadOnlyList<string> All { get; } = [Low, Medium, High, XHigh, Max];
    public static IReadOnlyList<string> ClaudeLevels { get; } = [Low, Medium, High, XHigh, Max];
    public static IReadOnlyList<string> CodexLevels { get; } = [Low, Medium, High, XHigh];
    public static IReadOnlyList<string> AgyLevels { get; } = [Low, Medium, High, XHigh];
    public static IReadOnlyList<string> OpenAiLevels { get; } = [Low, Medium, High, XHigh];

    /// <summary>
    /// Parses a configured or CLI effort string. Blank/null yields <c>true</c> with <c>normalized = null</c> (unset).
    /// </summary>
    public static bool TryParse(string? raw, out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = null;
            return true;
        }

        var trimmed = raw.Trim().ToLowerInvariant();
        if (All.Contains(trimmed, StringComparer.Ordinal))
        {
            normalized = trimmed;
            return true;
        }

        normalized = null;
        return false;
    }

    public static string FormatModel(string? model, string? effort)
    {
        var m = string.IsNullOrWhiteSpace(model) ? "<unset>" : model;
        var e = string.IsNullOrWhiteSpace(effort) ? DefaultDisplay : effort.Trim().ToLowerInvariant();
        return $"{m} ({e})";
    }

    public static string? EffectiveArchitectEffort(Policy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (TryParse(policy.Models.ArchitectEffort, out var parsed) && parsed is not null)
        {
            return parsed;
        }

        return policy.ArchitectProvider.Kind == ArchitectProviderConfig.AgyCliKind
            ? SplitAgySuffix(policy.Models.Architect).SuffixEffort
            : null;
    }

    public static string? EffectiveWorkerEffort(Policy policy, ExecutorDefinition? executor = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (TryParse(policy.Models.WorkerEffort, out var parsed) && parsed is not null)
        {
            return parsed;
        }

        var isAgy = executor is not null
            ? IsAgyExecutor(executor)
            : string.Equals(policy.Executors.Default, "antigravity", StringComparison.OrdinalIgnoreCase);
        return isAgy ? SplitAgySuffix(policy.Models.Worker).SuffixEffort : null;
    }

    public static string ExecutorCli(ExecutorDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return Path.GetFileNameWithoutExtension(definition.Cmd.FirstOrDefault() ?? "").ToLowerInvariant();
    }

    public static bool IsAgyExecutor(ExecutorDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return string.Equals(definition.UsageFormat, "agy-json", StringComparison.OrdinalIgnoreCase)
            || ExecutorCli(definition) == "agy";
    }

    public static IReadOnlyList<string> SupportedForArchitectProvider(ArchitectProviderConfig provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return provider.Kind switch
        {
            ArchitectProviderConfig.ClaudeCliKind => ClaudeLevels,
            ArchitectProviderConfig.CodexCliKind => CodexLevels,
            ArchitectProviderConfig.AgyCliKind => AgyLevels,
            ArchitectProviderConfig.ApiKind => OpenAiLevels,
            _ => [],
        };
    }

    public static IReadOnlyList<string> SupportedForExecutor(ExecutorDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (IsAgyExecutor(definition))
        {
            return AgyLevels;
        }

        if (definition.EffortArgs.Count == 0)
        {
            return [];
        }

        return ExecutorCli(definition) switch
        {
            "codex" => CodexLevels,
            "claude" => ClaudeLevels,
            _ => All,
        };
    }

    /// <summary>
    /// If <paramref name="model"/> ends with an Antigravity effort suffix (<c>-low</c>, <c>-medium</c>, <c>-high</c>, <c>-xhigh</c>),
    /// splits it into the base model ID and suffix effort; otherwise returns <c>(model, null)</c>.
    /// </summary>
    public static (string BaseModel, string? SuffixEffort) SplitAgySuffix(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return ("", null);
        }

        var trimmed = model.Trim();
        foreach (var level in AgyLevels)
        {
            var suffix = "-" + level;
            if (trimmed.Length > suffix.Length && trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return (trimmed[..^suffix.Length], level);
            }
        }

        return (trimmed, null);
    }

    /// <summary>
    /// Resolves <c>(model, effort)</c> for an Antigravity connection (<c>agy-cli</c> or <c>antigravity</c> executor).
    /// Rejects double-specification unless <paramref name="allowRewriteSuffix"/> is true (CLI effort override on a config model).
    /// </summary>
    public static bool TryResolveAgy(
        string model,
        string? rawEffort,
        bool allowRewriteSuffix,
        out string resolvedModel,
        out string? effectiveEffort,
        out string? error)
    {
        resolvedModel = model;
        effectiveEffort = null;
        error = null;

        if (!TryParse(rawEffort, out var effort))
        {
            error = $"Unsupported thinking effort '{rawEffort}'; use low, medium, high, xhigh, or max.";
            return false;
        }

        var (baseModel, suffixEffort) = SplitAgySuffix(model);
        if (effort is null)
        {
            resolvedModel = model.Trim();
            effectiveEffort = suffixEffort;
            return true;
        }

        if (!AgyLevels.Contains(effort, StringComparer.Ordinal))
        {
            error = $"Antigravity does not support thinking effort '{effort}' (supported: {string.Join(", ", AgyLevels)}).";
            return false;
        }

        if (suffixEffort is not null)
        {
            if (!allowRewriteSuffix)
            {
                error = $"Antigravity model '{model}' already includes effort '-{suffixEffort}'; remove the suffix or leave the effort setting unset so there is one source of truth.";
                return false;
            }

            resolvedModel = $"{baseModel}-{effort}";
            effectiveEffort = effort;
            return true;
        }

        if (string.IsNullOrWhiteSpace(baseModel))
        {
            error = "Antigravity model id is empty.";
            return false;
        }

        resolvedModel = $"{baseModel}-{effort}";
        effectiveEffort = effort;
        return true;
    }

    /// <summary>Resolves model + effort for an architect provider connection.</summary>
    public static bool TryResolveArchitectProvider(
        ArchitectProviderConfig provider,
        string model,
        string? rawEffort,
        bool allowRewriteAgySuffix,
        out string resolvedModel,
        out string? effectiveEffort,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(provider);
        resolvedModel = model;
        effectiveEffort = null;
        error = null;

        if (!TryParse(rawEffort, out var effort))
        {
            error = $"Unsupported thinking effort '{rawEffort}'; use low, medium, high, xhigh, or max.";
            return false;
        }

        if (provider.Kind == ArchitectProviderConfig.AgyCliKind)
        {
            return TryResolveAgy(model, effort, allowRewriteAgySuffix, out resolvedModel, out effectiveEffort, out error);
        }

        if (effort is null)
        {
            return true;
        }

        var supported = SupportedForArchitectProvider(provider);
        if (supported.Count == 0)
        {
            error = $"architect_provider '{provider.Kind}' does not support thinking effort.";
            return false;
        }

        if (!supported.Contains(effort, StringComparer.Ordinal))
        {
            error = $"architect_provider '{provider.Kind}' does not support thinking effort '{effort}' (supported: {string.Join(", ", supported)}).";
            return false;
        }

        effectiveEffort = effort;
        return true;
    }

    /// <summary>Resolves model + effort for an executor.</summary>
    public static bool TryResolveExecutor(
        string executorName,
        ExecutorDefinition definition,
        string model,
        string? rawEffort,
        bool allowRewriteAgySuffix,
        out string resolvedModel,
        out string? effectiveEffort,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(definition);
        resolvedModel = model;
        effectiveEffort = null;
        error = null;

        if (!TryParse(rawEffort, out var effort))
        {
            error = $"Unsupported thinking effort '{rawEffort}'; use low, medium, high, xhigh, or max.";
            return false;
        }

        if (IsAgyExecutor(definition))
        {
            return TryResolveAgy(model, effort, allowRewriteAgySuffix, out resolvedModel, out effectiveEffort, out error);
        }

        if (effort is null)
        {
            return true;
        }

        var supported = SupportedForExecutor(definition);
        if (supported.Count == 0)
        {
            error = UnsupportedExecutorEffortMessage(executorName, definition);
            return false;
        }

        if (!supported.Contains(effort, StringComparer.Ordinal))
        {
            error = $"executor '{executorName}' does not support thinking effort '{effort}' (supported: {string.Join(", ", supported)}).";
            return false;
        }

        effectiveEffort = effort;
        return true;
    }

    /// <summary>
    /// Resolves the Antigravity <c>--model</c> id at call time for both <see cref="AgyCliProvider"/> semantics and the
    /// <c>antigravity</c> executor: a matching suffix keeps the model as-is, a differing suffix throws, an unsuffixed model
    /// with effort appends <c>-&lt;effort&gt;</c>, and unsupported levels such as <c>max</c> throw.
    /// </summary>
    public static string? ResolveAgyForCall(string? model, string? effort)
    {
        if (string.IsNullOrWhiteSpace(effort))
        {
            return string.IsNullOrWhiteSpace(model) ? model : model.Trim();
        }

        if (!TryParse(effort, out var normalized) || normalized is null)
        {
            throw new InvalidOperationException($"Unsupported thinking effort '{effort}'.");
        }

        if (!AgyLevels.Contains(normalized, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"Antigravity does not support thinking effort '{normalized}' (supported: {string.Join(", ", AgyLevels)}).");
        }

        var (baseModel, suffixEffort) = SplitAgySuffix(model);
        if (suffixEffort is not null)
        {
            if (!string.Equals(suffixEffort, normalized, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Antigravity model '{model}' already specifies effort '-{suffixEffort}', conflicting with effort '{normalized}'.");
            }

            return model!.Trim();
        }

        return string.IsNullOrWhiteSpace(baseModel) ? model : $"{baseModel}-{normalized}";
    }

    /// <summary>
    /// Actionable config/runtime error message when an executor without <c>effort_args</c> receives an effort setting.
    /// Executors that cannot take an effort (such as <c>opencode</c>) keep the plain unsupported message.
    /// </summary>
    public static string UnsupportedExecutorEffortMessage(string executorName, ExecutorDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.Equals(ExecutorCli(definition), "opencode", StringComparison.OrdinalIgnoreCase))
        {
            return $"executor '{executorName}' does not support thinking effort.";
        }

        return $"executor '{executorName}' does not support thinking effort (no effort_args configured); " +
               "add effort_args: [\"--effort\", \"{effort}\"] (Claude Code) or [\"-c\", \"model_reasoning_effort={effort}\"] (Codex) " +
               "to this executor in .tokonomy/executors.yaml, or re-run `tokonomy init --force`.";
    }
}
