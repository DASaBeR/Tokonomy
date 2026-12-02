using Spectre.Console;
using Spectre.Console.Cli;
using Tokonomy.Cli.Commands;
using Tokonomy.Cli.Infrastructure;
using Tokonomy.Runtime.Process;

namespace Tokonomy.Cli;

public static class TokonomyApp
{
    public static async Task<int> RunAsync(string[] args, IAnsiConsole console, IProcessRunner? runner = null, Services? services = null)
    {
        // No arguments in a real terminal: open the interactive menu. (Pipes/CI keep printing help.)
        if (args.Length == 0 && Ui.IsInteractive(console))
        {
            return await new Infrastructure.Tui.Shell(console, a => RunCommandsAsync(a, console, runner, services)).RunAsync();
        }

        if (args is ["shell"])
        {
            return await new Infrastructure.Tui.Shell(console, a => RunCommandsAsync(a, console, runner, services)).RunAsync();
        }

        return await RunCommandsAsync(args, console, runner, services);
    }

    private static async Task<int> RunCommandsAsync(string[] args, IAnsiConsole console, IProcessRunner? runner, Services? services)
    {
        var registrar = new TypeRegistrar();
        registrar.RegisterInstance(typeof(IAnsiConsole), console);
        registrar.RegisterInstance(typeof(IProcessRunner), runner ?? new ProcessRunner());
        registrar.RegisterInstance(typeof(Services), services ?? new Services());

        var app = new CommandApp(registrar);
        app.Configure(config =>
        {
            config.SetApplicationName("tokonomy");
            config.ConfigureConsole(console);
            config.SetExceptionHandler((ex, _) =>
            {
                if (ex is OperationCanceledException)
                {
                    Output.Warn(console, "Cancelled.");
                    return 130;
                }

                Output.Error(console, ex.Message);
                return ex is CommandParseException or CommandRuntimeException ? ExitCodes.Usage : ExitCodes.Failed;
            });

            config.AddCommand<BuildCommand>("build").WithDescription("Do everything in one go: set up, plan, confirm, build and verify, merge.")
                .WithExample("build", "\"a responsive landing page for a SaaS product\"");
            config.AddCommand<InitCommand>("init").WithDescription("Guided setup: pick who plans and who codes (no files to edit).");
            config.AddCommand<SetupCommand>("setup").WithDescription("Guided setup and isolation self-test for Windows Sandbox, Podman, or Docker.");
            config.AddCommand<DoctorCommand>("doctor").WithDescription("Check git, executors, capabilities, API keys and gate tools.");
            config.AddCommand<PlanCommand>("plan").WithDescription("Step by step: only plan (see the plan, then use `run`).")
                .WithExample("plan", "\"Add rate limiting to /login\"");
            config.AddCommand<RunCommand>("run").WithDescription("Step by step: execute the latest plan.");
            config.AddCommand<LoginCommand>("login").WithDescription("Sign Claude Code, Codex or Antigravity in to its provider (opens the browser).")
                .WithExample("login", "codex");
            config.AddBranch("proxy", proxy =>
            {
                proxy.SetDescription("Send every connection through an HTTP or SOCKS5 proxy (per user).");
                proxy.SetDefaultCommand<ProxyShowCommand>();
                proxy.AddCommand<ProxySetCommand>("set").WithDescription("Save and turn on a proxy.")
                    .WithExample("proxy", "set", "127.0.0.1:10808");
                proxy.AddCommand<ProxyScopeCommand>("scope").WithDescription("Choose which models or connections use the proxy.")
                    .WithExample("proxy", "scope", "--only", "openrouter");
                proxy.AddCommand<ProxyOnCommand>("on").WithDescription("Turn the saved proxy on.");
                proxy.AddCommand<ProxyOffCommand>("off").WithDescription("Turn the proxy off (the address is kept).");
                proxy.AddCommand<ProxyTestCommand>("test").WithDescription("Check the proxy and each model or subscription you use through it.");
            });
            config.AddCommand<ReportCommand>("report").WithDescription("Show the cost and quality ledger.");
            config.AddCommand<DecideCommand>("decide").WithDescription("List or answer pending human decisions for paused runs.")
                .WithExample("decide", "--list");
            config.AddCommand<BenchCommand>("bench").WithDescription("Compare modes and baseline arms on a taskset.")
                .WithExample("bench", "tasks.yaml", "--arms", "solo,review,supervise,direct,cheap-alone", "--repeat", "3");
        });

        using var cts = new CancellationTokenSource();
        var finished = false;
        var presses = 0;
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            // Tokonomy always handles Ctrl+C itself, so nothing is left behind by the default hard exit.
            e.Cancel = true;
            if (Interlocked.Increment(ref presses) == 1)
            {
                // First press: stop gracefully (kill worker process trees, stop sandboxes, record the run).
                Console.Error.WriteLine("Stopping... (press Ctrl+C again to force quit)");
                cts.Cancel();
                _ = Task.Run(() => ForceQuitIfStuckAsync(() => Volatile.Read(ref finished)));
            }
            else
            {
                ForceQuit();
            }
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            return await app.RunAsync(args, cts.Token);
        }
        finally
        {
            Volatile.Write(ref finished, true);
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static readonly TimeSpan IdleGrace = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan CleanupGrace = TimeSpan.FromSeconds(45);

    /// <summary>
    /// After Ctrl+C: if nothing is running that needs a graceful stop (for instance the user is sitting at a prompt, which
    /// cannot see the cancellation) quit soon; if a run is cleaning up, give it time, but never forever.
    /// </summary>
    private static async Task ForceQuitIfStuckAsync(Func<bool> finished)
    {
        var since = System.Diagnostics.Stopwatch.StartNew();
        var idle = TimeSpan.Zero;
        var step = TimeSpan.FromMilliseconds(100);
        while (!finished())
        {
            await Task.Delay(step);
            idle = ChildProcesses.Busy > 0 ? TimeSpan.Zero : idle + step;
            if (idle >= IdleGrace || since.Elapsed >= CleanupGrace)
            {
                ForceQuit();
            }
        }
    }

    /// <summary>Stops every subprocess Tokonomy started, restores the cursor and exits.</summary>
    private static void ForceQuit()
    {
        ChildProcesses.KillAll();
        try
        {
            Console.Out.Write("\u001b[?25h"); // a prompt may have hidden the cursor
            Console.Out.Flush();
        }
        catch (IOException)
        {
        }

        Console.Error.WriteLine("Cancelled.");
        Environment.Exit(130);
    }
}
