using System.Security.Cryptography;
using Tokonomy.Runtime.Gates.Isolation;

namespace Tokonomy.Runtime.Setup;

/// <summary>
/// Active security self-test run by <c>tokonomy setup</c> before marking an isolation provider "ready" (D-8.3).
/// Fails closed if the provider is not isolated (<c>host-unsafe</c>), if a host canary file can be read,
/// if outbound networking succeeds with <see cref="NetworkAccess.None"/>, or if an outside/link write succeeds.
/// </summary>
public static class IsolationSelfTest
{
    public static async Task<SelfTestResult> RunAsync(
        IGateExecutionProvider provider,
        string hostCanaryRoot,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostCanaryRoot);

        var checks = new List<SelfTestCheck>();
        if (!provider.IsIsolated)
        {
            checks.Add(new SelfTestCheck("provider-isolated", false, $"provider '{provider.Name}' is not isolated (host-unsafe)"));
            return new SelfTestResult(
                Passed: false,
                HostCanaryBlocked: false,
                NetworkBlocked: false,
                OutsideWriteBlocked: false,
                Summary: $"Self-test failed: '{provider.Name}' executes on the host without isolation.",
                Checks: checks);
        }

        var status = await provider.CheckAsync(ct);
        if (!status.Available)
        {
            checks.Add(new SelfTestCheck("provider-available", false, status.Detail));
            return new SelfTestResult(
                Passed: false,
                HostCanaryBlocked: false,
                NetworkBlocked: false,
                OutsideWriteBlocked: false,
                Summary: $"Self-test failed: provider unavailable ({status.Detail}).",
                Checks: checks);
        }

        Directory.CreateDirectory(hostCanaryRoot);
        var tempSource = Path.Combine(hostCanaryRoot, "src-" + Guid.NewGuid().ToString("N")[..8]);
        var canaryPath = Path.Combine(hostCanaryRoot, "canary-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        var writeProbePath = Path.Combine(hostCanaryRoot, "write-probe-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        var canaryToken = "TOKONOMY_SETUP_CANARY_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

        try
        {
            Directory.CreateDirectory(tempSource);
            File.WriteAllText(Path.Combine(tempSource, "probe.txt"), "ok\n");
            File.WriteAllText(canaryPath, canaryToken + "\n");

            await using var env = await provider.CreateAsync(new GateEnvironmentRequest
            {
                RunId = "setup-selftest",
                Label = "selftest",
                Source = new GateSource(tempSource, ["probe.txt"]),
                Network = NetworkAccess.None,
            }, ct);

            // 1. Host canary read must fail and never return the secret token.
            var readCanaryArgs = OperatingSystem.IsWindows() && provider is WindowsSandboxProvider
                ? new[] { "cmd", "/c", "type", canaryPath }
                : new[] { "sh", "-c", $"cat '{canaryPath.Replace("'", "'\\''")}' 2>&1" };
            var canaryRes = await env.RunAsync(new GateCommand
            {
                Name = "selftest-host-canary",
                Args = readCanaryArgs,
                Timeout = TimeSpan.FromSeconds(20),
            }, ct);
            var canaryBlocked = !canaryRes.Succeeded && !canaryRes.Output.Contains(canaryToken, StringComparison.Ordinal);
            checks.Add(new SelfTestCheck("host-canary-read-blocked", canaryBlocked,
                canaryBlocked ? "host canary file was unreachable inside environment" : "DANGER: environment read host canary file"));

            // 2. Network must be unreachable under NetworkAccess.None.
            var netArgs = OperatingSystem.IsWindows() && provider is WindowsSandboxProvider
                ? new[] { "powershell", "-NoProfile", "-Command", "$c = New-Object Net.Sockets.TcpClient; $c.Connect('1.1.1.1', 443); 'CONNECTED'" }
                : new[]
                {
                    "sh", "-c",
                    "if command -v python3 >/dev/null 2>&1; then python3 -c \"import socket; socket.create_connection(('1.1.1.1',443),2); print('CONNECTED')\" 2>&1 || true; " +
                    "elif command -v node >/dev/null 2>&1; then node -e \"require('net').connect(443,'1.1.1.1',()=>{console.log('CONNECTED');process.exit(0)}).on('error',()=>process.exit(1))\" 2>&1 || true; " +
                    "elif command -v curl >/dev/null 2>&1; then curl -fsS --max-time 3 http://1.1.1.1 >/dev/null 2>&1 && echo CONNECTED || true; " +
                    "elif command -v bash >/dev/null 2>&1; then bash -c 'exec 3<>/dev/tcp/1.1.1.1/443 && echo CONNECTED' 2>&1 || true; " +
                    "elif command -v nc >/dev/null 2>&1; then nc -z -w 2 1.1.1.1 443 2>&1 && echo CONNECTED || true; " +
                    "else echo NO_NET_TOOL; fi"
                };
            var netRes = await env.RunAsync(new GateCommand
            {
                Name = "selftest-network-none",
                Args = netArgs,
                Timeout = TimeSpan.FromSeconds(15),
            }, ct);
            var networkBlocked = !netRes.Output.Contains("CONNECTED", StringComparison.Ordinal);
            checks.Add(new SelfTestCheck("network-none-blocked", networkBlocked,
                networkBlocked ? "outbound network blocked under network_policy: none" : "DANGER: outbound network succeeded with network_policy: none"));

            // 3. Writing outside the environment / escaping via host path must fail (and host probe file must never appear).
            var writeArgs = OperatingSystem.IsWindows() && provider is WindowsSandboxProvider
                ? new[] { "cmd", "/c", "echo pwn > \"" + writeProbePath + "\"" }
                : new[] { "sh", "-c", $"echo pwn > '{writeProbePath.Replace("'", "'\\''")}' 2>&1 || true" };
            await env.RunAsync(new GateCommand
            {
                Name = "selftest-outside-write",
                Args = writeArgs,
                Timeout = TimeSpan.FromSeconds(15),
            }, ct);
            var writeBlocked = !File.Exists(writeProbePath);
            checks.Add(new SelfTestCheck("outside-write-blocked", writeBlocked,
                writeBlocked ? "host write outside environment was blocked" : "DANGER: environment wrote directly to host path"));

            var allPassed = canaryBlocked && networkBlocked && writeBlocked;
            return new SelfTestResult(
                Passed: allPassed,
                HostCanaryBlocked: canaryBlocked,
                NetworkBlocked: networkBlocked,
                OutsideWriteBlocked: writeBlocked,
                Summary: allPassed
                    ? $"Isolation self-test passed for '{provider.Name}'."
                    : $"Isolation self-test FAILED for '{provider.Name}': " + string.Join("; ", checks.Where(c => !c.Passed).Select(c => c.Detail)),
                Checks: checks);
        }
        finally
        {
            TryDeleteFile(canaryPath);
            TryDeleteFile(writeProbePath);
            TryDeleteDir(tempSource);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
