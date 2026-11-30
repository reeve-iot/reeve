using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class FirePayloadSchemaTests
{
    private sealed class DeclaresNothingFactory : ITriggerPluginFactory
    {
        public string TriggerTypeId => "DeclaresNothing";
        public string DisplayName => "Declares Nothing";
        public string Description => "A trigger type that reports no fire payload.";
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) =>
            throw new NotSupportedException("Schema-only fixture.");
    }

    [Fact]
    public void A_factory_that_declares_nothing_gets_the_empty_schema_for_free()
    {
        ITriggerPluginFactory factory = new DeclaresNothingFactory();

        factory.FirePayloadSchema.Should().BeEmpty();
    }

    [Fact]
    public void The_reserved_names_are_the_two_the_host_sets_last()
        => TriggerPayloadField.ReservedNames.Should().BeEquivalentTo(new[] { "id", "firedAt" });

    [Fact]
    public void The_contract_and_the_engine_agree_on_which_names_are_reserved()
    {
        TriggerPayloadField.ReservedNames.Should().BeEquivalentTo(TriggerEnvelope.ReservedKeys);
        TriggerPayloadField.ReservedId.Should().Be(TriggerEnvelope.IdKey);
        TriggerPayloadField.ReservedFiredAt.Should().Be(TriggerEnvelope.FiredAtKey);
    }

    [Fact]
    public void The_device_event_trigger_declares_what_it_actually_sends()
    {
        var factory = new DeviceEventTriggerPluginFactory(
            Substitute.For<IDeviceEventFeed>(), NullLogger<DeviceEventTriggerPlugin>.Instance);

        factory.FirePayloadSchema.Select(f => f.Name).Should().BeEquivalentTo(
            new[] { "deviceId", "eventType", "eventId", "buttonIndex", "clickCount", "sceneId" });
    }

    [Theory]
    [MemberData(nameof(EveryInTreeFactory))]
    public void No_declared_field_can_shadow_a_reserved_key(ITriggerPluginFactory factory)
    {
        factory.FirePayloadSchema.Select(f => f.Name)
            .Should().NotIntersectWith(TriggerPayloadField.ReservedNames);
    }

    [Theory]
    [MemberData(nameof(EveryInTreeFactory))]
    public void Every_declared_field_is_addressable_from_an_expression(ITriggerPluginFactory factory)
    {
        foreach (var field in factory.FirePayloadSchema)
        {
            field.Name.Should().MatchRegex("^[A-Za-z_][A-Za-z0-9_]*$",
                $"'{field.Name}' on {factory.TriggerTypeId} must be reachable as ${{trigger.{field.Name}}}");
            field.Type.Should().NotBeNullOrWhiteSpace();
            field.Description.Should().NotBeNullOrWhiteSpace();
        }
    }

    public static IEnumerable<object[]> EveryInTreeFactory() =>
    [
        [new DeviceEventTriggerPluginFactory(Substitute.For<IDeviceEventFeed>(), NullLogger<DeviceEventTriggerPlugin>.Instance)],
        [new WebhookTriggerPluginFactory(Substitute.For<IWebhookTriggerService>())],

        [new CameraObjectDetectedTriggerPluginFactory(Substitute.For<IDeviceEventFeed>(), new FakeCooldownGate())],
        [new CameraPlateRecognizedTriggerPluginFactory(Substitute.For<IDeviceEventFeed>())],
        [new CameraSoundDetectedTriggerPluginFactory(Substitute.For<IDeviceEventFeed>(), new FakeCooldownGate())],
    ];
}
