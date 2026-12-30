using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Serialization;
using Reeve.PluginHost.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class PoolCallSerializationTests
{
    private static readonly byte[] Payload = [1, 2, 250];

    private static readonly ServiceProvider Services = new ServiceCollection()
        .AddSerializer(builder => builder.AddAssembly(typeof(PoolCall).Assembly).AddAssembly(typeof(PoolCallWithoutCaller).Assembly))
        .BuildServiceProvider();

    private static readonly Serializer<PoolCall> Current = Services.GetRequiredService<Serializer<PoolCall>>();

    private static readonly Serializer<PoolCallWithoutCaller> Older = Services.GetRequiredService<Serializer<PoolCallWithoutCaller>>();

    [Fact]
    public void A_pool_process_that_knows_neither_the_caller_nor_the_incarnation_reads_the_rest_of_the_call()
    {
        var binding = Guid.NewGuid();

        var read = Older.Deserialize(Current.SerializeToArray(new PoolCall("plugin.test", Payload, binding, TimeSpan.FromSeconds(30), "backend-a", 7)))!;

        read.Target.Should().Be("plugin.test");
        read.Payload.ToArray().Should().Equal(Payload);
        read.Binding.Should().Be(binding);
        read.Deadline.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void A_call_of_a_backend_that_names_no_caller_is_read_as_a_call_without_a_name()
    {
        var binding = Guid.NewGuid();

        var read = Current.Deserialize(Older.SerializeToArray(new PoolCallWithoutCaller("plugin.test", Payload, binding, TimeSpan.FromSeconds(30))))!;

        read.Target.Should().Be("plugin.test");
        read.Payload.ToArray().Should().Equal(Payload);
        read.Binding.Should().Be(binding);
        read.Deadline.Should().Be(TimeSpan.FromSeconds(30));
        read.Caller.Should().BeNull();
        read.Incarnation.Should().BeNull();
    }
}

[GenerateSerializer, Immutable, Alias("reeve.test.PoolCallWithoutCaller")]
public sealed record PoolCallWithoutCaller(
    [property: Id(0)] string Target,
    [property: Id(1)] ReadOnlyMemory<byte> Payload,
    [property: Id(2)] Guid? Binding,
    [property: Id(3)] TimeSpan? Deadline);
