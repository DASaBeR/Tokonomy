using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Tokonomy.Core.Config;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Process;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Tokonomy.Runtime.Executors;

public static partial class ExecutorVersionProbe
{
    public static async Task<string?> DetectAsync(
        IProcessRunner runner,
        ExecutorDefinition definition,
        string workingDirectory,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.VersionCmd.Count == 0)
        {
            return null;
        }

        try
        {
            var outcome = await runner.RunAsync(new ProcessSpec
            {
                Args = definition.VersionCmd,
                WorkingDirectory = workingDirectory,
                Timeout = TimeSpan.FromSeconds(10),
            }, ct);
            if (!outcome.Succeeded)
            {
                return null;
            }

            var text = (outcome.Stdout + outcome.Stderr).Trim();
            if (text.Length == 0)
            {
                return null;
            }

            return VersionRegex().Match(text) is { Success: true } m
                ? m.Value
                : text.Split('\n')[0].Trim();
        }
        catch (Exception ex) when (ex is ExecutableNotFoundException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"\d+\.\d+(\.\d+)?([-+][0-9A-Za-z.\-]+)?")]
    private static partial Regex VersionRegex();
}

public sealed record ExecutorVerificationEntry(
    string Executor,
    string Version,
    bool CanDenyRead,
    bool CanDenyWrite,
    DateTimeOffset VerifiedAt);

public sealed record ExecutorVerificationReport(
    string ExecutorName,
    string BinaryKind,
    string? DetectedVersion,
    bool CanDenyRead,
    bool CanDenyWrite,
    bool IsVerifiedForLiveWorkspace,
    string Reason);

