using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Api.Configuration;

namespace Reeve.Api.Tests.Configuration;

public sealed class SafeModeReplicaIdResolutionTests
{
    private static IConfiguration BuildConfig(params (string Key, string? Value)[] entries) =>
        new ConfigurationBuilder().AddInMemoryCollection(entries.Select(e =>
            new KeyValuePair<string, string?>(e.Key, e.Value))).Build();

    [Fact]
    public void Configured_ids_produce_distinct_boot_state_keys()
    {
        var replicaA = SafeModeBootstrap.ResolveReplicaId(BuildConfig(("Workflow:Engine:ReplicaId", "replica-a")));
        var replicaB = SafeModeBootstrap.ResolveReplicaId(BuildConfig(("Workflow:Engine:ReplicaId", "replica-b")));
        replicaA.Should().Be("replica-a");
        replicaB.Should().Be("replica-b");
        replicaA.Should().NotBe(replicaB);
    }

    [Fact]
    public void Environment_configuration_precedes_workflow_configuration()
    {
        var config = BuildConfig(("REPLICA_ID", "pod-ordinal-7"), ("Workflow:Engine:ReplicaId", "ignored"));
        SafeModeBootstrap.ResolveReplicaId(config).Should().Be("pod-ordinal-7");
    }

    [Fact]
    public void Workflow_configuration_is_a_stable_fallback_for_the_explicit_id()
    {
        var config = BuildConfig(("Workflow:Engine:ReplicaId", "stable-replica"));
        SafeModeBootstrap.ResolveReplicaId(config).Should().Be(SafeModeBootstrap.ResolveReplicaId(config));
        SafeModeBootstrap.ResolveReplicaId(config).Should().Be("stable-replica");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Unconfigured_boot_state_is_refused_rather_than_keyed_to_a_guess(string? blank)
    {
        var act = () => SafeModeBootstrap.ResolveReplicaId(BuildConfig(("REPLICA_ID", blank)));
        act.Should().Throw<InvalidOperationException>().WithMessage("*REPLICA_ID*");
    }
}
