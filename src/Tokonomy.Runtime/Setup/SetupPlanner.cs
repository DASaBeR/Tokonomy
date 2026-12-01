using Tokonomy.Core.Config;

namespace Tokonomy.Runtime.Setup;

/// <summary>
/// Builds OS-specific, beginner-friendly isolation setup plans from probed capabilities (D-8.3).
/// Prefers an already-working isolated provider first, then Podman over Docker Desktop (licence notice).
/// </summary>
public static class SetupPlanner
{
    public const string DockerDesktopLicenceNotice =
        "Docker Desktop requires a paid subscription for larger commercial organizations " +
        "(more than 250 employees or more than $10M annual revenue; verify current Docker Desktop terms before accepting). " +
        "Podman is open-source and free for all organizations.";

    public static IReadOnlyList<SetupPlanOption> BuildPlans(SetupEnvironmentProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var plans = new List<SetupPlanOption>();

        if (probe.HasWorkingWindowsSandbox)
        {
            plans.Add(new SetupPlanOption(
                "existing-windows-sandbox",
                "Use existing Windows Sandbox",
                GateExecutionConfig.WindowsSandboxProvider,
                "Windows Sandbox (`wsb`) is already installed and ready for Hyper-V isolated gates.",
                "Windows 10/11 Pro, Enterprise, or Education (24H2+)",
                "0 MB (already installed)",
                "~1 minute (self-test only)",
                MayRequireReboot: false,
                CommercialLicenceNotice: null,
                Steps:
                [
                    new SetupStep("verify-wsb", "Verify Windows Sandbox isolation", "Run a quick canary self-test inside Windows Sandbox."),
                ],
                UninstallGuidance: "Disable-WindowsOptionalFeature -Online -FeatureName Containers-DisposableClientVM"));
        }

        if (probe.HasWorkingContainerRuntime)
        {
            var rt = probe.PodmanRunning ? "Podman" : "Docker";
            plans.Add(new SetupPlanOption(
                probe.PodmanRunning ? "existing-podman" : "existing-docker",
                $"Use existing {rt} container runtime",
                GateExecutionConfig.ContainerProvider,
                $"{rt} is already running on this machine and can run isolated container gates.",
                $"{rt} daemon/machine running",
                "~200-800 MB for pinned language base image cache",
                "~1-2 minutes",
                MayRequireReboot: false,
                CommercialLicenceNotice: probe.PodmanRunning ? null : DockerDesktopLicenceNotice,
                Steps:
                [
                    new SetupStep("verify-container", $"Verify {rt} container isolation", $"Run the container isolation self-test via {rt.ToLowerInvariant()}."),
                ],
                UninstallGuidance: probe.PodmanRunning
                    ? "Remove unused cached images with `podman image prune -a`."
                    : "Remove unused cached images with `docker image prune -a`."));
        }

        switch (probe.Os)
        {
            case HostOs.Windows:
                AddWindowsPlans(probe, plans);
                break;
            case HostOs.Linux:
                AddLinuxPlans(probe, plans);
                break;
            case HostOs.MacOs:
                AddMacPlans(probe, plans);
                break;
        }

        return plans;
    }

