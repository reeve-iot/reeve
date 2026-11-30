using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Workloads.Gateway;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class SessionLossReaderTests
{
    private readonly IAdapterSessionPresence presence = Substitute.For<IAdapterSessionPresence>();
    private readonly Dictionary<Guid, AdapterSessionReading> readings = [];

    public SessionLossReaderTests() =>
        presence.ReadManyAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<Guid>>().Where(readings.ContainsKey).ToDictionary(id => id, id => readings[id]));

    private SessionLossReader Reader => new(presence, NullLogger<SessionLossReader>.Instance);

    [Fact]
    public async Task Only_an_absent_session_is_lost()
    {
        var absent = Given(AdapterSessionReading.Absent);
        var present = Given(AdapterSessionReading.Present);
        var unknown = Given(AdapterSessionReading.Unknown);
        var noSession = Given(AdapterSessionReading.NotSessionInstance);

        var lost = await Reader.ReadLostAsync([absent, present, unknown, noSession], CancellationToken.None);

        lost.Should().BeEquivalentTo([absent]);
    }

    [Fact]
    public async Task One_batched_read_covers_every_distinct_instance_however_many_devices_it_has()
    {
        var absent = Given(AdapterSessionReading.Absent);
        var present = Given(AdapterSessionReading.Present);

        await Reader.ReadLostAsync(Enumerable.Repeat(absent, 44).Concat(Enumerable.Repeat(present, 3)), CancellationToken.None);

        await presence.Received(1).ReadManyAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 2 && ids.Contains(absent) && ids.Contains(present)), Arg.Any<CancellationToken>());
        await presence.DidNotReceiveWithAnyArgs().ReadAsync(default, default);
    }

    [Fact]
    public async Task A_failed_read_loses_no_device_label()
    {
        presence.ReadManyAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("database down"));

        var lost = await Reader.ReadLostAsync([Given(AdapterSessionReading.Absent)], CancellationToken.None);

        lost.Should().BeEmpty();
    }

    [Fact]
    public async Task No_instance_reads_nothing()
    {
        (await Reader.ReadLostAsync([], CancellationToken.None)).Should().BeEmpty();

        await presence.DidNotReceiveWithAnyArgs().ReadManyAsync(default!, default);
    }

    [Fact]
    public async Task A_cancelled_request_is_not_swallowed()
    {
        using var cancellation = new CancellationTokenSource();
        presence.ReadManyAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns<Task<IReadOnlyDictionary<Guid, AdapterSessionReading>>>(_ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });

        var read = () => Reader.ReadLostAsync([Guid.NewGuid()], cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    private Guid Given(AdapterSessionReading reading)
    {
        var instance = Guid.NewGuid();
        readings[instance] = reading;
        return instance;
    }
}
