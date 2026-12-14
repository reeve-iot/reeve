using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Serialization;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.Feeds;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds;

public sealed class PooledFeedStatePublisherTests
{
    [Fact]
    public async Task Nothing_is_published_while_no_pool_reports_a_feed_subscription()
    {
        await using var rig = await PublisherRig.StartAsync();

        await rig.PublishStateAsync("before-any-report");
        await rig.SubscriberReportsAsync(false);
        await rig.PublishStateAsync("report-without-flag");
        rig.Publisher.Pending.Should().Be(0);

        await rig.SubscriberReportsAsync(true);
        await rig.PublishStateAsync("after-report");
        await rig.Bus.WaitForSourceAsync("after-report");

        rig.Bus.Real.Select(message => message.SourceId).Should().Equal("after-report");
    }

    [Fact]
    public async Task A_plain_change_is_published_once_with_every_field_on_the_channel()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);
        var canonical = new Dictionary<string, string?> { ["on"] = "true", ["level"] = null };
        var observed = new DateTimeOffset(2026, 12, 2, 9, 14, 58, TimeSpan.Zero);

        await rig.State.PublishAsync(
            new Reeve.PluginAbstractions.DeviceStateSnapshot(PublisherRig.Device, "0xabc", """{"n":1}""", PublisherRig.Captured, observed) { CanonicalState = canonical },
            CancellationToken.None);
        await rig.Bus.WaitForSourceAsync("0xabc");
        await rig.SettledAsync();

        var message = rig.Bus.Real.Should().ContainSingle().Which;
        message.Should().BeEquivalentTo(new PooledFeedStateMessage(
            PooledFeedKinds.State, PublisherRig.Device, "0xabc", PublisherRig.Captured, """{"n":1}""", observed, canonical, null, null, null, null));
        rig.Bus.Channels.Should().OnlyContain(channel => channel == ClusterChannels.PooledFeedStates);
    }

    [Fact]
    public async Task A_typed_change_is_published_once_with_its_version_stamp()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);
        var stampSource = Guid.NewGuid();

        await rig.PublishTypedAsync("0xlock", stampSource, 7);
        await rig.Bus.WaitForSourceAsync("0xlock");
        await rig.SettledAsync();

        var message = rig.Bus.Real.Should().ContainSingle().Which;
        (message.Kind, message.SourceId, message.DeviceType, message.Online, message.Stamp).Should()
            .Be((PooledFeedKinds.Typed, "0xlock", "Light", true, new PooledFeedStamp(stampSource, 7)));
        message.Properties!["on"].GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_report_that_no_longer_says_a_feed_is_subscribed_stops_the_publishing()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);
        await rig.PublishStateAsync("first");
        await rig.Bus.WaitForSourceAsync("first");

        await rig.SubscriberReportsAsync(false);
        await rig.PublishStateAsync("second");
        rig.Publisher.Pending.Should().Be(0);

        await rig.SubscriberReportsAsync(true);
        await rig.PublishStateAsync("third");
        await rig.Bus.WaitForSourceAsync("third");
        rig.Bus.Real.Select(message => message.SourceId).Should().Equal("first", "third");
    }

    [Fact]
    public async Task A_table_older_than_the_stale_age_publishes_nothing_until_a_refresh_succeeds_again()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);
        await rig.PublishStateAsync("fresh");
        await rig.Bus.WaitForSourceAsync("fresh");
        rig.RosterFails();

        rig.Time.Advance(Reeve.Infrastructure.Cluster.ReplicaStatus.ReplicaRosterReader.ReportStaleAfter);
        await rig.Remote.RefreshAsync(CancellationToken.None);
        await rig.PublishStateAsync("still-known");
        await rig.Bus.WaitForSourceAsync("still-known");

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await rig.Remote.RefreshAsync(CancellationToken.None);
        await rig.PublishStateAsync("stale");
        rig.Publisher.Pending.Should().Be(0);

        await rig.SubscriberReportsAsync(true);
        await rig.PublishStateAsync("again");
        await rig.Bus.WaitForSourceAsync("again");
        rig.Bus.Real.Select(message => message.SourceId).Should().Equal("fresh", "still-known", "again");
    }

    [Fact]
    public async Task A_held_drain_keeps_at_most_the_bound_of_sources_and_drops_the_rest_with_one_warning()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);
        var release = rig.Bus.Hold();
        await rig.PublishStateAsync("taken");
        await rig.Bus.EnteredAsync();

        for (var number = 0; number <= PooledFeedStatePublisher.MaxKeys; number++)
        {
            await rig.PublishStateAsync($"source-{number}");
        }

        rig.Publisher.Pending.Should().Be(PooledFeedStatePublisher.MaxKeys);
        rig.Logs.Warnings.Should().ContainSingle();
        release();
        await rig.Bus.WaitForCountAsync(PooledFeedStatePublisher.MaxKeys + 1);
        rig.Bus.Published.Select(message => message.SourceId).Should()
            .BeEquivalentTo(["taken", .. Enumerable.Range(0, PooledFeedStatePublisher.MaxKeys).Select(number => $"source-{number}")]);
        rig.Bus.Published.Should().OnlyHaveUniqueItems(message => message.SourceId);
    }

    [Fact]
    public async Task A_change_of_a_held_source_replaces_the_held_one_even_at_the_bound()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);
        var release = rig.Bus.Hold();
        await rig.PublishStateAsync("taken");
        await rig.Bus.EnteredAsync();
        for (var number = 0; number < PooledFeedStatePublisher.MaxKeys; number++)
        {
            await rig.PublishStateAsync($"source-{number}", $$"""{"n":1}""");
        }

        await rig.PublishStateAsync("source-0", """{"n":2}""");

        rig.Publisher.Pending.Should().Be(PooledFeedStatePublisher.MaxKeys);
        rig.Logs.Warnings.Should().BeEmpty();
        release();
        await rig.Bus.WaitForCountAsync(PooledFeedStatePublisher.MaxKeys + 1);
        rig.Bus.Published.Single(message => message.SourceId == "source-0").StateJson.Should().Be("""{"n":2}""");
    }

    [Fact]
    public async Task The_same_source_twice_before_the_drain_runs_publishes_the_later_value_only_and_keeps_its_place()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);
        var release = rig.Bus.Hold();
        await rig.PublishStateAsync("taken");
        await rig.Bus.EnteredAsync();
        await rig.PublishStateAsync("a", """{"v":1}""");
        await rig.PublishStateAsync("b", """{"v":1}""");
        await rig.PublishStateAsync("a", """{"v":2}""");

        rig.Publisher.Pending.Should().Be(2);
        release();
        await rig.Bus.WaitForCountAsync(3);

        rig.Bus.Published.Select(message => (message.SourceId, message.StateJson)).Should()
            .Equal(("taken", "{}"), ("a", """{"v":2}"""), ("b", """{"v":1}"""));
    }

    [Fact]
    public async Task A_plain_and_a_typed_change_of_one_source_are_both_held()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);
        var release = rig.Bus.Hold();
        await rig.PublishStateAsync("taken");
        await rig.Bus.EnteredAsync();

        await rig.PublishStateAsync("0xabc");
        await rig.PublishTypedAsync("0xabc", Guid.NewGuid(), 1);

        rig.Publisher.Pending.Should().Be(2);
        release();
        await rig.Bus.WaitForCountAsync(3);
        rig.Bus.Published.Skip(1).Select(message => message.Kind).Should().BeEquivalentTo(PooledFeedKinds.State, PooledFeedKinds.Typed);
    }

    [Fact]
    public async Task Drops_over_the_bound_warn_again_after_a_minute_and_name_the_count_since_the_last_warning()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);
        var release = rig.Bus.Hold();
        await rig.PublishStateAsync("taken");
        await rig.Bus.EnteredAsync();
        for (var number = 0; number < PooledFeedStatePublisher.MaxKeys; number++)
        {
            await rig.PublishStateAsync($"source-{number}");
        }

        await rig.PublishStateAsync("over-1");
        await rig.PublishStateAsync("over-2");
        await rig.PublishStateAsync("over-3");
        rig.Logs.Warnings.Should().ContainSingle();
        rig.Time.Advance(PooledFeedStatePublisher.DropWarningInterval);
        await rig.SubscriberReportsAsync(true);
        await rig.PublishStateAsync("over-4");

        rig.Logs.Warnings.Should().HaveCount(2);
        rig.Logs.Warnings[1].Message.Should().Contain(" 3 changes");
        release();
    }

    [Fact]
    public async Task A_change_over_the_size_cap_is_not_published_and_warns_once_per_source_until_one_fits()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);
        var oversize = new string('x', PooledFeedStatePublisher.MaxPayloadBytes + 1);

        await rig.PublishStateAsync("big", oversize);
        await rig.SettledAsync();
        await rig.PublishStateAsync("big", oversize);
        await rig.SettledAsync();
        rig.Logs.Warnings.Should().ContainSingle();
        rig.Bus.Real.Should().BeEmpty();

        await rig.PublishStateAsync("big", "{}");
        await rig.SettledAsync();
        rig.Bus.Real.Should().ContainSingle().Which.StateJson.Should().Be("{}");
        rig.Logs.Warnings.Should().ContainSingle();

        await rig.PublishStateAsync("big", oversize);
        await rig.SettledAsync();
        rig.Logs.Warnings.Should().HaveCount(2);
        rig.Bus.Real.Should().ContainSingle();
    }

    [Fact]
    public async Task An_oversize_change_of_one_source_does_not_silence_the_warning_for_another()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);
        var oversize = new string('x', PooledFeedStatePublisher.MaxPayloadBytes + 1);

        await rig.PublishStateAsync("one", oversize);
        await rig.SettledAsync();
        await rig.PublishStateAsync("two", oversize);
        await rig.SettledAsync();

        rig.Logs.Warnings.Should().HaveCount(2);
    }

    private static string StateJsonOfWireSize(int wireBytes)
    {
        var empty = PooledFeedStateMessage.OfState(new DeviceStateSnapshot(PublisherRig.Device, "edge", string.Empty, PublisherRig.Captured, null));
        var overhead = JsonSerializer.SerializeToUtf8Bytes(empty, JsonSerializerOptionsDefaults.CanonicalWire).Length;
        return new string('x', wireBytes - overhead);
    }

    [Fact]
    public async Task A_change_of_exactly_the_size_cap_is_published()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);

        await rig.PublishStateAsync("edge", StateJsonOfWireSize(PooledFeedStatePublisher.MaxPayloadBytes));
        await rig.Bus.WaitForSourceAsync("edge");

        rig.Logs.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_change_one_byte_over_the_size_cap_is_dropped_with_a_warning()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);

        await rig.PublishStateAsync("edge", StateJsonOfWireSize(PooledFeedStatePublisher.MaxPayloadBytes + 1));
        await rig.SettledAsync();

        rig.Bus.Real.Should().BeEmpty();
        rig.Logs.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task Stopping_the_publisher_unsubscribes_it_from_both_feeds()
    {
        await using var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);

        await rig.Publisher.StopAsync(CancellationToken.None);
        await rig.PublishStateAsync("after-stop");
        await rig.PublishTypedAsync("after-stop-typed", Guid.NewGuid(), 1);

        rig.Publisher.Pending.Should().Be(0);
    }

    [Fact]
    public async Task A_host_stopping_the_publisher_again_after_it_was_disposed_stops_without_an_error()
    {
        var rig = await PublisherRig.StartAsync();
        await rig.SubscriberReportsAsync(true);
        await rig.Publisher.StopAsync(CancellationToken.None);
        await rig.Publisher.DisposeAsync();

        var stopAgain = () => rig.Publisher.StopAsync(CancellationToken.None);

        await stopAgain.Should().NotThrowAsync();
        await rig.PublishStateAsync("after-dispose");
        rig.Publisher.Pending.Should().Be(0);
    }
}
