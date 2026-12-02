using Tokonomy.Core.Config;
using Tokonomy.Runtime.Config;

namespace Tokonomy.Runtime.Tests;

public class StackDetectorTests
{
    [Fact]
    public void Dotnet_gates_are_argument_arrays_starting_with_dotnet()
    {
        using var tmp = new TempDir();
        tmp.File("App.sln", "");

        var stack = Assert.Single(StackDetector.Detect(tmp.Path));

        Assert.Equal("dotnet", stack.Name);
        Assert.All(stack.Gates, g => Assert.Equal("dotnet", g.Cmd[0]));
        Assert.Equal(["dotnet", "build", "--nologo"], stack.Gates[0].Cmd);
        Assert.Null(stack.Gates[0].Report);
        Assert.EndsWith("test-results.trx", stack.Gates.Single(g => g.Name == "test").Report, StringComparison.Ordinal);
    }

    [Fact]
    public void Node_gates_depend_on_package_json_contents()
    {
        using var tmp = new TempDir();
        tmp.File("package.json", """
            { "scripts": { "test": "vitest" }, "devDependencies": { "typescript": "5.0.0" } }
            """);

        var stack = Assert.Single(StackDetector.Detect(tmp.Path));

        Assert.Contains(stack.Gates, g => g.Name == "test");
        Assert.Contains(stack.Gates, g => g.Name == "types");
        Assert.DoesNotContain(stack.Gates, g => g.Name == "lint");
    }

    [Fact]
    public void Npm_placeholder_test_script_is_ignored()
    {
        using var tmp = new TempDir();
        tmp.File("package.json", """{ "scripts": { "test": "echo \"Error: no test specified\" && exit 1" } }""");

        Assert.Empty(Assert.Single(StackDetector.Detect(tmp.Path)).Gates);
    }

    [Fact]
    public void Python_and_go_are_detected_together()
    {
        using var tmp = new TempDir();
        tmp.File("pyproject.toml", "");
        tmp.File("go.mod", "");

        var names = StackDetector.Detect(tmp.Path).Select(s => s.Name).ToList();

        Assert.Equal(["python", "go"], names);
    }

    [Fact]
    public void Empty_directory_detects_nothing()
    {
        using var tmp = new TempDir();
        Assert.Empty(StackDetector.Detect(tmp.Path));
    }
}

public class ConfigLoaderTests
{
    [Fact]
    public void Scaffolded_config_loads_without_errors()
    {
        using var tmp = new TempDir();
        tmp.File("pyproject.toml", "");
        var result = Scaffolder.Init(tmp.Path, force: false);

        var config = ConfigLoader.Load(result.ConfigDirectory);

        Assert.False(config.HasErrors, string.Join("\n", config.Issues));
        Assert.Equal(["ruff", "check", "."], config.Policy.Gates[0].Cmd);
        Assert.Equal(GateConfig.LockedRegionsType, config.Policy.Gates[^1].Type);
        Assert.Contains("opencode", config.Executors.Executors.Keys);
        Assert.True(config.Executors.Executors["opencode"].Capabilities.Headless);
        Assert.Equal(Path.GetFullPath(tmp.Path).TrimEnd(Path.DirectorySeparatorChar), config.RepoRoot);
    }

    [Fact]
    public void Opencode_adapter_uses_the_v1_config_shape_it_was_verified_with()
    {
        // OpenCode 1.19.5 (npm `opencode-ai`) rejects the V2 shape (`providers`/`permissions`) outright.
        using var tmp = new TempDir();
        var config = ConfigLoader.Load(Scaffolder.Init(tmp.Path, force: false).ConfigDirectory);

        var opencode = config.Executors.Executors["opencode"];
        var json = opencode.Files["opencode.json"];

        Assert.Equal("1.19.5", opencode.TestedVersion);
        Assert.Contains("\"provider\":", json, StringComparison.Ordinal);
        Assert.Contains("\"permission\":", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"providers\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"permissions\"", json, StringComparison.Ordinal);
        Assert.Contains("{proxy_url}", json, StringComparison.Ordinal);
        Assert.Equal(["--model", "tokonomy/{model}"], opencode.ModelArgs);
    }

