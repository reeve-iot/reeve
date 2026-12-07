using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Application.Tests.Alerts;

public sealed class FailedWorkloadAlertsTests
{
    private const string Lost = "No Kubernetes workload object matches the instance label selector.";
    private static readonly DateTimeOffset T0 = new(2026, 11, 15, 15, 5, 11, TimeSpan.Zero);
    private static readonly Guid PluginInstanceId = Guid.Parse("b12d4bf1-0000-4000-8000-000000000001");
    private readonly IWorkloadInstanceRepository workloads = Substitute.For<IWorkloadInstanceRepository>();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly AlertStore store = new();
    private readonly List<WorkloadInstance> rows = [];

    public FailedWorkloadAlertsTests()
    {
        workloads.ListAllAsync(Arg.Any<CancellationToken>()).Returns(_ => rows.ToList());
    }

    [Fact]
    public async Task A_workload_lost_out_of_band_raises_an_error_alert_within_one_pass_after_the_grace()
    {
        rows.Add(Healthy().Fail(T0, Lost));

        await PassAt(T0 + FailedWorkloadAlerts.RaiseAfter);

        var alert = store.Single("simulator");
        alert.Open.Should().BeTrue();
        alert.Severity.Should().Be(WorkloadDiagnosticSeverity.Error);
        alert.Message.Should().Contain(Lost);
    }

    [Fact]
    public async Task A_failure_shorter_than_the_grace_raises_nothing()
    {
        rows.Add(Healthy().Fail(T0, "ErrImagePull"));

        await PassAt(T0 + FailedWorkloadAlerts.RaiseAfter - TimeSpan.FromSeconds(1));

        store.Alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_crash_loop_is_one_occurrence_that_stays_open_until_the_workload_serves_again()
    {
        var workload = Healthy().Fail(T0, "CrashLoopBackOff");
        rows.Add(workload);
        await PassAt(T0 + TimeSpan.FromSeconds(30));
        for (var cycle = 0; cycle < 3; cycle++)
        {
            var start = T0 + TimeSpan.FromMinutes(1 + cycle);
            workload.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, start);
            await PassAt(start + TimeSpan.FromSeconds(5));
            workload.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, start + TimeSpan.FromSeconds(10));
            await PassAt(start + TimeSpan.FromSeconds(25));
            workload.Fail(start + TimeSpan.FromSeconds(30), "CrashLoopBackOff");
            await PassAt(start + TimeSpan.FromSeconds(55));
        }

