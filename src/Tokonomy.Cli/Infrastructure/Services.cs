using Tokonomy.Bench;
using Tokonomy.Core.Abstractions;
using Tokonomy.Core.Config;
using Tokonomy.Llm.Providers;
using Tokonomy.Runtime.Config;
using Tokonomy.Runtime.Executors;
using Tokonomy.Runtime.Gates.Isolation;
using Tokonomy.Runtime.Process;
using Tokonomy.Runtime.Providers;
using Tokonomy.Runtime.Setup;

namespace Tokonomy.Cli.Infrastructure;

/// <summary>Swappable dependencies. Tests replace the provider and executor; production uses the defaults.</summary>
public sealed class Services
{
    public Func<TokonomyConfig, PriceTable, IProvider> ProviderFactory { get; init; } = CreateProvider;

    /// <summary>When set, replaces the configured executor and disables the metering proxy.</summary>
    public Func<ExecutorSession, IExecutor>? ExecutorFactory { get; init; }

    public Func<string, string?> GetEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>Optional system probe override for <c>tokonomy setup</c> tests.</summary>
    public Func<IProcessRunner, ISystemProbe>? SystemProbeFactory { get; init; }

    /// <summary>Optional gate provider override for <c>tokonomy setup</c> self-test tests.</summary>
    public Func<string, IGateExecutionProvider>? SelfTestProviderFactory { get; init; }

    /// <summary>Optional override path for <c>~/.tokonomy/setup-state.json</c> (used by tests).</summary>
    public string? SetupStatePath { get; init; }

    private static IProvider CreateProvider(TokonomyConfig config, PriceTable prices) =>
        config.Policy.ArchitectProvider.Kind switch
        {
            // CLI providers on a subscription may report tokens without a cost; PricedProvider prices them from prices.yaml.
            ArchitectProviderConfig.ClaudeCliKind => new PricedProvider(new ClaudeCliProvider(new ProcessRunner(), config.Policy.ArchitectProvider.CommandOrDefault), prices),
            ArchitectProviderConfig.AgyCliKind => new PricedProvider(new AgyCliProvider(new ProcessRunner(), config.Policy.ArchitectProvider.CommandOrDefault), prices),
            ArchitectProviderConfig.CodexCliKind => new PricedProvider(new CodexCliProvider(new ProcessRunner(), config.Policy.ArchitectProvider.CommandOrDefault), prices),
            _ => new OpenAiCompatibleProvider(config.Policy.ArchitectProvider.EffectiveProvider(config.Policy.Provider), prices),
        };

    /// <summary>When set, replaces the real judge providers (tests).</summary>
    public Func<JudgeSpec, PriceTable, IProvider>? JudgeProviderFactory { get; init; }

    /// <summary>Builds the provider for one benchmark judge. An <c>api</c> judge reads its key from the variable the taskset names.</summary>
    public IProvider CreateJudgeProvider(JudgeSpec judge, PriceTable prices) =>
        JudgeProviderFactory is { } custom ? custom(judge, prices) : judge.Provider switch
        {
            "claude-cli" => new PricedProvider(new ClaudeCliProvider(new ProcessRunner(), "claude"), prices),
            "agy-cli" => new PricedProvider(new AgyCliProvider(new ProcessRunner(), "agy"), prices),
            "codex-cli" => new PricedProvider(new CodexCliProvider(new ProcessRunner(), "codex"), prices),
            _ => new OpenAiCompatibleProvider(new ProviderConfig { BaseUrl = judge.BaseUrl!, ApiKeyEnv = judge.ApiKeyEnv! }, prices, GetEnvironmentVariable),
        };

    public static PriceTable LoadPrices(TokonomyConfig config) =>
        PriceTable.Load(Path.Combine(config.ConfigDirectory, TokonomyConfig.PricesFile));
}
