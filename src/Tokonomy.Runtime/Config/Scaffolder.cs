using System.Text;
using System.Text.Json;
using Tokonomy.Core.Config;

namespace Tokonomy.Runtime.Config;

public sealed record ScaffoldResult(string ConfigDirectory, IReadOnlyList<StackInfo> Stacks, IReadOnlyList<string> Written, IReadOnlyList<string> Skipped);

/// <summary>Writes the initial <c>.tokonomy/</c> directory. Existing files are kept unless <c>force</c> is set.</summary>
public static class Scaffolder
{
    public static ScaffoldResult Init(string repoRoot, bool force, SetupChoices? choices = null)
    {
        var dir = Path.Combine(repoRoot, TokonomyConfig.DirectoryName);
        Directory.CreateDirectory(dir);

        var stacks = StackDetector.Detect(repoRoot);
        var files = new (string Name, string Content)[]
        {
            (TokonomyConfig.PolicyFile, PolicyYaml(stacks, choices)),
            (TokonomyConfig.ExecutorsFileName, ExecutorsYamlFor(choices)),
            (TokonomyConfig.PricesFile, PricesFor(choices)),
            (".gitignore", GitIgnore),
        };

        var written = new List<string>();
        var skipped = new List<string>();
        foreach (var (name, content) in files)
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path) && !force)
            {
                skipped.Add(name);
                continue;
            }

            File.WriteAllText(path, content.ReplaceLineEndings("\n"), new UTF8Encoding(false));
            written.Add(name);
        }

        return new ScaffoldResult(dir, stacks, written, skipped);
    }

    internal static string PolicyYaml(IReadOnlyList<StackInfo> stacks, SetupChoices? choices = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Tokonomy policy. Docs: docs/config.md");
        sb.AppendLine("# LLMs produce content; this file makes decisions.");
        sb.AppendLine();
        sb.AppendLine("models:");
        sb.AppendLine($"  architect: {Quote(choices?.ArchitectModel ?? "")}   # strong model: plans, takes over hard units, reviews, writes the tests");
        if (!string.IsNullOrWhiteSpace(choices?.ArchitectEffort))
        {
            sb.AppendLine($"  architect_effort: {choices.ArchitectEffort}");
        }

        sb.AppendLine($"  worker: {Quote(choices?.WorkerModel ?? "")}      # cheap model that writes the code");
        if (!string.IsNullOrWhiteSpace(choices?.WorkerEffort))
        {
            sb.AppendLine($"  worker_effort: {choices.WorkerEffort}");
        }

        sb.AppendLine();
        if (choices is null)
        {
            WriteProvider(sb, Sources.OpenRouter);
        }
        else
        {
            // The strong model: a CLI login, or its own API endpoint (which may differ from the worker's).
            switch (choices.Strong.Kind)
            {
                case ConnectionKind.ClaudeCode:
                    sb.AppendLine("# The strong model runs on your Claude Code login: no API key.");
                    sb.AppendLine("architect_provider: { kind: claude-cli }");
                    break;
                case ConnectionKind.Antigravity:
                    sb.AppendLine("# The strong model runs on your Antigravity login: no API key.");
                    sb.AppendLine("architect_provider: { kind: agy-cli }");
                    break;
                case ConnectionKind.Codex:
                    sb.AppendLine("# The strong model runs through the Codex CLI on its own login (ChatGPT plan or an API key given to `codex login`).");
                    sb.AppendLine("architect_provider: { kind: codex-cli }");
                    break;
                default:
                    sb.AppendLine($"# The strong model is called over the {choices.Strong.Api!.Title} API.");
                    sb.AppendLine($"architect_provider: {{ kind: api, base_url: {Quote(choices.Strong.Api.BaseUrl)}, api_key_env: {choices.Strong.Api.KeyVariable} }}");
                    break;
            }

            sb.AppendLine();
            if (choices.Cheap.IsApi)
            {
                sb.AppendLine("# The cheap model's traffic goes through Tokonomy's metering proxy to this API.");
                WriteProvider(sb, choices.Cheap.Api!);
            }
        }

        sb.AppendLine("executors:");
        sb.AppendLine($"  default: {(choices is null ? "opencode" : Sources.Executor(choices.Cheap))}");
        if (choices is not null && !choices.Strong.IsApi && Sources.Executor(choices.Strong) != Sources.Executor(choices.Cheap))
        {
            sb.AppendLine($"  strong: {Sources.Executor(choices.Strong)}   # runs the strong model when it does the work itself (solo mode and escalations)");
        }
        sb.AppendLine();
        sb.AppendLine("# Run once per run in the fresh worktree, before the baseline (network allowed).");
        var prepare = stacks.SelectMany(s => s.Prepare).ToList();
        if (prepare.Count == 0)
        {
            sb.AppendLine("prepare: []   # e.g. [{ name: deps, cmd: [\"pip\", \"install\", \"-e\", \".\"] }]");
        }
        else
        {
            sb.AppendLine("prepare:");
            foreach (var step in prepare)
            {
                sb.AppendLine("  - " + InlineGate(step));
            }
        }

        sb.AppendLine();
        sb.AppendLine("# Gates are argument arrays, never shell strings. They run on the base commit first;");
        sb.AppendLine("# only failures that are new relative to that baseline block a unit.");
        sb.AppendLine("gates:");
        if (stacks.Count == 0)
        {
            sb.AppendLine("  # No stack detected. Add your build/lint/test commands, e.g.:");
            sb.AppendLine("  # - { name: test, cmd: [\"make\", \"test\"] }");
        }

        foreach (var stack in stacks)
        {
            sb.AppendLine($"  # detected: {stack.Name} ({stack.Marker})");
            foreach (var gate in stack.Gates)
            {
                sb.AppendLine("  - " + InlineGate(gate));
            }
        }

        sb.AppendLine("  - { type: locked_regions }");
        sb.AppendLine();
        if (choices?.Acceptance is { } acceptance)
        {
            sb.AppendLine("# The architect writes the tests for each unit; the worker cannot change them and the unit is accepted");
            sb.AppendLine("# only when this command passes. Docs: docs/config.md (Acceptance tests).");
            sb.AppendLine("acceptance:");
            sb.AppendLine($"  cmd: [{string.Join(", ", acceptance.Cmd.Select(Quote))}]");
            sb.AppendLine("  dir: acceptance");
            sb.AppendLine($"  hint: {Quote(acceptance.Hint)}");
            sb.AppendLine();
        }

        sb.AppendLine("escalation:");
        sb.AppendLine("  max_retries_per_unit: 2    # failed attempts on a unit before escalation");
        sb.AppendLine("  max_takeovers_per_unit: 1  # architect takeovers allowed per unit (0 disables takeover)");
        sb.AppendLine("  protected_paths: []        # e.g. [\"src/auth/**\", \"migrations/**\"]");
        sb.AppendLine("  max_diff_lines: 400        # larger diffs are rejected and the unit is split");
        sb.AppendLine("  review_on_new_dependency: true");
        sb.AppendLine("  allowed_dependencies: []   # packages you approve in advance, e.g. [xunit, \"Microsoft.*\"]; a trailing * matches a prefix");
        sb.AppendLine("  worker_timeout_seconds: 1200");
        sb.AppendLine();
        sb.AppendLine("# How the strong model plans and reviews. Docs: docs/config.md.");
        sb.AppendLine("default_mode: review         # solo | review | supervise");
        sb.AppendLine("extra_tests: risky_units     # supervise only: every_unit | risky_units | none");
        sb.AppendLine();
        sb.AppendLine("planning:");
        sb.AppendLine("  blueprint: true            # analysis, architecture, decisions and detailed units");
        sb.AppendLine("  critique: true             # a second strong-model call reviews the plan before you see it");
        sb.AppendLine("  max_revision_rounds: 1");
        sb.AppendLine();
        sb.AppendLine("review:                      # supervise mode: architect review of units whose gates passed");
        sb.AppendLine("  mode: risk                 # off | risk | always");
        sb.AppendLine();
        sb.AppendLine("budget:");
        sb.AppendLine("  max_usd_per_task: 3.00     # hard abort");
        sb.AppendLine("  max_architect_token_share: 0.30");
        sb.AppendLine();
        sb.AppendLine("isolation:");
        sb.AppendLine("  worker_env_allow: []       # extra env var names workers may see (keys are never passed)");
        sb.AppendLine("  worker_read_allow: []      # git-ignored paths the worker may read in the live workspace (off by default)");
        sb.AppendLine();
        sb.AppendLine("# Gates and prepare steps run code the worker wrote. They run in a disposable Windows Sandbox VM:");
        sb.AppendLine("# a copy of the source (no .git, no .tokonomy), no network for gates, host toolchains mapped read-only.");
        sb.AppendLine("# Needs Windows Pro/Enterprise/Education 24H2+ with the Windows Sandbox feature (see docs/config.md).");
        sb.AppendLine("# host-unsafe runs them on this machine with your privileges; there is no automatic fallback.");
        sb.AppendLine("gate_execution:");
        sb.AppendLine($"  provider: {choices?.GateExecution ?? "windows-sandbox"}     # windows-sandbox | host-unsafe");
        sb.AppendLine("  network_policy: none          # gates: none | full");
        sb.AppendLine("  prepare_network: full         # prepare steps (base commit only): none | full");
        sb.AppendLine("  resource_limits: { memory_mb: 4096 }");
        sb.AppendLine("  toolchains: []                # default: the folders of the gate commands' executables, e.g. [\"C:/Program Files/dotnet\"]");
        return sb.ToString();
    }

    private static void WriteProvider(StringBuilder sb, ApiService service)
    {
        sb.AppendLine("provider:");
        sb.AppendLine($"  base_url: {service.BaseUrl}");
        sb.AppendLine($"  api_key_env: {service.KeyVariable}   # the variable NAME; the key never goes in this file");
        sb.AppendLine();
    }

    private static string InlineGate(GateConfig gate)
    {
        var parts = new List<string>();
        if (gate.Name is not null)
        {
            parts.Add($"name: {gate.Name}");
        }

        parts.Add($"cmd: [{string.Join(", ", gate.Cmd.Select(Quote))}]");
        if (gate.Report is not null)
        {
            parts.Add($"report: {Quote(gate.Report)}");
        }

        return "{ " + string.Join(", ", parts) + " }";
    }

    // JSON string literals are valid YAML double-quoted scalars.
    private static string Quote(string s) => JsonSerializer.Serialize(s);

    /// <summary>The executors file, with "Allow all shell commands" switched on for the executor that runs the worker when chosen.</summary>
    internal static string ExecutorsYamlFor(SetupChoices? choices)
    {
        if (choices is null || !string.Equals(choices.WorkerShell, "all", StringComparison.OrdinalIgnoreCase))
        {
            return ExecutorsYaml;
        }

        return EnableAllCommands(ExecutorsYaml.ReplaceLineEndings("\n"), Sources.Executor(choices.Cheap));
    }

    /// <summary>Adds <c>allow_all_commands: true</c> to one executor's <c>permissions</c> (creating the block when it has none).</summary>
    internal static string EnableAllCommands(string yaml, string executor)
    {
        var header = $"\n  {executor}:\n";
        var at = yaml.IndexOf(header, StringComparison.Ordinal);
        if (at < 0)
        {
            throw new InvalidOperationException($"executors template has no '{executor}' entry");
        }

        // The entry ends at the next line indented by exactly two spaces (the next executor).
        var end = yaml.Length;
        var scan = at + header.Length;
        while (scan < yaml.Length)
        {
            var nl = yaml.IndexOf('\n', scan);
            if (nl < 0 || nl + 3 >= yaml.Length)
            {
                break;
            }

            if (yaml[nl + 1] == ' ' && yaml[nl + 2] == ' ' && yaml[nl + 3] != ' ' && yaml[nl + 3] != '#' && yaml[nl + 3] != '\n')
            {
                end = nl;
                break;
            }

            scan = nl + 1;
        }

        const string line = "      allow_all_commands: true   # chosen in `tokonomy init`: the worker may run ANY shell command\n";
        var block = yaml[at..end];
        const string existing = "    permissions:\n";
        var enabled = block.Contains(existing, StringComparison.Ordinal)
            ? block.Replace(existing, existing + line, StringComparison.Ordinal)
            : block.Replace(header, header + existing + line, StringComparison.Ordinal);
        return yaml[..at] + enabled + yaml[end..];
    }

    internal const string ExecutorsYaml = """
        # Executor adapters: config-driven wrappers around coding-agent CLIs.
        # Agent CLI flags change often. Each entry records the version it was tested against;
        # `tokonomy doctor` compares it with what is installed.
        #
        # Placeholders in cmd/env/files: {prompt} {model} {workdir} {proxy_url} (ends in /v1) {proxy_root} {proxy_token}.
        # Workers get a scrubbed environment: no provider API keys, only the per-run proxy token.
        # `files` are written into the worktree for one attempt and restored afterwards (never committed).

        executors:
          opencode:
            # Per opencode.ai/docs (V2): prompt is positional; project config in opencode.json supports {env:VAR}.
            # Verified against OpenCode 1.19.5 (the `opencode-ai` npm package, "V1"): `run -m provider/model`,
            # V1 config shape (`provider`/`permission`). The V2 docs shape is rejected by this version.
            cmd: ["opencode", "run", "{prompt}"]
            model_args: ["--model", "tokonomy/{model}"]
            brief_file: AGENTS.md
            version_cmd: ["opencode", "--version"]
            tested_version: "1.19.5"
            env:
              TOKONOMY_PROXY_TOKEN: "{proxy_token}"
            files:
              opencode.json: |
                {
                  "$schema": "https://opencode.ai/config.json",
                  "autoupdate": false,
                  "share": "disabled",
                  "provider": {
                    "tokonomy": {
                      "npm": "@ai-sdk/openai-compatible",
                      "name": "Tokonomy metering proxy",
                      "options": { "baseURL": "{proxy_url}", "apiKey": "{env:TOKONOMY_PROXY_TOKEN}" },
                      "models": { "{model}": { "name": "{model}" } }
                    }
                  },
                  "permission": { "edit": "allow", "bash": "allow", "webfetch": "deny", "external_directory": "deny" }
                }
            capabilities:
              headless: true
              model_override: true
              structured_output: false
              session_resume: false
              reports_tokens: false
              permission_modes: true
              proxy_routable: true

          claude-code:
            # UNVERIFIED: confirm flags against current Claude Code docs before first use (M3).
            cmd: ["claude", "-p", "{prompt}", "--output-format", "json", "--permission-mode", "acceptEdits", "--setting-sources", "", "--strict-mcp-config"]
            model_args: ["--model", "{model}"]
            effort_args: ["--effort", "{effort}"]
            brief_file: CLAUDE.md
            version_cmd: ["claude", "--version"]
            tested_version: null
            env:
              ANTHROPIC_BASE_URL: "{proxy_root}"
              ANTHROPIC_AUTH_TOKEN: "{proxy_token}"
            capabilities:
              headless: true
              model_override: true
              structured_output: true
              session_resume: true
              reports_tokens: true
              permission_modes: true
              proxy_routable: true

          claude-code-sub:
            # Claude Code on a subscription login (no API key). No proxy and no endpoint override, so the login keeps
            # working. --setting-sources "" and --strict-mcp-config stop the repository's own hooks and MCP servers from
            # running as the worker (threat-model T21; Tokonomy adds them at run time too, `trust_project_config: true` opts out); usage and cost come from Claude Code's own JSON output and are recorded as estimated.
            # Check your plan's terms before running automated batches. Smoke-tested against Claude Code 2.1.316.
            cmd: ["claude", "-p", "{prompt}", "--output-format", "json", "--permission-mode", "acceptEdits", "--no-session-persistence", "--setting-sources", "", "--strict-mcp-config"]
            model_args: ["--model", "{model}"]
            effort_args: ["--effort", "{effort}"]
            brief_file: CLAUDE.md
            version_cmd: ["claude", "--version"]
            tested_version: "2.1.316"
            usage_format: claude-json
            capabilities:
              headless: true
              model_override: true
              structured_output: true
              session_resume: false
              reports_tokens: true
              permission_modes: true
              proxy_routable: false

          codex:
            # OpenAI Codex CLI (`codex exec`) on its own login: a ChatGPT plan, or an API key given to `codex login`.
            # No proxy and no endpoint override. Tokens come from the --json event stream; cost is unknown and recorded as
            # estimated. Codex's own sandbox (workspace-write) limits what it can touch. Not yet verified against a live run
            # on a signed-in account: `tokonomy init` tests the connection with a tiny call.
            # --ignore-rules keeps the repository's own execpolicy .rules files from allowing commands outside the sandbox
            # (accepted by codex 0.123.0; a full model call with it has not been verified).
            cmd: ["codex", "exec", "--skip-git-repo-check", "--ephemeral", "--sandbox", "workspace-write", "--json", "--color", "never", "--ignore-rules", "{prompt}"]
            model_args: ["--model", "{model}"]
            effort_args: ["-c", "model_reasoning_effort={effort}"]
            brief_file: AGENTS.md
            version_cmd: ["codex", "--version"]
            tested_version: null
            usage_format: codex-json
            capabilities:
              headless: true
              model_override: true
              structured_output: true
              session_resume: false
              reports_tokens: true
              permission_modes: true
              proxy_routable: false

          antigravity:
            # Antigravity CLI (`agy`) on your own Antigravity login: no API key, no proxy. Run `agy models` for ids such as
            # gemini-3.8-flash-medium. Tokens come from its JSON output; cost is unknown and recorded as estimated.
            # `agy` is found on PATH, then in ~/.gemini/bin (where the installer puts it on Windows).
            #
            # Headless mode cannot prompt, so permissions are given up front. --dangerously-skip-permissions is used only when you choose
            # "Allow all shell commands" (permissions.allow_all_commands: true):
            #  * No edit mode. `permissions` below becomes a per-attempt --settings file ({settings_file}, written outside the
            #    worktree): read_file/write_file on the worktree only, plus one literal command(...) rule per allowed command.
            #    agy 1.5.3 matches command rules literally (no prefix, no wildcards, regex characters are NOT interpreted).
            #  * stream-json lets Tokonomy see the model the session really used, every shell command and every refused call.
            #    The run is failed (never accepted) on a model mismatch, a denied or out-of-allowlist command, a non-zero exit
            #    or an error status. Nothing falls back to another model.
            #  * Worktrees live outside temp by default (agy lets any run read and write temp); temp is denied too.
            #  * No shell commands by default: a test command runs code the worker wrote (docs/threat-model.md, T16).
            cmd: ["agy", "-p", "{prompt}", "--output-format", "stream-json", "--settings", "{settings_file}", "--sandbox"]
            model_args: ["--model", "{model}"]
            brief_file: AGENTS.md
            version_cmd: ["agy", "--version"]
            tested_version: "1.5.3"
            usage_format: agy-json
            verify_model: true
            permissions:
              commands: []                # extra exact command lines, e.g. ["python -m unittest"]
              allow_gate_commands: false  # true lets the worker run the gates itself, which runs code it wrote: see threat-model T16
              scope_files_to_worktree: true
              deny_temp_writes: true      # only effective when the worktree is outside temp
              deny_temp_reads: true       # same: agy lets any run read and write temp unless denied
              allow: []                   # raw extra rules, e.g. "read_url(docs.python.org)"
              deny: []                    # raw extra rules; deny always beats allow
            capabilities:
              headless: true
              model_override: true
              structured_output: true
              session_resume: false
              reports_tokens: true
              permission_modes: true
              proxy_routable: false
        """;

    /// <summary>prices.yaml with the chosen OpenRouter models priced, so their cost is measured instead of estimated.</summary>
    internal static string PricesFor(SetupChoices? choices)
    {
        if (choices is null || choices.Prices.Count == 0)
        {
            return PricesYaml;
        }

        var sb = new StringBuilder();
        sb.AppendLine("# Model prices in USD per million tokens, used to cost architect calls and metered worker calls.");
        sb.AppendLine("# Filled in by `tokonomy init` from OpenRouter's public price list; edit if yours differ.");
        sb.AppendLine();
        sb.AppendLine("models:");
        foreach (var (model, (input, output)) in choices.Prices.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            sb.AppendLine($"  {Quote(model)}:");
            sb.AppendLine(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"    input: {input}"));
            sb.AppendLine(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"    output: {output}"));
        }

        return sb.ToString();
    }

    internal const string PricesYaml = """
        # Model prices in USD per million tokens, used to cost architect calls and metered worker calls.
        # Tokonomy ships no built-in prices: they change often. Fill in the models you use from your
        # provider's pricing page. Calls to models missing here are recorded with cost "estimated".
        #
        # models:
        #   "provider/model-id":
        #     input: 0.00
        #     output: 0.00
        #     cached_input: 0.00

        models: {}
        """;

    internal const string GitIgnore = """
        # Tokonomy local state. Commit policy.yaml, executors.yaml and prices.yaml; ignore the rest.
        runs/
        tmp/
        reports/
        audit/
        ledger.db
        ledger.db-*
        """;
}
