using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveDescriptorInsertTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    [Fact]
    public async Task A_first_descriptor_whose_row_the_writer_inserted_in_between_is_added_to_that_state()
    {
        var deviceId = Guid.NewGuid();
        var sourceId = (await DeviceRows.AddDeviceAsync(world.ConnectionString, deviceId, [null]))[0];
        var typed = DeviceRows.Typed(21, DeviceRows.Start);
        var writerFirst = new BeforeDescriptorInsert(async () =>
        {
            world.Writer.Offer(
                new DeviceStateRow(sourceId, deviceId, null, typed, DeviceRows.Start, null, 2), changed: true);
            await world.Writer.FlushAsync(CancellationToken.None);
        });
        await using var database = world.Database(writerFirst);
        var signal = Substitute.For<IDeviceModelJobSignal>();

        await GateTestKit.Gate(database, new EfDeviceModelJobStore(database, signal, TimeProvider.System), signal)
            .ApplyAsync(sourceId, ModelChangeOrigin.Discovery, TestLamps.Descriptor(), CancellationToken.None);

        writerFirst.Ran.Should().BeTrue();
        var row = (await world.RowAsync(sourceId))!;
        row.Version.Should().Be(2);
        DeviceRows.TemperatureOf(row.TypedJson!).Should().Be(21);
        row.DescriptorJson.Should().Contain("light.brightness");
        await using var check = world.Database();
        var view = await DeviceIngestView.LoadAsync(check, deviceId, CancellationToken.None);
        view!.ActiveSource!.Descriptor!.Capabilities.Select(capability => capability.Key).Should().Contain("light.brightness");
    }

    private sealed class BeforeDescriptorInsert(Func<Task> run) : DbCommandInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Ran && command.CommandText.Contains("INSERT INTO core.device_current_states", StringComparison.Ordinal))
            {
                Ran = true;
                await run();
            }

            return result;
        }
    }
}
