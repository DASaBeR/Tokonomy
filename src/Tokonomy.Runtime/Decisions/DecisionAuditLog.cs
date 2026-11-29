using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tokonomy.Core.Decisions;
using Tokonomy.Runtime.Git;
using Tokonomy.Runtime.Ledger;
using Tokonomy.Runtime.Process;

namespace Tokonomy.Runtime.Decisions;

/// <summary>
/// Writes local-only audit entries for Pending Decisions to <c>.tokonomy/audit/decisions.jsonl</c>.
/// Contains OS account and unverified git identity claims; never included in shared run reports unless explicitly configured.
/// </summary>
public sealed class DecisionAuditLog(string configDirectory, string? repoRoot = null, IProcessRunner? runner = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _auditPath = Path.Combine(Path.GetFullPath(configDirectory), "audit", "decisions.jsonl");
    private readonly Lock _gate = new();

    public void RecordCreated(PendingDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        Append(new
        {
            @event = "created",
            decision_id = decision.Id,
            run_id = decision.RunId,
            unit_id = decision.UnitId,
            type = decision.Type.ToString(),
            security_sensitive = DecisionSecurity.IsSecuritySensitive(decision),
            timestamp = decision.Created,
            os_account = Environment.UserName,
        });
    }

    public void RecordAnswered(PendingDecision decision, DecisionAnswer answer, string outcome)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(answer);
        var (gitName, gitEmail) = ReadGitIdentityClaim();
        Append(new
        {
            @event = "answered",
            decision_id = decision.Id,
            run_id = decision.RunId,
            unit_id = decision.UnitId,
            type = decision.Type.ToString(),
            selected_option = answer.OptionId,
            outcome,
            source = answer.Source.Display(),
            timestamp = answer.Answered,
            os_account = Environment.UserName,
            git_user_name = gitName,
            git_user_email = gitEmail,
            identity_claim = gitName is not null || gitEmail is not null ? "git identity is unverified claim" : null,
        });
    }

    public (string? Name, string? Email) ReadGitIdentityClaim()
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || runner is null || !Directory.Exists(repoRoot))
        {
            return (null, null);
        }

        try
        {
            var git = new GitCli(runner);
            var name = git.RunAsync(repoRoot, ["config", "user.name"], CancellationToken.None, allowFailure: true).GetAwaiter().GetResult().Trim();
            var email = git.RunAsync(repoRoot, ["config", "user.email"], CancellationToken.None, allowFailure: true).GetAwaiter().GetResult().Trim();
            return (name.Length > 0 ? name : null, email.Length > 0 ? email : null);
        }
        catch (Exception ex) when (ex is GitException or IOException or InvalidOperationException)
        {
            return (null, null);
        }
    }

    private void Append(object entry)
    {
        var line = Redactor.Redact(JsonSerializer.Serialize(entry, JsonOptions)) + "\n";
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_auditPath)!);
            File.AppendAllText(_auditPath, line, new UTF8Encoding(false));
        }
    }
}
