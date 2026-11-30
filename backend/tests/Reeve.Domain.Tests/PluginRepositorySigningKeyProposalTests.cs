using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Domain.Tests;

public sealed class PluginRepositorySigningKeyProposalTests
{
    private const string OperatorKey = "cBRVRW8USjsP1GEff8x7fynepDJlyamt4Y05VY2//I8=";
    private const string IndexKey = "kR5nJ0nXqCPmL8vQ3sT7yW1zA4bE6gH9jK2mN5pR8uY=";

    private static PluginRepository Repo() => new(
        Guid.NewGuid(), "registry.example/reeve-plugin-x", "X", null, true,
        PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch);

    [Fact]
    public void A_proposal_never_modifies_the_key_the_operator_pinned()
    {
        var repo = Repo();
        repo.SetSigningKey(OperatorKey, "operator");

        repo.SetProposedSigningKey(IndexKey, "reeve", Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        repo.PublicKeyEd25519.Should().Be(OperatorKey,
            "SetSigningKey is the only writer of the pinned key — a sync must never overwrite it");
        repo.SignedByIdentifier.Should().Be("operator");
    }

    [Fact]
    public void Clearing_a_proposal_leaves_the_pinned_key_intact()
    {
        var repo = Repo();
        repo.SetSigningKey(OperatorKey, "operator");
        repo.SetProposedSigningKey(IndexKey, "reeve", Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        repo.SetProposedSigningKey(null, null, null, null);

        repo.PublicKeyEd25519.Should().Be(OperatorKey);
        repo.ProposedPublicKeyEd25519.Should().BeNull();
        repo.ProposedByIndexId.Should().BeNull();
        repo.ProposedAtUtc.Should().BeNull();
    }

    [Fact]
    public void State_is_NotConfigured_when_nothing_is_pinned_or_proposed()
    {
        Repo().SigningKeyState.Should().Be(PluginSigningKeyState.NotConfigured);
    }

    [Fact]
    public void State_is_Proposed_when_an_index_offered_a_key_and_nothing_is_pinned()
    {
        var repo = Repo();
        repo.SetProposedSigningKey(IndexKey, "reeve", Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        repo.SigningKeyState.Should().Be(PluginSigningKeyState.Proposed);
    }

    [Fact]
    public void State_is_Pinned_when_the_operator_pinned_a_key_and_no_index_proposes_one()
    {
        var repo = Repo();
        repo.SetSigningKey(OperatorKey, "operator");

        repo.SigningKeyState.Should().Be(PluginSigningKeyState.Pinned);
    }

    [Fact]
    public void State_is_Pinned_when_the_proposal_merely_restates_the_pinned_key()
    {
        var repo = Repo();
        repo.SetSigningKey(OperatorKey, "operator");
        repo.SetProposedSigningKey(OperatorKey, "reeve", Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        repo.SigningKeyState.Should().Be(PluginSigningKeyState.Pinned,
            "an index re-advertising the key already in force is the steady state, not a rotation");
    }

    [Fact]
    public void State_is_RotationProposed_when_the_index_offers_a_different_key()
    {
        var repo = Repo();
        repo.SetSigningKey(OperatorKey, "operator");
        repo.SetProposedSigningKey(IndexKey, "reeve", Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        repo.SigningKeyState.Should().Be(PluginSigningKeyState.RotationProposed,
            "a key rotation must surface as its own critical state and never apply itself");
    }

    [Fact]
    public void A_proposal_is_trimmed_and_blank_is_normalized_to_null()
    {
        var repo = Repo();

        repo.SetProposedSigningKey($"  {IndexKey}  ", "  reeve  ", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        repo.ProposedPublicKeyEd25519.Should().Be(IndexKey);
        repo.ProposedSignedByIdentifier.Should().Be("reeve");

        repo.SetProposedSigningKey("   ", "   ", null, null);
        repo.ProposedPublicKeyEd25519.Should().BeNull();
        repo.ProposedSignedByIdentifier.Should().BeNull();
    }

    [Fact]
    public void Whitespace_around_a_restated_proposal_does_not_fake_a_rotation()
    {
        var repo = Repo();
        repo.SetSigningKey($" {OperatorKey} ", "operator");
        repo.SetProposedSigningKey($"{OperatorKey}  ", "reeve", Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        repo.SigningKeyState.Should().Be(PluginSigningKeyState.Pinned,
            "both writers trim, so a formatting difference must not raise a critical rotation banner");
    }
}
