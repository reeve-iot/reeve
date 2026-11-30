using System.Text.Json;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class OidcRoleSyncAuditTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 16, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid UserId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public void An_empty_claim_is_diagnosed_as_a_configuration_fault()
    {
        var metadata = MetadataOf(Build(claimValues: [], before: ["Administrator"], after: ["Household Member"], matched: false));

        metadata.GetProperty("outcome").GetString().Should().Be("claim_empty");
        metadata.GetProperty("claimValueCount").GetInt32().Should().Be(0);
    }

    [Fact]
    public void A_claim_that_yielded_values_is_diagnosed_differently()
    {
        var metadata = MetadataOf(Build(claimValues: ["warehouse-staff"], before: ["Administrator"], after: ["Household Member"], matched: false));

        metadata.GetProperty("outcome").GetString().Should().Be("no_match");
        metadata.GetProperty("claimValueCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public void A_matched_claim_is_diagnosed_as_applied()
    {
        var metadata = MetadataOf(Build(claimValues: ["Administrator"], before: ["Household Member"], after: ["Administrator"], matched: true));

        metadata.GetProperty("outcome").GetString().Should().Be("applied");
    }

    [Fact]
    public void The_before_and_after_role_sets_are_recorded()
    {
        var metadata = MetadataOf(Build(
            claimValues: [],
            before: ["Power User", "Administrator"],
            after: ["Household Member"],
            matched: false));

        Strings(metadata, "rolesBefore").Should().Equal("Administrator", "Power User");
        Strings(metadata, "rolesAfter").Should().Equal("Household Member");
    }

    [Fact]
    public void The_configured_claim_name_is_recorded_because_it_is_the_thing_most_likely_wrong()
    {
        var metadata = MetadataOf(Build(claimValues: [], before: ["Administrator"], after: ["Household Member"], matched: false, rolesClaimName: "rolez"));

        metadata.GetProperty("rolesClaimName").GetString().Should().Be("rolez");
        metadata.GetProperty("provider").GetString().Should().Be("Keycloak");
    }

    [Fact]
    public void An_unchanged_role_set_writes_nothing()
    {
        Build(claimValues: ["Administrator"], before: ["Administrator"], after: ["Administrator"], matched: true)
            .Should().BeNull();
    }

    [Fact]
    public void An_unchanged_role_set_is_recognised_regardless_of_order_or_casing()
    {
        Build(claimValues: ["a", "b"], before: ["Power User", "Administrator"], after: ["administrator", "power user"], matched: true)
            .Should().BeNull();
    }

    [Fact]
    public void A_hostile_claim_does_not_get_to_size_the_audit_row()
    {
        var values = Enumerable.Range(0, 50).Select(index => new string('x', 200) + index).ToArray();

        var metadata = MetadataOf(Build(claimValues: values, before: ["Administrator"], after: ["Household Member"], matched: false));

        metadata.GetProperty("claimValueCount").GetInt32().Should().Be(50, "the count is the diagnosis and must stay honest");
        var recorded = Strings(metadata, "claimValues");
        recorded.Should().HaveCount(20);
        recorded.Should().NotBeEmpty().And.OnlyContain(value => value.Length == 64);
    }

    [Fact]
    public void The_entry_is_attributed_to_the_account_it_changed()
    {
        var entry = Build(claimValues: [], before: ["Administrator"], after: ["Household Member"], matched: false)!;

        entry.UserId.Should().Be(UserId);
        entry.EventType.Should().Be("auth.oidc.roles_synced");
        entry.Scope.Should().Be("auth");
        entry.CreatedAtUtc.Should().Be(Now);
    }

    private static AuditEntry? Build(
        IReadOnlyCollection<string> claimValues,
        IReadOnlyCollection<string> before,
        IReadOnlyCollection<string> after,
        bool matched,
        string? rolesClaimName = "roles")
    {
        return OidcRoleSyncAudit.TryBuild(UserId, "Keycloak", rolesClaimName, claimValues, before, after, matched, false, Now);
    }

    private static JsonElement MetadataOf(AuditEntry? entry)
    {
        entry.Should().NotBeNull();
        entry!.MetadataJson.Should().NotBeNullOrWhiteSpace();
        return JsonDocument.Parse(entry.MetadataJson!).RootElement.Clone();
    }

    private static string[] Strings(JsonElement metadata, string propertyName)
    {
        return metadata.GetProperty(propertyName).EnumerateArray().Select(value => value.GetString()!).ToArray();
    }
}
