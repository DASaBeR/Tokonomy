using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using Tokonomy.Cli.Infrastructure;
using Tokonomy.Core.Config;
using Tokonomy.Runtime.Config;
using Tokonomy.Runtime.Gates.Isolation;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Process;
using Tokonomy.Runtime.Setup;

namespace Tokonomy.Cli.Commands;

public sealed class SetupSettings : CommonSettings
{
    [CommandOption("--dry-run")]
    [Description("Show detected environment, plan options, licence notices, and uninstall guidance without changing anything.")]
    public bool DryRun { get; init; }

    [CommandOption("--verify")]
    [Description("Run the isolation self-test against the configured or detected isolation provider.")]
    public bool Verify { get; init; }

    [CommandOption("--repair")]
    [Description("Reset saved setup progress and re-run installation/verification steps.")]
    public bool Repair { get; init; }

    [CommandOption("--uninstall")]
    [Description("Show uninstall commands for the configured isolation tool and clear setup state.")]
    public bool Uninstall { get; init; }

    [CommandOption("--with-providers")]
    [Description("Also run the provider/model setup wizard (`tokonomy init`) after isolation setup.")]
    public bool WithProviders { get; init; }

    [CommandOption("--plan-id <ID>")]
    [Description("Select a specific setup plan id without prompting.")]
    public string? PlanId { get; init; }

    [CommandOption("-y|--yes")]
    [Description("Proceed non-interactively (refuses commercial licences that require explicit acceptance unless --accept-licence is given).")]
    public bool Yes { get; init; }

    [CommandOption("--accept-licence")]
    [Description("Explicitly acknowledge third-party commercial licence terms (such as Docker Desktop) when selecting that option.")]
    public bool AcceptLicence { get; init; }
}

