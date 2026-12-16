using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Bootstrap;
using Reeve.Application.Workflows;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Tests.Plugins.Repairs;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerArmAlertsTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-20T10:00:00Z");
    private const string MissingType = "acme.trigger";
    private readonly Guid _automationId = Guid.NewGuid();
    private readonly Guid _triggerId = Guid.NewGuid();
    private readonly InMemoryAlertStore _alerts = new();
    private readonly TriggerPluginRegistry _registry = new([], []);
    private readonly FakeTimeProvider _time = new(Now);
    private int _openReads;

    public TriggerArmAlertsTests() => _alerts.AfterOpenRead = () => Interlocked.Increment(ref _openReads);

    [Fact]
    public async Task On_the_trigger_host_a_missing_type_raises_its_automations_alert_once_it_persists_and_arming_clears_it()
    {
        await using var host = await HostAsync();

        await host.SyncAsync();
        OpenAlerts().Should().BeEmpty("one sync is not yet a failure that persists");

        _time.Advance(TriggerSyncRunner.ArmAlertMinimumAge);
        await host.SyncAsync();
        var alert = OpenAlerts().Should().ContainSingle().Subject;
        alert.Parameters["automationId"].Should().Be(_automationId.ToString("D"));
        alert.Payload.Message.Should().Contain("Porch light").And.Contain($"trigger type '{MissingType}' is not installed");

        _registry.Register(new StartingFactory(MissingType));
        await host.SyncAsync();
        OpenAlerts().Should().BeEmpty("the trigger armed");
    }

    [Fact]
    public async Task A_start_that_fails_on_every_retry_keeps_its_first_failure_time_and_raises_once_it_persists()
    {
        _registry.Register(new StartingFactory(MissingType, startFault: "the broker refused"));
        await using var host = await HostAsync();

        await host.SyncAsync();
        _time.Advance(TriggerSyncRunner.ArmAlertMinimumAge);
        await host.SyncAsync();

        OpenAlerts().Should().ContainSingle("each retried start fails again, so the failure dates from the first attempt")
            .Which.Payload.Message.Should().Contain($"'{MissingType}' failed to start: the broker refused");
    }

    [Fact]
    public async Task A_failure_younger_than_the_minimum_age_raises_nothing_however_many_syncs_run()
    {
        await using var host = await HostAsync();

        await host.SyncAsync();
        await host.SyncAsync();
        await host.SyncAsync();

        OpenAlerts().Should().BeEmpty("syncs follow every configuration change, so their count alone proves no persistence");
    }

    [Fact]
    public async Task A_new_trigger_host_whose_first_sync_throws_leaves_the_previous_hosts_alert_open()
    {
        await RaiseAsPreviousHostAsync();
        await using var host = await HostAsync(throwOnFirstRead: true);

        await host.SyncAsync();
        OpenAlerts().Should().ContainSingle("a sync that threw says nothing about which triggers fail");

        await host.SyncAsync();
        OpenAlerts().Should().ContainSingle("the trigger still cannot be armed on the new host");

        _registry.Register(new StartingFactory(MissingType));
        await host.SyncAsync();
        OpenAlerts().Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_trigger_host_clears_on_its_first_sync_an_open_alert_whose_trigger_arms_there()
    {
        await RaiseAsPreviousHostAsync();
        _registry.Register(new StartingFactory(MissingType));
        await using var host = await HostAsync();

        await host.SyncAsync();

        OpenAlerts().Should().BeEmpty();
    }

    [Fact]
    public async Task A_settled_host_skips_reading_open_alerts_but_rereads_them_periodically()
    {
        _registry.Register(new StartingFactory(MissingType));
        await using var host = await HostAsync();
        await host.SyncAsync();
        var readsWhenSettled = Volatile.Read(ref _openReads);

        for (var skipped = 1; skipped < TriggerSyncRunner.ArmAlertSettledPassesBetweenReads; skipped++)
            await host.SyncAsync();
        Volatile.Read(ref _openReads).Should().Be(readsWhenSettled, "nothing fails and nothing was left open");

        await RaiseAsPreviousHostAsync();
        await host.SyncAsync();
        Volatile.Read(ref _openReads).Should().Be(readsWhenSettled + 1);
        OpenAlerts().Should().BeEmpty("a late write by the previous host is cleared by the periodic read");
    }

    [Theory]
    [InlineData(TriggerArmFailureReason.TimedOut, null, "'acme.trigger' did not finish starting in time")]
    [InlineData(TriggerArmFailureReason.Faulted, "the broker refused", "'acme.trigger' failed to start: the broker refused")]
    [InlineData(TriggerArmFailureReason.TypeNotRegistered, null, "trigger type 'acme.trigger' is not installed")]
    public async Task The_alert_names_why_each_trigger_cannot_be_armed(TriggerArmFailureReason reason, string? error, string expected)
    {
        var applied = await Reconciler("Porch light").ReconcileAsync(
            [new UnarmedTrigger(_triggerId, _automationId, MissingType, new TriggerArmFailure(reason, error, Now), Persistent: true)],
            CancellationToken.None);

        applied.Should().BeTrue();
        OpenAlerts().Should().ContainSingle().Which.Payload.Message.Should().Contain($"({expected})");
    }

    [Fact]
    public async Task A_placeholder_in_the_automation_name_is_kept_as_written()
    {
        await Reconciler("{reasons} at {n}").ReconcileAsync(
            [new UnarmedTrigger(_triggerId, _automationId, MissingType,
                new TriggerArmFailure(TriggerArmFailureReason.TimedOut, null, Now), Persistent: true)],
            CancellationToken.None);

        OpenAlerts().Should().ContainSingle().Which.Payload.Message.Should().StartWith("Automation '{reasons} at {n}': ");
    }

    private async Task RaiseAsPreviousHostAsync()
    {
        var kind = AlertKindCatalog.All[TriggerArmAlerts.Kind];
        await _alerts.RaiseAsync(new AlertRaiseRequest(
            AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["automationId"] = _automationId.ToString("D") }),
            IssueSeverity.Warning, new AlertPayload("raised by the previous host", null, null, null, null), Now));
    }

    private List<AlertRecord> OpenAlerts() =>
        _alerts.Rows.Where(row => row.Kind == TriggerArmAlerts.Kind && row.State == AlertState.Open).ToList();

    private TriggerArmAlerts Reconciler(string automationName)
    {
        var facts = Substitute.For<ITriggerArmAlertFacts>();
        facts.ReadAutomationNamesAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, string> { [_automationId] = automationName });
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new TriggerArmAlerts(facts, _alerts, _alerts, clock, NullLogger<TriggerArmAlerts>.Instance);
    }

    private async Task<Host> HostAsync(bool throwOnFirstRead = false)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(TriggerArmAlerts)).Returns(_ => Reconciler("Porch light"));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(scope);

        var row = new TriggerSyncRow(_triggerId, _automationId, MissingType, "{}", Guid.NewGuid(), null, false, Guid.NewGuid());
        var source = new SteppedSource(row, throwOnFirstRead);
        var reloader = TestTriggerSync.Reloader();
        var runner = new TriggerSyncRunner(
            scopes, _registry, Substitute.For<IWorkflowEngine>(), reloader,
            new SafeModeState(false, null), NullLogger<TriggerSyncRunner>.Instance,
            TestTriggerRunDispatcher.Unstarted(), TestWakeSource.Over(), TestTriggerSync.Gate(scopes),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), _time, new ReplicaEligibility(),
            PermissivePluginGenerationGuard.Instance, source, TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        var stop = new CancellationTokenSource();
        var loop = Task.Run(() => runner.RunSyncLoopAsync(TriggerLoop.Leader, TimeSpan.FromHours(1), stop.Token));
        var host = new Host(runner, source, reloader, stop, loop);
        await source.Entered.Reader.ReadAsync().AsTask().WaitAsync(Patience);
        return host;
    }

    private sealed class Host(
        TriggerSyncRunner runner, SteppedSource source, AutomationTriggerReloader reloader,
        CancellationTokenSource stop, Task loop) : IAsyncDisposable
    {
        public async Task SyncAsync()
        {
            source.Release();
            reloader.RequestSyncHere();
            await source.Entered.Reader.ReadAsync().AsTask().WaitAsync(Patience);
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            source.Release();
            await loop.WaitAsync(Patience);
            await runner.StopLeaderOwnedTriggersAsync();
            stop.Dispose();
        }
    }

    private sealed class SteppedSource(TriggerSyncRow row, bool throwOnFirstRead) : ITriggerSyncSource
    {
        private readonly SemaphoreSlim _released = new(0);
        private int _reads;

        public Channel<int> Entered { get; } = Channel.CreateUnbounded<int>();

        public void Release() => _released.Release();

        public async Task<TriggerSyncInput?> TryReadAsync(CancellationToken cancellationToken)
        {
            var read = Interlocked.Increment(ref _reads);
            Entered.Writer.TryWrite(read);
            await _released.WaitAsync(cancellationToken);
            if (throwOnFirstRead && read == 1)
                throw new InvalidOperationException("the database is away");
            return new TriggerSyncInput([row], _ => false);
        }

        public Task WaitUntilServingAsync(TimeSpan bound, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StartingFactory(string triggerTypeId, string? startFault = null) : ITriggerPluginFactory
    {
        public string TriggerTypeId { get; } = triggerTypeId;
        public string DisplayName => TriggerTypeId;
        public string Description => TriggerTypeId;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => new StartingPlugin(startFault);
    }

    private sealed class StartingPlugin(string? startFault) : ITriggerPlugin
    {
        public Task StartAsync(TriggerContext context, CancellationToken cancellationToken) =>
            startFault is null ? Task.CompletedTask : Task.FromException(new InvalidOperationException(startFault));
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