    [Fact]
    public void Init_keeps_existing_files_unless_forced()
    {
        using var tmp = new TempDir();
        Scaffolder.Init(tmp.Path, force: false);
        File.WriteAllText(Path.Combine(tmp.Path, ".tokonomy", "policy.yaml"), "custom: true");

        var second = Scaffolder.Init(tmp.Path, force: false);

        Assert.Contains("policy.yaml", second.Skipped);
        Assert.Equal("custom: true", File.ReadAllText(Path.Combine(tmp.Path, ".tokonomy", "policy.yaml")));
    }

    [Fact]
    public void Unknown_key_reports_line_number()
    {
        using var tmp = new TempDir();
        var dir = Scaffolder.Init(tmp.Path, force: false).ConfigDirectory;
        File.WriteAllText(Path.Combine(dir, "policy.yaml"), "models:\n  architect: x\n  wroker: y\n");

        var config = ConfigLoader.Load(dir);

        var issue = Assert.Single(config.Issues, i => i.Severity == Severity.Error);
        Assert.Equal(3, issue.Line);
    }

    [Theory]
    [InlineData("provider:\n  api_key_env: sk-or-v1-abcdef0123456789abcdef0123456789\n", "looks like an API key")]
    [InlineData("gates:\n  - { cmd: [] }\n", "non-empty cmd")]
    [InlineData("gates:\n  - { type: magic }\n", "unknown type")]
    [InlineData("budget:\n  max_usd_per_task: 0\n", "max_usd_per_task")]
    [InlineData("review:\n  max_chunk_chars: 0\n", "max_chunk_chars")]
    [InlineData("review:\n  max_chunks_per_review: 0\n", "max_chunks_per_review")]
    [InlineData("decisions:\n  on_unit_failure: maybe\n", "decisions.on_unit_failure")]
    [InlineData("decisions:\n  max_escalation_usd: -1\n", "decisions.max_escalation_usd")]
    [InlineData("decisions:\n  on_review_findings: fix\n", "decisions.on_review_findings")]
    [InlineData("decisions:\n  on_dirty_workspace: stash\n", "decisions.on_dirty_workspace")]
    [InlineData("executors:\n  default: nope\n", "not defined")]
    [InlineData("provider:\n  base_url: ftp://x\n", "http(s)")]
    public void Invalid_policy_is_rejected(string yaml, string expectedMessage)
    {
        using var tmp = new TempDir();
        var dir = Scaffolder.Init(tmp.Path, force: false).ConfigDirectory;
        File.WriteAllText(Path.Combine(dir, "policy.yaml"), yaml);

        var config = ConfigLoader.Load(dir);

        Assert.Contains(config.Issues, i => i.Severity == Severity.Error && i.Message.Contains(expectedMessage, StringComparison.Ordinal));
    }

    [Fact]
    public void Shell_string_gate_produces_warning()
    {
        var issues = ConfigLoader.Validate(new Policy { Gates = [new GateConfig { Cmd = ["npm run test"] }] }, "policy.yaml");

        Assert.Contains(issues, i => i.Severity == Severity.Warning && i.Message.Contains("shell string", StringComparison.Ordinal));
    }

    [Fact]
    public void Literal_secret_in_executor_env_is_rejected()
    {
        var file = new ExecutorsFile
        {
            Executors = { ["x"] = new ExecutorDefinition { Cmd = ["x"], Env = { ["KEY"] = "sk-ant-api03-abc" } } },
        };

        Assert.Contains(ConfigLoader.Validate(file, "executors.yaml"), i => i.Severity == Severity.Error);
    }

    [Fact]
    public void Proxy_placeholders_in_executor_env_are_allowed()
    {
        var file = new ExecutorsFile
        {
            Executors = { ["x"] = new ExecutorDefinition { Cmd = ["x"], Env = { ["BASE"] = "{proxy_url}", ["TOKEN"] = "{proxy_token}" } } },
        };

        Assert.DoesNotContain(ConfigLoader.Validate(file, "executors.yaml"), i => i.Severity == Severity.Error);
    }

    [Fact]
    public void Missing_files_are_errors()
    {
        using var tmp = new TempDir();
        Directory.CreateDirectory(Path.Combine(tmp.Path, ".tokonomy"));

        var config = ConfigLoader.Load(Path.Combine(tmp.Path, ".tokonomy"));

        Assert.Equal(2, config.Issues.Count(i => i.Severity == Severity.Error));
    }

