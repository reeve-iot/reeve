using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Serialization;
using Reeve.Infrastructure.Devices.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.Grains;

public sealed class DeviceGrainStateSerializationTests
{
    private static readonly ServiceProvider Services = new ServiceCollection()
        .AddSerializer(builder => builder
            .AddAssembly(typeof(DeviceGrainState).Assembly)
            .AddAssembly(typeof(DeviceGrainStateWithoutHistory).Assembly))
        .BuildServiceProvider();

    [Fact]
    public void A_grain_state_of_a_build_that_carries_no_history_is_read_as_without_it()
    {
        var finished = new FinishedDeviceCommand(
            Guid.NewGuid(), null, null, "set", null, default, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var older = new DeviceGrainStateWithoutHistory([], [], [], [new CarriedFinishedCommand(finished, TimeSpan.FromSeconds(3))]);

        var read = Services.GetRequiredService<Serializer<DeviceGrainState>>().Deserialize(
            Services.GetRequiredService<Serializer<DeviceGrainStateWithoutHistory>>().SerializeToArray(older))!;

        read.HistoryLoaded.Should().BeFalse();
        read.Finished.Should().Equal(older.Finished);
    }
}

[GenerateSerializer, Immutable, Alias("reeve.test.DeviceGrainStateWithoutHistory")]
internal sealed record DeviceGrainStateWithoutHistory(
    [property: Id(0)] CarriedSource[] Sources,
    [property: Id(1)] WaitingRun[] Waiting,
    [property: Id(2)] CarriedCommand[] Commands,
    [property: Id(3)] CarriedFinishedCommand[] Finished);
