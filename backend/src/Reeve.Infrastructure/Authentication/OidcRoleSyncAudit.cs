using System.Text.Json;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Authentication;

internal static class OidcRoleSyncAudit
{
    internal const string EventType = "auth.oidc.roles_synced";

    private const int MaxRecordedValues = 20;
    private const int MaxRecordedValueLength = 64;

    internal static AuditEntry? TryBuild(
        Guid userId,
        string providerName,
        string? rolesClaimName,
        IReadOnlyCollection<string> claimValues,
        IReadOnlyCollection<string> rolesBefore,
        IReadOnlyCollection<string> rolesAfter,
        bool anyClaimValueMatched,
        bool builtInAdministratorKept,
        DateTimeOffset nowUtc)
    {
        var before = Order(rolesBefore);
        var after = Order(rolesAfter);
        if (before.SequenceEqual(after, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        var outcome = anyClaimValueMatched
            ? "applied"
            : claimValues.Count == 0 ? "claim_empty" : "no_match";

        var metadata = JsonSerializer.Serialize(new
        {
            provider = providerName,
            rolesClaimName,
            outcome,
            claimValueCount = claimValues.Count,
            claimValues = claimValues.Take(MaxRecordedValues).Select(Truncate).ToArray(),
            rolesBefore = before,
            rolesAfter = after,
            builtInAdministratorKept,
        });

        var description = builtInAdministratorKept
            ? $"{Describe(outcome)} Administrator was kept because this is the built-in administrator."
            : Describe(outcome);
        return new AuditEntry(Guid.NewGuid(), userId, EventType, "auth", description, metadata, nowUtc);
    }

    private static string Describe(string outcome)
    {
        return outcome switch
        {
            "applied" => "OIDC role sync applied the roles asserted by the identity provider.",
            "claim_empty" => "OIDC role sync found no values in the configured roles claim and fell back to Household Member; check the claim name and the provider's mapper.",
            _ => "OIDC role sync matched none of the roles asserted by the identity provider and fell back to Household Member.",
        };
    }

    private static string[] Order(IReadOnlyCollection<string> roles)
    {
        return roles.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string Truncate(string value)
    {
        return value.Length <= MaxRecordedValueLength ? value : value[..MaxRecordedValueLength];
    }
}
