using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class AutomationTriggerMatchGateTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-10T10:00:00Z");

    [Fact]
    public async Task An_any_match_automation_runs_without_consulting_anything()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.Any);
        var firing = world.AddTrigger("DeviceEvent");
        world.AddTrigger("StateChange");
        world.Save();

        world.Condition.Answer = false;

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().NotBeNull();
        world.Condition.Calls.Should().Be(0);
    }

    [Fact]
    public async Task An_all_match_automation_runs_when_every_sibling_holds()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.All);
        var firing = world.AddTrigger("StateChange");
        world.AddTrigger("StateChange");
        world.AddTrigger("StateChange");
        world.Save();

        world.Condition.Answer = true;

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().NotBeNull();
        world.Condition.Calls.Should().Be(2);
    }

    [Fact]
    public async Task An_all_match_automation_does_not_run_when_a_sibling_does_not_hold()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.All);
        var firing = world.AddTrigger("StateChange");
        world.AddTrigger("StateChange");
        world.Save();

        world.Condition.Answer = false;

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().BeNull();
        await world.AuditWriter.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task A_sibling_that_cannot_be_evaluated_holds_the_run_back()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.All);
        var firing = world.AddTrigger("StateChange");
        world.AddTrigger("StateChange");
        world.Save();

        world.Condition.Answer = null;

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task An_event_sibling_holds_the_run_back_because_it_has_no_state()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.All);
        var firing = world.AddTrigger("StateChange");
        world.AddTrigger("Webhook");
        world.Save();

        world.Condition.Answer = true;

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task A_pulse_firing_while_the_state_holds_starts_the_run()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.All);
        var firing = world.AddTrigger("DeviceEvent");
        world.AddTrigger("StateChange");
        world.Save();

        world.Condition.Answer = true;

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().NotBeNull();
    }

    [Fact]
    public async Task An_all_match_automation_does_not_start_while_a_sibling_is_on_a_device_hidden_from_the_workflow_owner()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.All);
        var deviceId = Guid.NewGuid();
        var firing = world.AddTrigger("Cron");
        world.AddTrigger("StateChange", configurationJson: $$"""{"deviceId":"{{deviceId}}","toValue":"true"}""");
        world.Save();
        world.Condition.Answer = true;
        var workflowId = world.RunNow().WorkflowId;
        world.Owners.Hide(workflowId, deviceId);

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().BeNull("the run would tell the workflow the hidden device's state");
        world.Condition.Calls.Should().Be(0, "the hidden device's state is not read");

        world.Owners.Show(workflowId, deviceId);

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().NotBeNull("a sibling on a device the owner may view holds as before");
    }

    [Fact]
    public async Task An_all_match_automation_does_not_start_while_the_owner_lookup_for_its_device_siblings_fails()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.All);
        var firing = world.AddTrigger("Cron");
        world.AddTrigger("StateChange", configurationJson: $$"""{"deviceId":"{{Guid.NewGuid()}}","toValue":"true"}""");
        world.Save();
        world.Condition.Answer = true;
        world.Owners.DeviceSetLookupThrows = true;

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().BeNull("a sibling whose device access could not be read counts as not satisfied");
        world.Condition.Calls.Should().Be(0, "the device's state is not read while its access is unknown");

        world.Owners.DeviceSetLookupThrows = false;

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().NotBeNull("once the lookup answers, the sibling holds as before");
    }

    [Fact]
    public async Task A_disabled_sibling_is_not_part_of_the_predicate()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.All);
        var firing = world.AddTrigger("StateChange");
        world.AddTrigger("StateChange", enabled: false);
        world.Save();

        world.Condition.Answer = false;

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().NotBeNull();
        world.Condition.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(AutomationTriggerMatchMode.Any)]
    [InlineData(AutomationTriggerMatchMode.All)]
    public async Task An_automation_disabled_since_the_fire_does_not_run(AutomationTriggerMatchMode mode)
    {
        await using var world = World.Create(mode);
        var firing = world.AddTrigger("StateChange");
        world.Save();

        world.DisableAutomation();

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task A_firing_trigger_disabled_since_the_fire_does_not_start_a_run()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.Any);
        var firing = world.AddTrigger("StateChange", enabled: false);
        world.Save();

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task An_automation_or_trigger_deleted_since_the_fire_does_not_run()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.Any);
        var firing = world.AddTrigger("StateChange");
        world.Save();

        (await world.Gate.AdmitRunAsync(Guid.NewGuid(), firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().BeNull("the automation is gone");
        (await world.Gate.AdmitRunAsync(world.AutomationId, Guid.NewGuid(), world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().BeNull("the trigger that fired is gone");
    }

    [Theory]
    [InlineData("configuration")]
    [InlineData("type")]
    public async Task A_fire_from_a_plugin_built_before_an_edit_does_not_start_a_run_and_the_re_armed_one_does(string edit)
    {
        await using var world = World.Create(AutomationTriggerMatchMode.Any);
        var firing = world.AddTrigger("StateChange");
        world.Save();
        var stale = world.Armed(firing);

        world.Edit(firing, edit);

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, stale, world.LastKnown, CancellationToken.None))
            .Should().BeNull($"the {edit} the plugin was built from is no longer the trigger's");
        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().Be(world.RunNow(), "a plugin re-armed after the edit fires with what the rows say now");
    }

    [Theory]
    [InlineData("configuration")]
    [InlineData("type")]
    public async Task A_fire_matched_before_an_edit_does_not_start_a_run_and_one_matched_after_it_does(string edit)
    {
        await using var world = World.Create(AutomationTriggerMatchMode.Any);
        var firing = world.AddTrigger("StateChange");
        world.Save();
        var stale = world.Fire(firing);

        world.Edit(firing, edit);

        var subject = await world.Gate.LoadAsync(world.AutomationId, CancellationToken.None);
        (await world.Gate.AdmitRunAsync(stale, subject, CancellationToken.None)).Should().BeNull();
        (await world.Gate.AdmitRunAsync(world.Fire(firing), subject, CancellationToken.None)).Should().Be(world.RunNow());
    }

    [Theory]
    [InlineData("workflow")]
    [InlineData("inputs")]
    [InlineData("debug")]
    public async Task A_fire_after_an_edit_to_what_it_runs_starts_the_run_the_rows_describe_now(string edit)
    {
        await using var world = World.Create(AutomationTriggerMatchMode.Any);
        var firing = world.AddTrigger("StateChange");
        world.Save();
        var armed = world.Armed(firing);
        var before = world.RunNow();

        world.Edit(firing, edit);

        var run = await world.Gate.AdmitRunAsync(world.AutomationId, firing, armed, before, CancellationToken.None);
        run.Should().Be(world.RunNow(), $"the {edit} is read when the run is taken up");
        run.Should().NotBe(before);
    }

    [Fact]
    public async Task When_the_rows_cannot_be_read_the_run_starts_with_the_last_known_parameters()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(_ => throw new InvalidOperationException("the database is away"));
        var gate = new AutomationTriggerMatchGate(
            scopes, new TriggerStateConditionRegistry([]), Reeve.Tests.Shared.TestTriggerSync.NoRemovedDevices, Reeve.Tests.Shared.TestTriggerSync.EveryDeviceVisible, NullLogger<AutomationTriggerMatchGate>.Instance);
        var lastKnown = new AutomationRunParameters(Guid.NewGuid(), "{\"Room\":\"hall\"}", true);

        (await gate.AdmitRunAsync(Guid.NewGuid(), Guid.NewGuid(), new ArmedTriggerIdentity("StateChange", "{}"),
                lastKnown, CancellationToken.None))
            .Should().Be(lastKnown, "a transient read failure must not silence the home");
        (await gate.AllowsWakeAsync(Guid.NewGuid(), new ArmedTriggerIdentity("StateChange", "{}"), CancellationToken.None))
            .Should().BeTrue("a wake is let out on a failed read as a run is");
    }

    [Theory]
    [InlineData("configuration", false)]
    [InlineData("type", false)]
    [InlineData("workflow", true)]
    [InlineData("inputs", true)]
    [InlineData("debug", true)]
    [InlineData("name", true)]
    public async Task A_fire_wakes_parked_runs_only_while_its_plugin_matches_the_row(string edit, bool wakes)
    {
        await using var world = World.Create(AutomationTriggerMatchMode.Any);
        var firing = world.AddTrigger("StateChange");
        world.Save();
        var armed = world.Armed(firing);

        world.Edit(firing, edit);

        (await world.Gate.AllowsWakeAsync(firing, armed, CancellationToken.None)).Should().Be(wakes);
    }

    [Fact]
    public async Task A_disabled_or_deleted_trigger_or_automation_wakes_no_parked_run()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.Any);
        var firing = world.AddTrigger("StateChange");
        var off = world.AddTrigger("StateChange", enabled: false);
        world.Save();

        (await world.Gate.AllowsWakeAsync(firing, world.Armed(firing), CancellationToken.None)).Should().BeTrue();
        (await world.Gate.AllowsWakeAsync(off, world.Armed(off), CancellationToken.None)).Should().BeFalse();
        (await world.Gate.AllowsWakeAsync(Guid.NewGuid(), world.Armed(firing), CancellationToken.None)).Should().BeFalse();

        world.DisableAutomation();
        (await world.Gate.AllowsWakeAsync(firing, world.Armed(firing), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task An_automation_stopped_for_a_removed_device_does_not_run()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.Any);
        var firing = world.AddTrigger("StateChange");
        world.Save();

        world.RemovedDevices.Stops = true;

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().BeNull();
        world.RemovedDevices.Checked.Should().Equal(world.AutomationId);
    }

    [Fact]
    public async Task A_failed_removed_device_check_lets_the_run_start()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.Any);
        var firing = world.AddTrigger("StateChange");
        world.Save();

        world.RemovedDevices.Fails = true;

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, world.Armed(firing), world.LastKnown, CancellationToken.None))
            .Should().NotBeNull("a transient read failure must not silence the home");
    }

    [Fact]
    public async Task Renaming_the_automation_leaves_its_armed_triggers_firing()
    {
        await using var world = World.Create(AutomationTriggerMatchMode.Any);
        var firing = world.AddTrigger("StateChange");
        world.Save();
        var armed = world.Armed(firing);

        world.Edit(firing, "name");

        (await world.Gate.AdmitRunAsync(world.AutomationId, firing, armed, world.LastKnown, CancellationToken.None))
            .Should().NotBeNull("nothing the arm captured changed");
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly ReeveDbContext _db;

        public Guid AutomationId { get; }
        public StubCondition Condition { get; } = new();
        public StubRemovedDevices RemovedDevices { get; } = new();
        public Reeve.Tests.Shared.HidingOwnerDeviceView Owners { get; } = new();
        public IAuditWriter AuditWriter { get; } = Substitute.For<IAuditWriter>();
        public AutomationTriggerMatchGate Gate { get; }

        private World(ReeveDbContext db, Guid automationId)
        {
            _db = db;
            AutomationId = automationId;

            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(ReeveDbContext)).Returns(db);
            provider.GetService(typeof(IAuditWriter)).Returns(AuditWriter);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            var scopeFactory = Substitute.For<IServiceScopeFactory>();
            scopeFactory.CreateScope().Returns(scope);

            Gate = new AutomationTriggerMatchGate(
                scopeFactory,
                new TriggerStateConditionRegistry([Condition]),
                RemovedDevices, Owners, NullLogger<AutomationTriggerMatchGate>.Instance);
        }

        public static World Create(AutomationTriggerMatchMode matchMode)
        {
            var db = new ReeveDbContext(
                new DbContextOptionsBuilder<ReeveDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString())
                    .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                    .Options);

            var automationId = Guid.NewGuid();
            db.Automations.Add(new Automation(
                automationId, "Heating", null, Guid.NewGuid(), null, true, false, Guid.NewGuid(), Now,
                folderId: null, triggerMatchMode: matchMode));

            return new World(db, automationId);
        }

        public Guid AddTrigger(string triggerTypeId, bool enabled = true, string configurationJson = "{}")
        {
            var trigger = new AutomationTrigger(Guid.NewGuid(), AutomationId, triggerTypeId, configurationJson, enabled, Now);
            _db.AutomationTriggers.Add(trigger);
            return trigger.Id;
        }

        public void Save() => _db.SaveChanges();

        public ArmedTriggerIdentity Armed(Guid triggerId)
        {
            var trigger = _db.AutomationTriggers.AsNoTracking().SingleOrDefault(t => t.Id == triggerId);
            return trigger is null ? new ArmedTriggerIdentity("StateChange", "{\"none\":true}") : new ArmedTriggerIdentity(trigger.TriggerTypeId, trigger.ConfigurationJson);
        }

        public AutomationFire Fire(Guid triggerId) =>
            new(AutomationId, triggerId, Armed(triggerId).TriggerTypeId, Armed(triggerId).ConfigurationJson, Now, null, null, null);

        public AutomationRunParameters RunNow() =>
            _db.Automations.AsNoTracking().Where(a => a.Id == AutomationId)
                .Select(a => new AutomationRunParameters(a.WorkflowId, a.InputParametersJson, a.IsDebugMode)).Single();

        public AutomationRunParameters LastKnown { get; } = new(Guid.NewGuid(), null, false);

        public void Edit(Guid triggerId, string what)
        {
            var automation = _db.Automations.Single(a => a.Id == AutomationId);
            var trigger = _db.AutomationTriggers.Single(t => t.Id == triggerId);
            switch (what)
            {
                case "workflow":
                    automation.Update(automation.Name, null, Guid.NewGuid(), automation.InputParametersJson, Now);
                    break;
                case "inputs":
                    automation.Update(automation.Name, null, automation.WorkflowId, "{\"Room\":\"attic\"}", Now);
                    break;
                case "debug":
                    automation.SetDebugMode(!automation.IsDebugMode, Now);
                    break;
                case "configuration":
                    trigger.Update(trigger.TriggerTypeId, "{\"toValue\":\"true\"}");
                    break;
                case "type":
                    trigger.Update("DeviceEvent", trigger.ConfigurationJson);
                    break;
                case "name":
                    automation.Update("Renamed", "and described", automation.WorkflowId, automation.InputParametersJson, Now);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(what), what, null);
            }
            _db.SaveChanges();
        }

        public void DisableAutomation()
        {
            _db.Automations.Single(automation => automation.Id == AutomationId).SetEnabled(false, Now);
            _db.SaveChanges();
        }

        public async ValueTask DisposeAsync() => await _db.DisposeAsync();
    }

    private sealed class StubCondition : ITriggerStateCondition
    {
        public string TriggerTypeId => "StateChange";

        public bool? Answer { get; set; } = true;

        public int Calls { get; private set; }

        public bool DescribesState(IReadOnlyDictionary<string, string> config) => true;

        public ValueTask<bool?> IsSatisfiedAsync(
            IReadOnlyDictionary<string, string> config,
            CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(Answer);
        }
    }

    private sealed class StubRemovedDevices : IRemovedDeviceRunCheck
    {
        public bool Stops { get; set; }
        public bool Fails { get; set; }
        public List<Guid> Checked { get; } = [];

        public Task<bool> StoppedForRemovedDeviceAsync(Guid automationId, CancellationToken cancellationToken)
        {
            Checked.Add(automationId);
            return Fails ? throw new InvalidOperationException("the database is away") : Task.FromResult(Stops);
        }
    }
}
