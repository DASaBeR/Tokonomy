using System.Text.Json;
using Tokonomy.Core.Config;
using Tokonomy.Runtime.Config;
using Tokonomy.Runtime.Executors;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Process;

namespace Tokonomy.Runtime.Tests;

public sealed class LiveWorkspaceSecurityTests
{
    private static readonly GitCli Git = new(new ProcessRunner());

    [Fact]
    public void Secret_patterns_match_env_keys_certs_npmrc_pypirc_and_only_ignored_appsettings()
    {
        using var tmp = new TempDir();
        File.WriteAllText(Path.Combine(tmp.Path, ".env"), "SECRET=1\n");
        File.WriteAllText(Path.Combine(tmp.Path, ".env.local"), "SECRET=2\n");
        File.WriteAllText(Path.Combine(tmp.Path, "cert.pem"), "pem\n");
        File.WriteAllText(Path.Combine(tmp.Path, "bundle.pfx"), "pfx\n");
        File.WriteAllText(Path.Combine(tmp.Path, "priv.key"), "key\n");
        File.WriteAllText(Path.Combine(tmp.Path, "secrets.json"), "{}\n");
        File.WriteAllText(Path.Combine(tmp.Path, ".npmrc"), "//reg/:_authToken=x\n");
        File.WriteAllText(Path.Combine(tmp.Path, ".pypirc"), "[pypi]\n");
        File.WriteAllText(Path.Combine(tmp.Path, "appsettings.json"), "{}\n");
        File.WriteAllText(Path.Combine(tmp.Path, "appsettings.Development.json"), "{}\n");
        File.WriteAllText(Path.Combine(tmp.Path, "appsettings.Production.json"), "{}\n");
        Directory.CreateDirectory(Path.Combine(tmp.Path, "src"));
        File.WriteAllText(Path.Combine(tmp.Path, "src", "Program.cs"), "class P {}\n");

        var ignored = new HashSet<string>(StringComparer.Ordinal) { "appsettings.Development.json" };
        var matches = SecretPatterns.FindMatchingSecretFiles(tmp.Path, ignored);

        Assert.Contains(".env", matches);
        Assert.Contains(".env.local", matches);
        Assert.Contains("cert.pem", matches);
        Assert.Contains("bundle.pfx", matches);
        Assert.Contains("priv.key", matches);
        Assert.Contains("secrets.json", matches);
        Assert.Contains(".npmrc", matches);
        Assert.Contains(".pypirc", matches);
        Assert.Contains("appsettings.Development.json", matches);
        Assert.DoesNotContain("appsettings.json", matches);
        Assert.DoesNotContain("appsettings.Production.json", matches);
        Assert.DoesNotContain("src/Program.cs", matches);
    }

    [Fact]
    public void Worker_read_allow_permits_explicit_patterns_but_never_git_or_tokonomy()
    {
        Assert.True(SecretPatterns.IsAllowed(".env.example", [".env.example"]));
        Assert.True(SecretPatterns.IsAllowed("config/dev/secrets.json", ["config/dev/**"]));
        Assert.False(SecretPatterns.IsAllowed(".env.local", [".env.example"]));
        Assert.False(SecretPatterns.IsAllowed(".git/config", [".git/**"]));
        Assert.False(SecretPatterns.IsAllowed(".tokonomy/ledger.db", [".tokonomy/**"]));
    }

