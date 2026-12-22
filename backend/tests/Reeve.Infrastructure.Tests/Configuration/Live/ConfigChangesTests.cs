using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Tests.Cluster;

namespace Reeve.Infrastructure.Tests.Configuration.Live;

public sealed class ConfigChangesTests
{
    private readonly ObservedTime time = new();
    private readonly FakeClusterBus bus = new();
    private readonly ScriptedLoads devices = new();
    private readonly ScriptedLoads helpers = new();
    private readonly ConfigSnapshot<int[], Numbers> snapshot;
    private readonly ConfigChanges changes;

    public ConfigChangesTests()
    {
        snapshot = devices.Snapshot(ConfigGroup.Devices, time);
        changes = new ConfigChanges([snapshot, helpers.Snapshot(ConfigGroup.Helpers, time)], bus, time, NullLogger<ConfigChanges>.Instance);
    }

    [Fact]
    public async Task The_writer_sees_its_change_before_the_others_are_told()
    {
        var publish = changes.PublishAsync(ConfigGroup.Devices, CancellationToken.None);
        var load = await devices.NextAsync();
        bus.Published.Should().BeEmpty();
        load.SetResult([1]);
        await publish.Guarded();

        snapshot.Current.Values.Should().Equal(1);
        ShouldHaveToldTheOthers();
        helpers.Started.Should().Be(0);
    }

    [Fact]
    public async Task A_reload_that_hangs_holds_the_writer_for_five_seconds_and_fails_nothing()
    {
        var publish = changes.PublishAsync(ConfigGroup.Devices, CancellationToken.None);
        await time.TimerStartedAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromSeconds(5));
        await publish.Guarded();

        ShouldHaveToldTheOthers();
    }

    [Fact]
    public async Task A_reload_that_fails_is_not_a_failure_of_the_writer()
    {
        var publish = changes.PublishAsync(ConfigGroup.Devices, CancellationToken.None);
        (await devices.NextAsync()).SetException(new InvalidOperationException("no database"));
        await publish.Guarded();

        ShouldHaveToldTheOthers();
    }

    [Fact]
    public async Task A_writer_that_hangs_up_after_its_commit_still_tells_the_others()
    {
        await changes.PublishAsync(ConfigGroup.Devices, new CancellationToken(canceled: true)).Guarded();

        ShouldHaveToldTheOthers();
    }

    private void ShouldHaveToldTheOthers() =>
        bus.Published.Should().Equal((ClusterChannels.ConfigurationChanged, (object?)"Devices"));
}
