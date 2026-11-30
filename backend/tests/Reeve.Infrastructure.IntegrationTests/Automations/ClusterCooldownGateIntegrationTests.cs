using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Triggers;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("RedisIntegration")]
public sealed class ClusterCooldownGateIntegrationTests : IAsyncLifetime
{
    private const string KeyPrefix = RedisBackedClaims.KeyPrefix + "cooldown:";

    private readonly List<WindowClaimRig> _rigs = [];
    private readonly RedisContainerFixture _redisFixture;
    private IConnectionMultiplexer _mux = null!;

    public ClusterCooldownGateIntegrationTests(RedisContainerFixture redisFixture)
    {
        _redisFixture = redisFixture;
    }

    public async ValueTask InitializeAsync() => _mux = await _redisFixture.ConnectAsync();

    public ValueTask DisposeAsync()
    {
        _rigs.ForEach(rig => rig.Dispose());
        _mux.Dispose();
        return ValueTask.CompletedTask;
    }

    private ClusterCooldownGate Gate()
    {
        var rig = new WindowClaimRig(new RedisBackedClaims(_mux));
        _rigs.Add(rig);
        return new ClusterCooldownGate(rig.Claim);
    }

    private static string FreshKey() =>
        CooldownKey.ForCameraDetection(Guid.NewGuid(), Guid.NewGuid(), "person", "driveway");

    [Fact]
    public async Task Two_replicas_sharing_one_redis_admit_exactly_one_claim()
    {
        var replicaA = Gate();
        var replicaB = Gate();
        var key = FreshKey();
        var window = TimeSpan.FromSeconds(30);

        var results = await Task.WhenAll(
            replicaA.TryClaimAsync(key, window, CancellationToken.None),
            replicaB.TryClaimAsync(key, window, CancellationToken.None));

        results.Count(claimed => claimed).Should().Be(1, "the claim admits exactly one, whoever gets there first");
    }

    [Fact]
    public async Task The_window_becomes_the_claim_key_own_expiry()
    {
        var key = FreshKey();
        var window = TimeSpan.FromSeconds(30);

        (await Gate().TryClaimAsync(key, window, CancellationToken.None)).Should().BeTrue();

        var remaining = await _mux.GetDatabase().KeyTimeToLiveAsync(KeyPrefix + key);
        remaining.Should().NotBeNull("a claim with no expiry would silence the trigger forever");
        remaining!.Value.Should().BeGreaterThan(TimeSpan.FromSeconds(25)).And.BeLessThanOrEqualTo(window);
    }

    [Fact]
    public async Task The_window_expires_on_its_own_and_the_next_detection_is_admitted()
    {
        var gate = Gate();
        var key = FreshKey();
        var window = TimeSpan.FromMilliseconds(300);

        (await gate.TryClaimAsync(key, window, CancellationToken.None)).Should().BeTrue();
        (await gate.TryClaimAsync(key, window, CancellationToken.None)).Should().BeFalse();

        var readmitted = await PollUntilAdmittedAsync(gate, key, window, TimeSpan.FromSeconds(15));

        readmitted.Should().BeTrue("the expiry is the window — nothing releases the claim, and nothing has to");
    }

    private static async Task<bool> PollUntilAdmittedAsync(
        ClusterCooldownGate gate, string key, TimeSpan window, TimeSpan giveUpAfter)
    {
        var deadline = DateTime.UtcNow + giveUpAfter;
        while (DateTime.UtcNow < deadline)
        {
            if (await gate.TryClaimAsync(key, window, CancellationToken.None))
            {
                return true;
            }

            await Task.Delay(50);
        }

        return false;
    }

    [Fact]
    public async Task The_cooldown_and_the_fire_dedup_gate_do_not_share_a_claim()
    {
        var key = FreshKey();
        var window = TimeSpan.FromSeconds(30);
        var rig = new WindowClaimRig(new RedisBackedClaims(_mux));
        _rigs.Add(rig);

        (await new Reeve.Infrastructure.Automations.Seams.ReeveWorkflowFireDedup(rig.Claim, rig.UnreachableHolder())
            .TryClaimFireAsync(key, window, CancellationToken.None)).Should().BeTrue();

        (await Gate().TryClaimAsync(key, window, CancellationToken.None)).Should().BeTrue(
            "the two primitives ask different questions; a shared prefix would let one answer the other's");
    }
}