    private static void AddWindowsPlans(SetupEnvironmentProbe probe, List<SetupPlanOption> plans)
    {
        if (probe.WindowsEdition != WindowsEditionKind.Home && !probe.HasWorkingWindowsSandbox)
        {
            var steps = new List<SetupStep>();
            if (probe.VirtualizationSupported == false)
            {
                steps.Add(new SetupStep(
                    "enable-bios-virt",
                    "Enable hardware virtualization in BIOS/UEFI",
                    "Firmware virtualization (Intel VT-x / AMD-V) is disabled; Windows Sandbox and WSL2 require it.",
                    IsManual: true,
                    MayRequireReboot: true,
                    ManualGuidance: "Reboot into your PC's BIOS/UEFI firmware settings, enable Virtualization Technology (VT-x / SVM), save, and re-run `tokonomy setup`."));
            }

            steps.Add(new SetupStep(
                "enable-wsb",
                "Enable Windows Sandbox optional feature",
                "Turns on Microsoft's lightweight disposable VM feature (no third-party software).",
                Command: ["powershell", "-NoProfile", "-Command", "Enable-WindowsOptionalFeature -Online -FeatureName Containers-DisposableClientVM -All -NoRestart"],
                RequiresElevation: true,
                MayRequireReboot: true));

            plans.Add(new SetupPlanOption(
                "windows-sandbox",
                "Enable Windows Sandbox (recommended on Windows Pro/Enterprise/Education)",
                GateExecutionConfig.WindowsSandboxProvider,
                "Runs every gate batch inside a fresh Hyper-V isolated Windows Sandbox VM.",
                "Windows 10/11 Pro, Enterprise, or Education (24H2+), hardware virtualization, administrator prompt, reboot",
                "~500 MB Windows feature",
                "2-5 minutes + reboot",
                MayRequireReboot: true,
                CommercialLicenceNotice: null,
                Steps: steps,
                UninstallGuidance: "Run as Administrator: `Disable-WindowsOptionalFeature -Online -FeatureName Containers-DisposableClientVM`"));
        }

        if (!probe.PodmanRunning)
        {
            var steps = new List<SetupStep>();
            if (probe.VirtualizationSupported == false)
            {
                steps.Add(new SetupStep(
                    "enable-bios-virt",
                    "Enable hardware virtualization in BIOS/UEFI",
                    "WSL2 and Podman require firmware virtualization.",
                    IsManual: true,
                    MayRequireReboot: true,
                    ManualGuidance: "Enable Intel VT-x or AMD-V in BIOS/UEFI, restart Windows, and re-run `tokonomy setup`."));
            }

            if (!probe.WslInstalled)
            {
                steps.Add(new SetupStep(
                    "install-wsl2",
                    "Install WSL2",
                    "Installs Windows Subsystem for Linux 2 so Podman containers run isolated on Windows.",
                    Command: ["wsl", "--install", "--no-launch"],
                    RequiresElevation: true,
                    MayRequireReboot: true));
            }

            if (!probe.PodmanAvailable)
            {
                steps.Add(probe.WingetAvailable
                    ? new SetupStep("install-podman", "Install Podman via winget", "Installs the open-source Podman CLI.",
                        Command: ["winget", "install", "--id", "RedHat.Podman", "-e", "--source", "winget"])
                    : new SetupStep("install-podman-manual", "Install Podman for Windows", "Download and run the official Podman Windows installer.",
                        IsManual: true, ManualGuidance: "Install Podman from https://podman.io/docs/installation and re-run `tokonomy setup`."));
            }

            steps.Add(new SetupStep("podman-machine-init", "Initialize Podman machine", "Creates the local WSL2 container VM.", Command: ["podman", "machine", "init"]));
            steps.Add(new SetupStep("podman-machine-start", "Start Podman machine", "Starts the local Podman container VM.", Command: ["podman", "machine", "start"]));

            plans.Add(new SetupPlanOption(
                "windows-podman",
                probe.WindowsEdition == WindowsEditionKind.Home ? "Install WSL2 + Podman (recommended on Windows Home)" : "Install WSL2 + Podman",
                GateExecutionConfig.ContainerProvider,
                "Open-source container engine running gates in isolated Linux containers via WSL2.",
                "Windows 10/11 (Home supported), hardware virtualization",
                "~1.5 GB (WSL2 + Podman machine)",
                "5-10 minutes",
                MayRequireReboot: !probe.WslInstalled,
                CommercialLicenceNotice: null,
                Steps: steps,
                UninstallGuidance: "`podman machine rm -f` then `winget uninstall RedHat.Podman`"));
        }

        if (!probe.DockerRunning)
        {
            var dockerSteps = new List<SetupStep>();
            if (!probe.DockerAvailable)
            {
                dockerSteps.Add(probe.WingetAvailable
                    ? new SetupStep("install-docker-desktop", "Install Docker Desktop via winget", "Installs Docker Desktop (requires accepting Docker Desktop terms).",
                        Command: ["winget", "install", "--id", "Docker.DockerDesktop", "-e", "--source", "winget"],
                        MayRequireReboot: true)
                    : new SetupStep("install-docker-manual", "Install Docker Desktop", "Install Docker Desktop manually after reviewing licence terms.",
                        IsManual: true, ManualGuidance: "Download Docker Desktop from https://www.docker.com/products/docker-desktop/ and re-run `tokonomy setup`."));
            }
            else
            {
                dockerSteps.Add(new SetupStep("start-docker", "Start Docker Desktop", "Docker CLI is installed, but the daemon is not running.",
                    IsManual: true, ManualGuidance: "Start Docker Desktop, wait until the engine is running, then re-run `tokonomy setup --verify`."));
            }

            plans.Add(new SetupPlanOption(
                "windows-docker",
                "Use Docker Desktop (alternative; commercial licence check)",
                GateExecutionConfig.ContainerProvider,
                "Runs isolated container gates using Docker Desktop.",
                "Windows 10/11 with WSL2 or Hyper-V",
                "~2 GB",
                "5-10 minutes",
                MayRequireReboot: !probe.DockerAvailable,
                CommercialLicenceNotice: DockerDesktopLicenceNotice,
                Steps: dockerSteps,
                UninstallGuidance: "Uninstall Docker Desktop via Windows Settings -> Apps or `winget uninstall Docker.DockerDesktop`."));
        }
    }

