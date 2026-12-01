using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tokonomy.Core.Config;
using Tokonomy.Runtime.Git;

namespace Tokonomy.Runtime.Gates.Isolation;

public sealed record ContainerConfigInspection
{
    public bool Found { get; init; }
    public string ConfigHash { get; init; } = "";
    public string? DevcontainerPath { get; init; }
    public string? DockerfilePath { get; init; }
    public IReadOnlyList<string> BaseImages { get; init; } = [];
    public IReadOnlyList<string> UntrustedBaseImages { get; init; } = [];
    public IReadOnlyList<string> FloatingTags { get; init; } = [];
    public IReadOnlyList<string> StrippedSettings { get; init; } = [];
    public IReadOnlyList<string> LifecycleCommands { get; init; } = [];
    public IReadOnlyList<string> Features { get; init; } = [];
    public string? BuildContextRelative { get; init; }

    public bool HasUntrustedBase => UntrustedBaseImages.Count > 0;
    public bool HasLifecycleOrFeatures => LifecycleCommands.Count > 0 || Features.Count > 0;
}

/// <summary>
/// Inspects repository <c>Dockerfile</c> and <c>.devcontainer/devcontainer.json</c> files before any container runs
/// (D-11.5): strips dangerous flags/mounts/capabilities, identifies untrusted base images and floating tags, and
/// surfaces lifecycle commands/features for per-repo consent keyed by config SHA-256 hash.
/// </summary>
public static partial class ContainerConfigInspector
{
    private static readonly string[] TrustedRegistries =
    [
        "mcr.microsoft.com/",
        "ghcr.io/devcontainers/",
        "cgr.dev/chainguard/",
        "public.ecr.aws/",
        "docker.io/library/",
        "registry.hub.docker.com/library/",
    ];

    public static ContainerConfigInspection Inspect(string repoRoot, ContainerGateConfig config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentNullException.ThrowIfNull(config);

        if (!config.UseRepoConfig)
        {
            return new ContainerConfigInspection();
        }

        var fullRoot = Path.GetFullPath(repoRoot);
        var devRel = ResolveCandidate(fullRoot, config.Devcontainer, [".devcontainer/devcontainer.json", ".devcontainer.json"]);
        var dockerRel = ResolveCandidate(fullRoot, config.Dockerfile, ["Dockerfile"]);

        string? devText = devRel is null ? null : ReadSafe(fullRoot, devRel);
        if (devText is not null && dockerRel is null && devRel is not null)
        {
            // Support build.dockerfile inside devcontainer.json only when strictly inside repoRoot.
            var inferredDockerfile = TryExtractDockerfileFromDevcontainer(fullRoot, devText, Path.GetDirectoryName(devRel)?.Replace('\\', '/') ?? "");
            if (inferredDockerfile is not null)
            {
                dockerRel = inferredDockerfile;
            }
        }

        string? dockerText = dockerRel is null ? null : ReadSafe(fullRoot, dockerRel);
        if (devText is null && dockerText is null)
        {
            return new ContainerConfigInspection();
        }

        var stripped = new List<string>();
        var baseImages = new List<string>();
        var lifecycle = new List<string>();
        var features = new List<string>();
        string? buildContext = null;

        if (devText is not null)
        {
            var devDir = Path.GetDirectoryName(devRel!)?.Replace('\\', '/') ?? "";
            InspectDevcontainer(fullRoot, devDir, devText, baseImages, stripped, lifecycle, features, ref buildContext);
        }

        if (dockerText is not null)
        {
            InspectDockerfile(dockerText, baseImages, stripped);
            buildContext ??= Path.GetDirectoryName(dockerRel!)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(buildContext))
            {
                buildContext = ".";
            }
        }

        var distinctImages = baseImages.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var untrusted = distinctImages.Where(i => !IsTrustedBaseImage(i)).ToList();
        var floating = distinctImages.Where(IsFloatingTag).ToList();

