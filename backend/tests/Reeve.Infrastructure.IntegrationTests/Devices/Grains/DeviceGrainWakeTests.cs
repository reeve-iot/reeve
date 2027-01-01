using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Xunit;
using StatementCounter = Reeve.Infrastructure.IntegrationTests.CommandCounter;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class DeviceGrainWakeTests : IAsyncLifetime
{
    private const int Devices = 200;

    private readonly StatementCounter statements = new();
    private readonly FirstStatementHeld held = new();

    private ReeveDbContext database = null!;
    private ServiceProvider services = null!;

    public async ValueTask InitializeAsync()
    {
        database = await TestDbContextFactory.CreateAsync();
        var registered = new ServiceCollection();
        DeviceRows.AddDeviceServices(
            registered, DeviceRows.Pooled(database.Database.GetConnectionString()!), statements, held);
        services = registered.BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        held.Release();
        await services.DisposeAsync();
        await database.DisposeAsync();
    }

    [Fact]
    public async Task Two_hundred_devices_that_wake_while_the_first_loads_are_loaded_in_two_rounds_of_three_statements()
    {
        var devices = Enumerable.Range(0, Devices).Select(index => (Id: Guid.NewGuid(), Temperature: (double)index)).ToArray();
        foreach (var (id, temperature) in devices)
        {
            await DeviceRows.AddDeviceAsync(
                database.Database.GetConnectionString()!, id,
                new StoredState(DeviceRows.Typed(temperature, DeviceRows.Start)));
        }

        var loader = services.GetRequiredService<DeviceWakeLoader>();

        var waking = devices.Select(device => loader.LoadAsync(device.Id, TestContext.Current.CancellationToken)).ToArray();
        held.Release();
        var wakes = await Task.WhenAll(waking);

        wakes.Select(wake => DeviceRows.TemperatureOf(wake.Sources.Single().TypedStateJson!))
            .Should().Equal(devices.Select(device => device.Temperature));
        statements.Commands.Should().HaveCount(6);
        statements.Commands.Count(text => text.Contains("device_sources", StringComparison.Ordinal)).Should().Be(2);
        statements.Commands.Count(text => text.Contains("device_command_logs", StringComparison.Ordinal)).Should().Be(2);
    }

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
