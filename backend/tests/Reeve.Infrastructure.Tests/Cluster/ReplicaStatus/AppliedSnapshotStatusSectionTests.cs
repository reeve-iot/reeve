using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Cluster.ReplicaStatus;

namespace Reeve.Infrastructure.Tests.Cluster.ReplicaStatus;

public sealed class AppliedSnapshotStatusSectionTests
{
    private static readonly DeclaredSnapshotStatus[] Declared =
    [
        new("workload-orchestrator", new string('c', 64), null, []),
        new("snapshot-test", null, "Limit must be positive", [new UnresolvedSnapshotReference("Token", "vault:kv/app#token")]),
        new("gone", null, DeclaredSnapshotStatus.DeclarationMissing, []),
    ];

    private static ReeveStatusValues Values(IReadOnlyList<DeclaredSnapshotStatus>? declared) => new()
    {
        ProcessId = Guid.NewGuid(),
        ProcessStartedAtUtc = new DateTimeOffset(2026, 11, 12, 8, 0, 0, TimeSpan.Zero),
        SafeMode = false,
        PluginFaultsKnown = true,
        FaultedPlugins = [],
        PluginsWaitingForSecret = [],
        SecretProvidersKnown = true,
        SecretProviders = [],
        HeldUnitKinds = [],
        DeclaredSnapshots = declared,
    };

    private static JsonElement AsSection(ReeveStatusValues values) =>
        JsonSerializer.SerializeToElement(values.ToSectionValues());

    [Fact]
    public void Declared_snapshots_survive_the_status_section_and_reach_the_report()
    {
        var parsed = ReeveStatusValues.Parse(AsSection(Values(Declared)));

        parsed!.DeclaredSnapshots.Should().BeEquivalentTo(Declared, options => options.WithStrictOrdering());
        parsed.ToReport("reeve-0", "8.13.0", DateTimeOffset.UnixEpoch).DeclaredSnapshots.Should().BeEquivalentTo(Declared);
    }

    [Fact]
    public void A_section_without_declared_snapshots_is_what_an_older_build_wrote()
    {
        var parsed = ReeveStatusValues.Parse(AsSection(Values(null)));

        parsed.Should().NotBeNull();
        parsed!.DeclaredSnapshots.Should().BeNull();
    }

    [Fact]
    public void A_member_in_the_section_that_the_record_does_not_declare_is_skipped_by_the_parser()
    {
        var section = JsonSerializer.SerializeToNode(Values([]).ToSectionValues())!.AsObject();
        section["declaredSomethingNew"] = JsonSerializer.SerializeToNode(new[] { new { feature = "x", sha = "y" } });

        var parsed = ReeveStatusValues.Parse(JsonSerializer.SerializeToElement(section));

        parsed.Should().NotBeNull();
        parsed!.DeclaredSnapshots.Should().BeEmpty();
    }
}
