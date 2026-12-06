using AwesomeAssertions;
using Reeve.Cluster;
using Reeve.Infrastructure.Automations.Triggers;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class ClusterCooldownGateTests : IDisposable
{
    private static readonly Guid TriggerA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TriggerB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Camera = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    private readonly FakeRedisClaims _claims = new();
    private readonly WindowClaimRig _rig;
    private readonly ClusterCooldownGate _gate;

    public ClusterCooldownGateTests()
    {
        _rig = new WindowClaimRig(_claims);
        _gate = new ClusterCooldownGate(_rig.Claim);
    }

    public void Dispose() => _rig.Dispose();

    private static string Key(Guid trigger, string cls = "person", string? zone = "driveway") =>
        CooldownKey.ForCameraDetection(trigger, Camera, cls, zone);

    [Fact]
    public async Task The_first_claim_wins_and_the_second_inside_the_window_loses()
    {
        var key = Key(TriggerA);

        (await _gate.TryClaimAsync(key, Window, CancellationToken.None)).Should().BeTrue();
        (await _gate.TryClaimAsync(key, Window, CancellationToken.None)).Should().BeFalse(
            "the operator asked not to be told about the same thing again inside the window");
    }

    [Theory]
    [InlineData("trigger")]
    [InlineData("class")]
    [InlineData("zone")]
    public async Task Distinct_subjects_get_distinct_claims(string vary)
    {
        var second = vary switch
        {
            "trigger" => Key(TriggerB),
            "class" => Key(TriggerA, cls: "car"),
            _ => Key(TriggerA, zone: "porch"),
        };

        (await _gate.TryClaimAsync(Key(TriggerA), Window, CancellationToken.None)).Should().BeTrue();
        (await _gate.TryClaimAsync(second, Window, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task The_cooldown_and_the_fire_dedup_do_not_share_a_claim()
    {
        var key = Key(TriggerA);
        var dedup = new Reeve.Infrastructure.Automations.Seams.ReeveWorkflowFireDedup(_rig.Claim, _rig.UnreachableHolder());

        (await dedup.TryClaimFireAsync(key, Window, CancellationToken.None)).Should().BeTrue();

        (await _gate.TryClaimAsync(key, Window, CancellationToken.None)).Should().BeTrue(
            "the two primitives ask different questions; one answering the other's would silence a trigger");
    }

    [Fact]
    public async Task The_window_the_caller_asked_for_is_the_ttl_of_the_claim()
    {
        await _gate.TryClaimAsync(Key(TriggerA), TimeSpan.FromMinutes(5), CancellationToken.None);

        _claims.Calls.Should().ContainSingle().Which.Ttl.Should().Be(TimeSpan.FromMinutes(5),
            "nothing else expires the claim, so a wrong TTL is a wrong cooldown with no other symptom");
    }

    [Fact]
    public async Task A_non_positive_window_or_an_empty_key_is_not_a_cooldown_at_all()
    {
        var key = Key(TriggerA);

        (await _gate.TryClaimAsync(key, TimeSpan.Zero, CancellationToken.None)).Should().BeTrue();
        (await _gate.TryClaimAsync(key, TimeSpan.FromSeconds(-1), CancellationToken.None)).Should().BeTrue();
        (await _gate.TryClaimAsync(string.Empty, Window, CancellationToken.None)).Should().BeTrue();

        _claims.Calls.Should().BeEmpty(
            "'no minimum interval' is the default configuration; it must not cost a Redis round trip per detection");
    }

    [Fact]
    public async Task A_replica_that_is_not_serving_does_not_claim()
    {
        _claims.Script = _ => new ClaimResult.NotServing();

        (await _gate.TryClaimAsync(Key(TriggerA), Window, CancellationToken.None)).Should().BeFalse(
            "a replica that is fenced or draining claims nothing; on a fleet a serving peer takes the detection");
    }

    public static TheoryData<string, Exception> BackendFailures() => new()
    {
        { "rejected", new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, "WRONGTYPE Operation against a key holding the wrong kind of value") },
        { "malformed reply", new InvalidCastException("the reply was not a boolean") },
        { "unexpected", new InvalidOperationException("something nobody predicted") },
    };

    [Theory]
    [MemberData(nameof(BackendFailures))]
    public async Task Every_backend_failure_admits_counts_and_warns_once_per_trigger(string name, Exception failure)
    {
        _ = name;
        _claims.Throw = failure;

        (await _gate.TryClaimAsync(Key(TriggerA), Window, CancellationToken.None)).Should().BeTrue();
        (await _gate.TryClaimAsync(Key(TriggerA, zone: "porch"), Window, CancellationToken.None)).Should().BeTrue();
        (await _gate.TryClaimAsync(Key(TriggerB), Window, CancellationToken.None)).Should().BeTrue();

        _rig.Logger.Warnings.Should().HaveCount(2, "one line per trigger, however busy its camera");
        _rig.Logger.Warnings.Should().Contain(w => w.Contains(TriggerA.ToString("N")));
        _rig.Logger.Warnings.Should().Contain(w => w.Contains(TriggerB.ToString("N")));
        _rig.ErrorUses.Should().Equal("cooldown", "cooldown", "cooldown");
    }

    [Fact]
    public async Task A_cancelled_token_aborts_instead_of_admitting()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var claim = () => _gate.TryClaimAsync(Key(TriggerA), Window, cancelled.Token);

        await claim.Should().ThrowAsync<OperationCanceledException>();
        _claims.Calls.Should().BeEmpty();
        _rig.Logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancellation_that_lands_mid_claim_propagates_rather_than_reading_as_a_backend_fault()
    {
        _claims.Throw = new OperationCanceledException("the host is shutting down");

        var claim = () => _gate.TryClaimAsync(Key(TriggerA), Window, CancellationToken.None);

        await claim.Should().ThrowAsync<OperationCanceledException>();
        _rig.Logger.Warnings.Should().BeEmpty("nothing about the backend failed");
        _rig.ErrorUses.Should().BeEmpty();
    }

    [Fact]
    public async Task The_warning_latch_resets_after_an_answered_claim()
    {
        var key = Key(TriggerA);

        _claims.Throw = new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, "WRONGTYPE");
        await _gate.TryClaimAsync(key, Window, CancellationToken.None);
        _claims.Throw = null;
        await _gate.TryClaimAsync(key, Window, CancellationToken.None);
        _claims.Throw = new RedisServerException(RedisErrorKind.Unknown, CommandFlags.None, "WRONGTYPE");
        await _gate.TryClaimAsync(key, Window, CancellationToken.None);

        _rig.Logger.Warnings.Should().HaveCount(2,
            "a latch that never resets makes every outage after the first one silent");
    }
}
