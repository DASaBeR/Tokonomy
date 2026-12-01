using System.Text.Json;
using Tokonomy.Runtime.Git;

namespace Tokonomy.Runtime.Setup;

/// <summary>
/// Persists resumable <c>tokonomy setup</c> state in <c>~/.tokonomy/setup-state.json</c>
/// so multi-step installs can continue cleanly after a reboot or WSL setup.
/// </summary>
public static class SetupStateStore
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
            return Path.Combine(home, ".tokonomy", "setup-state.json");
        }

        return Path.Combine(HostPathGuard.DefaultAppDataDir() ?? Path.GetTempPath(), "setup-state.json");
    }

    public static SetupState Load(string? path = null)
    {
        var file = path ?? DefaultPath();
        if (!File.Exists(file))
        {
            return new SetupState();
        }

        try
        {
            return JsonSerializer.Deserialize<SetupState>(File.ReadAllText(file), JsonOptions) ?? new SetupState();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new SetupState();
        }
    }

    public static void Save(SetupState state, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.UpdatedAt = DateTimeOffset.UtcNow;
        var file = path ?? DefaultPath();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        File.WriteAllText(file, JsonSerializer.Serialize(state, JsonOptions));
    }

    public static void Clear(string? path = null)
    {
        var file = path ?? DefaultPath();
        if (File.Exists(file))
        {
            File.Delete(file);
        }
    }
}