        var hashInput = new StringBuilder();
        if (devText is not null)
        {
            hashInput.Append("devcontainer:").Append(devRel).Append('\n').Append(devText).Append('\n');
        }
        if (dockerText is not null)
        {
            hashInput.Append("dockerfile:").Append(dockerRel).Append('\n').Append(dockerText).Append('\n');
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput.ToString())));

        return new ContainerConfigInspection
        {
            Found = true,
            ConfigHash = hash,
            DevcontainerPath = devRel,
            DockerfilePath = dockerRel,
            BaseImages = distinctImages,
            UntrustedBaseImages = untrusted,
            FloatingTags = floating,
            StrippedSettings = stripped.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            LifecycleCommands = lifecycle.Distinct(StringComparer.Ordinal).ToList(),
            Features = features.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            BuildContextRelative = buildContext,
        };
    }

    public static bool IsTrustedBaseImage(string image)
    {
        if (string.IsNullOrWhiteSpace(image))
        {
            return false;
        }

        var clean = image.Trim();
        var withoutDigest = clean.Split('@', 2)[0];
        var slash = withoutDigest.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0)
        {
            // Docker Official Image (e.g. python:3.12-slim, node:22-bookworm, debian:bookworm-slim).
            return !string.Equals(withoutDigest, "scratch", StringComparison.OrdinalIgnoreCase) || true;
        }

        var firstSegment = withoutDigest[..slash];
        if (!firstSegment.Contains('.', StringComparison.Ordinal)
            && !firstSegment.Contains(':', StringComparison.Ordinal)
            && !string.Equals(firstSegment, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            // Docker Hub user image (e.g. myorg/myimage) unless library/*.
            return string.Equals(firstSegment, "library", StringComparison.OrdinalIgnoreCase);
        }

        return TrustedRegistries.Any(prefix => withoutDigest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsFloatingTag(string image)
    {
        var clean = image.Trim();
        if (clean.Contains("@sha256:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(clean, "scratch", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var lastSlash = clean.LastIndexOf('/');
        var lastColon = clean.LastIndexOf(':');
        if (lastColon <= lastSlash)
        {
            return true; // untagged image implies :latest
        }

        var tag = clean[(lastColon + 1)..];
        return string.Equals(tag, "latest", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveCandidate(string repoRoot, string? configuredRelative, IReadOnlyList<string> defaults)
    {
        if (!string.IsNullOrWhiteSpace(configuredRelative))
        {
            var normalized = configuredRelative.Replace('\\', '/').TrimStart('/');
            if (IsSafeRelative(repoRoot, normalized))
            {
                return normalized;
            }

            return null;
        }

        foreach (var candidate in defaults)
        {
            if (IsSafeRelative(repoRoot, candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool IsSafeRelative(string repoRoot, string relative)
    {
        try
        {
            var full = WorktreeGuard.ResolveInside(repoRoot, relative);
            return File.Exists(full) && !WorktreeGuard.IsLink(full);
        }
        catch (WorktreeEscapeException)
        {
            return false;
        }
    }

    private static string? ReadSafe(string repoRoot, string relative)
    {
        try
        {
            return WorktreeGuard.ReadAllText(repoRoot, relative, maxBytes: 1024 * 1024);
        }
        catch (WorktreeEscapeException)
        {
            return null;
        }
    }

    private static string? ResolveRepoRelative(string repoRoot, string baseDir, string candidate, bool allowRoot)
    {
        if (string.IsNullOrWhiteSpace(candidate) || Path.IsPathRooted(candidate) || candidate.Contains(':', StringComparison.Ordinal))
        {
            return null;
        }

        var fullRoot = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var baseFull = string.IsNullOrEmpty(baseDir) ? fullRoot : Path.GetFullPath(Path.Combine(fullRoot, baseDir));
        var resolved = Path.GetFullPath(Path.Combine(baseFull, candidate)).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(resolved, fullRoot, cmp))
        {
            return allowRoot ? "." : null;
        }

        if (!resolved.StartsWith(fullRoot + Path.DirectorySeparatorChar, cmp))
        {
            return null;
        }

        return Path.GetRelativePath(fullRoot, resolved).Replace('\\', '/');
    }

    private static string? TryExtractDockerfileFromDevcontainer(string repoRoot, string jsonc, string baseDir)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonc, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (doc.RootElement.TryGetProperty("build", out var build)
                && build.ValueKind == JsonValueKind.Object
                && build.TryGetProperty("dockerfile", out var df)
                && df.ValueKind == JsonValueKind.String
                && df.GetString() is { Length: > 0 } rel)
            {
                var normalized = ResolveRepoRelative(repoRoot, baseDir, rel, allowRoot: false);
                if (normalized is not null && IsSafeRelative(repoRoot, normalized))
                {
                    return normalized;
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static void InspectDevcontainer(
        string repoRoot,
        string devDir,
        string jsonc,
        List<string> baseImages,
        List<string> stripped,
        List<string> lifecycle,
        List<string> features,
        ref string? buildContext)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonc, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (root.TryGetProperty("image", out var imageEl) && imageEl.ValueKind == JsonValueKind.String && imageEl.GetString() is { Length: > 0 } img)
            {
                baseImages.Add(img.Trim());
            }

            if (root.TryGetProperty("build", out var buildEl) && buildEl.ValueKind == JsonValueKind.Object)
            {
                if (buildEl.TryGetProperty("dockerfile", out var dfEl) && dfEl.ValueKind == JsonValueKind.String && dfEl.GetString() is { Length: > 0 } dfVal)
                {
                    if (ResolveRepoRelative(repoRoot, devDir, dfVal, allowRoot: false) is null)
                    {
                        stripped.Add($"build.dockerfile escaping repo: {dfVal}");
                    }
                }

                if (buildEl.TryGetProperty("context", out var ctxEl) && ctxEl.ValueKind == JsonValueKind.String && ctxEl.GetString() is { Length: > 0 } ctxVal)
                {
                    if (ResolveRepoRelative(repoRoot, devDir, ctxVal, allowRoot: true) is { } safeCtx)
                    {
                        buildContext = safeCtx;
                    }
                    else
                    {
                        stripped.Add($"build.context escaping repo: {ctxVal}");
                        buildContext = ".";
                    }
                }
            }

            if (root.TryGetProperty("privileged", out var privEl) && privEl.ValueKind == JsonValueKind.True)
            {
                stripped.Add("privileged: true");
            }

            if (root.TryGetProperty("capAdd", out var capEl) && capEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in capEl.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String))
                {
                    stripped.Add($"capAdd: {c.GetString()}");
                }
            }

            if (root.TryGetProperty("mounts", out var mountsEl) && mountsEl.ValueKind == JsonValueKind.Array && mountsEl.GetArrayLength() > 0)
            {
                stripped.Add($"mounts ({mountsEl.GetArrayLength()} host/volume mount(s))");
            }

            if (root.TryGetProperty("securityOpt", out var secEl) && secEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in secEl.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String))
                {
                    var val = s.GetString() ?? "";
                    if (val.Contains("unconfined", StringComparison.OrdinalIgnoreCase))
                    {
                        stripped.Add($"securityOpt: {val}");
                    }
                }
            }

            if (root.TryGetProperty("runArgs", out var runArgsEl) && runArgsEl.ValueKind == JsonValueKind.Array)
            {
                var args = runArgsEl.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
                InspectDangerousRunArgs(args, stripped);
            }

            if (root.TryGetProperty("features", out var featEl) && featEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in featEl.EnumerateObject())
                {
                    features.Add(prop.Name);
                }
            }

            foreach (var key in new[] { "onCreateCommand", "postCreateCommand", "postStartCommand", "updateContentCommand" })
            {
                if (root.TryGetProperty(key, out var cmdEl) && cmdEl.ValueKind is not JsonValueKind.Null)
                {
                    lifecycle.Add($"{key}: {cmdEl.GetRawText()}");
                }
            }
        }
        catch (JsonException)
        {
            stripped.Add("devcontainer.json: invalid JSON (ignored)");
        }
    }

    private static void InspectDangerousRunArgs(List<string> args, List<string> stripped)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            var next = i + 1 < args.Count ? args[i + 1] : null;
            if (arg.Equals("--privileged", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--privileged=", StringComparison.OrdinalIgnoreCase))
            {
                stripped.Add(arg);
            }
            else if (arg.StartsWith("--network=host", StringComparison.OrdinalIgnoreCase)
                     || arg.StartsWith("--net=host", StringComparison.OrdinalIgnoreCase)
                     || ((arg.Equals("--network", StringComparison.OrdinalIgnoreCase) || arg.Equals("--net", StringComparison.OrdinalIgnoreCase))
                         && string.Equals(next, "host", StringComparison.OrdinalIgnoreCase)))
            {
                stripped.Add("--network=host");
            }
            else if (arg.StartsWith("--pid=host", StringComparison.OrdinalIgnoreCase)
                     || arg.StartsWith("--ipc=host", StringComparison.OrdinalIgnoreCase)
                     || (arg is "--pid" or "--ipc" && string.Equals(next, "host", StringComparison.OrdinalIgnoreCase)))
            {
                stripped.Add($"{arg}{(next is "host" ? "=host" : "")}");
            }
            else if (arg.Equals("--cap-add", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("--cap-add=", StringComparison.OrdinalIgnoreCase))
            {
                stripped.Add(next is not null && arg == "--cap-add" ? $"--cap-add {next}" : arg);
            }
            else if (arg is "-v" or "--volume" or "--mount"
                     || arg.StartsWith("--volume=", StringComparison.OrdinalIgnoreCase)
                     || arg.StartsWith("--mount=", StringComparison.OrdinalIgnoreCase)
                     || arg.Contains("docker.sock", StringComparison.OrdinalIgnoreCase))
            {
                stripped.Add(next is not null && arg is "-v" or "--volume" or "--mount" ? $"{arg} {next}" : arg);
            }
            else if (arg.Contains("unconfined", StringComparison.OrdinalIgnoreCase))
            {
                stripped.Add(arg);
            }
        }
    }

    private static void InspectDockerfile(string content, List<string> baseImages, List<string> stripped)
    {
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (FromRegex().Match(line) is { Success: true } m)
            {
                var image = m.Groups["image"].Value;
                if (!image.StartsWith('$'))
                {
                    baseImages.Add(image);
                }
            }

            if (line.Contains("docker.sock", StringComparison.OrdinalIgnoreCase))
            {
                stripped.Add("Dockerfile references docker.sock");
            }
        }
    }

    [GeneratedRegex(@"^FROM\s+(?:--platform=\S+\s+)?(?<image>\S+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FromRegex();
}
