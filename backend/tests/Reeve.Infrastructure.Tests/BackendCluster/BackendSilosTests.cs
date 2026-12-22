using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendSilosTests
{
    private readonly FakeTimeProvider time = new();
    private readonly IManagementGrain management = Substitute.For<IManagementGrain>();
    private readonly IBackendCluster cluster = Substitute.For<IBackendCluster>();

    public BackendSilosTests()
    {
        var grains = Substitute.For<IGrainFactory>();
        grains.GetGrain<IManagementGrain>(0, null).Returns(management);
        cluster.Grains.Returns(grains);
    }

    [Fact]
    public async Task The_count_is_the_number_of_active_hosts()
    {
        management.GetHosts(true, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new Dictionary<SiloAddress, SiloStatus>
        {
            [SiloAddress.New(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 1), 1)] = SiloStatus.Active,
            [SiloAddress.New(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 2), 1)] = SiloStatus.Active,
        }));

        (await new BackendSilos(cluster, time).CountActiveAsync(CancellationToken.None)).Should().Be(2);
    }

    [Fact]
    public async Task A_count_that_does_not_answer_within_the_bound_times_out()
    {
        management.GetHosts(true, Arg.Any<CancellationToken>()).Returns(new TaskCompletionSource<Dictionary<SiloAddress, SiloStatus>>().Task);
        var count = () => new BackendSilos(cluster, time).CountActiveAsync(CancellationToken.None);
        var pending = count();

        time.Advance(ClusterStatusReads.Bound + TimeSpan.FromSeconds(1));

        await pending.Invoking(task => task).Should().ThrowAsync<TimeoutException>();
    }
}
