namespace Tokonomy.Runtime.Setup;

public enum HostOs
{
    Windows,
    Linux,
    MacOs,
    Other,
}

public enum WindowsEditionKind
{
    None,
    Home,
    ProOrEnterprise,
    Unknown,
}

public sealed record SetupEnvironmentProbe
{
    public required HostOs Os { get; init; }
    public required string Architecture { get; init; }
    public bool IsAdmin { get; init; }
    public bool? VirtualizationSupported { get; init; }
    public WindowsEditionKind WindowsEdition { get; init; } = WindowsEditionKind.None;
    public bool WslInstalled { get; init; }
    public bool? WindowsSandboxEnabled { get; init; }
    public bool WsbCliAvailable { get; init; }
    public bool DockerAvailable { get; init; }
    public bool DockerRunning { get; init; }
    public bool PodmanAvailable { get; init; }
    public bool PodmanRunning { get; init; }
    public bool WingetAvailable { get; init; }
    public bool HomebrewAvailable { get; init; }
    public bool AptAvailable { get; init; }
    public bool DnfAvailable { get; init; }

    public bool HasWorkingContainerRuntime => PodmanRunning || DockerRunning;
    public bool HasWorkingWindowsSandbox => Os == HostOs.Windows && WsbCliAvailable && WindowsSandboxEnabled != false;
}

public sealed record SetupStep(
    string Id,
    string Title,
    string Explanation,
    IReadOnlyList<string>? Command = null,
    bool RequiresElevation = false,
    bool MayRequireReboot = false,
    bool IsManual = false,
    string? ManualGuidance = null);

public sealed record SetupPlanOption(
    string Id,
    string Title,
    string RecommendedProvider,
    string Explanation,
    string Prerequisites,
    string EstimatedDisk,
    string EstimatedTime,
    bool MayRequireReboot,
    string? CommercialLicenceNotice,
    IReadOnlyList<SetupStep> Steps,
    string UninstallGuidance);

public sealed class SetupState
{
    public string? SelectedPlanId { get; set; }
    public string? RecommendedProvider { get; set; }
    public List<string> CompletedStepIds { get; set; } = [];
    public bool PendingReboot { get; set; }
    public bool SelfTestPassed { get; set; }
    public string? LastSelfTestDetail { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed record SelfTestCheck(string Name, bool Passed, string Detail);

public sealed record SelfTestResult(
    bool Passed,
    bool HostCanaryBlocked,
    bool NetworkBlocked,
    bool OutsideWriteBlocked,
    string Summary,
    IReadOnlyList<SelfTestCheck> Checks);
