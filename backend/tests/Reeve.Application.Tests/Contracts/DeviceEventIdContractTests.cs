using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.PluginAbstractions;

namespace Reeve.Application.Tests.Contracts;

public sealed class DeviceEventIdContractTests
{
    [Theory]
    [InlineData(typeof(DeviceEventPayload))]
    [InlineData(typeof(DeviceEventLogResponse))]
    public void EventId_is_an_init_string_member(Type contract)
    {
        var property = contract.GetProperty("EventId", BindingFlags.Public | BindingFlags.Instance);

        property.Should().NotBeNull($"{contract.Name} must carry the producer's identifier for the event");
        property!.PropertyType.Should().Be<string>();

        var setter = property.SetMethod;
        setter.Should().NotBeNull("an init property still has a setter");

        setter!.ReturnParameter.GetRequiredCustomModifiers()
            .Should().Contain(typeof(IsExternalInit),
                $"{contract.Name}.EventId must be init-only — a plain setter is the same binary break as renaming it");
    }

    [Theory]
    [InlineData(typeof(DeviceEventPayload))]
    [InlineData(typeof(DeviceEventLogResponse))]
    public void EventId_is_not_a_primary_constructor_parameter(Type contract)
    {
        foreach (var ctor in contract.GetConstructors())
        {
            ctor.GetParameters().Select(p => p.Name)
                .Should().NotContain("EventId",
                    $"{contract.Name}.EventId must be an init property on the record body, not a ctor parameter");
        }
    }

    [Fact]
    public void The_feed_snapshot_reports_the_payloads_event_id()
    {
        var snapshot = new DeviceEventSnapshot(
            Guid.NewGuid(),
            DeviceEventTypeTokens.CameraObjectDetected,
            new DeviceEventPayload(ObjectClass: "person") { EventId = "1755031234.567-abcd" },
            DateTimeOffset.UtcNow);

        snapshot.EventId.Should().Be("1755031234.567-abcd");
    }

    [Fact]
    public void A_snapshot_whose_producer_reports_no_event_id_says_so()
        => new DeviceEventSnapshot(
                Guid.NewGuid(), DeviceEventTypeTokens.ButtonSingleClick,
                new DeviceEventPayload(ButtonIndex: 0), DateTimeOffset.UtcNow)
            .EventId.Should().BeNull();
}