    private static void AddLinuxPlans(SetupEnvironmentProbe probe, List<SetupPlanOption> plans)
    {
        if (!probe.PodmanRunning)
        {
            var steps = new List<SetupStep>();
            if (!probe.PodmanAvailable)
            {
                if (probe.AptAvailable)
                {
                    steps.Add(new SetupStep("apt-update", "Update apt package index", "Refreshes distro package metadata.",
                        Command: ["sudo", "apt-get", "update"], RequiresElevation: true));
                    steps.Add(new SetupStep("apt-podman", "Install Podman via apt", "Installs rootless Podman from official distro repositories.",
                        Command: ["sudo", "apt-get", "install", "-y", "podman"], RequiresElevation: true));
                }
                else if (probe.DnfAvailable)
                {
                    steps.Add(new SetupStep("dnf-podman", "Install Podman via dnf", "Installs rootless Podman from official distro repositories.",
                        Command: ["sudo", "dnf", "install", "-y", "podman"], RequiresElevation: true));
                }
                else
                {
                    steps.Add(new SetupStep("linux-podman-manual", "Install Podman using your distribution's package manager",
                        "Neither apt-get nor dnf was detected.", IsManual: true,
                        ManualGuidance: "Install `podman` using your distro's package manager and re-run `tokonomy setup`."));
                }
            }

            steps.Add(new SetupStep("verify-podman", "Verify rootless Podman", "Checks that Podman can inspect containers.", Command: ["podman", "info"]));

            plans.Add(new SetupPlanOption(
                "linux-podman",
                "Install rootless Podman (recommended on Linux)",
                GateExecutionConfig.ContainerProvider,
                "Runs gates in rootless Linux containers with no daemon required.",
                "Linux with user namespaces enabled",
                "~150 MB",
                "1-3 minutes",
                MayRequireReboot: false,
                CommercialLicenceNotice: null,
                Steps: steps,
                UninstallGuidance: probe.AptAvailable ? "`sudo apt-get remove podman`" : "`sudo dnf remove podman`"));
        }

        if (!probe.DockerRunning && probe.DockerAvailable)
        {
            plans.Add(new SetupPlanOption(
                "linux-docker-start",
                "Start Docker Engine service",
                GateExecutionConfig.ContainerProvider,
                "Docker CLI is installed, but the daemon is not running or accessible to your user.",
                "systemd + docker group membership",
                "0 MB",
                "~1 minute",
                MayRequireReboot: false,
                CommercialLicenceNotice: null,
                Steps:
                [
                    new SetupStep("start-docker-service", "Start Docker service", "Starts the Docker daemon.",
                        Command: ["sudo", "systemctl", "start", "docker"], RequiresElevation: true),
                ],
                UninstallGuidance: "`sudo systemctl stop docker`"));
        }
    }

