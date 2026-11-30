using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("RedisIntegration")]
public sealed class FireDedupClaimTests : IAsyncLifetime
{
    private readonly RedisContainerFixture _redisFixture;
    private readonly List<WindowClaimRig> _rigs = [];
    private IConnectionMultiplexer _mux = null!;

    public FireDedupClaimTests(RedisContainerFixture redisFixture)
    {
        _redisFixture = redisFixture;
    }

    public async ValueTask InitializeAsync()
    {
        _mux = await _redisFixture.ConnectAsync();
    }

    public ValueTask DisposeAsync()
    {
        _rigs.ForEach(rig => rig.Dispose());
        _mux.Dispose();
        return ValueTask.CompletedTask;
    }

    private ReeveWorkflowFireDedup Gate()
    {
        var rig = new WindowClaimRig(new RedisBackedClaims(_mux));
        _rigs.Add(rig);
        return new ReeveWorkflowFireDedup(rig.Claim, rig.Holder(_mux));
    }

    [Fact]
    public async Task First_claim_wins_duplicate_in_window_loses()
    {
        var gate = Gate();
        var key = $"state:dev1:{Guid.NewGuid():N}|obs:2026-06-23T10:00:00.0000000";
        var window = TimeSpan.FromSeconds(30);

        var sibling = Gate();

        (await gate.TryClaimFireAsync(key, window, CancellationToken.None)).Should().BeTrue("first replica claims the fire");
        (await sibling.TryClaimFireAsync(key, window, CancellationToken.None)).Should().BeFalse("a sibling replica's duplicate of the SAME physical event is collapsed");
    }

    [Fact]
    public async Task New_key_after_window_is_admitted()
    {
        var gate = Gate();
        var key = $"state:dev2:{Guid.NewGuid():N}|obs:A";
        var window = TimeSpan.FromMilliseconds(200);

        (await gate.TryClaimFireAsync(key, window, CancellationToken.None)).Should().BeTrue();
        await Task.Delay(400);
        (await gate.TryClaimFireAsync(key, window, CancellationToken.None))
            .Should().BeTrue("the window elapsed; a genuinely-later repeat is a new fire");
    }

    [Fact]
    public async Task Distinct_keys_both_admitted()
    {
        var gate = Gate();
        var prefix = $"state:dev3:{Guid.NewGuid():N}";
        var window = TimeSpan.FromSeconds(30);
        (await gate.TryClaimFireAsync($"{prefix}|obs:A", window, CancellationToken.None)).Should().BeTrue();
        (await gate.TryClaimFireAsync($"{prefix}|obs:B", window, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task An_empty_key_is_admitted_rather_than_dropped()
    {
        (await Gate().TryClaimFireAsync(string.Empty, TimeSpan.FromSeconds(30), CancellationToken.None))
            .Should().BeTrue();
    }

    [Fact]
    public async Task A_payload_named_key_admits_each_claim_of_its_holder_and_refuses_a_peer()
    {
        var (holder, peer) = (Gate(), Gate());
        var key = $"{FireDedupKey.PayloadNamed}trigger:{Guid.NewGuid():N}|state:dev|sha:A";
        var window = TimeSpan.FromSeconds(30);

        (await holder.TryClaimFireAsync(key, window, CancellationToken.None)).Should().BeTrue();
        (await peer.TryClaimFireAsync(key, window, CancellationToken.None)).Should().BeFalse("a peer's copy of the occurrence");
        (await holder.TryClaimFireAsync(key, window, CancellationToken.None)).Should().BeTrue("the holder's own repeat");
        (await Gate().TryClaimFireAsync(key, window, CancellationToken.None))
            .Should().BeFalse("a restarted process is another holder, so it under-fires rather than run a copy");
    }

    [Fact]
    public async Task A_holder_claim_renews_the_window_against_a_peer_copy_that_comes_after_its_first_expiry()
    {
        var (holder, peer) = (Gate(), Gate());
        var key = $"{FireDedupKey.PayloadNamed}trigger:{Guid.NewGuid():N}|state:dev|sha:B";
        var window = TimeSpan.FromSeconds(2);

        (await holder.TryClaimFireAsync(key, window, CancellationToken.None)).Should().BeTrue();
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        (await holder.TryClaimFireAsync(key, window, CancellationToken.None)).Should().BeTrue();
        await Task.Delay(TimeSpan.FromSeconds(1.2));

        (await peer.TryClaimFireAsync(key, window, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_holder_whose_key_lapses_before_its_renewal_takes_it_again_and_runs_its_occurrence()
    {
        var key = $"{FireDedupKey.PayloadNamed}trigger:{Guid.NewGuid():N}|state:dev|sha:C";
        var window = TimeSpan.FromSeconds(30);
        var lapsed = false;
        var holder = Holder(beforeRenewal: async () =>
        {
            if (!lapsed)
            {
                lapsed = true;
                await _mux.GetDatabase().KeyDeleteAsync(HolderWindowClaim.KeyOf("fire", key));
            }
        });

        (await holder.TryClaimAsync("fire", key, window, CancellationToken.None)).Should().BeTrue();
        (await holder.TryClaimAsync("fire", key, window, CancellationToken.None))
            .Should().BeTrue("the key expired between finding it held and renewing it, and nobody else took it");

        lapsed.Should().BeTrue();
        (await Holder().TryClaimAsync("fire", key, window, CancellationToken.None))
            .Should().BeFalse("the holder took the key again, so a peer's copy is still refused");
    }

    [Fact]
    public async Task A_holder_whose_key_a_peer_takes_before_its_renewal_is_refused()
    {
        var key = $"{FireDedupKey.PayloadNamed}trigger:{Guid.NewGuid():N}|state:dev|sha:D";
        var window = TimeSpan.FromSeconds(30);
        var peer = Holder();
        var interleaved = false;
        var holder = Holder(beforeRenewal: async () =>
        {
            if (!interleaved)
            {
                interleaved = true;
                await _mux.GetDatabase().KeyDeleteAsync(HolderWindowClaim.KeyOf("fire", key));
                (await peer.TryClaimAsync("fire", key, window, CancellationToken.None)).Should().BeTrue();
            }
        });

        (await holder.TryClaimAsync("fire", key, window, CancellationToken.None)).Should().BeTrue();
        (await holder.TryClaimAsync("fire", key, window, CancellationToken.None))
            .Should().BeFalse("the key lapsed to a peer between finding it held and renewing it");

        interleaved.Should().BeTrue();
        (await peer.TryClaimAsync("fire", key, window, CancellationToken.None)).Should().BeTrue("the peer holds it now");
    }

    private HolderWindowClaim Holder(Func<Task>? beforeRenewal = null)
    {
        var rig = new WindowClaimRig(new RedisBackedClaims(_mux));
        _rigs.Add(rig);
        return new HolderWindowClaim(new Lazy<IConnectionMultiplexer>(() => _mux), rig.Metrics, NullLogger<HolderWindowClaim>.Instance)
        {
            BeforeRenewal = beforeRenewal,
        };
    }
}