/// <summary>
/// Beginner-friendly guided setup for isolated gate execution (Windows Sandbox, Podman, or Docker),
/// resumable across reboots via <c>~/.tokonomy/setup-state.json</c> and verified by <see cref="IsolationSelfTest"/>.
/// </summary>
public sealed class SetupCommand(IAnsiConsole console, IProcessRunner runner, Services services) : AsyncCommand<SetupSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, SetupSettings settings, CancellationToken cancellationToken)
    {
        var cwd = Directory.GetCurrentDirectory();
        var probeImpl = services.SystemProbeFactory?.Invoke(runner) ?? new SystemProbe(runner);
        var probe = await probeImpl.ProbeAsync(cwd, cancellationToken);
        var plans = SetupPlanner.BuildPlans(probe);
        var statePath = services.SetupStatePath;
        var state = settings.Repair ? new SetupState() : SetupStateStore.Load(statePath);
        if (settings.Repair)
        {
            SetupStateStore.Clear(statePath);
        }

        if (settings.Uninstall)
        {
            SetupStateStore.Clear(statePath);
            if (settings.Json)
            {
                Output.Json(console, new
                {
                    uninstalled_state = true,
                    plans = plans.Select(p => new { p.Id, p.Title, p.UninstallGuidance }),
                });
                return ExitCodes.Ok;
            }

            Ui.Banner(console, "setup --uninstall");
            Ui.Note(console, $"Cleared saved setup state ({statePath ?? SetupStateStore.DefaultPath()}).");
            foreach (var plan in plans)
            {
                console.MarkupLine($"[bold]{Markup.Escape(plan.Title)}:[/] {Markup.Escape(plan.UninstallGuidance)}");
            }

            return ExitCodes.Ok;
        }

        if (settings.Verify)
        {
            var selfTest = await RunSelfTestAsync(cwd, probe, plans, state, cancellationToken);
            state.SelfTestPassed = selfTest.Passed;
            state.LastSelfTestDetail = selfTest.Summary;
            SetupStateStore.Save(state, statePath);

            if (settings.Json)
            {
                Output.Json(console, selfTest);
                return selfTest.Passed ? ExitCodes.Ok : ExitCodes.Failed;
            }

            Ui.Banner(console, "setup --verify");
            RenderSelfTest(selfTest);
            return selfTest.Passed ? ExitCodes.Ok : ExitCodes.Failed;
        }

        var selected = PickPlan(probe, plans, state, settings);
        if (settings.DryRun)
        {
            if (settings.Json)
            {
                Output.Json(console, new { probe, state, selected_plan = selected, plans });
                return selected is null ? ExitCodes.Failed : ExitCodes.Ok;
            }

            Ui.Banner(console, "setup --dry-run");
            RenderProbe(probe);
            if (selected is not null)
            {
                RenderPlan(selected);
            }
            else
            {
                Output.Warn(console, "No isolation plan matched this platform.");
            }

            return selected is null ? ExitCodes.Failed : ExitCodes.Ok;
        }

        Ui.Banner(console, "setup");
        RenderProbe(probe);
        if (selected is null)
        {
            Output.Error(console, "No supported isolation plan is available for this platform.");
            return ExitCodes.Failed;
        }

        if (selected.CommercialLicenceNotice is { } notice)
        {
            Output.Warn(console, "Licence notice: " + notice);
            if (!settings.AcceptLicence)
            {
                if (!Ui.IsInteractive(console) || settings.Yes)
                {
                    Output.Error(console, "Refusing to accept third-party commercial licence silently. Re-run with `--accept-licence` or choose Podman.");
                    return ExitCodes.Usage;
                }

                if (!console.Confirm("Have you reviewed and accepted these licence terms?", defaultValue: false))
                {
                    Output.Warn(console, "Setup paused before accepting licence terms.");
                    return ExitCodes.Usage;
                }
            }
        }

        state.SelectedPlanId = selected.Id;
        state.RecommendedProvider = selected.RecommendedProvider;
        state.PendingReboot = false;
        SetupStateStore.Save(state, statePath);

        RenderPlan(selected);

        foreach (var step in selected.Steps)
        {
            if (state.CompletedStepIds.Contains(step.Id, StringComparer.Ordinal))
            {
                Ui.Done(console, $"Already completed: {step.Title}");
                continue;
            }

            if (step.IsManual)
            {
                Output.Warn(console, $"Manual step required: {step.Title}");
                if (!string.IsNullOrWhiteSpace(step.ManualGuidance))
                {
                    Ui.Note(console, step.ManualGuidance);
                }

                state.PendingReboot = step.MayRequireReboot;
                SetupStateStore.Save(state, statePath);
                return ExitCodes.Ok;
            }

            if (step.Command is { Count: > 0 } cmd)
            {
                var approved = settings.Yes || !Ui.IsInteractive(console) || console.Confirm(
                    $"Run step '{step.Title}' ({string.Join(' ', cmd)})?", defaultValue: true);
                if (!approved)
                {
                    Output.Warn(console, $"Skipped '{step.Title}'. Re-run `tokonomy setup` to resume.");
                    return ExitCodes.Usage;
                }

                if (step.RequiresElevation && !probe.IsAdmin && OperatingSystem.IsWindows())
                {
                    Output.Warn(console, $"'{step.Title}' requires Administrator privileges. Re-run in an elevated terminal or run: {string.Join(' ', cmd)}");
                    state.PendingReboot = step.MayRequireReboot;
                    SetupStateStore.Save(state, statePath);
                    return ExitCodes.Failed;
                }

                var res = await runner.RunAsync(new ProcessSpec { Args = cmd, WorkingDirectory = cwd, Timeout = TimeSpan.FromMinutes(10) }, cancellationToken);
                if (!res.Succeeded)
                {
                    Output.Error(console, $"Step '{step.Title}' failed (exit {res.ExitCode}): {(string.IsNullOrWhiteSpace(res.Stderr) ? res.Stdout : res.Stderr).Trim()}");
                    Ui.Note(console, "Re-run `tokonomy setup --repair` to retry cleanly.");
                    return ExitCodes.Failed;
                }
            }

            state.CompletedStepIds.Add(step.Id);
            SetupStateStore.Save(state, statePath);
            Ui.Done(console, step.Title);

            if (step.MayRequireReboot)
            {
                state.PendingReboot = true;
                SetupStateStore.Save(state, statePath);
                Ui.Note(console, "A system restart is needed before verifying isolation. After restarting, run `tokonomy setup --verify`.");
                return ExitCodes.Ok;
            }
        }

        // Run isolation self-test before reporting ready.
        var verification = await RunSelfTestAsync(cwd, probe, plans, state, cancellationToken);
        state.SelfTestPassed = verification.Passed;
        state.LastSelfTestDetail = verification.Summary;
        SetupStateStore.Save(state, statePath);
        RenderSelfTest(verification);

        if (!verification.Passed)
        {
            return ExitCodes.Failed;
        }

        if (settings.WithProviders)
        {
            var wizard = await new SetupWizard(console, runner).RunAsync(cwd, new SetupOptions
            {
                Yes = settings.Yes,
                Isolation = selected.RecommendedProvider,
            }, cancellationToken);
            if (wizard is null)
            {
                return ExitCodes.Failed;
            }
        }

        return ExitCodes.Ok;
    }

    private SetupPlanOption? PickPlan(SetupEnvironmentProbe probe, IReadOnlyList<SetupPlanOption> plans, SetupState state, SetupSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.PlanId))
        {
            return plans.FirstOrDefault(p => string.Equals(p.Id, settings.PlanId, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(state.SelectedPlanId))
        {
            var resumed = plans.FirstOrDefault(p => string.Equals(p.Id, state.SelectedPlanId, StringComparison.OrdinalIgnoreCase));
            if (resumed is not null)
            {
                return resumed;
            }
        }

        if (plans.Count == 0)
        {
            return null;
        }

        if (settings.DryRun || settings.Yes || !Ui.IsInteractive(console))
        {
            return plans[0];
        }

        var prompt = new SelectionPrompt<SetupPlanOption>()
            .Title("Choose how Tokonomy isolates gate tests")
            .UseConverter(p => p.Title)
            .AddChoices(plans);
        return console.Prompt(prompt);
    }

    private async Task<SelfTestResult> RunSelfTestAsync(
        string cwd, SetupEnvironmentProbe probe, IReadOnlyList<SetupPlanOption> plans, SetupState state, CancellationToken ct)
    {
        IGateExecutionProvider? provider = services.SelfTestProviderFactory?.Invoke(cwd);
        if (provider is null)
        {
            var configDir = ConfigLoader.FindConfigDirectory(cwd);
            if (configDir is not null)
            {
                var loaded = ConfigLoader.Load(configDir);
                if (!loaded.HasErrors && loaded.Policy.GateExecution is { } gx)
                {
                    try
                    {
                        provider = GateExecutionFactory.Create(gx, runner, loaded.RepoRoot, [], loaded.Policy.KeyVariables);
                    }
                    catch (GateIsolationUnavailableException ex)
                    {
                        return new SelfTestResult(false, false, false, false, ex.Message, [new SelfTestCheck("provider-create", false, ex.Message)]);
                    }
                }
            }
        }

        if (provider is null)
        {
            var chosenProvider = state.RecommendedProvider ?? (plans.Count > 0 ? plans[0].RecommendedProvider : null);
            var root = GateEnvStore.DefaultRoot() ?? Path.Combine(HostPathGuard.DefaultAppDataDir() ?? Path.GetTempPath(), "gate-envs");
            if (chosenProvider == GateExecutionConfig.WindowsSandboxProvider && probe.HasWorkingWindowsSandbox)
            {
                provider = new WindowsSandboxProvider(runner, new GateExecutionConfig { Provider = GateExecutionConfig.WindowsSandboxProvider }, new GateEnvStore(root), []);
            }
            else if (probe.HasWorkingContainerRuntime)
            {
                var gx = new GateExecutionConfig { Provider = GateExecutionConfig.ContainerProvider };
                gx.Container.Runtime = probe.PodmanRunning ? ContainerGateConfig.RuntimePodman : ContainerGateConfig.RuntimeDocker;
                provider = new ContainerGateProvider(runner, gx, new GateEnvStore(root), cwd,
                    new SelectedContainerImage(ContainerImageSelector.GenericImage, "selftest", null, new ContainerConfigInspection(), false));
            }
            else
            {
                return new SelfTestResult(false, false, false, false,
                    "No working isolated provider found yet; run `tokonomy setup` to install/start Windows Sandbox, Podman, or Docker.",
                    [new SelfTestCheck("provider-detected", false, "no running isolated gate provider")]);
            }
        }

        var canaryRoot = Path.Combine(HostPathGuard.DefaultAppDataDir() ?? Path.GetTempPath(), "selftest");
        return await IsolationSelfTest.RunAsync(provider, canaryRoot, ct);
    }

    private void RenderProbe(SetupEnvironmentProbe probe)
    {
        var table = new Table().Border(TableBorder.Rounded).AddColumns("Property", "Detected");
        table.AddRow("OS / Arch", $"{probe.Os} ({probe.Architecture})");
        if (probe.Os == HostOs.Windows)
        {
            table.AddRow("Windows edition", probe.WindowsEdition.ToString());
            table.AddRow("Windows Sandbox", probe.HasWorkingWindowsSandbox ? "available" : probe.WindowsSandboxEnabled == false ? "disabled" : "not detected");
            table.AddRow("WSL2", probe.WslInstalled ? "installed" : "not detected");
        }

        table.AddRow("Podman", probe.PodmanRunning ? "running" : probe.PodmanAvailable ? "installed (not running)" : "not installed");
        table.AddRow("Docker", probe.DockerRunning ? "running" : probe.DockerAvailable ? "installed (daemon not running)" : "not installed");
        table.AddRow("Virtualization", probe.VirtualizationSupported?.ToString() ?? "unknown");
        console.Write(table);
    }

    private void RenderPlan(SetupPlanOption plan)
    {
        console.WriteLine();
        console.MarkupLine($"[bold]Plan:[/] {Markup.Escape(plan.Title)} ([aqua]{Markup.Escape(plan.RecommendedProvider)}[/])");
        console.MarkupLine($"  {Markup.Escape(plan.Explanation)}");
        console.MarkupLine($"  [grey]Prerequisites:[/] {Markup.Escape(plan.Prerequisites)}");
        console.MarkupLine($"  [grey]Disk / time:[/] {Markup.Escape(plan.EstimatedDisk)} · {Markup.Escape(plan.EstimatedTime)}");
        if (plan.CommercialLicenceNotice is { } notice)
        {
            console.MarkupLine($"  [yellow]Licence notice:[/] {Markup.Escape(notice)}");
        }

        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var s = plan.Steps[i];
            var cmd = s.Command is { Count: > 0 } ? $" (`{string.Join(' ', s.Command)}`)" : "";
            console.MarkupLine($"  {i + 1}. {Markup.Escape(s.Title)}{Markup.Escape(cmd)} — [grey]{Markup.Escape(s.Explanation)}[/]");
        }

        console.MarkupLine($"  [grey]Uninstall:[/] {Markup.Escape(plan.UninstallGuidance)}");
    }

    private void RenderSelfTest(SelfTestResult result)
    {
        foreach (var check in result.Checks)
        {
            if (check.Passed)
            {
                Ui.Done(console, $"{check.Name}: {check.Detail}");
            }
            else
            {
                Output.Error(console, $"{check.Name}: {check.Detail}");
            }
        }

        if (result.Passed)
        {
            Ui.Done(console, result.Summary);
        }
        else
        {
            Output.Error(console, result.Summary);
        }
    }
}
