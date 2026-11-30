using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Automations.Triggers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class ReeveWorkflowFireDedupTests
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task One_fire_key_claims_once_across_two_replicas_and_distinct_keys_both_claim()
    {
        var claims = new FakeRedisClaims();
        using var replicaA = new WindowClaimRig(claims);
        using var replicaB = new WindowClaimRig(claims);
        var a = new ReeveWorkflowFireDedup(replicaA.Claim, replicaA.UnreachableHolder());
        var b = new ReeveWorkflowFireDedup(replicaB.Claim, replicaB.UnreachableHolder());

        (await a.TryClaimFireAsync("state:dev|obs:A", Window, CancellationToken.None)).Should().BeTrue();
        (await b.TryClaimFireAsync("state:dev|obs:A", Window, CancellationToken.None)).Should().BeFalse();
        (await b.TryClaimFireAsync("state:dev|obs:B", Window, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task The_engines_own_keys_pass_through_unchanged()
    {
        var claims = new FakeRedisClaims();
        using var rig = new WindowClaimRig(claims);
        var dedup = new ReeveWorkflowFireDedup(rig.Claim, rig.UnreachableHolder());

        await dedup.TryClaimFireAsync("reeveworkflow:refused-row:abc:k", Window, CancellationToken.None);

        claims.Calls.Should().ContainSingle().Which.Key.Should().Be("fire:reeveworkflow:refused-row:abc:k");
    }

    [Fact]
    public void The_fingerprint_does_not_carry_the_key()
    {
        using var rig = new WindowClaimRig(new FakeRedisClaims());

        new ReeveWorkflowFireDedup(rig.Claim, rig.UnreachableHolder()).Fingerprint("geofence:user-42:51.1,17.0").Should().NotContain("user-42");
    }

    [Fact]
    public async Task A_payload_named_key_is_claimed_by_its_holder_not_by_the_window_claim()
    {
        var claims = new FakeRedisClaims();
        using var rig = new WindowClaimRig(claims);
        var dedup = new ReeveWorkflowFireDedup(rig.Claim, rig.UnreachableHolder());

        (await dedup.TryClaimFireAsync(FireDedupKey.PayloadNamed + "trigger:t|state:dev|sha:A", Window, CancellationToken.None))
            .Should().BeTrue();

        claims.Calls.Should().BeEmpty();
        rig.ErrorUses.Should().Equal(ReeveWorkflowFireDedup.Use);
    }
}
