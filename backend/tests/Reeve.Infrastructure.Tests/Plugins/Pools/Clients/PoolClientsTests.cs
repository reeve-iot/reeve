using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Orleans.Runtime;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolClientsTests
{
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));
    private readonly FakePoolClientFactory factory;
    private readonly PoolClients clients;

    public PoolClientsTests()
    {
        factory = new FakePoolClientFactory(clock);
        clients = new PoolClients(factory, PoolClientSettings.Default, clock, NullLogger<PoolClients>.Instance);
    }

    private static Dictionary<string, string> Wanted(params (string Pool, string Fingerprint)[] pools) =>
        pools.ToDictionary(pool => pool.Pool, pool => pool.Fingerprint);

    [Fact]
    public void A_pool_nobody_asked_for_is_unknown()
    {
        clients.For("garage").Should().BeOfType<PoolClientResult.Unknown>();
    }

    [Fact]
    public async Task Each_live_pool_gets_exactly_one_client_and_applying_the_same_pools_again_creates_none()
    {
        await clients.ApplyAsync(Wanted(("garage", "f1"), ("edge", "e1")), CancellationToken.None);
        await clients.ApplyAsync(Wanted(("garage", "f1"), ("edge", "e1")), CancellationToken.None);

        factory.Created.Select(client => (client.PoolId, client.Fingerprint)).Should().BeEquivalentTo([("garage", "f1"), ("edge", "e1")]);
    }

    [Fact]
    public async Task A_client_that_connects_while_it_is_being_added_is_listed_when_its_connection_is_signalled()
    {
        var listed = new List<bool>();
        var signal = clients.NextConnectionAsync(CancellationToken.None);
        factory.WhenStatusIsFirstRead = client =>
        {
            client.Status = new PoolClientStatus(new PoolClientState.Connected(), clock.GetUtcNow());
            client.RaiseConnected();
            listed.Add(clients.Connected().Any(pool => pool.PoolId == "garage"));
        };

        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);

        await signal.WaitAsync(TimeSpan.FromSeconds(30));
        listed.Should().Equal(true);
    }

    [Fact]
    public async Task A_client_that_is_connected_before_it_is_added_signals_its_connection()
    {
        factory.WhenCreated = client => client.Status = new PoolClientStatus(new PoolClientState.Connected(), clock.GetUtcNow());
        var signal = clients.NextConnectionAsync(CancellationToken.None);

        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);

        await signal.WaitAsync(TimeSpan.FromSeconds(30));
        clients.Connected().Should().ContainSingle(pool => pool.PoolId == "garage");
    }

    [Fact]
    public async Task A_deleted_pool_loses_and_disposes_its_client_and_becomes_unknown()
    {
        await clients.ApplyAsync(Wanted(("garage", "f1"), ("edge", "e1")), CancellationToken.None);

        await clients.ApplyAsync(Wanted(("edge", "e1")), CancellationToken.None);

        factory.Created.Single(client => client.PoolId == "garage").Disposed.Should().BeTrue();
        factory.Created.Single(client => client.PoolId == "edge").Disposed.Should().BeFalse();
        clients.For("garage").Should().BeOfType<PoolClientResult.Unknown>();
    }

    [Fact]
    public async Task A_withdrawn_client_is_disposed_with_its_removal_handlers_run_and_is_built_again_by_the_next_apply_while_its_pool_is_still_wanted()
    {
        var removed = new List<string>();
        clients.BeforeRemoval((poolId, _) =>
        {
            removed.Add(poolId);
            return Task.CompletedTask;
        });
        await clients.ApplyAsync(Wanted(("garage", "f1"), ("edge", "e1")), CancellationToken.None);

        await clients.WithdrawAsync("garage", CancellationToken.None);

        factory.Created.Single(client => client.PoolId == "garage").Disposed.Should().BeTrue();
        factory.Created.Single(client => client.PoolId == "edge").Disposed.Should().BeFalse();
        clients.For("garage").Should().BeOfType<PoolClientResult.Unknown>();
        removed.Should().Equal("garage");
        await clients.ApplyAsync(Wanted(("garage", "f1"), ("edge", "e1")), CancellationToken.None);
        factory.Created.Count(client => client.PoolId == "garage").Should().Be(2);
    }

    [Fact]
    public async Task A_pool_that_leaves_runs_the_removal_handlers_with_its_client_before_the_client_is_disposed_and_a_rotated_token_runs_none()
    {
        var seen = new List<(string Pool, bool DisposedThen)>();
        clients.BeforeRemoval((poolId, _) =>
        {
            seen.Add((poolId, factory.Created.Last(client => client.PoolId == poolId).Disposed));
            return Task.CompletedTask;
        });
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        factory.Created[0].Status = new PoolClientStatus(new PoolClientState.Connected(), clock.GetUtcNow());

        await clients.ApplyAsync(Wanted(("garage", "f2")), CancellationToken.None);
        seen.Should().BeEmpty();
        await clients.ApplyAsync(Wanted(), CancellationToken.None);

        seen.Should().Equal(("garage", false));
    }

    [Fact]
    public async Task A_rotated_token_builds_a_new_client_with_the_new_fingerprint_and_disposes_the_old_one()
    {
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        factory.Created[0].Status = new PoolClientStatus(new PoolClientState.Connected(), clock.GetUtcNow());

        await clients.ApplyAsync(Wanted(("garage", "f2")), CancellationToken.None);

        factory.Created.Select(client => client.Fingerprint).Should().Equal("f1", "f2");
        factory.Created[0].Disposed.Should().BeTrue();
        factory.Created[1].Disposed.Should().BeFalse();
        clients.For("garage").Should().BeOfType<PoolClientResult.NotConnected>();
    }

    [Fact]
    public async Task A_connected_client_answers_connected_with_its_cluster_client()
    {
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        factory.Created[0].Status = new PoolClientStatus(new PoolClientState.Connected(), clock.GetUtcNow());

        clients.For("garage").Should().Be(new PoolClientResult.Connected(factory.Created[0].Client));
    }

    [Fact]
    public async Task A_client_that_cannot_connect_answers_not_connected_with_the_reason_and_the_other_pools_are_not_touched()
    {
        await clients.ApplyAsync(Wanted(("garage", "f1"), ("edge", "e1")), CancellationToken.None);
        factory.Created.Single(client => client.PoolId == "edge").Status = new PoolClientStatus(new PoolClientState.Unreachable(["10.0.0.7:30000"]), clock.GetUtcNow());
        factory.Created.Single(client => client.PoolId == "garage").Status = new PoolClientStatus(new PoolClientState.Connected(), clock.GetUtcNow());

        clients.For("edge").Should().Be(new PoolClientResult.NotConnected("the gateway 10.0.0.7:30000 cannot be reached"));
        clients.For("garage").Should().BeOfType<PoolClientResult.Connected>();
    }

    [Fact]
    public async Task A_pool_with_a_silo_of_another_build_is_not_refused_for_the_build_before_or_after_ten_minutes()
    {
        var membership = Substitute.For<IPoolMembership>();
        membership.ReadAllAsync("garage", Arg.Any<CancellationToken>()).Returns(new MembershipTableData(
            [Tuple.Create(new MembershipEntry
            {
                SiloAddress = SiloAddress.New(new IPEndPoint(IPAddress.Parse("10.0.0.7"), 11111), 1),
                ProxyPort = 30000,
                SiloName = PoolSiloName.Of("1.5.0+old"),
                Status = SiloStatus.Active,
            }, "etag")],
            new TableVersion(1, "v")));
        var view = new PoolClientView("garage", clock, NullLogger.Instance);
        var provider = new PoolGatewayListProvider("garage", membership, "1.6.0+new", view, Substitute.For<IPoolMembershipWatch>(), TimeSpan.FromSeconds(10));
        var viewed = new PoolClients(new ViewBackedPoolClientFactory(view, clock), PoolClientSettings.Default, clock, NullLogger<PoolClients>.Instance);
        await viewed.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        var link = new PoolClientLink(view);
        await provider.GetGateways();
        link.Gateways(true);
        link.Started();

        viewed.For("garage").Should().BeOfType<PoolClientResult.Connected>();
        clock.Advance(TimeSpan.FromMinutes(11));
        await provider.GetGateways();

        viewed.For("garage").Should().BeOfType<PoolClientResult.Connected>();
        viewed.Connected().Should().ContainSingle().Which.PoolId.Should().Be("garage");
        viewed.Current().Should().ContainSingle().Which.Kind.Should().Be(PoolClientFaultKind.BuildMismatch);
    }

    [Fact]
    public async Task A_connected_pool_beside_another_build_for_more_than_ten_minutes_is_a_build_fault_since_the_first_sighting()
    {
        var difference = new PoolBuildDifference("1.6.0+new", "1.5.0+old");
        var firstSeen = clock.GetUtcNow();
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        factory.Created[0].Status = new PoolClientStatus(
            new PoolClientState.Connected { Builds = new PoolBuildSpread.LastingMismatch(firstSeen, difference) },
            clock.GetUtcNow() + TimeSpan.FromMinutes(11));

        clients.For("garage").Should().BeOfType<PoolClientResult.Connected>();
        clients.Current().Should().ContainSingle().Which.Should().BeEquivalentTo(
            new PoolClientFaultStatus("garage", PoolClientFaultKind.BuildMismatch, firstSeen, [], null, "1.6.0+new", "1.5.0+old"));
    }

    [Fact]
    public async Task A_connected_pool_beside_another_build_for_less_than_ten_minutes_has_no_fault()
    {
        var difference = new PoolBuildDifference("1.6.0+new", "1.5.0+old");
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        factory.Created[0].Status = new PoolClientStatus(
            new PoolClientState.Connected { Builds = new PoolBuildSpread.MixedSince(clock.GetUtcNow(), difference) },
            clock.GetUtcNow());

        clients.Current().Should().BeEmpty();
    }

    [Fact]
    public async Task A_client_that_could_not_be_created_is_not_connected_keeps_its_first_failure_time_and_is_tried_again()
    {
        factory.Refusal = _ => new InvalidOperationException("the authority is expired");
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        var failedAt = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromMinutes(3));

        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);

        clients.For("garage").Should().BeOfType<PoolClientResult.NotConnected>().Which.Reason.Should().Contain("the authority is expired");
        clients.Current().Should().ContainSingle().Which.Should().BeEquivalentTo(new PoolClientFaultStatus("garage", PoolClientFaultKind.ClientNotCreated, failedAt, [], "the authority is expired"));

        factory.Refusal = _ => null;
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        factory.Created.Should().ContainSingle().Which.PoolId.Should().Be("garage");
        clients.Current().Should().BeEmpty();
    }

    [Fact]
    public async Task The_faults_name_the_gateways_this_replica_cannot_reach_and_leave_out_healthy_and_connecting_pools()
    {
        await clients.ApplyAsync(Wanted(("garage", "f1"), ("edge", "e1"), ("attic", "a1")), CancellationToken.None);
        var since = clock.GetUtcNow();
        factory.Created.Single(client => client.PoolId == "garage").Status = new PoolClientStatus(new PoolClientState.Unreachable(["10.0.0.7:30000"]), since);
        factory.Created.Single(client => client.PoolId == "edge").Status = new PoolClientStatus(new PoolClientState.Connected(), since);

        clients.Current().Should().ContainSingle().Which.Should().BeEquivalentTo(new PoolClientFaultStatus("garage", PoolClientFaultKind.GatewayUnreachable, since, ["10.0.0.7:30000"]));
    }

    [Fact]
    public async Task Disposing_the_clients_disposes_every_client()
    {
        await clients.ApplyAsync(Wanted(("garage", "f1"), ("edge", "e1")), CancellationToken.None);

        await clients.DisposeAsync();

        factory.Created.Should().OnlyContain(client => client.Disposed);
    }

    [Fact]
    public async Task Clients_closed_by_the_container_open_no_pool_again_and_a_later_stop_of_the_host_closes_them_without_failing()
    {
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);

        await clients.DisposeAsync();
        await clients.ApplyAsync(Wanted(("garage", "f1"), ("edge", "e1")), CancellationToken.None);
        await clients.CloseAsync();

        factory.Created.Should().ContainSingle().Which.Disposed.Should().BeTrue();
        clients.For("edge").Should().BeOfType<PoolClientResult.Unknown>();
    }

    [Fact]
    public async Task A_client_whose_start_ended_for_good_is_kept_with_its_fault_and_its_since_until_a_rotation()
    {
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        var endedAt = clock.GetUtcNow();
        factory.Created[0].Status = new PoolClientStatus(new PoolClientState.NotCreated("boom"), endedAt);

        clock.Advance(PoolClientFaultText.AlertAfter + TimeSpan.FromSeconds(1));
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);

        factory.Created.Should().ContainSingle();
        clients.Current().Should().ContainSingle().Which.SinceUtc.Should().Be(endedAt);
        (clock.GetUtcNow() - endedAt).Should().BeGreaterThanOrEqualTo(PoolClientFaultText.AlertAfter);

        await clients.ApplyAsync(Wanted(("garage", "f2")), CancellationToken.None);
        factory.Created.Should().HaveCount(2);
        factory.Created[0].Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_certificate_that_ends_with_the_authority_is_not_renewed_and_one_warning_names_the_remedy_once()
    {
        var log = new RecordingLogger<PoolClients>();
        var own = new PoolClients(factory, PoolClientSettings.Default, clock, log);
        await own.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        factory.Created[0].CertificateNotAfter = clock.GetUtcNow().AddDays(10);
        factory.Created[0].AuthorityNotAfter = clock.GetUtcNow().AddDays(10);

        await own.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        await own.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);

        factory.Created.Should().ContainSingle();
        log.Inner.Entries.Should().ContainSingle().Which.Message.Should().Contain("The pool certificate authority ends at").And.Contain("poolCluster/ca");
    }

    [Fact]
    public async Task A_client_whose_certificate_nears_its_end_is_renewed_and_a_failed_renewal_keeps_the_working_client()
    {
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        factory.Created[0].Status = new PoolClientStatus(new PoolClientState.Connected(), clock.GetUtcNow());
        clock.Advance(TimeSpan.FromDays(340));

        factory.Refusal = _ => new InvalidOperationException("authority unavailable");
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        factory.Created.Should().ContainSingle().Which.Disposed.Should().BeFalse();
        clients.For("garage").Should().BeOfType<PoolClientResult.Connected>();

        factory.Refusal = _ => null;
        await clients.ApplyAsync(Wanted(("garage", "f1")), CancellationToken.None);
        factory.Created.Should().HaveCount(2);
        factory.Created[0].Disposed.Should().BeTrue();
    }
}
