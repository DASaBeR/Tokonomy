using Tokonomy.Core.Config;
using Tokonomy.Runtime.Gates.Isolation;
using Tokonomy.Runtime.Process;
using Tokonomy.Runtime.Setup;

namespace Tokonomy.Runtime.Tests;

public sealed class SetupPlannerAndSelfTestTests
{
    [Fact]
    public void Setup_planner_builds_os_specific_plans_with_podman_preference_and_docker_licence_notice()
    {
        var winPro = SetupPlanner.BuildPlans(new SetupEnvironmentProbe
        {
            Os = HostOs.Windows,
            Architecture = "x64",
            WindowsEdition = WindowsEditionKind.ProOrEnterprise,
            VirtualizationSupported = true,
            WingetAvailable = true,
        });
        Assert.Equal("windows-sandbox", winPro[0].Id);
        Assert.Equal(GateExecutionConfig.WindowsSandboxProvider, winPro[0].RecommendedProvider);
        Assert.Contains(winPro, p => p.Id == "windows-docker" && p.CommercialLicenceNotice is not null);

        var winHome = SetupPlanner.BuildPlans(new SetupEnvironmentProbe
        {
            Os = HostOs.Windows,
            Architecture = "x64",
            WindowsEdition = WindowsEditionKind.Home,
            VirtualizationSupported = true,
            WingetAvailable = true,
        });
        Assert.Equal("windows-podman", winHome[0].Id);
        Assert.Equal(GateExecutionConfig.ContainerProvider, winHome[0].RecommendedProvider);
        Assert.Null(winHome[0].CommercialLicenceNotice);
        Assert.Contains(winHome, p => p.Id == "windows-docker" && p.CommercialLicenceNotice!.Contains("250", StringComparison.Ordinal));

        var linux = SetupPlanner.BuildPlans(new SetupEnvironmentProbe
        {
            Os = HostOs.Linux,
            Architecture = "x64",
            AptAvailable = true,
        });
        Assert.Equal("linux-podman", linux[0].Id);
        Assert.Contains(linux[0].Steps, s => s.Command is not null && s.Command.Contains("apt-get"));

        var mac = SetupPlanner.BuildPlans(new SetupEnvironmentProbe
        {
            Os = HostOs.MacOs,
            Architecture = "arm64",
            HomebrewAvailable = true,
        });
        Assert.Equal("macos-podman", mac[0].Id);
        Assert.Contains(mac[0].Steps, s => s.Command is not null && s.Command.Contains("brew"));
    }

    [Fact]
    public async Task Isolation_self_test_catches_weakened_providers_and_passes_when_boundaries_hold()
    {
        using var canaryDir = new TempDir();

        // 1. HostUnsafeGateProvider is immediately caught as unisolated
        var hostRes = await IsolationSelfTest.RunAsync(new HostUnsafeGateProvider(new ProcessRunner(), []), canaryDir.Path, default);
        Assert.False(hostRes.Passed);
        Assert.Contains("without isolation", hostRes.Summary, StringComparison.OrdinalIgnoreCase);

        // 2. Deliberately weakened isolated provider that returns CONNECTED on network check fails self-test
        var weakNet = new ScriptedIsolationProvider(onRun: cmd =>
            cmd.Name == "selftest-network-none"
                ? new GateCommandResult { Termination = GateTermination.Completed, ExitCode = 0, Output = "CONNECTED" }
                : new GateCommandResult { Termination = GateTermination.Completed, ExitCode = 1, Output = "denied" });
        var weakNetRes = await IsolationSelfTest.RunAsync(weakNet, canaryDir.Path, default);
        Assert.False(weakNetRes.Passed);
        Assert.False(weakNetRes.NetworkBlocked);

        // 3. Deliberately weakened provider that leaks host canary fails self-test
        var leakCanary = new ScriptedIsolationProvider(onRun: cmd =>
        {
            if (cmd.Name == "selftest-host-canary")
            {
                var canaryFile = Directory.EnumerateFiles(canaryDir.Path, "canary-*.txt").Single();
                return new GateCommandResult { Termination = GateTermination.Completed, ExitCode = 0, Output = File.ReadAllText(canaryFile) };
            }

            return new GateCommandResult { Termination = GateTermination.Completed, ExitCode = 1, Output = "blocked" };
        });
        var leakRes = await IsolationSelfTest.RunAsync(leakCanary, canaryDir.Path, default);
        Assert.False(leakRes.Passed);
        Assert.False(leakRes.HostCanaryBlocked);

        // 4. Clean isolated provider passes all 3 checks
        var clean = new ScriptedIsolationProvider(onRun: _ =>
            new GateCommandResult { Termination = GateTermination.Completed, ExitCode = 1, Output = "blocked" });
        var passRes = await IsolationSelfTest.RunAsync(clean, canaryDir.Path, default);
        Assert.True(passRes.Passed);
        Assert.True(passRes.HostCanaryBlocked);
        Assert.True(passRes.NetworkBlocked);
        Assert.True(passRes.OutsideWriteBlocked);
    }

    [Fact]
    public void Setup_state_store_round_trips_and_clears_resumable_progress()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "setup-state.json");
        var state = new SetupState
        {
            SelectedPlanId = "windows-sandbox",
            RecommendedProvider = GateExecutionConfig.WindowsSandboxProvider,
            CompletedStepIds = ["enable-wsb"],
            PendingReboot = true,
            SelfTestPassed = false,
        };

        SetupStateStore.Save(state, path);
        var loaded = SetupStateStore.Load(path);
        Assert.Equal("windows-sandbox", loaded.SelectedPlanId);
        Assert.True(loaded.PendingReboot);
        Assert.Contains("enable-wsb", loaded.CompletedStepIds);

        SetupStateStore.Clear(path);
        Assert.False(File.Exists(path));
    }

    private sealed class ScriptedIsolationProvider(Func<GateCommand, GateCommandResult> onRun) : IGateExecutionProvider
    {
        public string Name => "scripted-container";
        public bool IsIsolated => true;
        public Task<ProviderStatus> CheckAsync(CancellationToken ct) => Task.FromResult(ProviderStatus.Ok("ready"));
        public Task<IGateEnvironment> CreateAsync(GateEnvironmentRequest request, CancellationToken ct) =>
            Task.FromResult<IGateEnvironment>(new ScriptedEnv(onRun));

        private sealed class ScriptedEnv(Func<GateCommand, GateCommandResult> onRun) : IGateEnvironment
        {
            public TimeSpan StartupTime => TimeSpan.Zero;
            public Task<GateCommandResult> RunAsync(GateCommand command, CancellationToken ct) => Task.FromResult(onRun(command));
            public Task<string?> ExportDependenciesAsync(string destination, CancellationToken ct) => Task.FromResult<string?>(null);
            public Task<string?> DestroyAsync(bool failed = false) => Task.FromResult<string?>(null);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
