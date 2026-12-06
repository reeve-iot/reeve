using AwesomeAssertions;
using Reeve.Cluster;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class WindowClaimTests
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    public static TheoryData<string, ClaimResult, bool> Answers() => new()
    {
        { "won", new ClaimResult.Won(Guid.NewGuid()), true },
        { "lost", new ClaimResult.Lost("peer"), false },
        { "not serving", new ClaimResult.NotServing(), false },
        { "unknown", new ClaimResult.Unknown(), true },
    };

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task A_library_answer_maps_to_the_seam_answer(string name, ClaimResult answer, bool expected)
    {
        _ = name;
        using var rig = new WindowClaimRig(new FakeRedisClaims { Script = _ => answer });

        (await rig.Claim.TryClaimAsync("fire", "k", Window, "fire", CancellationToken.None)).Should().Be(expected);

        rig.ErrorUses.Should().BeEmpty("an answer the library gave is not a host-counted error");
    }

    [Fact]
    public async Task The_key_is_the_use_prefix_and_the_key_and_the_ttl_is_the_window()
    {
        var claims = new FakeRedisClaims();
        using var rig = new WindowClaimRig(claims);

        await rig.Claim.TryClaimAsync("babymonitor-sound", "evt-1", Window, "babymonitor-sound", CancellationToken.None);

        claims.Calls.Should().ContainSingle().Which.Should().Be(("babymonitor-sound:evt-1", Window));
    }

    [Fact]
    public async Task Two_providers_over_one_store_claim_one_key_once_and_distinct_uses_apart()
    {
        var claims = new FakeRedisClaims();
        using var first = new WindowClaimRig(claims);
        using var second = new WindowClaimRig(claims);

        (await first.Claim.TryClaimAsync("fire", "k", Window, "fire", CancellationToken.None)).Should().BeTrue();
        (await second.Claim.TryClaimAsync("fire", "k", Window, "fire", CancellationToken.None)).Should().BeFalse();
        (await second.Claim.TryClaimAsync("cooldown", "k", Window, "k", CancellationToken.None)).Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task An_empty_key_admits_with_no_round_trip(string? key)
    {
        var claims = new FakeRedisClaims();
        using var rig = new WindowClaimRig(claims);

        (await rig.Claim.TryClaimAsync("fire", key!, Window, "fire", CancellationToken.None)).Should().BeTrue();

        claims.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task An_error_the_library_throws_admits_counts_and_warns_once_until_the_next_answer()
    {
        var claims = new FakeRedisClaims();
        using var rig = new WindowClaimRig(claims);

        claims.Throw = new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, "WRONGTYPE");
        (await rig.Claim.TryClaimAsync("fire", "a", Window, "fire", CancellationToken.None)).Should().BeTrue();
        (await rig.Claim.TryClaimAsync("fire", "b", Window, "fire", CancellationToken.None)).Should().BeTrue();
        rig.ErrorUses.Should().Equal("fire", "fire");
        rig.Logger.Warnings.Should().ContainSingle();
        rig.Logger.Warnings[0].Should().NotContain("WRONGTYPE", "a thrown client error carries the failed key");

        claims.Throw = null;
        await rig.Claim.TryClaimAsync("fire", "c", Window, "fire", CancellationToken.None);
        claims.Throw = new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, "WRONGTYPE");
        await rig.Claim.TryClaimAsync("fire", "d", Window, "fire", CancellationToken.None);

        rig.Logger.Warnings.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_cancelled_token_throws_without_a_claim()
    {
        var claims = new FakeRedisClaims();
        using var rig = new WindowClaimRig(claims);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => rig.Claim.TryClaimAsync("fire", "k", Window, "fire", cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        claims.Calls.Should().BeEmpty();
    }
}