    [Fact]
    public void Finds_config_directory_in_parent()
    {
        using var tmp = new TempDir();
        Directory.CreateDirectory(Path.Combine(tmp.Path, ".tokonomy"));
        var nested = Directory.CreateDirectory(Path.Combine(tmp.Path, "a", "b")).FullName;

        Assert.Equal(Path.Combine(tmp.Path, ".tokonomy"), ConfigLoader.FindConfigDirectory(nested));
    }
}

public class ReportsLocationTests
{
    [Fact]
    public void Precedence_prefers_run_flag_then_project_then_global_then_default()
    {
        using var tmp = new TempDir();
        var root = Path.GetFullPath(tmp.Path);

        Assert.Equal(Path.Combine(root, ".tokonomy", "reports"), ReportsLocation.Resolve(root));
        Assert.Equal(Path.Combine(root, "global-reports"), ReportsLocation.Resolve(root, globalConfig: "global-reports"));
        Assert.Equal(Path.Combine(root, "docs", "tokonomy"), ReportsLocation.Resolve(root, projectConfig: "docs/tokonomy", globalConfig: "global-reports"));
        Assert.Equal(Path.Combine(root, "cli-reports"), ReportsLocation.Resolve(root, runFlag: "cli-reports", projectConfig: "docs/tokonomy", globalConfig: "global-reports"));
    }

    [Fact]
    public void Blank_candidates_fall_through_and_absolute_paths_stay_rooted()
    {
        using var tmp = new TempDir();
        var root = Path.GetFullPath(tmp.Path);
        var abs = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "tk-abs-reports"));

        Assert.Equal(abs, ReportsLocation.Resolve(root, runFlag: "   ", projectConfig: abs, globalConfig: "ignored"));
        Assert.Equal(Path.Combine(root, ".tokonomy", "reports"), ReportsLocation.Resolve(root, runFlag: "", projectConfig: "  ", globalConfig: null));
    }

    [Fact]
    public void Policy_reports_dir_loads_and_validates()
    {
        using var tmp = new TempDir();
        var dir = Scaffolder.Init(tmp.Path, force: false).ConfigDirectory;
        File.AppendAllText(Path.Combine(dir, "policy.yaml"), "\nreports:\n  dir: docs/tokonomy\n");

        var config = ConfigLoader.Load(dir);

        Assert.False(config.HasErrors, string.Join("\n", config.Issues));
        Assert.Equal("docs/tokonomy", config.Policy.Reports.Dir);
        Assert.Equal(Path.Combine(Path.GetFullPath(tmp.Path), "docs", "tokonomy"), ReportsLocation.Resolve(config));

        File.WriteAllText(Path.Combine(dir, "policy.yaml"), "reports:\n  dir: \"   \"\n");
        var bad = ConfigLoader.Load(dir);
        Assert.Contains(bad.Issues, i => i.Severity == Severity.Error && i.Message.Contains("reports.dir", StringComparison.Ordinal));
    }
}

public class GateExecutionValidationTests
{
    [Fact]
    public void Scaffolded_policy_isolates_gates_in_windows_sandbox_by_default()
    {
        using var tmp = new TempDir();
        tmp.File("pyproject.toml", "[project]\nname='x'\n");

        var config = ConfigLoader.Load(Scaffolder.Init(tmp.Path, force: false).ConfigDirectory);

        Assert.Equal(GateExecutionConfig.WindowsSandboxProvider, config.Policy.GateExecution?.Provider);
        Assert.Equal(GateExecutionConfig.NetworkNone, config.Policy.GateExecution!.NetworkPolicy);
    }

