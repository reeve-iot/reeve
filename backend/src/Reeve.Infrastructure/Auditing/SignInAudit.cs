using System.Text.Json;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Auditing;

public sealed class SignInAudit(IOptions<AuditOptions> options)
{
    private static readonly string[] ExternalIdentifiers = ["subject", "email"];

    private readonly bool recorded = options.Value.LogSensitiveData;

    public string Blocked(string address) =>
        recorded ? $"Sign-in refused: too many failed attempts from {address}." : "Sign-in refused: too many failed attempts.";

    public string Failed(string outcome, string address) => recorded ? $"{outcome} Source {address}." : outcome;

    public string? UnknownName(string userName) => recorded ? JsonSerializer.Serialize(new { userName }) : null;

    public object RefusedName(string userName, string reason) =>
        recorded ? new { UserName = userName, Reason = reason } : new { Reason = reason };

    public object ExternalIdentity(object metadata)
    {
        if (recorded)
            return metadata;

        var kept = JsonSerializer.SerializeToNode(metadata)!.AsObject();
        foreach (var name in kept.Select(property => property.Key).Where(key => ExternalIdentifiers.Contains(key, StringComparer.OrdinalIgnoreCase)).ToArray())
            kept.Remove(name);

        return kept;
    }
}