        var alert = store.Single("simulator");
        alert.Occurrences.Should().Be(1);
        alert.Open.Should().BeTrue();
    }

    [Fact]
    public async Task A_redeploy_clears_the_alert_only_once_the_workload_has_served_for_the_hold()
    {
        var workload = Healthy().Fail(T0, Lost);
        rows.Add(workload);
        await PassAt(T0 + FailedWorkloadAlerts.RaiseAfter);
        var redeploy = T0 + TimeSpan.FromMinutes(4);
        workload.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, redeploy);
        await PassAt(redeploy + TimeSpan.FromSeconds(1));
        store.Single("simulator").Open.Should().BeTrue("a Redeploy that has only started is not a workload serving again");

        var serving = redeploy + TimeSpan.FromSeconds(11);
        workload.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, serving);
        await PassAt(serving + FailedWorkloadAlerts.ServingHold - TimeSpan.FromSeconds(1));
        store.Single("simulator").Open.Should().BeTrue();

        await PassAt(serving + FailedWorkloadAlerts.ServingHold);
        store.Single("simulator").Open.Should().BeFalse();
        store.Single("simulator").Occurrences.Should().Be(1);
    }

    [Fact]
    public async Task A_workload_that_moved_from_failed_to_degraded_keeps_one_alert_that_does_not_call_it_failed()
    {
        var workload = Healthy().Fail(T0, Lost);
        rows.Add(workload);
        await PassAt(T0 + FailedWorkloadAlerts.RaiseAfter);
        workload.TransitionTo(WorkloadInstanceState.Degraded, WorkloadStateReason.HealthLost, "1 of 2 pods ready", T0 + TimeSpan.FromMinutes(1));

        await PassAt(T0 + TimeSpan.FromMinutes(2));

        var alert = store.Single("simulator");
        alert.Open.Should().BeTrue();
        alert.Occurrences.Should().Be(1);
        alert.Message.Should().NotContain("is Failed").And.NotContain(nameof(WorkloadInstanceState.Degraded));
    }

    [Theory]
    [InlineData(WorkloadInstanceState.Suspended)]
    [InlineData(WorkloadInstanceState.Terminating)]
    public async Task A_workload_stopped_on_purpose_clears_its_alert_at_once(WorkloadInstanceState stopped)
    {
        var workload = Healthy().Fail(T0, Lost);
        rows.Add(workload);
        await PassAt(T0 + FailedWorkloadAlerts.RaiseAfter);
        workload.TransitionTo(stopped, WorkloadStateReason.Uninstalling, null, T0 + TimeSpan.FromMinutes(1));

        await PassAt(T0 + TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));

        store.Single("simulator").Open.Should().BeFalse();
    }

    [Fact]
    public async Task The_alert_of_a_workload_whose_row_is_gone_is_cleared()
    {
        rows.Add(Healthy().Fail(T0, Lost));
        await PassAt(T0 + FailedWorkloadAlerts.RaiseAfter);
        rows.Clear();

        await PassAt(T0 + TimeSpan.FromMinutes(1));

        store.Single("simulator").Open.Should().BeFalse();
    }

    [Fact]
    public async Task The_library_alerts_of_a_workload_without_an_outage_are_left_to_the_library()
    {
        var stuck = PluginIssueAlerts.FingerprintOf(PluginInstanceId, "workload.simulator.stuck");
        store.OpenForeign(stuck, "workload.simulator.stuck");
        rows.Add(Healthy());

        await PassAt(T0 + TimeSpan.FromHours(1));

        store.IsOpen(stuck.Hash).Should().BeTrue();
    }

    [Fact]
    public async Task The_stuck_and_crash_loop_alerts_of_a_workload_whose_outage_alert_opens_are_folded_into_it()
    {
        var stuck = OpenForeign("workload.simulator.stuck");
        var crashLoop = OpenForeign("workload.simulator.crashloop");
        var skew = OpenForeign("workload.simulator.version_skew");
        var otherStuck = OpenForeign("workload.bridge.stuck");
        rows.Add(Healthy().Fail(T0, Lost));
        rows.Add(Healthy(workloadId: "bridge"));

        await PassAt(T0 + FailedWorkloadAlerts.RaiseAfter);

        store.Single("simulator").Open.Should().BeTrue();
        store.Alerts[stuck].Should().Match<StoredAlert>(alert => alert.Open && alert.Severity == WorkloadDiagnosticSeverity.Info);
        store.Alerts[crashLoop].Should().Match<StoredAlert>(alert => alert.Open && alert.Severity == WorkloadDiagnosticSeverity.Info);
        store.Alerts[skew].Severity.Should().Be(WorkloadDiagnosticSeverity.Warning);
        store.Alerts[otherStuck].Severity.Should().Be(WorkloadDiagnosticSeverity.Warning);
    }

    [Fact]
    public async Task A_stuck_alert_left_open_beside_an_open_outage_alert_is_folded_on_the_next_pass()
    {
        rows.Add(Healthy().Fail(T0, Lost));
        await PassAt(T0 + FailedWorkloadAlerts.RaiseAfter);
        var stuck = OpenForeign("workload.simulator.stuck");

        await PassAt(T0 + TimeSpan.FromMinutes(20));

        store.Alerts[stuck].Severity.Should().Be(WorkloadDiagnosticSeverity.Info);
        store.Single("simulator").Open.Should().BeTrue();
    }

    [Fact]
    public async Task An_outage_alert_that_could_not_be_raised_folds_nothing()
    {
        var stuck = OpenForeign("workload.simulator.stuck");
        store.FailRaisesFor(PluginInstanceId);
        rows.Add(Healthy().Fail(T0, Lost));

        await PassAt(T0 + FailedWorkloadAlerts.RaiseAfter);

        store.Alerts[stuck].Severity.Should().Be(WorkloadDiagnosticSeverity.Warning);
    }

    [Fact]
    public async Task When_the_workload_serves_again_the_outage_closes_and_a_folded_crash_loop_returns_to_its_warning()
    {
        var workload = Healthy().Fail(T0, "CrashLoopBackOff");
        rows.Add(workload);
        var crashLoop = OpenForeign("workload.simulator.crashloop");
        var stuck = OpenForeign("workload.simulator.stuck");
        await PassAt(T0 + FailedWorkloadAlerts.RaiseAfter);
        store.Alerts[crashLoop].Severity.Should().Be(WorkloadDiagnosticSeverity.Info);
        var serving = T0 + TimeSpan.FromMinutes(1);
        workload.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, serving);

        await PassAt(serving + FailedWorkloadAlerts.ServingHold);

        store.Single("simulator").Open.Should().BeFalse();
        store.Alerts[crashLoop].Should().Match<StoredAlert>(alert => alert.Open && alert.Severity == WorkloadDiagnosticSeverity.Warning);
        store.Alerts[stuck].Severity.Should().Be(WorkloadDiagnosticSeverity.Info);
    }

    [Fact]
    public async Task A_detail_the_library_clears_while_it_is_being_folded_is_not_reopened()
    {
        var stuck = OpenForeign("workload.simulator.stuck");
        store.AfterFind = fingerprint => store.Alerts[fingerprint].Open = false;
        rows.Add(Healthy().Fail(T0, Lost));

        await PassAt(T0 + FailedWorkloadAlerts.RaiseAfter);

        store.Alerts[stuck].Should().Match<StoredAlert>(alert => !alert.Open && alert.Occurrences == 1);
    }

    [Fact]
    public async Task One_workload_whose_raise_fails_does_not_stop_the_others()
    {
        var other = Guid.NewGuid();
        store.FailRaisesFor(PluginInstanceId);
        rows.Add(Healthy().Fail(T0, Lost));
        rows.Add(Healthy(other, "bridge").Fail(T0, Lost));

        await PassAt(T0 + FailedWorkloadAlerts.RaiseAfter);

        store.Single("bridge").Open.Should().BeTrue();
    }

    [Fact]
    public async Task An_unreadable_workload_list_raises_nothing_and_does_not_throw()
    {
        workloads.ListAllAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("database unavailable"));

        var act = () => PassAt(T0);

        await act.Should().NotThrowAsync();
        store.Alerts.Should().BeEmpty();
    }

    private string OpenForeign(string code)
    {
        var fingerprint = PluginIssueAlerts.FingerprintOf(PluginInstanceId, code);
        store.OpenForeign(fingerprint, code);
        return fingerprint.Hash;
    }

    private Task PassAt(DateTimeOffset now)
    {
        clock.UtcNow.Returns(now);
        return new FailedWorkloadAlerts(workloads, store, store, store, store, clock, NullLogger<FailedWorkloadAlerts>.Instance).ReconcileAsync();
    }

    private static WorkloadInstance Healthy(Guid? pluginInstanceId = null, string workloadId = "simulator")
    {
        var start = T0 - TimeSpan.FromHours(1);
        var workload = WorkloadInstance.Create(Guid.NewGuid(), pluginInstanceId ?? PluginInstanceId, "virtual-devices", workloadId, start);
        workload.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, start);
        workload.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, start);
        return workload;
    }

    private sealed class AlertStore : IWorkloadDiagnosticsSinkFactory, IOpenAlertReader, IAlertLookup, IAlertRegistry
    {
        private readonly HashSet<Guid> failingInstances = [];

        public Dictionary<string, StoredAlert> Alerts { get; } = new(StringComparer.Ordinal);

        public StoredAlert Single(string workloadId) =>
            Alerts.Values.Single(alert => alert.Code == PluginIssueAlerts.WorkloadUnavailableCode(workloadId));

        public bool IsOpen(string fingerprint) => Alerts[fingerprint].Open;

        public void FailRaisesFor(Guid instanceId) => failingInstances.Add(instanceId);

        public Action<string>? AfterFind { get; set; }

        public void OpenForeign(AlertFingerprint fingerprint, string code) =>
            Alerts[fingerprint.Hash] = new StoredAlert(fingerprint, code)
            {
                Open = true, Occurrences = 1, Severity = WorkloadDiagnosticSeverity.Warning, Message = code,
            };

        public Task<AlertRecord?> FindAsync(string fingerprint, CancellationToken cancellationToken = default)
        {
            if (!Alerts.TryGetValue(fingerprint, out var alert)) return Task.FromResult<AlertRecord?>(null);
            var record = Record(alert);
            AfterFind?.Invoke(fingerprint);
            return Task.FromResult<AlertRecord?>(record);
        }

        private static AlertRecord Record(StoredAlert alert) =>
            AlertTransition.Raise(AlertKindCatalog.All[alert.Fingerprint.Kind], alert.Fingerprint, null, Guid.NewGuid(),
                Enum.Parse<IssueSeverity>(alert.Severity.ToString()), new AlertPayload(alert.Message, null, null, null, alert.MetadataJson), 1,
                DateTimeOffset.UnixEpoch, []) with { State = alert.Open ? AlertState.Open : AlertState.Resolved };

        public Task<AlertRecord?> FindAsync(Guid alertId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task RaiseAsync(AlertRaiseRequest request, int countDelta = 1, CancellationToken cancellationToken = default)
        {
            var alert = Alerts[request.Fingerprint.Hash];
            if (!AlertTransition.RaiseApplies(Record(alert), request.OnlyWhileOpen)) return Task.CompletedTask;
            if (!alert.Open) alert.Occurrences++;
            alert.Open = true;
            alert.Severity = Enum.Parse<WorkloadDiagnosticSeverity>(request.Severity.ToString());
            alert.Message = request.Payload.Message;
            return Task.CompletedTask;
        }

        public Task<bool> ClearAsync(string fingerprint, DateTimeOffset now, DateTimeOffset? unlessSeenAfter = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> ClearRollAsync(string fingerprint, Guid intentId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> AcknowledgeAsync(string fingerprint, Guid userId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> SnoozeAsync(string fingerprint, TimeSpan duration, Guid? userId, string? note, DateTimeOffset now,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> SilenceAsync(string fingerprint, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> RemoveSuppressionAsync(string fingerprint, AlertSuppressionMode mode, DateTimeOffset now,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IWorkloadDiagnosticsSink Create(Guid instanceId) => new Sink(this, instanceId);

        public void Prune(IEnumerable<Guid> liveInstanceIds)
        {
        }

        public Task<IReadOnlyList<OpenAlertRef>> ListOpenAsync(IReadOnlyCollection<string> kinds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpenAlertRef>>(Alerts.Values
                .Where(alert => alert.Open && kinds.Contains(alert.Fingerprint.Kind))
                .Select(alert => new OpenAlertRef(alert.Fingerprint.Hash, alert.Fingerprint.Kind, alert.Fingerprint.Parameters, alert.MetadataJson))
                .ToList());

        private sealed class Sink(AlertStore store, Guid instanceId) : IWorkloadDiagnosticsSink
        {
            public Task RaiseAsync(WorkloadDiagnostic diagnostic, CancellationToken cancellationToken = default)
            {
                if (store.failingInstances.Contains(instanceId)) throw new InvalidOperationException("store down");
                var fingerprint = PluginIssueAlerts.FingerprintOf(instanceId, diagnostic.Code);
                if (!store.Alerts.TryGetValue(fingerprint.Hash, out var alert))
                    store.Alerts[fingerprint.Hash] = alert = new StoredAlert(fingerprint, diagnostic.Code);
                if (!alert.Open) alert.Occurrences++;
                alert.Open = true;
                alert.Severity = diagnostic.Severity;
                alert.Message = diagnostic.Message;
                alert.MetadataJson = JsonSerializer.Serialize(diagnostic.Metadata);
                return Task.CompletedTask;
            }

            public Task ClearAsync(string code, CancellationToken cancellationToken = default)
            {
                if (store.Alerts.TryGetValue(PluginIssueAlerts.FingerprintOf(instanceId, code).Hash, out var alert)) alert.Open = false;
                return Task.CompletedTask;
            }
        }
    }

    private sealed class StoredAlert(AlertFingerprint fingerprint, string code)
    {
        public AlertFingerprint Fingerprint { get; } = fingerprint;
        public string Code { get; } = code;
        public bool Open { get; set; }
        public int Occurrences { get; set; }
        public WorkloadDiagnosticSeverity Severity { get; set; }
        public string Message { get; set; } = "";
        public string? MetadataJson { get; set; }
    }
}

internal static class WorkloadInstanceTestTransitions
{
    public static WorkloadInstance Fail(this WorkloadInstance workload, DateTimeOffset at, string message)
    {
        workload.TransitionTo(WorkloadInstanceState.Failed, WorkloadStateReason.HealthLost, message, at);
        return workload;
    }
}
