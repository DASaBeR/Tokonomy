using System.Runtime.InteropServices;
using System.Security.Principal;
using Tokonomy.Runtime.Process;

namespace Tokonomy.Runtime.Setup;

public interface ISystemProbe
{
    Task<SetupEnvironmentProbe> ProbeAsync(string workingDirectory, CancellationToken ct);
}

public sealed class SystemProbe(IProcessRunner runner) : ISystemProbe
{
    public async Task<SetupEnvironmentProbe> ProbeAsync(string workingDirectory, CancellationToken ct)
    {
        var os = OperatingSystem.IsWindows() ? HostOs.Windows
            : OperatingSystem.IsLinux() ? HostOs.Linux
            : OperatingSystem.IsMacOS() ? HostOs.MacOs
            : HostOs.Other;

        var arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        var isAdmin = DetectIsAdmin(os);

        var dockerAvailable = ExecutableResolver.TryResolve("docker", workingDirectory) is not null;
        var podmanAvailable = ExecutableResolver.TryResolve("podman", workingDirectory) is not null;
        var wsbCliAvailable = os == HostOs.Windows && ExecutableResolver.TryResolve("wsb", workingDirectory) is not null;

        var dockerInfo = dockerAvailable ? await TryRunAsync(["docker", "info", "--format", "{{.ServerVersion}}"], workingDirectory, ct) : null;
        var podmanInfo = podmanAvailable ? await TryRunAsync(["podman", "info", "--format", "{{.Version.Version}}"], workingDirectory, ct) : null;
        var dockerRunning = dockerInfo is { Succeeded: true } && !string.IsNullOrWhiteSpace(dockerInfo.Stdout);
        var podmanRunning = podmanInfo is { Succeeded: true } && !string.IsNullOrWhiteSpace(podmanInfo.Stdout);

        var winEdition = os == HostOs.Windows ? await DetectWindowsEditionAsync(workingDirectory, ct) : WindowsEditionKind.None;
        var wsbEnabled = os == HostOs.Windows ? await DetectWsbFeatureAsync(workingDirectory, ct) : null;
        var wslInstalled = os == HostOs.Windows && await SucceedsAsync(["wsl", "--status"], workingDirectory, ct);
        var virt = await DetectVirtualizationAsync(os, workingDirectory, ct);

        return new SetupEnvironmentProbe
        {
            Os = os,
            Architecture = arch,
            IsAdmin = isAdmin,
            VirtualizationSupported = virt,
            WindowsEdition = winEdition,
            WslInstalled = wslInstalled,
            WindowsSandboxEnabled = wsbEnabled,
            WsbCliAvailable = wsbCliAvailable,
            DockerAvailable = dockerAvailable,
            DockerRunning = dockerRunning,
            PodmanAvailable = podmanAvailable,
            PodmanRunning = podmanRunning,
            WingetAvailable = os == HostOs.Windows && ExecutableResolver.TryResolve("winget", workingDirectory) is not null,
            HomebrewAvailable = (os == HostOs.MacOs || os == HostOs.Linux) && ExecutableResolver.TryResolve("brew", workingDirectory) is not null,
            AptAvailable = os == HostOs.Linux && ExecutableResolver.TryResolve("apt-get", workingDirectory) is not null,
            DnfAvailable = os == HostOs.Linux && ExecutableResolver.TryResolve("dnf", workingDirectory) is not null,
        };
    }

    private static bool DetectIsAdmin(HostOs os)
    {
        if (os == HostOs.Windows && OperatingSystem.IsWindows())
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        return string.Equals(Environment.UserName, "root", StringComparison.Ordinal);
    }

    private async Task<WindowsEditionKind> DetectWindowsEditionAsync(string cwd, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return WindowsEditionKind.None;
        }

        var res = await TryRunAsync(["reg", "query", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "/v", "EditionID"], cwd, ct);
        if (res is null || !res.Succeeded)
        {
            return WindowsEditionKind.Unknown;
        }

        if (res.Stdout.Contains("Core", StringComparison.OrdinalIgnoreCase)
            || res.Stdout.Contains("Home", StringComparison.OrdinalIgnoreCase))
        {
            return WindowsEditionKind.Home;
        }

        if (res.Stdout.Contains("Professional", StringComparison.OrdinalIgnoreCase)
            || res.Stdout.Contains("Enterprise", StringComparison.OrdinalIgnoreCase)
            || res.Stdout.Contains("Education", StringComparison.OrdinalIgnoreCase))
        {
            return WindowsEditionKind.ProOrEnterprise;
        }

        return WindowsEditionKind.Unknown;
    }

    private async Task<bool?> DetectWsbFeatureAsync(string cwd, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        if (ExecutableResolver.TryResolve("wsb", cwd) is not null)
        {
            return true;
        }

        var res = await TryRunAsync(["powershell", "-NoProfile", "-Command",
            "(Get-WindowsOptionalFeature -Online -FeatureName Containers-DisposableClientVM -ErrorAction SilentlyContinue).State"], cwd, ct);
        if (res is null || !res.Succeeded)
        {
            return null;
        }

        var text = res.Stdout.Trim();
        if (text.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (text.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return null;
    }

    private async Task<bool?> DetectVirtualizationAsync(HostOs os, string cwd, CancellationToken ct)
    {
        if (os == HostOs.Windows)
        {
            var res = await TryRunAsync(["powershell", "-NoProfile", "-Command",
                "(Get-CimInstance Win32_Processor | Select-Object -First 1 -ExpandProperty VirtualizationFirmwareEnabled)"], cwd, ct);
            if (res is { Succeeded: true })
            {
                if (bool.TryParse(res.Stdout.Trim(), out var v))
                {
                    return v;
                }
            }
        }
        else if (os == HostOs.Linux && File.Exists("/proc/cpuinfo"))
        {
            try
            {
                var cpu = await File.ReadAllTextAsync("/proc/cpuinfo", ct);
                return cpu.Contains("vmx", StringComparison.Ordinal) || cpu.Contains("svm", StringComparison.Ordinal);
            }
            catch (IOException)
            {
            }
        }

        return null;
    }

    private async Task<bool> SucceedsAsync(IReadOnlyList<string> args, string cwd, CancellationToken ct)
    {
        var res = await TryRunAsync(args, cwd, ct);
        return res is { Succeeded: true };
    }

    private async Task<ProcessOutcome?> TryRunAsync(IReadOnlyList<string> args, string cwd, CancellationToken ct)
    {
        try
        {
            return await runner.RunAsync(new ProcessSpec { Args = args, WorkingDirectory = cwd, Timeout = TimeSpan.FromSeconds(15) }, ct);
        }
        catch (Exception ex) when (ex is ExecutableNotFoundException or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}
