using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Workloads;
using Reeve.Tests.Shared;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Tests.Plugins.Repairs;
using Reeve.Infrastructure.Workloads;
using Reeve.PluginAbstractions.Alerts;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadOutageAlertTests : IAsyncDisposable
{
    private const string WorkloadId = "simulator";
    private static readonly TimeSpan Pass = TimeSpan.FromSeconds(30);
    private readonly DeliveryCountingAlertStore store = new();
    private readonly List<WorkloadInstance> rows = [];
    private readonly ServiceProvider services;
    private readonly Guid pluginInstanceId = Guid.NewGuid();
    private readonly WorkloadInstance workload;
    private DateTimeOffset now = new(2026, 11, 15, 12, 0, 0, TimeSpan.Zero);
    private int mostOpenAtOnce;
    private Host host;

    public WorkloadOutageAlertTests()
    {
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(_ => rows.ToList());
        var collection = new ServiceCollection();
        collection.AddSingleton<IAlertRegistry>(store);
        collection.AddSingleton<IAlertLookup>(store);
        collection.AddSingleton<IOpenAlertReader>(store);
        collection.AddSingleton(Substitute.For<IAuditWriter>());
        collection.AddSingleton(repository);
        collection.AddSingleton(Substitute.For<IWorkloadUpdateIntentRepository>());
        services = collection.BuildServiceProvider();
        workload = WorkloadInstance.Create(Guid.NewGuid(), pluginInstanceId, "virtual-devices", WorkloadId, now - TimeSpan.FromHours(1));
        workload.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, now - TimeSpan.FromHours(1));
        workload.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, now - TimeSpan.FromHours(1));
        rows.Add(workload);
        host = StartHost();
    }

    public ValueTask DisposeAsync() => services.DisposeAsync();

    [Fact]
    public async Task An_outage_of_an_hour_is_one_alert_and_one_notification()
    {
        await RunAsync(TimeSpan.FromMinutes(1));
        Fail("No Kubernetes workload object matches the instance label selector.");

        await RunAsync(TimeSpan.FromHours(1));

        OpenAlerts().Should().ContainSingle().Which.Fingerprint.Should().Be(Outage());
        store.Deliveries.Should().ContainSingle().Which.Should().Be((Outage(), IssueSeverity.Error));
        mostOpenAtOnce.Should().Be(1);
    }

    [Fact]
    public async Task A_crash_loop_inside_an_outage_adds_no_alert_and_the_outage_alert_names_the_crash()
    {
        await RunAsync(TimeSpan.FromMinutes(1));
        Fail("CrashLoopBackOff: container simulator exited with code 1");

        await RunAsync(TimeSpan.FromMinutes(20), restartsPerPass: 1);

        OpenAlerts().Should().ContainSingle().Which.Payload.Message.Should().Contain("CrashLoopBackOff");
        store.Deliveries.Should().ContainSingle();
        mostOpenAtOnce.Should().Be(1);
    }

    [Fact]
    public async Task A_stalled_deploy_alert_raised_before_the_outage_is_folded_into_it()
    {
        workload.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, now);
        workload.TransitionTo(WorkloadInstanceState.Degraded, WorkloadStateReason.Provisioning, "Deploy stalled for over 10 min.", now);
        await RunAsync(Pass);
        OpenAlerts().Should().ContainSingle().Which.Fingerprint.Should().Be(Detail("stuck"));

        Fail("ErrImagePull");
        await RunAsync(TimeSpan.FromMinutes(30));

        OpenAlerts().Should().ContainSingle().Which.Fingerprint.Should().Be(Outage());
        ErrorDeliveries().Should().ContainSingle();
        mostOpenAtOnce.Should().Be(1);
    }

    [Fact]
    public async Task A_workload_degraded_past_the_stuck_threshold_that_then_fails_ends_with_only_the_outage_alert()
    {
        workload.TransitionTo(WorkloadInstanceState.Degraded, WorkloadStateReason.HealthLost, "1 of 2 pods ready", now);
        await RunAsync(TimeSpan.FromMinutes(16));
        OpenAlerts().Should().ContainSingle().Which.Fingerprint.Should().Be(Detail("stuck"));

        Fail("CrashLoopBackOff");
        await RunAsync(TimeSpan.FromMinutes(30));

        OpenAlerts().Should().ContainSingle().Which.Fingerprint.Should().Be(Outage());
        ErrorDeliveries().Should().Equal(Detail("stuck"));
        mostOpenAtOnce.Should().Be(1);
    }

    [Fact]
    public async Task An_outage_of_failed_spells_too_short_for_the_outage_alert_raises_the_stuck_error()
    {
        await RunAsync(TimeSpan.FromMinutes(20), flapping: true);

        OpenAlerts().Should().ContainSingle().Which.Fingerprint.Should().Be(Detail("stuck"));
        ErrorDeliveries().Should().Equal(Detail("stuck"));
    }

    [Fact]
    public async Task A_flapping_outage_that_settles_into_failed_hands_its_stuck_error_to_the_outage_alert_without_a_second_notification()
    {
        await RunAsync(TimeSpan.FromMinutes(20), flapping: true);
        Fail("CrashLoopBackOff");

        await RunAsync(TimeSpan.FromMinutes(10));

        OpenAlerts().Should().ContainSingle().Which.Fingerprint.Should().Be(Outage());
        ErrorDeliveries().Should().Equal(Detail("stuck"));
        mostOpenAtOnce.Should().Be(1);
    }

    [Fact]
    public async Task A_new_failure_reason_refreshes_the_open_outage_alert_without_a_new_notification()
    {
        Fail("ErrImagePull");
        await RunAsync(TimeSpan.FromMinutes(2));

        Fail("CrashLoopBackOff: container simulator exited with code 1");
        await RunAsync(TimeSpan.FromMinutes(2));

        var outage = OpenAlerts().Should().ContainSingle().Subject;
        outage.Payload.Message.Should().Contain("CrashLoopBackOff").And.NotContain("ErrImagePull");
        outage.Occurrence.Should().Be(1);
        store.Deliveries.Should().ContainSingle();
    }

    [Fact]
    public async Task A_crash_loop_alert_raised_before_the_outage_is_folded_into_it()
    {
        await RunAsync(TimeSpan.FromMinutes(3), restartsPerPass: 1);
        OpenAlerts().Should().ContainSingle().Which.Fingerprint.Should().Be(Detail("crashloop"));

        Fail("CrashLoopBackOff");
        await RunAsync(TimeSpan.FromMinutes(10), restartsPerPass: 1);

        OpenAlerts().Should().ContainSingle().Which.Fingerprint.Should().Be(Outage());
        ErrorDeliveries().Should().ContainSingle();
        mostOpenAtOnce.Should().Be(1);
    }

    [Fact]
    public async Task A_crash_loop_without_an_outage_still_raises_its_own_alert()
    {
        await RunAsync(TimeSpan.FromMinutes(5), restartsPerPass: 1);

        OpenAlerts().Should().ContainSingle().Which.Fingerprint.Should().Be(Detail("crashloop"));
    }

    [Fact]
    public async Task Recovery_through_degraded_keeps_one_alert_and_leaves_nothing_open_after_the_serving_hold()
    {
        Fail("CrashLoopBackOff");
        await RunAsync(TimeSpan.FromMinutes(20));
        workload.TransitionTo(WorkloadInstanceState.Degraded, WorkloadStateReason.HealthLost, "1 of 2 pods ready", now);
        await RunAsync(TimeSpan.FromMinutes(5));
        OpenAlerts().Should().ContainSingle().Which.Fingerprint.Should().Be(Outage());

        workload.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, now);
        await RunAsync(TimeSpan.FromMinutes(30));

        OpenAlerts().Should().BeEmpty();
        store.Deliveries.Should().ContainSingle();
        mostOpenAtOnce.Should().Be(1);
    }

    [Fact]
    public async Task A_crash_loop_that_settles_inside_the_outage_leaves_the_outage_alert_until_the_hold()
    {
        Fail("CrashLoopBackOff");
        await RunAsync(TimeSpan.FromMinutes(5), restartsPerPass: 1);
        await RunAsync(TimeSpan.FromMinutes(20));
        OpenAlerts().Should().ContainSingle().Which.Fingerprint.Should().Be(Outage());

        workload.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, now);
        await RunAsync(TimeSpan.FromMinutes(3));

        OpenAlerts().Should().BeEmpty();
        store.Deliveries.Should().ContainSingle();
    }

    [Fact]
    public async Task A_crash_loop_that_goes_on_after_the_workload_serves_again_is_its_own_warning_without_another_error()
    {
        Fail("CrashLoopBackOff");
        await RunAsync(TimeSpan.FromMinutes(3), restartsPerPass: 1);
        workload.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, now);

        for (var crash = 0; crash < 6; crash++)
        {
            await RunAsync(TimeSpan.FromMinutes(3));
            workload.SetRestartCount(workload.RestartCount + 1, now);
            var open = OpenAlerts().Should().ContainSingle().Subject;
            open.Fingerprint.Should().Be(Detail("crashloop"));
            open.Severity.Should().Be(IssueSeverity.Warning);
        }

        await RunAsync(TimeSpan.FromMinutes(20));

        OpenAlerts().Should().BeEmpty();
        ErrorDeliveries().Should().Equal(Outage());
        mostOpenAtOnce.Should().Be(1);
    }

    [Fact]
    public async Task A_suspend_and_resume_after_a_handed_over_stuck_error_notifies_the_new_outage()
    {
        await RunAsync(TimeSpan.FromMinutes(20), flapping: true);
        Fail("CrashLoopBackOff");
        await RunAsync(TimeSpan.FromMinutes(1));
        workload.TransitionTo(WorkloadInstanceState.Suspended, WorkloadStateReason.Uninstalling, null, now);
        await host.Outages.ReconcileAsync();
        workload.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, now);
        Fail("CrashLoopBackOff");

        now += FailedWorkloadAlerts.RaiseAfter;
        await host.Outages.ReconcileAsync();

        ErrorDeliveries().Should().Equal(Detail("stuck"), Outage());
    }

    [Fact]
    public async Task A_redeploy_that_resets_the_restart_count_closes_the_outage_after_the_serving_hold()
    {
        Fail("CrashLoopBackOff");
        await RunAsync(TimeSpan.FromMinutes(5), restartsPerPass: 1);

        workload.SetRestartCount(0, now);
        workload.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, now);
        await RunAsync(FailedWorkloadAlerts.ServingHold + Pass);

        OpenAlerts().Should().BeEmpty();
        store.Rows.Should().NotContain(row => row.State == AlertState.Open);
    }

    [Fact]
    public async Task A_host_restart_during_an_outage_adds_no_alert_and_no_notification()
    {
        await RunAsync(TimeSpan.FromMinutes(1));
        Fail("CrashLoopBackOff");
        await RunAsync(TimeSpan.FromMinutes(20), restartsPerPass: 1);

        host = StartHost();
        await RunAsync(TimeSpan.FromMinutes(20), restartsPerPass: 1);

        OpenAlerts().Should().ContainSingle().Which.Fingerprint.Should().Be(Outage());
        store.Deliveries.Should().ContainSingle();
        mostOpenAtOnce.Should().Be(1);
    }

    private Host StartHost()
    {
        var hostClock = Substitute.For<ISystemClock>();
        hostClock.UtcNow.Returns(_ => now);
        var libraryClock = Substitute.For<IWorkloadClock>();
        libraryClock.UtcNow.Returns(_ => now);
        var sinks = new WorkloadDiagnosticsSinkFactory(services.GetRequiredService<IServiceScopeFactory>(), hostClock,
            NullLoggerFactory.Instance, Substitute.For<ISystemAlertBus>());
        var scanner = new WorkloadRepairsScanner(services.GetRequiredService<IServiceScopeFactory>(), sinks,
            Substitute.For<IWorkloadProviderRegistry>(), libraryClock, Options.Create(new WorkloadRepairsOptions()),
            NullLogger<WorkloadRepairsScanner>.Instance);
        var deployments = new ComputedConfigView<DeploymentState>(() => DeploymentStates.Of(workloads: Read(async () =>
        {
            await using var scope = services.CreateAsyncScope();
            var rows = await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>().ListAllAsync();
            return rows.Select(row => row.Deployed()).ToList();
        })));
        var openAlerts = new ComputedConfigView<OpenAlertState>(() => AlertStates.Open(Read(() => store.ListOpenAsync(["workload.diagnostic"]))));
        var outages = new FailedWorkloadAlerts(deployments, openAlerts, store, store, sinks, hostClock, NullLogger<FailedWorkloadAlerts>.Instance);
        return new Host(scanner, outages);
    }

    private static T Read<T>(Func<Task<T>> read) => Task.Run(read).GetAwaiter().GetResult();

    private async Task RunAsync(TimeSpan duration, int restartsPerPass = 0, bool flapping = false)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < duration; elapsed += Pass)
        {
            now += Pass;
            if (restartsPerPass > 0) workload.SetRestartCount(workload.RestartCount + restartsPerPass, now);
            if (flapping && workload.State == WorkloadInstanceState.Failed)
                workload.TransitionTo(WorkloadInstanceState.Degraded, WorkloadStateReason.HealthLost, "0 of 1 pods ready", now);
            else if (flapping) Fail("CrashLoopBackOff");
            await host.Scanner.ScanAsync(CancellationToken.None);
            mostOpenAtOnce = Math.Max(mostOpenAtOnce, OpenAlerts().Count);
            await host.Outages.ReconcileAsync();
            mostOpenAtOnce = Math.Max(mostOpenAtOnce, OpenAlerts().Count);
        }
    }

    private void Fail(string reason) =>
        workload.TransitionTo(WorkloadInstanceState.Failed, WorkloadStateReason.HealthLost, reason, now);

    private List<string> ErrorDeliveries() =>
        store.Deliveries.Where(delivery => delivery.Severity >= IssueSeverity.Error).Select(delivery => delivery.Fingerprint).ToList();

    private List<AlertRecord> OpenAlerts() =>
        store.Rows.Where(row => row.State == AlertState.Open && row.Severity >= IssueSeverity.Warning).ToList();

    private string Outage() => PluginIssueAlerts.FingerprintOf(pluginInstanceId, PluginIssueAlerts.WorkloadUnavailableCode(WorkloadId)).Hash;

    private string Detail(string suffix) => PluginIssueAlerts.FingerprintOf(pluginInstanceId, $"workload.{WorkloadId}.{suffix}").Hash;

    private sealed record Host(WorkloadRepairsScanner Scanner, FailedWorkloadAlerts Outages);

    private sealed class DeliveryCountingAlertStore : IAlertRegistry, IAlertLookup, IOpenAlertReader
    {
        private readonly InMemoryAlertStore inner = new();
        private readonly Dictionary<string, AlertDeliveryMark> marks = new(StringComparer.Ordinal);

        public List<(string Fingerprint, IssueSeverity Severity)> Deliveries { get; } = [];

        public IReadOnlyCollection<AlertRecord> Rows => inner.Rows;

        public async Task RaiseAsync(AlertRaiseRequest request, int countDelta = 1, CancellationToken cancellationToken = default)
        {
            var before = await inner.FindAsync(request.Fingerprint.Hash, cancellationToken);
            await inner.RaiseAsync(request, countDelta, cancellationToken);
            var after = (await inner.FindAsync(request.Fingerprint.Hash, cancellationToken))!;
            var mark = marks.GetValueOrDefault(after.Fingerprint);
            if (request.Continues is { Count: > 0 } continues)
            {
                var continued = new List<ContinuedAlert>();
                foreach (var fingerprint in continues)
                {
                    if (await inner.FindAsync(fingerprint, cancellationToken) is { } alert)
                        continued.Add(new ContinuedAlert(alert.State, alert.Occurrence, alert.Severity, marks.GetValueOrDefault(fingerprint)));
                }

                mark = AlertDelivery.Continuing(after, mark, continued);
                if (mark is not null) marks[after.Fingerprint] = mark;
            }

            if (AlertDelivery.Candidate(before, after, mark, [], request.RaisedAtUtc) is not { } severity
                || !AlertDelivery.Admits(IssueSeverity.Warning, 1, severity)) return;
            marks[after.Fingerprint] = new AlertDeliveryMark(after.Occurrence, severity);
            Deliveries.Add((after.Fingerprint, severity));
        }

        public Task<bool> ClearAsync(string fingerprint, DateTimeOffset now, DateTimeOffset? unlessSeenAfter = null,
            CancellationToken cancellationToken = default) => inner.ClearAsync(fingerprint, now, unlessSeenAfter, cancellationToken);

        public Task<AlertRecord?> FindAsync(string fingerprint, CancellationToken cancellationToken = default) =>
            inner.FindAsync(fingerprint, cancellationToken);

        public Task<AlertRecord?> FindAsync(Guid alertId, CancellationToken cancellationToken = default) =>
            inner.FindAsync(alertId, cancellationToken);

        public Task<IReadOnlyList<OpenAlertRef>> ListOpenAsync(IReadOnlyCollection<string> kinds, CancellationToken cancellationToken = default) =>
            inner.ListOpenAsync(kinds, cancellationToken);

        public Task<bool> AcknowledgeAsync(string fingerprint, Guid userId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            inner.AcknowledgeAsync(fingerprint, userId, now, cancellationToken);

        public Task<bool> SnoozeAsync(string fingerprint, TimeSpan duration, Guid? userId, string? note, DateTimeOffset now,
            CancellationToken cancellationToken = default) => inner.SnoozeAsync(fingerprint, duration, userId, note, now, cancellationToken);

        public Task<bool> SilenceAsync(string fingerprint, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            inner.SilenceAsync(fingerprint, userId, note, now, cancellationToken);

        public Task<bool> RemoveSuppressionAsync(string fingerprint, AlertSuppressionMode mode, DateTimeOffset now,
            CancellationToken cancellationToken = default) => inner.RemoveSuppressionAsync(fingerprint, mode, now, cancellationToken);
    }
}
