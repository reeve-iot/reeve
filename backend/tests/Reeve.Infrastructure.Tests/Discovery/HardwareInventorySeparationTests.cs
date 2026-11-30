using System;
using System.Linq;
using AwesomeAssertions;
using Reeve.Discovery.Contracts;
using Xunit;
using AdoptionCandidateEntity = Reeve.Domain.Entities.DiscoveredCandidate;
using AdoptionCandidateDto = Reeve.PluginAbstractions.Discovery.DiscoveredCandidate;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class HardwareInventorySeparationTests
{
    private static bool HasNodeMember(Type t) =>
        t.GetProperties().Any(p => p.Name.Contains("Node", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void Adoption_candidate_entity_stays_node_anonymous()
    {
        HasNodeMember(typeof(AdoptionCandidateEntity)).Should().BeFalse(
            "the TTL'd auto-adoption store must remain node-anonymous — B1 adds a SEPARATE store, not a node column here");
    }

    [Fact]
    public void Adoption_candidate_dto_stays_node_anonymous()
    {
        HasNodeMember(typeof(AdoptionCandidateDto)).Should().BeFalse();
    }

    [Fact]
    public void Adoption_envelope_has_no_node_but_inventory_envelope_does()
    {
        HasNodeMember(typeof(DiscoveryCandidateEnvelope)).Should().BeFalse(
            "the adoption envelope carries no node identity");
        typeof(HardwareInventoryEnvelope).GetProperty(nameof(HardwareInventoryEnvelope.NodeName))
            .Should().NotBeNull("the inventory envelope is the node-attributed one");
    }
}
