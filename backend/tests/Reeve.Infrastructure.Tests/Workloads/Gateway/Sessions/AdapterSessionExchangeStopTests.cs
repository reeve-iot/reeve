using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Sessions;

public sealed class AdapterSessionExchangeStopTests
{
    [Fact]
    public async Task A_second_stop_during_the_first_one_lets_both_finish()
    {
        var time = new FakeTimeProvider();
        var view = new FakeBackendReplicas("a", time.GetUtcNow());
        var requests = Substitute.For<IReplicaRequests>();
        var subscription = Substitute.For<IDisposable>();
        var bus = Substitute.For<IClusterBus>();
        bus.Subscribe(Arg.Any<string>(), Arg.Any<Func<AdapterSessionList, CancellationToken, Task>>()).Returns(subscription);
        var registry = new WorkloadSessionRegistry(
            view, requests, bus, new InProcessWorkloadCommandAwaiter(), Options.Create(new WorkloadGatewayOptions()), time,
            NullLogger<WorkloadSessionRegistry>.Instance);
        var exchange = new AdapterSessionExchange(
            registry, view, requests, bus, Substitute.For<IWorkloadReconcileNudge>(), time, NullLogger<AdapterSessionExchange>.Instance);
        await exchange.StartAsync(CancellationToken.None);
        Task? second = null;
        subscription.When(item => item.Dispose()).Do(_ =>
        {
            if (second is null)
            {
                second = Task.CompletedTask;
                second = exchange.StopAsync(CancellationToken.None);
            }
        });

        var first = () => exchange.StopAsync(CancellationToken.None);

        await first.Should().NotThrowAsync();
        second.Should().NotBeNull();
        await second!;
    }
}