    [Fact]
    public void A_policy_with_gates_but_no_gate_execution_is_warned_about()
    {
        var issues = ConfigLoader.Validate(new Policy { Gates = [new GateConfig { Cmd = ["pytest"] }] }, "policy.yaml").ToList();

        Assert.Contains(issues, i => i.Severity == Severity.Warning && i.Message.Contains("gate_execution is not set", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("docker", "not supported")]
    [InlineData("", "is required")]
    public void An_unknown_or_empty_provider_is_an_error(string provider, string message)
    {
        var issues = ConfigLoader.Validate(new Policy { GateExecution = new() { Provider = provider } }, "policy.yaml");

        Assert.Contains(issues, i => i.Severity == Severity.Error && i.Message.Contains(message, StringComparison.Ordinal));
    }

    [Fact]
    public void Host_unsafe_and_full_network_are_flagged()
    {
        var issues = ConfigLoader.Validate(new Policy { GateExecution = new() { Provider = "host-unsafe", NetworkPolicy = "full" } }, "policy.yaml").ToList();

        Assert.Contains(issues, i => i.Severity == Severity.Warning && i.Message.Contains("host-unsafe", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Severity == Severity.Warning && i.Message.Contains("network_policy is full", StringComparison.Ordinal));
    }

    [Fact]
    public void Bad_values_are_errors()
    {
        var policy = new Policy
        {
            GateExecution = new()
            {
                Provider = "windows-sandbox",
                NetworkPolicy = "some",
                CleanupPolicy = "never",
                ResourceLimits = { MemoryMb = 0 },
                Toolchains = ["relative/dotnet"],
            },
        };

        var errors = ConfigLoader.Validate(policy, "policy.yaml").Where(i => i.Severity == Severity.Error).Select(i => i.Message).ToList();

        Assert.Contains(errors, m => m.Contains("network_policy", StringComparison.Ordinal));
        Assert.Contains(errors, m => m.Contains("cleanup_policy", StringComparison.Ordinal));
        Assert.Contains(errors, m => m.Contains("memory_mb", StringComparison.Ordinal));
        Assert.Contains(errors, m => m.Contains("absolute path", StringComparison.Ordinal));
    }

    [Fact]
    public void The_yaml_keys_load()
    {
        using var tmp = new TempDir();
        var dir = Scaffolder.Init(tmp.Path, force: false).ConfigDirectory;
        var path = Path.Combine(dir, "policy.yaml");
        var yaml = File.ReadAllText(path);
        var start = yaml.IndexOf("gate_execution:", StringComparison.Ordinal);
        File.WriteAllText(path, yaml[..start] + """
            gate_execution:
              provider: windows-sandbox
              network_policy: none
              prepare_network: none
              startup_timeout_seconds: 240
              resource_limits: { memory_mb: 8192 }
              artifact_limits: { max_snapshot_mb: 100, max_dependencies_mb: 900, max_log_kb: 512, max_report_mb: 4 }
              cleanup_policy: keep-on-failure
              toolchains: ["C:/Program Files/dotnet"]
            """);

        var g = ConfigLoader.Load(dir).Policy.GateExecution!;

        Assert.Equal(240, g.StartupTimeoutSeconds);
        Assert.Equal(8192, g.ResourceLimits.MemoryMb);
        Assert.Equal(900, g.ArtifactLimits.MaxDependenciesMb);
        Assert.Equal("keep-on-failure", g.CleanupPolicy);
        Assert.Equal("none", g.PrepareNetwork);
        Assert.Equal(["C:/Program Files/dotnet"], g.Toolchains);
    }

    [Fact]
    public void Mode_and_extra_tests_settings_validate_and_load()
    {
        var invalid = new Policy { DefaultMode = "invalid", ExtraTests = "sometimes" };
        var errors = ConfigLoader.Validate(invalid, "policy.yaml").Where(i => i.Severity == Severity.Error).Select(i => i.Message).ToList();
        Assert.Contains(errors, m => m.Contains("default_mode", StringComparison.Ordinal));
        Assert.Contains(errors, m => m.Contains("extra_tests", StringComparison.Ordinal));

        using var tmp = new TempDir();
        var dir = Scaffolder.Init(tmp.Path, force: false).ConfigDirectory;
        var path = Path.Combine(dir, "policy.yaml");
        File.AppendAllText(path, "\ndefault_mode: supervise\nextra_tests: every_unit\n");

        var loaded = ConfigLoader.Load(dir);
        Assert.False(loaded.HasErrors, string.Join("\n", loaded.Issues));
        Assert.Equal("supervise", loaded.Policy.DefaultMode);
        Assert.Equal("every_unit", loaded.Policy.ExtraTests);
    }

    [Theory]
    [InlineData("architect_effort: ultra", "models.architect_effort")]
    [InlineData("worker_effort: ultra", "models.worker_effort")]
    public void Invalid_effort_values_are_rejected(string line, string expected)
    {
        using var tmp = new TempDir();
        var dir = Scaffolder.Init(tmp.Path, force: false).ConfigDirectory;
        File.WriteAllText(Path.Combine(dir, "policy.yaml"), $"models:\n  architect: a\n  worker: w\n  {line}\n");

        var loaded = ConfigLoader.Load(dir);

        Assert.Contains(loaded.Issues, i => i.Severity == Severity.Error && i.Message.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Unsupported_effort_per_connection_and_double_source_on_agy_are_config_errors()
    {
        using var tmp = new TempDir();
        var dir = Scaffolder.Init(tmp.Path, force: false).ConfigDirectory;

        // 1. opencode cannot honour worker_effort
        File.WriteAllText(Path.Combine(dir, "policy.yaml"), """
            models:
              architect: claude-opus-5-5
              worker: deepseek/deepseek-chat
              worker_effort: medium
            executors:
              default: opencode
            """);
        var openCode = ConfigLoader.Load(dir);
        Assert.Contains(openCode.Issues, i =>
            i.Severity == Severity.Error &&
            i.Message.Contains("opencode", StringComparison.Ordinal) &&
            i.Message.Contains("does not support thinking effort", StringComparison.Ordinal) &&
            !i.Message.Contains("effort_args", StringComparison.Ordinal));

        // 1b. pre-P7.5 executor without effort_args prints an actionable hint
        var legacyExecPath = Path.Combine(dir, "executors.yaml");
        var originalExecYaml = File.ReadAllText(legacyExecPath);
        File.WriteAllText(legacyExecPath, """
            executors:
              legacy-claude:
                cmd: ["claude", "-p", "{prompt}", "--output-format", "stream-json"]
                model_args: ["--model", "{model}"]
            """);
        File.WriteAllText(Path.Combine(dir, "policy.yaml"), """
            models:
              architect: claude-opus-5-5
              worker: claude-sonnet-5-5
              worker_effort: medium
            executors:
              default: legacy-claude
            """);
        var legacy = ConfigLoader.Load(dir);
        Assert.Contains(legacy.Issues, i =>
            i.Severity == Severity.Error &&
            i.Message.Contains("effort_args", StringComparison.Ordinal) &&
            i.Message.Contains("tokonomy init --force", StringComparison.Ordinal));
        File.WriteAllText(legacyExecPath, originalExecYaml);

        // 2. api architect_provider rejects max
        File.WriteAllText(Path.Combine(dir, "policy.yaml"), """
            models:
              architect: openai/gpt-5
              architect_effort: max
              worker: gemini-4-hydrogen-medium
            architect_provider: { kind: api }
            executors:
              default: antigravity
            """);
        var apiMax = ConfigLoader.Load(dir);
        Assert.Contains(apiMax.Issues, i => i.Severity == Severity.Error && i.Message.Contains("max", StringComparison.Ordinal));

        // 3. codex-cli rejects max
        File.WriteAllText(Path.Combine(dir, "policy.yaml"), """
            models:
              architect: gpt-5.4
              architect_effort: max
              worker: gemini-4-hydrogen-medium
            architect_provider: { kind: codex-cli }
            executors:
              default: antigravity
            """);
        var codexMax = ConfigLoader.Load(dir);
        Assert.Contains(codexMax.Issues, i => i.Severity == Severity.Error && i.Message.Contains("max", StringComparison.Ordinal));

        // 4. agy suffixed model + worker_effort in policy.yaml rejected (one source of truth)
        File.WriteAllText(Path.Combine(dir, "policy.yaml"), """
            models:
              architect: claude-opus-5-5
              architect_effort: medium
              worker: gemini-4-hydrogen-high
              worker_effort: medium
            architect_provider: { kind: claude-cli }
            executors:
              default: antigravity
            """);
        var agyDouble = ConfigLoader.Load(dir);
        Assert.Contains(agyDouble.Issues, i => i.Severity == Severity.Error && i.Message.Contains("one source of truth", StringComparison.Ordinal));

        // 5. valid claude-cli (medium/max) + antigravity (suffixed, worker_effort unset)
        File.WriteAllText(Path.Combine(dir, "policy.yaml"), """
            models:
              architect: claude-opus-5-5
              architect_effort: medium
              worker: gemini-4-hydrogen-medium
            architect_provider: { kind: claude-cli }
            executors:
              default: antigravity
              strong: claude-code-sub
            """);
        var valid = ConfigLoader.Load(dir);
        Assert.False(valid.HasErrors, string.Join("\n", valid.Issues));
        Assert.Equal("medium", valid.Policy.Models.ArchitectEffort);
        Assert.Null(valid.Policy.Models.WorkerEffort);
    }
}
