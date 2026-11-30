using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Triggers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class TriggerSetSatisfiabilityTests
{
    private static readonly TriggerStateConditionRegistry Conditions =
        new([new StateChangeStateCondition(Substitute.For<IServiceScopeFactory>())]);

    private static string StateConfig(string @operator = "lt", string toValue = "20") =>
        JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["deviceId"] = Guid.NewGuid().ToString(),
            ["canonicalCapabilityKey"] = "sensor.temperature",
            ["operator"] = @operator,
            ["toValue"] = toValue,
        });

    [Fact]
    public void An_any_match_set_is_never_refused()
    {
        TriggerSetSatisfiability.DescribeRefusal(
            Conditions,
            AutomationTriggerMatchMode.Any,
            [("DeviceEvent", "{}"), ("Webhook", "{}"), ("Cron", "{}")])
            .Should().BeNull();
    }

    [Fact]
    public void An_all_match_set_of_states_is_accepted()
    {
        TriggerSetSatisfiability.DescribeRefusal(
            Conditions,
            AutomationTriggerMatchMode.All,
            [("StateChange", StateConfig()), ("StateChange", StateConfig("lt", "10"))])
            .Should().BeNull();
    }

    [Fact]
    public void An_all_match_set_with_ONE_event_is_accepted()
    {
        TriggerSetSatisfiability.DescribeRefusal(
            Conditions,
            AutomationTriggerMatchMode.All,
            [("DeviceEvent", "{}"), ("StateChange", StateConfig())])
            .Should().BeNull();
    }

    [Fact]
    public void An_all_match_set_with_TWO_events_is_refused_and_names_them()
    {
        var refusal = TriggerSetSatisfiability.DescribeRefusal(
            Conditions,
            AutomationTriggerMatchMode.All,
            [("DeviceEvent", "{}"), ("Webhook", "{}"), ("StateChange", StateConfig())]);

        refusal.Should().NotBeNull();
        refusal.Should().Contain("DeviceEvent").And.Contain("Webhook");
        refusal.Should().NotContain("StateChange");
    }

    [Fact]
    public void A_state_change_carrying_a_fromValue_counts_as_an_event()
    {
        var configurationJson = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["deviceId"] = Guid.NewGuid().ToString(),
            ["canonicalCapabilityKey"] = "lock.lockState",
            ["fromValue"] = "locked",
            ["toValue"] = "unlocked",
        });

        TriggerSetSatisfiability.DescribeRefusal(
            Conditions,
            AutomationTriggerMatchMode.All,
            [("StateChange", configurationJson), ("StateChange", StateConfig())])
            .Should().BeNull();

        TriggerSetSatisfiability.DescribeRefusal(
            Conditions,
            AutomationTriggerMatchMode.All,
            [("StateChange", configurationJson), ("DeviceEvent", "{}")])
            .Should().NotBeNull();
    }

    [Fact]
    public void An_all_match_set_of_one_is_accepted_whatever_it_holds()
    {
        TriggerSetSatisfiability.DescribeRefusal(
            Conditions, AutomationTriggerMatchMode.All, [("Webhook", "{}")])
            .Should().BeNull();
    }

    [Fact]
    public void A_trigger_type_with_no_condition_is_an_event()
    {
        TriggerSetSatisfiability.DescribesState(Conditions, "Cron", "{}").Should().BeFalse();
        TriggerSetSatisfiability.DescribesState(Conditions, "StateChange", StateConfig()).Should().BeTrue();
    }

    [Fact]
    public void Malformed_configuration_json_is_not_a_state()
    {
        TriggerSetSatisfiability.DescribesState(Conditions, "StateChange", "{not json").Should().BeFalse();
    }
}
