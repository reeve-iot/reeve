using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Tests.Automations.Matching;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class BuiltInTriggerTypeCatalogueTests
{
    public static TheoryData<string> Types() => new(
        BuiltInTriggerTypes.StateChange,
        BuiltInTriggerTypes.DeviceEvent,
        BuiltInTriggerTypes.GeofenceEnter,
        BuiltInTriggerTypes.GeofenceLeave,
        BuiltInTriggerTypes.Cron,
        BuiltInTriggerTypes.Sun,
        BuiltInTriggerTypes.Webhook,
        BuiltInTriggerTypes.CameraObjectDetected,
        BuiltInTriggerTypes.CameraSoundDetected,
        BuiltInTriggerTypes.CameraMotion,
        BuiltInTriggerTypes.CameraPlateRecognized);

    [Fact]
    public void Exactly_the_types_an_automation_can_use_are_described_each_once()
    {
        BuiltInTriggerTypeCatalogue.All.Select(type => type.Id).Should().BeEquivalentTo(Types().Select(row => row.Data));
        BuiltInTriggerTypeCatalogue.All.Select(type => type.Id).Should()
            .OnlyHaveUniqueItems().And.OnlyContain(id => BuiltInTriggerTypes.Exists(id));
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void A_type_and_each_of_its_fields_can_be_shown_in_the_editor(string typeId)
    {
        var type = BuiltInTriggerTypeCatalogue.Find(typeId)!;

        type.DisplayName.Should().NotBeNullOrWhiteSpace();
        type.Description.Should().NotBeNullOrWhiteSpace();
        type.ConfigurationSchema.Select(field => field.Name).Should().OnlyHaveUniqueItems();
        type.ConfigurationSchema.Should().OnlyContain(field =>
            !string.IsNullOrWhiteSpace(field.Label) && !string.IsNullOrWhiteSpace(field.Description));
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void Every_payload_field_is_addressable_from_an_expression_and_shadows_no_reserved_name(string typeId)
    {
        var fields = BuiltInTriggerTypeCatalogue.Find(typeId)!.FirePayloadSchema;

        fields.Select(field => field.Name).Should().OnlyHaveUniqueItems()
            .And.NotIntersectWith(TriggerPayloadField.ReservedNames);
        foreach (var field in fields)
        {
            field.Name.Should().MatchRegex("^[A-Za-z_][A-Za-z0-9_]*$",
                $"'{field.Name}' on {typeId} must be reachable as ${{trigger.{field.Name}}}");
            field.Type.Should().NotBeNullOrWhiteSpace();
            field.Description.Should().NotBeNullOrWhiteSpace();
        }
    }

    [Theory]
    [InlineData(BuiltInTriggerTypes.StateChange, "toValue")]
    [InlineData(BuiltInTriggerTypes.DeviceEvent, "deviceId")]
    [InlineData(BuiltInTriggerTypes.CameraObjectDetected, "deviceId")]
    [InlineData(BuiltInTriggerTypes.CameraSoundDetected, "deviceId")]
    [InlineData(BuiltInTriggerTypes.CameraMotion, "deviceId")]
    [InlineData(BuiltInTriggerTypes.CameraPlateRecognized, "deviceId")]
    [InlineData(BuiltInTriggerTypes.Cron, "cronExpression")]
    [InlineData(BuiltInTriggerTypes.Sun, "event")]
    [InlineData(BuiltInTriggerTypes.Webhook, "webhookId")]
    [InlineData(BuiltInTriggerTypes.GeofenceEnter)]
    [InlineData(BuiltInTriggerTypes.GeofenceLeave)]
    public void Only_what_a_trigger_cannot_work_without_is_required(string typeId, params string[] required)
    {
        BuiltInTriggerTypeCatalogue.Find(typeId)!.ConfigurationSchema
            .Where(field => field.Required).Select(field => field.Name).Should().Equal(required);
    }

    [Theory]
    [InlineData(BuiltInTriggerTypes.DeviceEvent, DeviceEventTypeTokens.ButtonSingleClick)]
    [InlineData(BuiltInTriggerTypes.CameraObjectDetected, DeviceEventTypeTokens.CameraObjectDetected)]
    [InlineData(BuiltInTriggerTypes.CameraSoundDetected, DeviceEventTypeTokens.CameraSoundDetected)]
    [InlineData(BuiltInTriggerTypes.CameraMotion, DeviceEventTypeTokens.CameraMotionStarted)]
    [InlineData(BuiltInTriggerTypes.CameraPlateRecognized, DeviceEventTypeTokens.CameraPlateRecognized)]
    public void A_fire_carries_exactly_the_payload_fields_its_type_describes(string typeId, string eventType)
    {
        var device = Guid.NewGuid();
        var index = AutomationTriggerIndex.Build(
            AutomationView.StateOf((typeId, $$"""{"deviceId":"{{device}}","matchMode":"any"}""")),
            NullLogger<AutomationTriggerIndex>.Instance);
        var report = new DeviceEventSnapshot(
            device, eventType, new DeviceEventPayload(ObjectClass: "person") { SoundClass = "bark", Plate = "WX12345", EventId = "e-1" },
            DateTimeOffset.UnixEpoch);

        var match = index.OnDeviceEvent(device).Should().ContainSingle().Subject.Matcher.Match(report)!;

        match.Payload!.Keys.Should().BeEquivalentTo(
            BuiltInTriggerTypeCatalogue.Find(typeId)!.FirePayloadSchema.Select(field => field.Name));
    }

    [Fact]
    public void A_type_is_found_whatever_the_casing_of_its_id()
    {
        BuiltInTriggerTypeCatalogue.Find("statechange")!.Id.Should().Be(BuiltInTriggerTypes.StateChange);
        BuiltInTriggerTypeCatalogue.Find("Unknown").Should().BeNull();
    }
}
