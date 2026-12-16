using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using Reeve.Application.Workflows;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;
using Reeve.Infrastructure.Tests.Plugins;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerRearmTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-27T10:00:00Z");
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private const string WatchedKey = "switch.isOn";

    private readonly ReeveDbContext _db = new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"trigger-rearm-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
    private readonly RecordingFactory _pulse = new("Pulse");
    private readonly RecordingFactory _beat = new("Beat");
    private readonly RecordingFactory _deviceEvent = new("DeviceEvent");
    private readonly RecordingFactory _plugin = new("PluginCustom");
    private readonly Feed _feed = new();
    private readonly IWorkflowEngine _engine = Substitute.For<IWorkflowEngine>();
    private readonly List<RunSeen> _runs = [];
    private readonly AutomationTriggerReloader _reloader = TestTriggerSync.Reloader();
    private readonly Guid _automationId = Guid.NewGuid();
    private readonly Guid _triggerId = Guid.NewGuid();
    private readonly Guid _deviceId = Guid.NewGuid();
    private int _wakes;
    private volatile bool _databaseAway;
    private IDisposable _wakeSubscription = null!;
    private TriggerRunDispatcher _dispatcher = null!;
    private TriggerPluginRegistry _registry = null!;
    private TriggerSyncRunner _runner = null!;

    public async ValueTask InitializeAsync()
    {
        _db.Automations.Add(new Automation(
            _automationId, "Porch", null, Guid.NewGuid(), "{\"Room\":\"porch\"}", true, false, Guid.NewGuid(), Now));
        _db.AutomationTriggers.Add(new AutomationTrigger(_triggerId, _automationId, "Pulse", "{}", true, Now));
        await _db.SaveChangesAsync();

        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ReeveDbContext)).Returns(_db);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(_ => _databaseAway ? throw new InvalidOperationException("the database is away") : scope);

        _engine.ExecuteAsync(
                Arg.Any<Guid>(), Arg.Any<WorkflowFire?>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(),
                Arg.Any<Guid?>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var observation = WorkflowRunObservationScope.Consume();
                lock (_runs)
                {
                    _runs.Add(new RunSeen(
                        call.ArgAt<Guid>(0),
                        call.ArgAt<IReadOnlyDictionary<string, object?>?>(2)?.GetValueOrDefault("Room")?.ToString(),
                        observation?.RecordLogEntries ?? false));
                }
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            });

        var wakeSource = TestWakeSource.Over(new WorkflowParkedWait(
            Guid.NewGuid(), Guid.NewGuid(), WorkflowSuspensionKind.WaitForTrigger,
            new HashSet<string>(StringComparer.Ordinal) { WorkflowDependencyKeys.TriggerIdPrefix + _triggerId },
            Now));
        _wakeSubscription = wakeSource.Subscribe((_, _) =>
        {
            Interlocked.Increment(ref _wakes);
            return Task.CompletedTask;
        });

        _dispatcher = TestTriggerRunDispatcher.Unstarted();
        _registry = new TriggerPluginRegistry([_pulse, _beat, _deviceEvent, _plugin, new StateChangeTriggerPluginFactory(_feed)], []);
        _runner = new TriggerSyncRunner(
            scopes, _registry,
            _engine, _reloader, new SafeModeState(false, null), NullLogger<TriggerSyncRunner>.Instance, _dispatcher,
            wakeSource, TestTriggerSync.Gate(scopes),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopes), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());
    }

    [Fact]
    public async Task Unknown_plugin_device_id_does_not_disarm_its_trigger()
    {
        _db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), _automationId, "PluginCustom",
            $$"""{"deviceId":"{{Guid.NewGuid()}}"}""", true, Now));
        await _db.SaveChangesAsync();

        await _runner.RunCycleAsync(CancellationToken.None);

        _plugin.Armed.Should().ContainSingle();
    }

    public async ValueTask DisposeAsync()
    {
        _wakeSubscription.Dispose();
        await _runner.StopLeaderOwnedTriggersAsync();
        await _runner.StopFeedDrivenTriggersAsync();
        await _dispatcher.StopAndDisposeAsync();
        await _db.DisposeAsync();
    }

    [Theory]
    [InlineData("workflow")]
    [InlineData("inputs")]
    [InlineData("debug")]
    public async Task An_edit_to_what_a_fire_runs_keeps_the_plugin_and_its_next_fire_runs_the_edit(string edit)
    {
        await _dispatcher.StartAsync(CancellationToken.None);
        await _runner.RunCycleAsync(CancellationToken.None);
        var armed = _pulse.Armed.Single();

        Edit(edit);
        await _runner.RunCycleAsync(CancellationToken.None);

        _pulse.Armed.Should().ContainSingle($"a new {edit} changes nothing the plugin was built from")
            .Which.IsRunning.Should().BeTrue();
        await armed.FireAsync();
        await _dispatcher.RunsFinishedAsync();
        Runs().Should().ContainSingle().Which.Should().Be(RunNow());
    }

    [Theory]
    [InlineData("configuration", "Pulse")]
    [InlineData("type", "Beat")]
    public async Task An_edit_to_what_the_plugin_is_built_from_re_arms_it(string edit, string rearmedType)
    {
        await _dispatcher.StartAsync(CancellationToken.None);
        await _runner.RunCycleAsync(CancellationToken.None);
        var first = _pulse.Armed.Single();

        Edit(edit);
        await _runner.RunCycleAsync(CancellationToken.None);

        first.IsRunning.Should().BeFalse("the plugin built from the old row is stopped");
        var rearmed = (rearmedType == "Pulse" ? _pulse : _beat).Armed.Last();
        rearmed.Should().NotBeSameAs(first);
        rearmed.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task An_armed_trigger_whose_type_is_no_longer_registered_is_stopped_on_the_next_cycle()
    {
        await _runner.RunCycleAsync(CancellationToken.None);
        var armed = _pulse.Armed.Should().ContainSingle().Subject;

        _registry.Unregister("Pulse");
        await _runner.RunCycleAsync(CancellationToken.None);

        armed.IsRunning.Should().BeFalse("an uninstalled trigger type must not keep deciding when the automation runs");
    }

    [Fact]
    public async Task An_edit_to_nothing_the_trigger_uses_leaves_it_armed()
    {
        await _dispatcher.StartAsync(CancellationToken.None);
        await _runner.RunCycleAsync(CancellationToken.None);

        Edit("name");
        await _runner.RunCycleAsync(CancellationToken.None);

        _pulse.Armed.Should().ContainSingle().Which.IsRunning.Should().BeTrue();
    }

    [Theory]
    [InlineData("workflow")]
    [InlineData("inputs")]
    [InlineData("debug")]
    public async Task A_fire_queued_before_an_edit_to_what_it_runs_runs_with_the_edit(string edit)
    {
        await _runner.RunCycleAsync(CancellationToken.None);
        await _pulse.Armed.Single().FireAsync();

        Edit(edit);
        await _dispatcher.StartAsync(CancellationToken.None);
        await _dispatcher.RunsFinishedAsync();

        Runs().Should().ContainSingle("the event matched the plugin the rows still describe")
            .Which.Should().Be(RunNow());
    }

    [Theory]
    [InlineData("configuration")]
    [InlineData("type")]
    public async Task A_fire_queued_before_an_edit_to_what_the_plugin_is_built_from_runs_nothing(string edit)
    {
        await _runner.RunCycleAsync(CancellationToken.None);
        await _pulse.Armed.Single().FireAsync();

        Edit(edit);
        await _dispatcher.StartAsync(CancellationToken.None);
        await _dispatcher.RunsFinishedAsync();

        Runs().Should().BeEmpty("the event answered a configuration the automation no longer has");
    }

    [Fact]
    public async Task A_stale_plugin_wakes_no_parked_run_and_the_re_armed_one_does()
    {
        await _dispatcher.StartAsync(CancellationToken.None);
        await _runner.RunCycleAsync(CancellationToken.None);
        var stale = _pulse.Armed.Single();

        Edit("configuration");
        await stale.FireAsync();
        await _dispatcher.RunsFinishedAsync();
        Volatile.Read(ref _wakes).Should().Be(0, "a wait on this trigger now waits for the new configuration");

        await _runner.RunCycleAsync(CancellationToken.None);
        await _pulse.Armed.Last().FireAsync();
        await _dispatcher.RunsFinishedAsync();
        Volatile.Read(ref _wakes).Should().Be(1);
    }

    [Theory]
    [InlineData("workflow")]
    [InlineData("inputs")]
    [InlineData("debug")]
    public async Task A_state_change_trigger_fires_on_the_first_edge_after_an_edit_to_what_it_runs(string edit)
    {
        await _dispatcher.StartAsync(CancellationToken.None);
        _db.LogicalDevices.Add(new LogicalDevice(
            _deviceId, "Switch", "Porch switch", null,
            new DeviceSource(Guid.NewGuid(), "porch-switch", "Switch", null, Now), Now));
        _db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), _automationId, "StateChange",
            $$"""{"deviceId":"{{_deviceId}}","canonicalCapabilityKey":"{{WatchedKey}}","toValue":"true"}""", true, Now));
        await _db.SaveChangesAsync();
        await _runner.RunCycleAsync(CancellationToken.None);
        await PublishAsync("false");

        Edit(edit);
        await _runner.RunCycleAsync(CancellationToken.None);
        await PublishAsync("true");
        await _dispatcher.RunsFinishedAsync();

        Runs().Should().ContainSingle("the plugin kept the value it had seen, so the switch turning on is an edge")
            .Which.Should().Be(RunNow());
    }

    [Theory]
    [InlineData("workflow")]
    [InlineData("inputs")]
    [InlineData("debug")]
    public async Task When_the_rows_cannot_be_read_a_fire_runs_what_the_last_cycle_read(string edit)
    {
        await _dispatcher.StartAsync(CancellationToken.None);
        await _runner.RunCycleAsync(CancellationToken.None);
        Edit(edit);
        await _runner.RunCycleAsync(CancellationToken.None);
        var expected = RunNow();

        _databaseAway = true;
        await _pulse.Armed.Single().FireAsync();
        await _dispatcher.RunsFinishedAsync();
        _databaseAway = false;

        Runs().Should().ContainSingle("a transient read failure must not silence the home").Which.Should().Be(expected);
    }

    [Fact]
    public async Task A_sync_request_arms_a_new_trigger_long_before_the_backstop()
    {
        using var stop = new CancellationTokenSource();
        var loop = Task.Run(() => _runner.RunSyncLoopAsync(TriggerLoop.Leader, TimeSpan.FromHours(1), stop.Token));
        await WaitUntilAsync(() => _pulse.Armed.Count == 1, "the first cycle arms the seeded trigger");

        _db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), _automationId, "Pulse", "{\"n\":2}", true, Now));
        await _db.SaveChangesAsync();
        _reloader.RequestSyncHere();

        await WaitUntilAsync(() => _pulse.Armed.Count == 2, "the request wakes the loop an hour early");
        await stop.CancelAsync();
        await loop.WaitAsync(Patience);
    }

    [Fact]
    public async Task A_trigger_is_disarmed_on_the_cycle_after_its_device_is_removed()
    {
        var device = new LogicalDevice(
            _deviceId, "Switch", "Porch switch", null,
            new DeviceSource(Guid.NewGuid(), "porch-switch", "Switch", null, Now), Now);
        _db.LogicalDevices.Add(device);
        _db.AutomationTriggers.Add(new AutomationTrigger(
            Guid.NewGuid(), _automationId, "DeviceEvent", $$"""{"deviceId":"{{_deviceId}}"}""", true, Now));
        await _db.SaveChangesAsync();

        await _runner.RunCycleAsync(CancellationToken.None);
        var armed = _deviceEvent.Armed.Single();
        armed.IsRunning.Should().BeTrue();

        _db.LogicalDevices.Remove(device);
        await _db.SaveChangesAsync();
        await _runner.RunCycleAsync(CancellationToken.None);

        armed.IsRunning.Should().BeFalse("the next sync sees that its referenced logical device is gone");
    }

    private List<RunSeen> Runs()
    {
        lock (_runs) return [.. _runs];
    }

    private RunSeen RunNow()
    {
        var automation = _db.Automations.AsNoTracking().Single(a => a.Id == _automationId);
        var room = System.Text.Json.JsonElement.Parse(automation.InputParametersJson!).GetProperty("Room");
        return new RunSeen(automation.WorkflowId, room.GetString(), automation.IsDebugMode);
    }

    private Task PublishAsync(string isOn) =>
        _feed.PublishAsync(new DeviceStateSnapshot(_deviceId, $"ext-{_deviceId:N}", null, Now)
        {
            CanonicalState = new Dictionary<string, string?> { [WatchedKey] = isOn },
        });

    private void Edit(string what)
    {
        var automation = _db.Automations.Single(a => a.Id == _automationId);
        var trigger = _db.AutomationTriggers.Single(t => t.Id == _triggerId);
        switch (what)
        {
            case "workflow":
                automation.Update(automation.Name, null, Guid.NewGuid(), automation.InputParametersJson, Now);
                break;
            case "inputs":
                automation.Update(automation.Name, null, automation.WorkflowId, "{\"Room\":\"attic\"}", Now);
                break;
            case "debug":
                automation.SetDebugMode(true, Now);
                break;
            case "configuration":
                trigger.Update("Pulse", "{\"n\":1}");
                break;
            case "type":
                trigger.Update("Beat", "{}");
                break;
            case "name":
                automation.Update("Front porch", "renamed", automation.WorkflowId, automation.InputParametersJson, Now);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(what), what, null);
        }
        _db.SaveChanges();
    }

    private static Task WaitUntilAsync(Func<bool> condition, string because) =>
        Spin.UntilAsync(condition, Patience, because);

    private sealed record RunSeen(Guid WorkflowId, string? Room, bool Debug);

    private sealed class Feed : IDeviceStateFeed
    {
        private readonly List<Func<DeviceStateSnapshot, CancellationToken, Task>> _handlers = [];

        public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
        {
            lock (_handlers) _handlers.Add(handler);
        }

        public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
        {
            lock (_handlers) _handlers.Remove(handler);
        }

        public async Task PublishAsync(DeviceStateSnapshot snapshot)
        {
            Func<DeviceStateSnapshot, CancellationToken, Task>[] handlers;
            lock (_handlers) handlers = [.. _handlers];
            foreach (var handler in handlers)
            {
                await handler(snapshot, CancellationToken.None);
            }
        }
    }

    private sealed class RecordingFactory(string triggerTypeId) : ITriggerPluginFactory
    {
        private readonly List<RecordingPlugin> _armed = [];

        public List<RecordingPlugin> Armed
        {
            get { lock (_armed) return [.. _armed.Where(plugin => plugin.Context is not null)]; }
        }

        public string TriggerTypeId { get; } = triggerTypeId;
        public string DisplayName => TriggerTypeId;
        public string Description => TriggerTypeId;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config)
        {
            var plugin = new RecordingPlugin();
            lock (_armed) _armed.Add(plugin);
            return plugin;
        }
    }

    private sealed class RecordingPlugin : ITriggerPlugin
    {
        public TriggerContext? Context { get; private set; }
        public bool IsRunning { get; private set; }

        public Task FireAsync() => Context!.FireAsync(null, null, CancellationToken.None);

        public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
        {
            Context = context;
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            IsRunning = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
