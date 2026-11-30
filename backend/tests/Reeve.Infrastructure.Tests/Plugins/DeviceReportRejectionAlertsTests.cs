using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Repairs;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DeviceReportRejectionAlertsTests
{
    private const string Code = "device.report_rejected";
    private static readonly Guid Instance = Guid.NewGuid();

    private readonly FakeAlertStore store = new();
    private readonly TestClock clock = new(DateTimeOffset.UnixEpoch);

    private DeviceReportRejectionAlerts Create(Guid? instance = null) =>
        new(instance ?? Instance, store.RegistryFor(instance ?? Instance), store, clock, NullLogger.Instance);

    [Fact]
    public async Task A_rejected_report_raises_a_warning_on_the_instance_with_the_source_as_subject_and_the_reason_in_the_message()
    {
        await Create().RejectedAsync("lamp-1", "switch.channels", "channel numbers must be unique within a device", CancellationToken.None);

        var raised = store.Open.Should().ContainSingle().Which;
        raised.Key.Should().Be((Instance, Code, "lamp-1"));
        raised.Value.Severity.Should().Be(IssueSeverity.Warning);
        raised.Value.Message.Should().Contain("lamp-1").And.Contain("channel numbers must be unique within a device").And.Contain("switch.channels");
    }

    [Fact]
    public async Task A_second_rejection_with_the_same_reason_writes_nothing_and_a_new_reason_replaces_the_message()
    {
        var alerts = Create();
        await alerts.RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);
        await alerts.RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);

        store.Raises.Should().Be(1);
        store.Open.Should().ContainSingle();

        await alerts.RejectedAsync("lamp-1", "a", "channel list has no declarations", CancellationToken.None);

        store.Raises.Should().Be(2);
        store.Open.Should().ContainSingle().Which.Value.Message.Should().Contain("channel list has no declarations");
    }

    [Fact]
    public async Task Two_sources_of_one_instance_keep_separate_alerts()
    {
        var alerts = Create();
        await alerts.RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);
        await alerts.RejectedAsync("lamp-2", "a", "duplicate capability keys", CancellationToken.None);
        await alerts.ClearAsync("lamp-1", CancellationToken.None);

        store.Open.Keys.Should().ContainSingle().Which.Subject.Should().Be("lamp-2");
    }

    [Fact]
    public async Task An_accepted_report_for_the_source_clears_its_alert_and_a_later_one_clears_nothing_more()
    {
        var alerts = Create();
        await alerts.RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);

        await alerts.ClearAsync("lamp-1", CancellationToken.None);
        await alerts.ClearAsync("lamp-1", CancellationToken.None);

        store.Open.Should().BeEmpty();
        store.Clears.Should().Be(1);
    }

    [Fact]
    public async Task An_accepted_report_for_a_source_with_no_open_rejection_writes_no_alert_and_reads_the_store_once_in_all()
    {
        var alerts = Create();
        for (var report = 0; report < 20; report++) await alerts.ClearAsync($"lamp-{report % 3}", CancellationToken.None);

        store.Raises.Should().Be(0);
        store.Clears.Should().Be(0);
        store.Reads.Should().Be(1);
    }

    [Fact]
    public async Task After_a_restart_the_open_alert_is_read_from_the_store_and_the_next_accepted_report_clears_it()
    {
        await Create().RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);
        var restarted = Create();

        await restarted.ClearAsync("lamp-1", CancellationToken.None);

        store.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task After_a_restart_the_same_rejection_refreshes_the_alert_once_and_then_writes_nothing()
    {
        await Create().RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);
        var restarted = Create();

        await restarted.RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);
        await restarted.RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);

        store.Raises.Should().Be(2);
        store.Open.Should().ContainSingle();
    }

    [Fact]
    public async Task An_alert_a_peer_replica_raised_after_the_first_read_is_cleared_once_the_open_set_is_reread()
    {
        var alerts = Create();
        await alerts.ClearAsync("lamp-1", CancellationToken.None);
        await Create().RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);

        await alerts.ClearAsync("lamp-1", CancellationToken.None);
        store.Open.Should().ContainSingle("the first read is still current");

        clock.UtcNow += DeviceReportRejectionAlerts.RefreshInterval;
        await alerts.ClearAsync("lamp-1", CancellationToken.None);

        store.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unreadable_store_is_not_asked_again_on_every_report_and_never_throws()
    {
        var alerts = Create();
        store.FailReads = true;

        for (var report = 0; report < 5; report++) await alerts.ClearAsync("lamp-1", CancellationToken.None);
        store.Reads.Should().Be(1);

        store.FailReads = false;
        await Create().RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);
        clock.UtcNow += DeviceReportRejectionAlerts.RetryInterval;
        await alerts.ClearAsync("lamp-1", CancellationToken.None);

        store.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_raise_is_logged_and_the_next_rejection_raises_again()
    {
        var alerts = Create();
        store.FailRaises = true;
        await alerts.RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);
        store.Open.Should().BeEmpty();

        store.FailRaises = false;
        await alerts.RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);

        store.Open.Should().ContainSingle();
    }

    [Fact]
    public async Task A_failed_clear_leaves_the_source_open_so_the_next_accepted_report_clears_it()
    {
        var alerts = Create();
        await alerts.RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);
        store.FailClears = true;
        await alerts.ClearAsync("lamp-1", CancellationToken.None);
        store.Open.Should().ContainSingle();

        store.FailClears = false;
        await alerts.ClearAsync("lamp-1", CancellationToken.None);

        store.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_instance_with_the_same_source_id_keeps_its_alert()
    {
        var other = Guid.NewGuid();
        await Create(other).RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);
        await Create().RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);

        await Create().ClearAsync("lamp-1", CancellationToken.None);

        store.Open.Keys.Should().ContainSingle().Which.Instance.Should().Be(other);
    }

    [Theory]
    [InlineData("  lamp-1  ")]
    [InlineData("0F8FAD5BD9CB469F8E1B4F5E9D2A4C11")]
    public async Task A_source_id_with_padding_or_a_guid_shape_clears_the_alert_it_raised(string sourceId)
    {
        var alerts = Create();
        await alerts.RejectedAsync(sourceId, "a", "duplicate capability keys", CancellationToken.None);

        await Create().ClearAsync(sourceId, CancellationToken.None);

        store.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task A_source_id_longer_than_a_subject_may_be_still_raises_and_clears()
    {
        var alerts = Create();
        var sourceId = new string('x', 400);
        await alerts.RejectedAsync(sourceId, "a", "duplicate capability keys", CancellationToken.None);
        store.Open.Should().ContainSingle();

        await Create().ClearAsync(sourceId, CancellationToken.None);

        store.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task While_the_first_read_has_failed_an_accepted_report_still_clears_an_alert_an_earlier_process_raised()
    {
        await Create().RejectedAsync("lamp-1", "a", "duplicate capability keys", CancellationToken.None);
        store.FailReads = true;

        await Create().ClearAsync("lamp-1", CancellationToken.None);

        store.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task A_removed_source_is_cleared_by_the_form_the_store_keeps_and_nothing_else_is()
    {
        await Create().RejectedAsync("0F8FAD5BD9CB469F8E1B4F5E9D2A4C11", "a", "duplicate capability keys", CancellationToken.None);
        await Create().RejectedAsync("lamp-2", "a", "duplicate capability keys", CancellationToken.None);

        await DeviceReportRejectionAlerts.ClearStoredAsync(store.RegistryFor(Instance), "0F8FAD5BD9CB469F8E1B4F5E9D2A4C11",
            NullLogger.Instance, CancellationToken.None);

        store.Open.Keys.Should().ContainSingle().Which.Subject.Should().Be("lamp-2");
    }

    private sealed class FakeAlertStore : IOpenAlertReader
    {
        public Dictionary<(Guid Instance, string Code, string Subject), IssueReport> Open { get; } = [];
        public int Raises { get; private set; }
        public int Clears { get; private set; }
        public int Reads { get; private set; }
        public bool FailReads { get; set; }
        public bool FailRaises { get; set; }
        public bool FailClears { get; set; }

        public IPluginIssueRegistry RegistryFor(Guid instance) => new Registry(this, instance);

        public void Add(Guid instance, string code, string subject)
            => Open[(instance, code, subject)] = new IssueReport { Code = code, Severity = IssueSeverity.Error, Message = "other", Subject = subject };

        public Task<IReadOnlyList<OpenAlertRef>> ListOpenAsync(IReadOnlyCollection<string> kinds, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (FailReads) throw new InvalidOperationException("store down");
            return Task.FromResult<IReadOnlyList<OpenAlertRef>>(Open.Keys.Select(key => new OpenAlertRef($"{key.Instance}/{key.Code}/{key.Subject}", "plugin.issue",
                new Dictionary<string, string> { ["pluginInstanceId"] = key.Instance.ToString("D"), ["code"] = key.Code, ["subject"] = key.Subject }, null)).ToList());
        }

        private sealed class Registry(FakeAlertStore owner, Guid instance) : IPluginIssueRegistry
        {
            public Task RaiseIssueAsync(string code, IssueSeverity severity, string message, string? fixHint = null, string? repairFlowId = null,
                IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken cancellationToken = default)
                => throw new InvalidOperationException("A rejection alert always carries its subject.");

            public Task RaiseIssueAsync(IssueReport report, CancellationToken cancellationToken)
            {
                if (owner.FailRaises) throw new InvalidOperationException("down");
                owner.Raises++;
                owner.Open[(instance, report.Code, Normalised(report.Subject!))] = report;
                return Task.CompletedTask;
            }

            public Task ClearIssueAsync(string code, CancellationToken cancellationToken = default) => ClearIssueAsync(code, null, cancellationToken);

            public Task ClearIssueAsync(string code, string? subject, CancellationToken cancellationToken)
            {
                if (owner.FailClears) throw new InvalidOperationException("down");
                if (owner.Open.Remove((instance, code, Normalised(subject!)))) owner.Clears++;
                return Task.CompletedTask;
            }

            private static string Normalised(string subject)
                => Guid.TryParseExact(subject.Trim(), "N", out var compact) ? compact.ToString("D") : subject.Trim();
        }
    }
}
