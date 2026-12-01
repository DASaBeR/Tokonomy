using Tokonomy.Core.Config;
using Tokonomy.Runtime.Orchestration;

namespace Tokonomy.Runtime.Gates.Isolation;

public sealed record SelectedContainerImage(
    string Image,
    string Source,
    string? Language,
    ContainerConfigInspection Inspection,
    bool RequiresBuild);

/// <summary>
/// Chooses the container image for gate execution (D-10.7):
/// 1) explicit <c>gate_execution.container.image</c>,
/// 2) inspected repository <c>.devcontainer/devcontainer.json</c> / <c>Dockerfile</c>,
/// 3) pinned official fallback image derived from detected repository or unit languages.
/// </summary>
public static class ContainerImageSelector
{
    public const string DotnetImage = "mcr.microsoft.com/dotnet/sdk:10.0";
    public const string NodeImage = "node:22-bookworm-slim";
    public const string PythonImage = "python:3.12-slim-bookworm";
    public const string GoImage = "golang:1.23-bookworm";
    public const string RustImage = "rust:1.83-slim-bookworm";
    public const string GenericImage = "debian:bookworm-slim";

    public static SelectedContainerImage Select(
        string repoRoot,
        GateExecutionConfig config,
        IReadOnlyList<string>? scopedFiles = null,
        IReadOnlyList<IReadOnlyList<string>>? commands = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentNullException.ThrowIfNull(config);

        var inspection = ContainerConfigInspector.Inspect(repoRoot, config.Container);

        if (!string.IsNullOrWhiteSpace(config.Container.Image))
        {
            return new SelectedContainerImage(
                config.Container.Image.Trim(),
                "policy override",
                null,
                inspection,
                RequiresBuild: false);
        }

        if (inspection.Found)
        {
            if (inspection.DockerfilePath is not null)
            {
                return new SelectedContainerImage(
                    $"tokonomy-repo-{inspection.ConfigHash[..12]}:pinned",
                    $"repo dockerfile ({inspection.DockerfilePath})",
                    null,
                    inspection,
                    RequiresBuild: true);
            }

            if (inspection.BaseImages.Count > 0)
            {
                return new SelectedContainerImage(
                    inspection.BaseImages[0],
                    $"repo devcontainer ({inspection.DevcontainerPath})",
                    null,
                    inspection,
                    RequiresBuild: false);
            }
        }

        var (image, language) = DetectOfficialImage(repoRoot, scopedFiles, commands);
        return new SelectedContainerImage(image, $"official ({language})", language, inspection, RequiresBuild: false);
    }

    public static (string Image, string Language) DetectOfficialImage(
        string repoRoot,
        IReadOnlyList<string>? scopedFiles = null,
        IReadOnlyList<IReadOnlyList<string>>? commands = null)
    {
        var files = scopedFiles ?? EnumerateRepoFiles(repoRoot);
        if (commands is not null)
        {
            foreach (var cmd in commands.Where(c => c.Count > 0))
            {
                var exe = Path.GetFileName(cmd[0]).ToLowerInvariant();
                if (exe is "dotnet")
                {
                    return (DotnetImage, "C#");
                }
                if (exe is "node" or "npm" or "npx" or "pnpm" or "yarn")
                {
                    return (NodeImage, "JavaScript");
                }
                if (exe is "python" or "python3" or "pytest" or "pip" or "uv")
                {
                    return (PythonImage, "Python");
                }
                if (exe is "go")
                {
                    return (GoImage, "Go");
                }
                if (exe is "cargo" or "rustc")
                {
                    return (RustImage, "Rust");
                }
            }
        }

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var ext = Path.GetExtension(file);
            if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".fsproj", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".sln", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase)
                || name.Equals("global.json", StringComparison.OrdinalIgnoreCase))
            {
                Increment(counts, "C#", 10);
            }
            else if (name.Equals("package.json", StringComparison.OrdinalIgnoreCase)
                     || name.Equals("tsconfig.json", StringComparison.OrdinalIgnoreCase))
            {
                Increment(counts, "JavaScript", 10);
            }
            else if (name.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase)
                     || name.Equals("requirements.txt", StringComparison.OrdinalIgnoreCase)
                     || name.Equals("setup.py", StringComparison.OrdinalIgnoreCase))
            {
                Increment(counts, "Python", 10);
            }
            else if (name.Equals("go.mod", StringComparison.OrdinalIgnoreCase))
            {
                Increment(counts, "Go", 10);
            }
            else if (name.Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase))
            {
                Increment(counts, "Rust", 10);
            }
            else if (RepositoryAnalyzer.LanguageByExtension.TryGetValue(ext, out var lang))
            {
                Increment(counts, lang, 1);
            }
        }

        var top = counts.OrderByDescending(kv => kv.Value).FirstOrDefault().Key;
        return top switch
        {
            "C#" or "F#" => (DotnetImage, top),
            "JavaScript" or "TypeScript" => (NodeImage, top),
            "Python" => (PythonImage, top),
            "Go" => (GoImage, top),
            "Rust" => (RustImage, top),
            _ => (GenericImage, string.IsNullOrEmpty(top) ? "generic" : top),
        };
    }

    private static void Increment(Dictionary<string, int> counts, string key, int delta) =>
        counts[key] = counts.GetValueOrDefault(key) + delta;

    private static List<string> EnumerateRepoFiles(string repoRoot)
    {
        if (!Directory.Exists(repoRoot))
        {
            return [];
        }

        var result = new List<string>();
        var stack = new Stack<string>();
        stack.Push(repoRoot);
        while (stack.Count > 0 && result.Count < 400)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if (entry.Name is ".git" or ".tokonomy" or "node_modules" or "bin" or "obj" or ".venv")
                    {
                        continue;
                    }

                    if (entry is DirectoryInfo)
                    {
                        stack.Push(entry.FullName);
                    }
                    else
                    {
                        result.Add(Path.GetRelativePath(repoRoot, entry.FullName).Replace('\\', '/'));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return result;
    }
}
