using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PendingDeviceReportsTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly Guid instanceId = Guid.NewGuid();
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
    private readonly RecordingLoggerFactory logs = new();
    private readonly ScriptedPoolCaller host = new();
    private readonly PendingDeviceReports reports;
    private volatile string? failure = PoolCallCodes.SessionEnded;

    public PendingDeviceReportsTests()
    {
        reports = new PendingDeviceReports(new HostCalls(TestIdentity.Of(instanceId), host), clock, logs.CreateLogger("reports"));
        host.Script(BaselineTargets.DeviceEvent, _ => failure is { } code ? throw new PoolCallException(code, "scripted") : new PoolEmpty());
    }

    [Theory]
    [InlineData(PoolCallCodes.SessionEnded)]
    [InlineData(PoolCallCodes.DeadlineExceeded)]
    [InlineData(InstanceFaults.SpecUnavailable)]
    public async Task Only_the_newest_state_of_a_device_is_sent_once_a_backend_answers_again(string unanswered)
    {
        failure = unanswered;
        await RawStateAsync("a", "1");
        await RawStateAsync("a", "2");
        await RawStateAsync("b", "3");
        await RawStateAsync("a", "4");

        var sent = await RecoverAsync(reports: 2);

        sent.Select(report => (report.DeviceSourceId, report.StateJson)).Should().Equal(("b", "3"), ("a", "4"));
    }

    [Fact]
    public async Task A_kept_raw_state_carries_the_time_of_its_report_and_a_direct_one_carries_none()
    {
        var reportedAt = clock.GetUtcNow();
        await RawStateAsync("a", "1");
        clock.Advance(TimeSpan.FromMilliseconds(500));

        var sent = await RecoverAsync(reports: 1);
        await RawStateAsync("a", "2");

        sent.Single().ObservedAtUtc.Should().Be(reportedAt);
        Sent()[^1].Should().Match<DeviceEventRequest>(report => report.StateJson == "2" && report.ObservedAtUtc == null);
    }

    [Fact]
    public async Task A_momentary_event_is_not_kept_and_the_plugin_gets_the_error()
    {
        await RawStateAsync("a", "1");

        await Assert.ThrowsAsync<HostCallFailedException>(() => ReportAsync("a", DeviceEventRequest.Occurred));

        (await RecoverAsync(reports: 1)).Should().ContainSingle().Which.Kind.Should().Be(DeviceEventRequest.RawState);
    }

    [Theory]
    [InlineData(DeviceEventRequest.RawState, true)]
    [InlineData(DeviceEventRequest.Removed, true)]
    [InlineData(DeviceEventRequest.Occurred, false)]
    public async Task Only_a_report_that_may_arrive_twice_is_sent_again_to_another_replica(string kind, bool mayRepeat)
    {
        failure = null;

        await ReportAsync("a", kind);

        host.Calls.Single().Options.Route.Should().Be(new PoolRoute.Instance(instanceId, mayRepeat));
    }

    [Fact]
    public async Task A_refused_report_is_given_to_the_plugin_and_not_repeated()
    {
        failure = HostFaultCodes.HostFailed;

        await Assert.ThrowsAsync<HostCallFailedException>(() => RawStateAsync("a", "1"));
        failure = null;
        clock.Advance(TimeSpan.FromMinutes(1));
        await RawStateAsync("b", "2");

        Sent().Select(report => report.StateJson).Should().Equal("1", "2");
    }

    [Fact]
    public async Task A_kept_report_that_is_refused_later_does_not_hold_up_the_ones_behind_it()
    {
        await RawStateAsync("a", "1");
        await RawStateAsync("b", "2");
        host.Script(BaselineTargets.DeviceEvent, call => call.RequestAs<DeviceEventRequest>().DeviceSourceId == "a" ? throw new PoolCallException(HostFaultCodes.HostFailed, "broken") : new PoolEmpty());

        var sent = await RecoverAsync(reports: 2);
        await RawStateAsync("c", "3");

        sent.Select(report => report.StateJson).Should().Equal("1", "2");
        Sent().Count(report => report.StateJson == "1").Should().Be(2);
    }

    [Fact]
    public async Task The_discovery_of_a_device_is_sent_before_its_other_reports()
    {
        await RawStateAsync("a", "1");
        await ReportAsync("b", DeviceEventRequest.Availability);
        await ReportAsync("a", DeviceEventRequest.Discovered);

        var sent = await RecoverAsync(reports: 3);

        sent.Select(report => (report.DeviceSourceId, report.Kind)).Should().Equal(
            ("a", DeviceEventRequest.Discovered),
            ("a", DeviceEventRequest.RawState),
            ("b", DeviceEventRequest.Availability));
    }

    [Fact]
    public async Task A_removal_replaces_everything_kept_of_its_device_and_is_sent_before_a_new_discovery()
    {
        await ReportAsync("a", DeviceEventRequest.Discovered);
        await RawStateAsync("a", "1");
        await ReportAsync("a", DeviceEventRequest.Removed);
        await RawStateAsync("a", "2");
        await ReportAsync("a", DeviceEventRequest.Discovered);

        var sent = await RecoverAsync(reports: 3);

        sent.Select(report => (report.Kind, report.StateJson)).Should().Equal(
            (DeviceEventRequest.Removed, null),
            (DeviceEventRequest.Discovered, null),
            (DeviceEventRequest.RawState, "2"));
    }

    [Fact]
    public async Task Beyond_the_limit_the_oldest_report_is_dropped_with_one_warning()
    {
        for (var device = 0; device < PendingDeviceReports.Limit + 2; device++)
        {
            await RawStateAsync($"device-{device}", "1");
        }

        var sent = await RecoverAsync(reports: PendingDeviceReports.Limit);

        sent.Should().HaveCount(PendingDeviceReports.Limit);
        sent[0].DeviceSourceId.Should().Be("device-2");
        logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning && entry.Message.StartsWith("More than", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_stopping_instance_sends_its_kept_reports_once_more_and_drops_the_rest()
    {
        await RawStateAsync("a", "1");
        await RawStateAsync("b", "2");

        await reports.StopAsync(new TeardownClock(PoolDeadlines.Teardown, clock)).WaitAsync(HangGuard);

        Sent().Select(report => report.StateJson).Should().Equal("1", "1");
        logs.Entries.Should().ContainSingle(entry => entry.Message.Contains("2 kept device reports are dropped", StringComparison.Ordinal));
    }

    private Task RawStateAsync(string device, string state) =>
        reports.ReportAsync(DeviceEventRequest.Create(instanceId, DeviceEventRequest.RawState, device, stateJson: state), CancellationToken.None).WaitAsync(HangGuard);

    private Task ReportAsync(string device, string kind) =>
        reports.ReportAsync(DeviceEventRequest.Create(instanceId, kind, device), CancellationToken.None).WaitAsync(HangGuard);

    private IReadOnlyList<DeviceEventRequest> Sent() =>
        host.CallsTo(BaselineTargets.DeviceEvent).Select(call => call.RequestAs<DeviceEventRequest>()).ToList();

    private async Task<IReadOnlyList<DeviceEventRequest>> RecoverAsync(int reports)
    {
        var before = Sent().Count;
        failure = null;
        var delivered = logs.WaitForAsync(entry => entry.Message == "The kept device reports were sent.");
        while (!delivered.IsCompleted)
        {
            clock.Advance(PendingDeviceReports.FirstRetry);
            await Task.Yield();
        }

        await delivered;
        var sent = Sent().Skip(before).ToList();
        sent.Should().HaveCount(reports);
        return sent;
    }
}