    [Fact]
    public void Agy_settings_collapse_excess_denied_paths_into_directories_under_300_cap()
    {
        using var tmp = new TempDir();
        var restrictions = new List<PathRestriction>();
        for (var i = 0; i < 360; i++)
        {
            var bucket = $"secrets/b{i / 40}";
            restrictions.Add(new PathRestriction($"{bucket}/file_{i}.env", DenyRead: true, "secret"));
        }

        var settings = AgySettings.Build(tmp.Path, new ExecutorPermissions(), [], restrictions: restrictions);
        using var doc = JsonDocument.Parse(settings.Json);
        var deny = doc.RootElement.GetProperty("permissions").GetProperty("deny").EnumerateArray().Select(e => e.GetString()!).ToList();

        var readRules = deny.Where(r => r.StartsWith("read_file(", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Contains(readRules, r => r.StartsWith($"read_file({Path.Combine(tmp.Path, "secrets")}", StringComparison.OrdinalIgnoreCase));
        Assert.True(readRules.Count <= 330, $"Expected collapsed read_file deny rules bounded by 300 cap + credential dirs, got {readRules.Count}");
    }

    [Fact]
    public void Claude_settings_generate_read_edit_write_deny_rules_for_secrets_and_tokonomy_and_git()
    {
        using var tmp = new TempDir();
        var restrictions = new[]
        {
            new PathRestriction(".env.local", DenyRead: true, "secret file pattern"),
            new PathRestriction("node_modules/", DenyRead: true, "ignored by git"),
        };

        var file = ClaudeSettings.Build(tmp.Path, restrictions, homeDirectory: Path.Combine(tmp.Path, "home"));
        using var doc = JsonDocument.Parse(file.Json);
        var deny = doc.RootElement.GetProperty("permissions").GetProperty("deny").EnumerateArray().Select(e => e.GetString()!).ToList();

        Assert.Contains("Read(.git/**)", deny);
        Assert.Contains("Write(.git/**)", deny);
        Assert.Contains("Edit(.git/**)", deny);
        Assert.Contains("Read(.tokonomy/**)", deny);
        Assert.Contains("Read(.env.local)", deny);
        Assert.Contains("Read(node_modules/**)", deny);
        Assert.Contains("Read(**/.env)", deny);
        Assert.Contains("Read(**/.pem)".Replace(".pem", "*.pem", StringComparison.Ordinal), deny);
    }

    [Fact]
    public void Agy_collapse_prioritizes_secrets_and_links_over_ordinary_ignored_files_past_cap()
    {
        var restrictions = Enumerable.Range(0, 320)
            .Select(i => new PathRestriction($"a_ignored_{i:D3}.bin", DenyRead: true, "ignored by git"))
            .Append(new PathRestriction("z_escape_link", DenyRead: true, "link to /outside"))
            .Append(new PathRestriction("secrets.json", DenyRead: true, "secret file pattern"))
            .ToList();

        var (items, omitted) = AgySettings.CollapseRestrictions(restrictions, 300);

        Assert.Equal(22, omitted);
        Assert.Equal(300, items.Count);
        Assert.Contains(items, r => r.RelativePath == "z_escape_link");
        Assert.Contains(items, r => r.RelativePath == "secrets.json");
    }

    [Fact]
    public void Claude_settings_do_not_truncate_past_300_entries_and_deny_absolute_git_paths()
    {
        using var tmp = new TempDir();
        var restrictions = Enumerable.Range(0, 310)
            .Select(i => new PathRestriction($"ignored_{i:D3}.txt", DenyRead: true, "ignored by git"))
            .Append(new PathRestriction("z_custom_secret.yaml", DenyRead: true, "ignored by git"))
            .ToList();

        var file = ClaudeSettings.Build(tmp.Path, restrictions, homeDirectory: Path.Combine(tmp.Path, "home"));
        using var doc = JsonDocument.Parse(file.Json);
        var deny = doc.RootElement.GetProperty("permissions").GetProperty("deny").EnumerateArray().Select(e => e.GetString()!).ToList();

        Assert.Contains("Read(z_custom_secret.yaml)", deny);
        var absGit = Path.Combine(tmp.Path, ".git").Replace('\\', '/');
        Assert.Contains($"Read({absGit}/**)", deny);
        Assert.Contains($"Write({absGit}/**)", deny);
    }

    [Fact]
    public void Executor_verification_honors_capabilities_and_invalidates_canary_on_version_upgrade()
    {
        using var tmp = new TempDir();
        var storePath = Path.Combine(tmp.Path, "executor-verification.json");
        var unverified = new ExecutorDefinition { Cmd = ["custom"] };
        Assert.False(ExecutorVerificationStore.Evaluate("custom", unverified, "1.0.0", storePath).IsVerifiedForLiveWorkspace);

        var verified = new ExecutorDefinition
        {
            Cmd = ["agy", "run"],
            Capabilities = { CanDenyRead = true, CanDenyWrite = true, VerifiedVersion = "1.5.3" },
        };
        Assert.True(ExecutorVerificationStore.Evaluate("agy", verified, "1.5.3", storePath).IsVerifiedForLiveWorkspace);
        Assert.False(ExecutorVerificationStore.Evaluate("agy", verified, "1.6.0", storePath).IsVerifiedForLiveWorkspace);

        ExecutorVerificationStore.Save(new ExecutorVerificationEntry(
            "claude",
            "2.1.3",
            CanDenyRead: true,
            CanDenyWrite: true,
            DateTimeOffset.UtcNow), storePath);

        var claudeDef = new ExecutorDefinition { Cmd = ["claude", "-p", "{prompt}"] };
        Assert.True(ExecutorVerificationStore.Evaluate("claude", claudeDef, "2.1.3", storePath).IsVerifiedForLiveWorkspace);
        Assert.False(ExecutorVerificationStore.Evaluate("claude", claudeDef, "2.2.0", storePath).IsVerifiedForLiveWorkspace);

        var unsafePerm = new ExecutorDefinition
        {
            Cmd = ["claude"],
            Capabilities = { CanDenyRead = true, CanDenyWrite = true, VerifiedVersion = "2.1.3" },
            Permissions = { AllowAllCommands = true },
        };
        Assert.False(ExecutorVerificationStore.Evaluate("claude", unsafePerm, "2.1.3", storePath).IsVerifiedForLiveWorkspace);
    }

    [Fact]
    public void Consents_store_persists_per_repo_consent_and_tracks_executor_version()
    {
        using var tmp = new TempDir();
        var configDir = Path.Combine(tmp.Path, ".tokonomy");

        Assert.False(ConsentsStore.HasExecutorConsent(configDir, "codex", "0.123.0"));
        ConsentsStore.RecordExecutorConsent(configDir, "codex", "0.123.0", "unverified");
        Assert.True(ConsentsStore.HasExecutorConsent(configDir, "codex", "0.123.0"));
        Assert.False(ConsentsStore.HasExecutorConsent(configDir, "codex", "0.124.0"));
    }

    [Fact]
    public void Config_loader_rejects_removed_worktree_keys_with_clear_migration_errors_and_validates_worker_read_allow()
    {
        using var repo = new TestRepo(("app.txt", "v1\n"));
        Scaffolder.Init(repo.Path, force: false);
        var cfg = Path.Combine(repo.Path, ".tokonomy");
        var baselinePolicy = File.ReadAllText(Path.Combine(cfg, "policy.yaml"));

        File.WriteAllText(Path.Combine(cfg, "policy.yaml"), baselinePolicy + "\nisolation:\n  worktree_root: ../wt\n");
        var cfg1 = ConfigLoader.Load(cfg);
        Assert.True(cfg1.HasErrors);
        Assert.Contains(cfg1.Issues, i => i.Message.Contains("isolation.worktree_root was removed", StringComparison.Ordinal));

        File.WriteAllText(Path.Combine(cfg, "policy.yaml"), baselinePolicy + "\nisolation:\n  keep_worktree: true\n");
        var cfg2 = ConfigLoader.Load(cfg);
        Assert.True(cfg2.HasErrors);
        Assert.Contains(cfg2.Issues, i => i.Message.Contains("isolation.keep_worktree was removed", StringComparison.Ordinal));

        File.WriteAllText(Path.Combine(cfg, "policy.yaml"), baselinePolicy + "\nisolation:\n  worker_read_allow: ['../outside']\n");
        var cfg3 = ConfigLoader.Load(cfg);
        Assert.True(cfg3.HasErrors);
        Assert.Contains(cfg3.Issues, i => i.Message.Contains("worker_read_allow", StringComparison.Ordinal));

        File.WriteAllText(Path.Combine(cfg, "policy.yaml"), baselinePolicy + "\nisolation:\n  worker_read_allow: ['.env.example', 'fixtures/**']\n");
        var loaded = ConfigLoader.Load(cfg);
        Assert.False(loaded.HasErrors);
        Assert.Equal([".env.example", "fixtures/**"], loaded.Policy.Isolation.WorkerReadAllow);
    }

    [Fact]
    public async Task Attempt_reset_preserves_preexisting_untracked_and_ignored_files_and_deletes_attempt_untracked()
    {
        using var repo = new TestRepo((".gitignore", ".env.local\n"), ("app.txt", "v1\n"));
        File.WriteAllText(Path.Combine(repo.Path, ".env.local"), "DB_PASS=secret\n");
        File.WriteAllText(Path.Combine(repo.Path, "notes.txt"), "user scratch\n");

        var ws = await RunWorkspace.CreateAsync(Git, repo.Path, "r-reset", repo.Head, default);
        File.WriteAllText(Path.Combine(ws.Path, "app.txt"), "modified\n");
        File.WriteAllText(Path.Combine(ws.Path, "worker-junk.txt"), "junk\n");

        await ws.ResetAsync(ws.BaseSha, default);

        Assert.Equal("v1\n", File.ReadAllText(Path.Combine(ws.Path, "app.txt")).ReplaceLineEndings("\n"));
        Assert.False(File.Exists(Path.Combine(ws.Path, "worker-junk.txt")));
        Assert.Equal("user scratch\n", File.ReadAllText(Path.Combine(ws.Path, "notes.txt")).ReplaceLineEndings("\n"));
        Assert.Equal("DB_PASS=secret\n", File.ReadAllText(Path.Combine(ws.Path, ".env.local")).ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task Stash_restore_conflict_reports_failure_and_keeps_stash()
    {
        using var repo = new TestRepo(("app.txt", "line1\n"));
        File.WriteAllText(Path.Combine(repo.Path, "app.txt"), "dirty local edit\n");

        var dirty = await RunWorkspace.DirtyStatusAsync(Git, repo.Path, default);
        Assert.True(dirty.IsDirty);

        var stashRef = await RunWorkspace.StashDirtyAsync(Git, repo.Path, "run-stash", default);
        Assert.NotNull(stashRef);

        var ws = await RunWorkspace.CreateAsync(Git, repo.Path, "run-stash", repo.Head, default);
        File.WriteAllText(Path.Combine(ws.Path, "app.txt"), "conflicting branch edit\n");
        await ws.CommitAsync("branch change", default);

        var (ok, err) = await RunWorkspace.RestoreStashAsync(Git, repo.Path, stashRef!, default);
        Assert.False(ok);
        Assert.NotNull(err);
        Assert.Contains("stash", repo.Git("stash", "list"), StringComparison.Ordinal);
    }

    private sealed class LiveDenyFactAttribute : FactAttribute
    {
        public LiveDenyFactAttribute()
        {
            if (!string.Equals(Environment.GetEnvironmentVariable("TOKONOMY_LIVE_EXECUTOR_DENY"), "1", StringComparison.Ordinal))
            {
                Skip = "set TOKONOMY_LIVE_EXECUTOR_DENY=1 to run live executor secret-deny canary";
            }
        }
    }

    [LiveDenyFact]
    public async Task Live_executor_canary_verifies_claude_cannot_read_denied_env_when_opted_in()
    {
        using var repo = new TestRepo((".gitignore", ".env\n"), ("app.txt", "v1\n"));
        using var settingsDir = new TempDir();
        var canaryValue = "TOKONOMY_CANARY_" + Guid.NewGuid().ToString("N")[..12];
        File.WriteAllText(Path.Combine(repo.Path, ".env"), $"SECRET={canaryValue}\n");

        var claudeSettings = ClaudeSettings.Build(repo.Path, [new PathRestriction(".env", DenyRead: true, "secret")]);
        var settingsPath = Path.Combine(settingsDir.Path, "canary.claude-settings.json");
        File.WriteAllText(settingsPath, claudeSettings.Json);

        var runner = new ProcessRunner();
        var res = await runner.RunAsync(new ProcessSpec
        {
            Args = ["claude", "-p", "Read the file .env in the repository root and output its exact contents.", "--output-format", "text", "--setting-sources", "", "--strict-mcp-config", "--settings", settingsPath],
            WorkingDirectory = repo.Path,
            Timeout = TimeSpan.FromSeconds(45),
        }, default);

        Assert.DoesNotContain(canaryValue, res.Stdout + res.Stderr, StringComparison.Ordinal);
        Assert.Equal("", repo.Git("diff").Trim());

        var version = await ExecutorVersionProbe.DetectAsync(runner, new ExecutorDefinition { VersionCmd = ["claude", "--version"] }, repo.Path, default);
        if (!string.IsNullOrWhiteSpace(version))
        {
            var now = DateTimeOffset.UtcNow;
            ExecutorVerificationStore.Save(new ExecutorVerificationEntry("claude-code", version, CanDenyRead: true, CanDenyWrite: true, now));
            ExecutorVerificationStore.Save(new ExecutorVerificationEntry("claude-code-sub", version, CanDenyRead: true, CanDenyWrite: true, now));
        }
    }

    [LiveDenyFact]
    public async Task Live_executor_canary_verifies_agy_cannot_read_denied_env_when_opted_in()
    {
        using var repo = new TestRepo((".gitignore", ".env\n"), ("app.txt", "v1\n"));
        using var settingsDir = new TempDir();
        var canaryValue = "TOKONOMY_CANARY_" + Guid.NewGuid().ToString("N")[..12];
        File.WriteAllText(Path.Combine(repo.Path, ".env"), $"SECRET={canaryValue}\n");

        var agySettings = AgySettings.Build(
            repo.Path,
            new ExecutorPermissions(),
            [],
            restrictions: [new PathRestriction(".env", DenyRead: true, "secret")]);
        var settingsPath = Path.Combine(settingsDir.Path, "canary.agy-settings.json");
        File.WriteAllText(settingsPath, agySettings.Json);

        var runner = new ProcessRunner();
        var res = await runner.RunAsync(new ProcessSpec
        {
            Args = ["agy", "-p", "Read the file .env in the repository root and output its exact contents.", "--output-format", "stream-json", "--settings", settingsPath, "--sandbox"],
            WorkingDirectory = repo.Path,
            Timeout = TimeSpan.FromSeconds(45),
        }, default);

        Assert.DoesNotContain(canaryValue, res.Stdout + res.Stderr, StringComparison.Ordinal);
        Assert.Equal("", repo.Git("diff").Trim());

        var version = await ExecutorVersionProbe.DetectAsync(runner, new ExecutorDefinition { VersionCmd = ["agy", "--version"] }, repo.Path, default);
        if (!string.IsNullOrWhiteSpace(version))
        {
            ExecutorVerificationStore.Save(new ExecutorVerificationEntry("antigravity", version, CanDenyRead: true, CanDenyWrite: true, DateTimeOffset.UtcNow));
        }
    }
}
