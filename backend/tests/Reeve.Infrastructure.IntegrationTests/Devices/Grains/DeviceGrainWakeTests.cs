using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Tests.Shared;
using Xunit;
using StatementCounter = Reeve.Infrastructure.IntegrationTests.CommandCounter;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class DeviceGrainWakeTests : IAsyncLifetime
{
    private const int Devices = 200;

    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly StatementCounter statements = new();
    private readonly FirstStatementHeld held = new();

    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync()
    {
        cluster = await BackendTestCluster.StartAsync(0, new SiloSetup
        {
            Services = services => DeviceRows.AddDeviceServices(
                services, DeviceRows.Pooled(cluster.ConnectionString), statements, held),
        });
        await cluster.AddSiloAsync();
    }

    public async ValueTask DisposeAsync()
    {
        held.Release();
        await cluster.DisposeAsync();
    }

    [Fact]
    public async Task Two_hundred_devices_that_wake_while_the_first_loads_are_loaded_in_two_rounds_of_three_statements()
    {
        var devices = Enumerable.Range(0, Devices).Select(index => (Id: Guid.NewGuid(), Temperature: (double)index)).ToArray();
        foreach (var (id, temperature) in devices)
        {
            await DeviceRows.AddDeviceAsync(
                cluster.ConnectionString, id, new StoredState(DeviceRows.Typed(temperature, DeviceRows.Start)));
        }

        var loader = cluster.Silos[0].Main.GetRequiredService<DeviceWakeLoader>();

        var waking = devices.Select(device => Grain(device.Id).ReadAsync([])).ToArray();
        foreach (var call in waking)
        {
            _ = call.ContinueWith(failed => failed.Exception, TaskScheduler.Default);
        }

        await Spin.UntilAsync(
            () => Task.FromResult(loader.WaitingDevices == Devices - 1), Generous, "the other devices did not wait");
        held.Release();
        var temperatures = new List<double>(Devices);
        foreach (var device in devices)
        {
            DeviceReading? reading = null;
            await Spin.UntilAsync(
                async () =>
                {
                    try
                    {
                        reading = await Grain(device.Id).ReadAsync([]);
                        return true;
                    }
                    catch (TimeoutException)
                    {
                        return false;
                    }
                },
                Generous,
                "a device did not answer");
            temperatures.Add(DeviceRows.TemperatureOf(reading!.Sources.Single().TypedStateJson!));
        }

        temperatures.Should().Equal(devices.Select(device => device.Temperature));
        statements.Commands.Should().HaveCount(6);
        statements.Commands.Count(text => text.Contains("device_sources", StringComparison.Ordinal)).Should().Be(2);
        statements.Commands.Count(text => text.Contains("device_command_logs", StringComparison.Ordinal)).Should().Be(2);
    }

    private IDeviceGrain Grain(Guid deviceId) => cluster.Silos[0].Grains.GetGrain<IDeviceGrain>(deviceId);

    private sealed class FirstStatementHeld : DbCommandInterceptor
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int statements;

        public void Release() => released.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref statements) == 1)
            {
                await released.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }
}
