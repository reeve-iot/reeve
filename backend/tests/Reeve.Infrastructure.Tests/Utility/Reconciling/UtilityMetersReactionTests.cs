using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Utility.Hours;
using Reeve.Infrastructure.Utility.Reconciling;
using Xunit;

namespace Reeve.Infrastructure.Tests.Utility.Reconciling;

public sealed class UtilityMetersReactionTests : IAsyncLifetime
{
    private static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);

    private readonly Channel<string> asked = Channel.CreateUnbounded<string>();
    private readonly List<UtilityMeterRow> meters = [];
    private ConfigSnapshot<List<UtilityMeterRow>, UtilityMeterState> view = null!;
    private ServiceProvider services = null!;
    private IHostedService[] hosted = [];

    public async ValueTask InitializeAsync()
    {
        var maintenance = Substitute.For<IMaintenanceGrain>();
        maintenance.StartNowAsync(Arg.Any<string>()).Returns(call =>
        {
            asked.Writer.TryWrite(call.Arg<string>());
            return Task.CompletedTask;
        });
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.GetGrain<IMaintenanceGrain>(0).Returns(maintenance);
        view = new ConfigSnapshot<List<UtilityMeterRow>, UtilityMeterState>(
            ConfigGroup.UtilityMeters,
            (_, _) => Task.FromResult(meters.ToList()),
            (rows, _) => UtilityMeterState.Of(rows),
            TimeProvider.System,
            NullLogger<ConfigSnapshot<List<UtilityMeterRow>, UtilityMeterState>>.Instance);
        await view.ReloadAsync(CancellationToken.None);

        services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddSingleton(cluster)
            .AddUtilityMetersConfigGroup()
            .AddSingleton<IConfigView<UtilityMeterState>>(view)
            .BuildServiceProvider();
        hosted = [.. services.GetServices<IHostedService>()];
        foreach (var service in hosted)
        {
            await service.StartAsync(CancellationToken.None);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var service in hosted)
        {
            await service.StopAsync(CancellationToken.None);
        }

        await services.DisposeAsync();
    }

    [Fact]
    public async Task A_new_meter_and_a_changed_source_ask_for_the_meter_hours()
    {
        (await NextAskAsync()).Should().Be(MeterHoursStep.Name);
        var meter = new UtilityMeterRow(Guid.NewGuid(), Guid.NewGuid(), "energy", "kWh", MeasurementKind.CumulativeCounter);

        meters.Add(meter);
        await view.ReloadAsync(CancellationToken.None);

        (await NextAskAsync()).Should().Be(MeterHoursStep.Name);

        meters[0] = meter with { DeviceId = Guid.NewGuid() };
        await view.ReloadAsync(CancellationToken.None);

        (await NextAskAsync()).Should().Be(MeterHoursStep.Name);
    }

    private async Task<string> NextAskAsync()
    {
        using var limit = new CancellationTokenSource(Hang);
        return await asked.Reader.ReadAsync(limit.Token);
    }
}