/// <summary>
/// Persists live canary verification results in <c>~/.tokonomy/executor-verification.json</c> keyed by
/// executor name and version (D-10.6). A version change automatically invalidates prior verification.
/// </summary>
public static class ExecutorVerificationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public static string DefaultPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            return Path.Combine(home, ".tokonomy", "executor-verification.json");
        }

        return Path.Combine(HostPathGuard.DefaultAppDataDir() ?? Path.GetTempPath(), "executor-verification.json");
    }

    public static Dictionary<string, ExecutorVerificationEntry> Load(string? path = null)
    {
        var file = path ?? DefaultPath();
        if (!File.Exists(file))
        {
            return new Dictionary<string, ExecutorVerificationEntry>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, ExecutorVerificationEntry>>(File.ReadAllText(file), JsonOptions);
            return dict is null
                ? new Dictionary<string, ExecutorVerificationEntry>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, ExecutorVerificationEntry>(dict, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new Dictionary<string, ExecutorVerificationEntry>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static void Save(ExecutorVerificationEntry entry, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var file = path ?? DefaultPath();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var dict = Load(file);
        dict[entry.Executor] = entry;
        File.WriteAllText(file, JsonSerializer.Serialize(dict, JsonOptions));
    }

    public static ExecutorVerificationReport Evaluate(
        string executorName,
        ExecutorDefinition definition,
        string? detectedVersion,
        string? storePath = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var kind = ConfigExecutor.ProxyIdOf(definition);
        var store = Load(storePath);

        if (definition.Permissions.AllowAllCommands)
        {
            return new ExecutorVerificationReport(
                executorName, kind, detectedVersion,
                CanDenyRead: false, CanDenyWrite: false,
                IsVerifiedForLiveWorkspace: false,
                "permissions.allow_all_commands is enabled, which allows shell commands to read any file in the repository");
        }

        var currentVersion = detectedVersion ?? definition.Capabilities.VerifiedVersion ?? definition.TestedVersion;
        if (store.TryGetValue(executorName, out var stored)
            && !string.IsNullOrWhiteSpace(currentVersion)
            && string.Equals(stored.Version, currentVersion, StringComparison.OrdinalIgnoreCase)
            && stored.CanDenyRead && stored.CanDenyWrite)
        {
            return new ExecutorVerificationReport(
                executorName, kind, currentVersion,
                stored.CanDenyRead, stored.CanDenyWrite,
                IsVerifiedForLiveWorkspace: true,
                $"live canary verified on {stored.Version} ({stored.VerifiedAt:yyyy-MM-dd})");
        }

        if (definition.Capabilities.CanDenyRead && definition.Capabilities.CanDenyWrite
            && !string.IsNullOrWhiteSpace(definition.Capabilities.VerifiedVersion)
            && (detectedVersion is null || string.Equals(detectedVersion, definition.Capabilities.VerifiedVersion, StringComparison.OrdinalIgnoreCase)))
        {
            return new ExecutorVerificationReport(
                executorName, kind, currentVersion,
                CanDenyRead: true, CanDenyWrite: true,
                IsVerifiedForLiveWorkspace: true,
                $"verified on {definition.Capabilities.VerifiedVersion}");
        }

        if (stored is not null && !string.IsNullOrWhiteSpace(currentVersion) && !string.Equals(stored.Version, currentVersion, StringComparison.OrdinalIgnoreCase))
        {
            return new ExecutorVerificationReport(
                executorName, kind, currentVersion,
                CanDenyRead: false, CanDenyWrite: false,
                IsVerifiedForLiveWorkspace: false,
                $"executor version changed from {stored.Version} to {currentVersion}; re-run live verification (TOKONOMY_LIVE_EXECUTOR_DENY=1)");
        }

        return new ExecutorVerificationReport(
            executorName, kind, currentVersion,
            definition.Capabilities.CanDenyRead,
            definition.Capabilities.CanDenyWrite,
            IsVerifiedForLiveWorkspace: false,
            $"read/write deny enforcement for '{executorName}' has not been live-verified for this version (run TOKONOMY_LIVE_EXECUTOR_DENY=1 or grant per-repo consent)");
    }
}

public sealed class RepoConsentEntry
{
    public string Executor { get; set; } = "";
    public string Version { get; set; } = "";
    public DateTimeOffset ConsentedAt { get; set; }
    public string Reason { get; set; } = "";
}

public sealed class ConsentsDocument
{
    public List<RepoConsentEntry> Executors { get; set; } = [];
    public List<RepoHostGateConsent> HostGates { get; set; } = [];
    public List<RepoContainerConsent> ContainerBases { get; set; } = [];
    public List<RepoContainerConsent> ContainerLifecycles { get; set; } = [];
}

public sealed class RepoHostGateConsent
{
    public DateTimeOffset ConsentedAt { get; set; }
    public string Reason { get; set; } = "";
}

public sealed class RepoContainerConsent
{
    public string Target { get; set; } = "";
    public string ConfigHash { get; set; } = "";
    public DateTimeOffset ConsentedAt { get; set; }
    public string Reason { get; set; } = "";
}

/// <summary>Reads and writes per-repo security consents in <c>.tokonomy/consents.yaml</c>.</summary>
public static class ConsentsStore
{
    public const string FileName = "consents.yaml";

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .Build();

    public static string PathFor(string configDirectory) => Path.Combine(Path.GetFullPath(configDirectory), FileName);

    public static ConsentsDocument Load(string configDirectory)
    {
        var path = PathFor(configDirectory);
        if (!File.Exists(path))
        {
            return new ConsentsDocument();
        }

        try
        {
            return Deserializer.Deserialize<ConsentsDocument>(File.ReadAllText(path)) ?? new ConsentsDocument();
        }
        catch (Exception ex) when (ex is IOException or YamlDotNet.Core.YamlException)
        {
            return new ConsentsDocument();
        }
    }

    public static bool HasExecutorConsent(string configDirectory, string executorName, string? version)
    {
        var doc = Load(configDirectory);
        var ver = version ?? "unknown";
        return doc.Executors.Any(e =>
            string.Equals(e.Executor, executorName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.Version, ver, StringComparison.OrdinalIgnoreCase));
    }

    public static void RecordExecutorConsent(string configDirectory, string executorName, string? version, string reason)
    {
        var doc = Load(configDirectory);
        var ver = version ?? "unknown";
        doc.Executors.RemoveAll(e =>
            string.Equals(e.Executor, executorName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.Version, ver, StringComparison.OrdinalIgnoreCase));
        doc.Executors.Add(new RepoConsentEntry
        {
            Executor = executorName,
            Version = ver,
            ConsentedAt = DateTimeOffset.UtcNow,
            Reason = reason,
        });
        Save(configDirectory, doc);
    }

    public static bool HasHostGateConsent(string configDirectory) => Load(configDirectory).HostGates.Count > 0;

    public static void RecordHostGateConsent(string configDirectory, string reason)
    {
        var doc = Load(configDirectory);
        doc.HostGates.Add(new RepoHostGateConsent
        {
            ConsentedAt = DateTimeOffset.UtcNow,
            Reason = reason,
        });
        Save(configDirectory, doc);
    }

    public static bool HasContainerBaseConsent(string configDirectory, string target, string configHash) =>
        HasContainerEntry(Load(configDirectory).ContainerBases, target, configHash);

    public static void RecordContainerBaseConsent(string configDirectory, string target, string configHash, string reason)
    {
        var doc = Load(configDirectory);
        UpsertContainerEntry(doc.ContainerBases, target, configHash, reason);
        Save(configDirectory, doc);
    }

    public static bool HasContainerLifecycleConsent(string configDirectory, string target, string configHash) =>
        HasContainerEntry(Load(configDirectory).ContainerLifecycles, target, configHash);

    public static void RecordContainerLifecycleConsent(string configDirectory, string target, string configHash, string reason)
    {
        var doc = Load(configDirectory);
        UpsertContainerEntry(doc.ContainerLifecycles, target, configHash, reason);
        Save(configDirectory, doc);
    }

    private static bool HasContainerEntry(List<RepoContainerConsent> entries, string target, string configHash) =>
        entries.Any(e =>
            string.Equals(e.Target, target, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.ConfigHash, configHash, StringComparison.OrdinalIgnoreCase));

    private static void UpsertContainerEntry(List<RepoContainerConsent> entries, string target, string configHash, string reason)
    {
        entries.RemoveAll(e => string.Equals(e.Target, target, StringComparison.OrdinalIgnoreCase));
        entries.Add(new RepoContainerConsent
        {
            Target = target,
            ConfigHash = configHash,
            ConsentedAt = DateTimeOffset.UtcNow,
            Reason = reason,
        });
    }

    private static void Save(string configDirectory, ConsentsDocument doc)
    {
        Directory.CreateDirectory(configDirectory);
        File.WriteAllText(PathFor(configDirectory), Serializer.Serialize(doc));
    }
}