    private static void AddMacPlans(SetupEnvironmentProbe probe, List<SetupPlanOption> plans)
    {
        if (!probe.PodmanRunning)
        {
            var steps = new List<SetupStep>();
            if (!probe.PodmanAvailable)
            {
                steps.Add(probe.HomebrewAvailable
                    ? new SetupStep("brew-podman", "Install Podman via Homebrew", "Installs open-source Podman CLI.", Command: ["brew", "install", "podman"])
                    : new SetupStep("mac-podman-manual", "Install Homebrew or Podman", "Homebrew was not found.",
                        IsManual: true, ManualGuidance: "Install Homebrew (https://brew.sh) or Podman Desktop (https://podman.io) and re-run `tokonomy setup`."));
            }

            steps.Add(new SetupStep("podman-machine-init", "Initialize Podman VM", "Creates the Apple Virtualization / QEMU Linux VM.", Command: ["podman", "machine", "init"]));
            steps.Add(new SetupStep("podman-machine-start", "Start Podman VM", "Starts the Podman Linux VM.", Command: ["podman", "machine", "start"]));

            plans.Add(new SetupPlanOption(
                "macos-podman",
                "Install Podman via Homebrew (recommended on macOS)",
                GateExecutionConfig.ContainerProvider,
                "Runs isolated Linux gate containers via Podman VM without Docker Desktop.",
                "macOS 13+ (Apple Silicon or Intel), Homebrew",
                "~1.5 GB",
                "3-5 minutes",
                MayRequireReboot: false,
                CommercialLicenceNotice: null,
                Steps: steps,
                UninstallGuidance: "`podman machine rm -f && brew uninstall podman`"));
        }

        if (!probe.DockerRunning)
        {
            var steps = new List<SetupStep>();
            if (!probe.DockerAvailable && probe.HomebrewAvailable)
            {
                steps.Add(new SetupStep("brew-docker-desktop", "Install Docker Desktop via Homebrew Cask", "Installs Docker Desktop (subject to Docker licence terms).",
                    Command: ["brew", "install", "--cask", "docker"]));
            }
            else if (!probe.DockerAvailable)
            {
                steps.Add(new SetupStep("mac-docker-manual", "Install Docker Desktop", "Download Docker Desktop manually after checking licence terms.",
                    IsManual: true, ManualGuidance: "Download Docker Desktop from https://www.docker.com/products/docker-desktop/ and start it."));
            }
            else
            {
                steps.Add(new SetupStep("mac-docker-start", "Start Docker Desktop", "Docker CLI is installed, but the engine is not running.",
                    IsManual: true, ManualGuidance: "Open Docker Desktop from Applications and wait for the engine to report running."));
            }

            plans.Add(new SetupPlanOption(
                "macos-docker",
                "Use Docker Desktop (alternative; commercial licence check)",
                GateExecutionConfig.ContainerProvider,
                "Runs isolated container gates using Docker Desktop.",
                "macOS 13+",
                "~2 GB",
                "3-6 minutes",
                MayRequireReboot: false,
                CommercialLicenceNotice: DockerDesktopLicenceNotice,
                Steps: steps,
                UninstallGuidance: "`brew uninstall --cask docker` or move Docker.app to Trash."));
        }
    }
}
