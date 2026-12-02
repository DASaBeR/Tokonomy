using System.Collections;
using Tokonomy.Core.Config;
using Tokonomy.Core.Model;
using Tokonomy.Runtime.Config;
using Tokonomy.Runtime.Executors;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Orchestration;
using Tokonomy.Runtime.Process;

namespace Tokonomy.Runtime.Tests;

/// <summary>Records the spec and snapshots the worktree while the "agent" runs.</summary>
internal sealed class RecordingRunner(Action<ProcessSpec>? during = null) : IProcessRunner
{
    public ProcessSpec? Last { get; private set; }

    public Task<ProcessOutcome> RunAsync(ProcessSpec spec, CancellationToken ct)
    {
        Last = spec;
        during?.Invoke(spec);
        return Task.FromResult(new ProcessOutcome { ExitCode = 0, TimedOut = false, Duration = TimeSpan.Zero, Stdout = "", Stderr = "" });
    }
}

public class ConfigExecutorTests
{
    private static ExecutorDefinition Definition() => new()
    {
        Cmd = ["agent", "run", "{prompt}"],
        ModelArgs = ["--model", "tokonomy/{model}"],
        BriefFile = "AGENTS.md",
        Env = { ["AGENT_TOKEN"] = "{proxy_token}", ["AGENT_URL"] = "{proxy_url}" },
        Files = { ["agent.json"] = """{"url":"{proxy_url}","key":"{env:AGENT_TOKEN}"}""" },
        Capabilities = new ExecutorCapabilities { Headless = true, ModelOverride = true },
    };

    private static ExecutorSession Session(string logs) => new()
    {
        ProxyUrl = "http://127.0.0.1:9/v1",
        ProxyRoot = "http://127.0.0.1:9",
        ProxyToken = "trk_abc",
        LogDirectory = logs,
    };

