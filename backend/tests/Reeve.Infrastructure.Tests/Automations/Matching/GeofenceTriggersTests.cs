using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Automations.Reconciling;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Matching;

public sealed class GeofenceTriggersTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Zone = Guid.NewGuid();
    private static readonly DateTimeOffset CapturedAt = new(2026, 5, 4, 8, 30, 0, TimeSpan.Zero);

    private static (AutomationState State, TriggerRow Trigger) One(string type, string configuration = "{}")
    {
        var (state, triggers) = Many((type, configuration));
        return (state, triggers[0]);
    }

    private static (AutomationState State, IReadOnlyList<TriggerRow> Triggers) Many(
        params (string Type, string Configuration)[] definitions)
    {
        var automations = definitions
            .Select(_ => new AutomationRow(Guid.NewGuid(), "Auto", true, Guid.NewGuid(), null, false, Owner, AutomationTriggerMatchMode.Any))
            .ToList();
        var triggers = definitions
            .Select((definition, index) => new TriggerRow(
                Guid.NewGuid(), automations[index].Id, definition.Type, definition.Configuration, true))
            .ToList();
        return (AutomationState.Build(automations, triggers), triggers);
    }

    private static IReadOnlyList<AutomationFire> Fires(AutomationState state, Guid userId, params ZoneCrossing[] crossings) =>
        GeofenceTriggers.FiresOf(state, userId, crossings, CapturedAt);

    private static string OfZone(Guid zone) => $$"""{"geofenceId":"{{zone}}"}""";

    [Theory]
    [InlineData("GeofenceEnter", true, 1)]
    [InlineData("GeofenceEnter", false, 0)]
    [InlineData("GeofenceLeave", false, 1)]
    [InlineData("GeofenceLeave", true, 0)]
    [InlineData("geofenceenter", true, 1)]
    [InlineData("GEOFENCELEAVE", false, 1)]
    [InlineData("StateChange", true, 0)]
    [InlineData("Cron", false, 0)]
    public void A_crossing_starts_the_geofence_triggers_of_its_direction(string type, bool entered, int expected)
    {
        var (state, _) = One(type);

        Fires(state, Owner, new ZoneCrossing(Zone, entered)).Should().HaveCount(expected);
    }

    [Fact]
    public void A_crossing_by_somebody_else_starts_nothing()
    {
        var (state, _) = One(BuiltInTriggerTypes.GeofenceEnter);

        Fires(state, Guid.NewGuid(), new ZoneCrossing(Zone, true)).Should().BeEmpty();
    }

    [Fact]
    public void A_configured_user_must_be_the_owner_whoever_reports()
    {
        var other = Guid.NewGuid();
        var (state, _) = One(BuiltInTriggerTypes.GeofenceEnter, $$"""{"userId":"{{other}}"}""");

        Fires(state, other, new ZoneCrossing(Zone, true)).Should().BeEmpty();
        Fires(state, Owner, new ZoneCrossing(Zone, true)).Should().BeEmpty();
    }

    [Fact]
    public void A_configured_user_that_is_the_owner_changes_nothing()
    {
        var (state, _) = One(BuiltInTriggerTypes.GeofenceEnter, $$"""{"userId":"{{Owner}}"}""");

        Fires(state, Owner, new ZoneCrossing(Zone, true)).Should().ContainSingle();
    }

    [Fact]
    public void A_trigger_of_one_zone_ignores_the_others()
    {
        var (state, _) = One(BuiltInTriggerTypes.GeofenceEnter, OfZone(Zone));

        Fires(state, Owner, new ZoneCrossing(Guid.NewGuid(), true)).Should().BeEmpty();
        Fires(state, Owner, new ZoneCrossing(Guid.NewGuid(), true), new ZoneCrossing(Zone, true))
            .Should().ContainSingle();
    }

    [Fact]
    public void The_direction_and_the_zone_must_be_those_of_the_same_crossing()
    {
        var (state, _) = One(BuiltInTriggerTypes.GeofenceEnter, OfZone(Zone));

        Fires(state, Owner, new ZoneCrossing(Zone, false), new ZoneCrossing(Guid.NewGuid(), true)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"geofenceId":""}""")]
    [InlineData("""{"geofenceId":"00000000-0000-0000-0000-000000000000"}""")]
    public void A_trigger_without_a_zone_starts_once_however_many_zones_one_report_crosses(string configuration)
    {
        var (state, _) = One(BuiltInTriggerTypes.GeofenceEnter, configuration);

        Fires(state, Owner, new ZoneCrossing(Zone, true), new ZoneCrossing(Guid.NewGuid(), true))
            .Should().ContainSingle();
    }

    [Fact]
    public void A_report_that_crossed_nothing_starts_nothing()
    {
        var (state, _) = One(BuiltInTriggerTypes.GeofenceEnter);

        Fires(state, Owner).Should().BeEmpty();
    }

    [Fact]
    public void An_unreadable_configuration_is_skipped_and_the_others_still_start()
    {
        var (state, triggers) = Many(
            (BuiltInTriggerTypes.GeofenceEnter, "not json"),
            (BuiltInTriggerTypes.GeofenceEnter, "[1]"),
            (BuiltInTriggerTypes.GeofenceEnter, "{}"));

        Fires(state, Owner, new ZoneCrossing(Zone, true))
            .Should().ContainSingle().Which.TriggerId.Should().Be(triggers[2].Id);
    }

    [Fact]
    public void A_fire_names_the_trigger_and_the_capture_time_and_carries_nothing_else()
    {
        var (state, trigger) = One(BuiltInTriggerTypes.GeofenceEnter, OfZone(Zone));

        Fires(state, Owner, new ZoneCrossing(Zone, true)).Should().Equal(new AutomationFire(
            trigger.AutomationId,
            trigger.Id,
            trigger.TriggerTypeId,
            trigger.ConfigurationJson,
            CapturedAt,
            Payload: null,
            FiringDeviceId: null,
            Interval: null));
    }
}
