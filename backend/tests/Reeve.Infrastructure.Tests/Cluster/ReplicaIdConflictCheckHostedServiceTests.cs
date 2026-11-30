using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class ReplicaIdConflictCheckHostedServiceTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly IReplicaIdConflictReporter reporter = Substitute.For<IReplicaIdConflictReporter>();
    private readonly Channel<int> checks = Channel.CreateUnbounded<int>();
    private readonly FakeTimeProvider time = new();
    private int count;

    public ReplicaIdConflictCheckHostedServiceTests() =>
        reporter.CheckAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            checks.Writer.TryWrite(Interlocked.Increment(ref count));
            return Task.CompletedTask;
        });

    private ReplicaIdConflictCheckHostedService Service(bool? clustered) => new(reporter,
        Options.Create(new CoordinationOptions { Clustered = clustered, HeartbeatInterval = Interval }), time);

    [Fact]
    public async Task A_clustered_host_checks_at_once_and_again_every_interval()
    {
        var service = Service(clustered: true);
        await service.StartAsync(CancellationToken.None);

        (await checks.Reader.ReadAsync().AsTask().WaitAsync(Patience)).Should().Be(1);
        time.Advance(Interval);
        (await checks.Reader.ReadAsync().AsTask().WaitAsync(Patience)).Should().Be(2);
        time.Advance(Interval);
        (await checks.Reader.ReadAsync().AsTask().WaitAsync(Patience)).Should().Be(3);

        await service.StopAsync(CancellationToken.None);
        await reporter.Received(1).StopAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task An_unclustered_host_neither_checks_nor_withdraws_a_claim(bool? clustered)
    {
        var service = Service(clustered);
        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(Patience);
        time.Advance(Interval * 3);

        await service.StopAsync(CancellationToken.None);

        reporter.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Stopping_ends_the_checks()
    {
        var service = Service(clustered: true);
        await service.StartAsync(CancellationToken.None);
        await checks.Reader.ReadAsync().AsTask().WaitAsync(Patience);

        await service.StopAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(Patience);
        time.Advance(Interval * 3);

        count.Should().Be(1);
    }
}