    [Fact]
    public async Task Writes_brief_and_files_during_run_and_restores_afterwards()
    {
        using var tmp = new TempDir();
        tmp.File("AGENTS.md", "# Project rules\nUse tabs.\n");
        string? briefDuring = null, configDuring = null;
        var runner = new RecordingRunner(spec =>
        {
            briefDuring = File.ReadAllText(Path.Combine(spec.WorkingDirectory, "AGENTS.md"));
            configDuring = File.ReadAllText(Path.Combine(spec.WorkingDirectory, "agent.json"));
        });
        var executor = new ConfigExecutor("agent", Definition(), Session(Path.Combine(tmp.Path, "logs")), runner);

        await executor.RunAsync(new Brief { Prompt = "Read AGENTS.md", Body = "UNIT BRIEF", Label = "U1-a1" }, tmp.Path, "cheap-model", TimeSpan.FromMinutes(1), default);

        Assert.Contains("Use tabs.", briefDuring, StringComparison.Ordinal);
        Assert.Contains("UNIT BRIEF", briefDuring, StringComparison.Ordinal);
        Assert.Equal("""{"url":"http://127.0.0.1:9/v1","key":"{env:AGENT_TOKEN}"}""", configDuring);
        Assert.Equal("# Project rules\nUse tabs.\n", File.ReadAllText(Path.Combine(tmp.Path, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(tmp.Path, "agent.json")));

        var spec = runner.Last!;
        Assert.Equal(["agent", "run", "Read AGENTS.md", "--model", "tokonomy/cheap-model"], spec.Args);
        Assert.True(spec.ReplaceEnvironment);
        Assert.Equal("trk_abc", spec.Environment!["AGENT_TOKEN"]);
    }

    [Fact]
    public async Task Claude_worker_gets_settings_isolation_at_run_time_even_from_an_old_executors_yaml()
    {
        using var tmp = new TempDir();
        var runner = new RecordingRunner();
        var old = new ExecutorDefinition { Cmd = ["claude", "-p", "{prompt}", "--output-format", "json"], BriefFile = "CLAUDE.md" };
        var executor = new ConfigExecutor("claude-code", old, Session(Path.Combine(tmp.Path, "logs")), runner);

        await executor.RunAsync(new Brief { Prompt = "p", Body = "b" }, tmp.Path, null, TimeSpan.FromMinutes(1), default);

        var args = runner.Last!.Args;
        Assert.Equal(["claude", "-p", "p", "--output-format", "json", "--setting-sources", "", "--strict-mcp-config"], args.Take(8));
        Assert.Equal("--settings", args[8]);
        Assert.EndsWith(".claude-settings.json", args[9], StringComparison.Ordinal);
    }

    [Fact]
    public void Isolation_respects_the_opt_out_other_executables_and_flags_the_user_already_set()
    {
        var args = new List<string> { "claude", "-p", "x" };
        Assert.Equal(args, ConfigExecutor.IsolateWorkerSettings(new ExecutorDefinition { Cmd = ["claude"], TrustProjectConfig = true }, args));
        Assert.Equal(args, ConfigExecutor.IsolateWorkerSettings(new ExecutorDefinition { Cmd = ["codex"] }, args));
        Assert.Equal(args, ConfigExecutor.IsolateWorkerSettings(new ExecutorDefinition { Cmd = ["opencode"] }, args));

        var own = new List<string> { "claude", "--setting-sources", "user", "--strict-mcp-config" };
        Assert.Equal(own, ConfigExecutor.IsolateWorkerSettings(new ExecutorDefinition { Cmd = ["claude"] }, own));
        Assert.Equal(["claude.cmd", "--setting-sources", "", "--strict-mcp-config"],
            ConfigExecutor.IsolateWorkerSettings(new ExecutorDefinition { Cmd = ["tools/claude.cmd"] }, ["claude.cmd"]));
    }

    [Fact]
    public async Task Worker_logs_are_written_through_the_redactor()
    {
        using var tmp = new TempDir();
        var runner = new RecordingRunner();
        var executor = new ConfigExecutor("agent", Definition(), Session(Path.Combine(tmp.Path, "logs")), runner);

        await executor.RunAsync(new Brief { Prompt = "p", Body = "b" }, tmp.Path, null, TimeSpan.FromMinutes(1), default);

        var fakeKey = "sk-" + new string('a', 30);
        Assert.NotNull(runner.Last!.RedactLogs);
        Assert.DoesNotContain(fakeKey, runner.Last.RedactLogs!("key is " + fakeKey), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_brief_writes_no_brief_file_and_leaves_an_existing_one_untouched()
    {
        using var tmp = new TempDir();
        tmp.File("AGENTS.md", "# Repo rules\n");
        string? during = null;
        var runner = new RecordingRunner(spec => during = File.ReadAllText(Path.Combine(spec.WorkingDirectory, "AGENTS.md")));
        var executor = new ConfigExecutor("agent", Definition(), Session(Path.Combine(tmp.Path, "logs")), runner);

        await executor.RunAsync(new Brief { Prompt = "the raw task", Body = "" }, tmp.Path, null, TimeSpan.FromMinutes(1), default);

        Assert.Equal("# Repo rules\n", during);
        Assert.Contains("the raw task", runner.Last!.Args, StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_raw_multi_line_task_reaches_claude_on_stdin_not_in_the_command_line()
    {
        using var tmp = new TempDir();
        var runner = new RecordingRunner();
        var claude = new ExecutorDefinition
        {
            Cmd = ["claude", "-p", "{prompt}", "--output-format", "json"],
            BriefFile = "CLAUDE.md",
            Capabilities = new ExecutorCapabilities { Headless = true },
        };
        var executor = new ConfigExecutor("claude", claude, Session(Path.Combine(tmp.Path, "logs")), runner);
        var ticket = "Bug: line one.\nLine \"two\" with <angle> brackets.";

        await executor.RunAsync(new Brief { Prompt = ticket, Body = "" }, tmp.Path, null, TimeSpan.FromMinutes(1), default);

        Assert.Equal(ticket, runner.Last!.StdinText);
        Assert.DoesNotContain(ticket, runner.Last.Args, StringComparer.Ordinal);
        Assert.Contains("-p", runner.Last.Args);
    }

    [Fact]
    public async Task Brief_file_is_removed_when_repo_had_none()
    {
        using var tmp = new TempDir();
        var executor = new ConfigExecutor("agent", Definition(), Session(Path.Combine(tmp.Path, "logs")), new RecordingRunner());

        await executor.RunAsync(new Brief { Prompt = "p", Body = "b" }, tmp.Path, null, TimeSpan.FromMinutes(1), default);

        Assert.False(File.Exists(Path.Combine(tmp.Path, "AGENTS.md")));
    }

    [Fact]
    public void Model_args_are_omitted_without_model_or_capability()
    {
        var def = Definition();
        var vars = new Dictionary<string, string> { ["prompt"] = "p", ["model"] = "m" };

        Assert.Equal(3, ConfigExecutor.BuildArgs(def, vars, null).Count);
        def.Capabilities.ModelOverride = false;
        Assert.Equal(3, ConfigExecutor.BuildArgs(def, vars, "m").Count);
    }

    [Fact]
    public async Task Effort_args_expand_when_set_and_reject_unsupported_executors()
    {
        using var tmp = new TempDir();
        var parsed = ConfigLoader.Load(Scaffolder.Init(tmp.Path, force: false).ConfigDirectory).Executors.Executors;

        var runner = new RecordingRunner();
        var claudeSub = new ConfigExecutor("claude-code-sub", parsed["claude-code-sub"], Session(Path.Combine(tmp.Path, "logs")), runner);
        await claudeSub.RunAsync(new Brief { Prompt = "p", Body = "b" }, tmp.Path, "claude-opus-5-5", "medium", TimeSpan.FromMinutes(1), default);
        Assert.Contains("--effort", runner.Last!.Args);
        var idx = runner.Last.Args.ToList().IndexOf("--effort");
        Assert.Equal("medium", runner.Last.Args[idx + 1]);

        await claudeSub.RunAsync(new Brief { Prompt = "p", Body = "b" }, tmp.Path, "claude-opus-5-5", null, TimeSpan.FromMinutes(1), default);
        Assert.DoesNotContain("--effort", runner.Last.Args);

        var codexExec = new ConfigExecutor("codex", parsed["codex"], Session(Path.Combine(tmp.Path, "logs")), runner);
        await codexExec.RunAsync(new Brief { Prompt = "p", Body = "b" }, tmp.Path, "gpt-5.4", "xhigh", TimeSpan.FromMinutes(1), default);
        var cIdx = runner.Last.Args.ToList().IndexOf("-c");
        Assert.True(cIdx >= 0);
        Assert.Equal("model_reasoning_effort=xhigh", runner.Last.Args[cIdx + 1]);

        var openCode = new ConfigExecutor("opencode", parsed["opencode"], Session(Path.Combine(tmp.Path, "logs")), runner);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            openCode.RunAsync(new Brief { Prompt = "p", Body = "b" }, tmp.Path, "cheap", "medium", TimeSpan.FromMinutes(1), default));
    }
}

public class EnvironmentBuilderTests
{
    private static readonly Hashtable Parent = new()
    {
        ["PATH"] = "/usr/bin",
        ["HOME"] = "/home/u",
        ["OPENROUTER_API_KEY"] = "sk-or-secret",
        ["GITHUB_TOKEN"] = "ghp_x",
        ["RANDOM_APP_SETTING"] = "1",
        ["JAVA_HOME"] = "/jdk",
    };

    [Fact]
    public void Worker_gets_allowlist_plus_executor_env_only()
    {
        var env = EnvironmentBuilder.ForWorker([], new Dictionary<string, string> { ["TOKONOMY_PROXY_TOKEN"] = "trk" }, Parent);

        Assert.Equal("/usr/bin", env["PATH"]);
        Assert.Equal("/jdk", env["JAVA_HOME"]);
        Assert.Equal("trk", env["TOKONOMY_PROXY_TOKEN"]);
        Assert.False(env.ContainsKey("OPENROUTER_API_KEY"));
        Assert.False(env.ContainsKey("GITHUB_TOKEN"));
        Assert.False(env.ContainsKey("RANDOM_APP_SETTING"));
    }

    [Fact]
    public void Extra_allowed_names_cannot_smuggle_secrets()
    {
        var env = EnvironmentBuilder.ForWorker(["RANDOM_APP_SETTING", "GITHUB_TOKEN"], new Dictionary<string, string>(), Parent);

        Assert.True(env.ContainsKey("RANDOM_APP_SETTING"));
        Assert.False(env.ContainsKey("GITHUB_TOKEN"));
    }

    [Fact]
    public void Gate_inherits_everything_except_secrets()
    {
        var env = EnvironmentBuilder.ForGate(["HOME"], Parent);

        Assert.True(env.ContainsKey("RANDOM_APP_SETTING"));
        Assert.False(env.ContainsKey("OPENROUTER_API_KEY"));
        Assert.False(env.ContainsKey("GITHUB_TOKEN"));
        Assert.False(env.ContainsKey("HOME"));
    }
}

public class RedactorTests
{
    [Theory]
    [InlineData("key=sk-or-v1-0123456789abcdef0123", "key=[REDACTED]")]
    [InlineData("Authorization: Bearer abc.def", "Authorization: Bearer [REDACTED]")]
    [InlineData("token ghp_0123456789abcdefghij0123456789abcd", "token [REDACTED]")]
    [InlineData("nothing secret here", "nothing secret here")]
    public void Redacts_known_patterns(string input, string expected) => Assert.Equal(expected, Redactor.Redact(input));

    [Fact]
    public void Redacts_known_secret_values() =>
        Assert.Equal("x [REDACTED] y", Redactor.Redact("x custom-secret-value y", ["custom-secret-value"]));
}

public class BudgetGuardTests
{
    [Fact]
    public void Cancels_token_when_limit_reached()
    {
        using var guard = new BudgetGuard(1.00m, alreadySpent: 0.40m);
        guard.Add(0.50m);
        Assert.False(guard.Exhausted);

        guard.Add(0.10m);
        Assert.True(guard.Exhausted);
        Assert.True(guard.Token.IsCancellationRequested);
        Assert.Equal(1.00m, guard.Spent);
    }

    [Fact]
    public void Planning_spend_alone_can_exhaust_budget()
    {
        using var guard = new BudgetGuard(1.00m, alreadySpent: 1.50m);
        Assert.True(guard.Exhausted);
    }
}
