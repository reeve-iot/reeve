using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using Reeve.PluginHost.Grains;
using Xunit;

namespace Reeve.PluginHost.Tests.Grains;

public sealed class ObservedInstanceSerializationTests
{
    private static readonly Serializer<ObservedInstance> Serializer = new ServiceCollection()
        .AddSerializer(builder => builder.AddAssembly(typeof(ObservedInstance).Assembly))
        .BuildServiceProvider()
        .GetRequiredService<Serializer<ObservedInstance>>();

    public static TheoryData<StartFailures?> Cases() => new()
    {
        default(StartFailures),
        new StartFailures(3, new DateTimeOffset(2026, 12, 17, 12, 5, 0, TimeSpan.Zero)),
        new StartFailures(1, null),
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void An_observation_keeps_its_start_failures_through_the_serializer(StartFailures? failures)
    {
        var original = new ObservedInstance(Guid.NewGuid(), 4, new InstanceState.Starting(), failures);

        var restored = Serializer.Deserialize(Serializer.SerializeToArray(original));

        restored!.InstanceId.Should().Be(original.InstanceId);
        restored.Failures.Should().Be(failures);
    }
}
