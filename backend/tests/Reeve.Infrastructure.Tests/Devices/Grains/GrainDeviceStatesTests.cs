using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.Grains;

public sealed class GrainDeviceStatesTests : IDisposable
{
    private static readonly SiloAddress Own = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 11111), 1);

    private readonly IDeviceGrain grain = Substitute.For<IDeviceGrain>();
    private readonly CancellationTokenSource stopping = new();
    private readonly DeviceStateWriter writer = new(
        Substitute.For<IServiceScopeFactory>(), new FakeTimeProvider(), NullLogger<DeviceStateWriter>.Instance);
    private readonly GrainDeviceStates states;
    private DeviceReport[] sent = [];

    public GrainDeviceStatesTests()
    {
        var grains = Substitute.For<IGrainFactory>();
        grains.GetGrain<IDeviceGrain>(Arg.Any<Guid>(), Arg.Any<string?>()).Returns(grain);
        grain.ReportAsync(Arg.Do<DeviceReport[]>(reports => sent = reports)).Returns(Task.FromResult<DeviceReportAnswer[]>([]));
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.Returns(grains);
        var replicas = new BackendReplicas(new BackendSiloName("1.0.0+test", "replica-0"), NullLogger<BackendReplicas>.Instance);
        replicas.Identify(Own);
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        states = new GrainDeviceStates(cluster, writer, replicas, lifetime);
    }

    public void Dispose()
    {
        writer.Dispose();
        stopping.Dispose();
    }

    [Fact]
    public async Task Only_a_report_of_the_active_source_names_the_replica_that_took_it()
    {
        await states.ReportAsync(Guid.NewGuid(), [Report(true), Report(false)], CancellationToken.None);

        sent.Select(report => report.TakenBy).Should().Equal(Own, null);
    }

    [Fact]
    public async Task A_stopping_replica_names_itself_on_no_report()
    {
        await stopping.CancelAsync();

        await states.ReportAsync(Guid.NewGuid(), [Report(true)], CancellationToken.None);

        sent.Should().ContainSingle().Which.TakenBy.Should().BeNull();
    }

    private static DeviceReport Report(bool fromActiveSource) =>
        new(Guid.NewGuid(), null, null, DateTimeOffset.UnixEpoch, null, [], FromActiveSource: fromActiveSource);
}
