using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Helpers;
using Xunit;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperDeviceReadingTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-18T10:00:00Z");
    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static CapabilityAvailabilityDescriptor Descriptor(params string[] keys) => new(
        CanonicalContracts.DeviceType.Light,
        [.. keys.Select(key => new CapabilityAvailability(key, KindOf(key), true, key))]);

    private static CapabilityKind KindOf(string key) => key switch
    {
        "light.isOn" => CapabilityKind.Toggle,
        "light.brightness" => CapabilityKind.Number,
        _ => CapabilityKind.OpenEnum,
    };

    private static void AttachState(DeviceSource source, object? typed, object? descriptor, string? raw)
    {
        var state = new DeviceCurrentState(
            source.Id,
            raw is null ? null : JsonDocument.Parse(raw),
            Now,
            Now,
            typed is null ? null : JsonSerializer.SerializeToDocument(typed, typed.GetType(), SinkOptions),
            descriptor is null ? null : JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options));
        typeof(DeviceSource).GetProperty(nameof(DeviceSource.CurrentState), BindingFlags.Public | BindingFlags.Instance)!
            .SetValue(source, state);
    }

    private static LogicalDevice Light(string name, string raw = "{\"temp\":21.5}", params string[] declared)
    {
        var source = new DeviceSource(Guid.NewGuid(), $"ext-{Guid.NewGuid():N}", "Light", "1.0", Now);
        var light = new CanonicalContracts.LightDevice(Guid.NewGuid(), source.ExternalId, name, Online: true, LastUpdateUtc: Now,
            IsOn: true, Brightness: 42);
        AttachState(source, light, Descriptor(declared), raw);
        return new LogicalDevice(Guid.NewGuid(), "Light", name, null, source, Now);
    }

    [Fact]
    public void The_reading_holds_the_declared_keys_the_canonical_values_and_the_raw_payload()
    {
        var reading = HelperDeviceReading.Of(Light("Lamp", declared: ["light.isOn", "light.brightness", "light.effect"]));

        reading.DeclaredKeys.Should().BeEquivalentTo("light.isOn", "light.brightness", "light.effect");
        reading.Values["light.isOn"]!.Toggle.Should().BeTrue();
        reading.Values["light.brightness"]!.Number.Should().Be(42);
        reading.Values["light.effect"].Should().BeNull();
        reading.Raw!.Value.GetProperty("temp").GetDouble().Should().Be(21.5);
    }

    [Fact]
    public void A_key_any_source_declares_is_declared_but_only_the_active_sources_state_gives_it_a_value()
    {
        var device = Light("Lamp", declared: ["light.isOn", "light.brightness"]);
        var spare = new DeviceSource(Guid.NewGuid(), "ext-spare", "Light", "1.0", Now);
        AttachState(spare, null, Descriptor("light.effect"), null);
        device.AttachSource(spare, Now);

        var reading = HelperDeviceReading.Of(device);

        reading.DeclaredKeys.Should().BeEquivalentTo("light.isOn", "light.brightness", "light.effect");
        reading.Values.ContainsKey("light.effect").Should().BeFalse();
        reading.Values["light.brightness"]!.Number.Should().Be(42);
    }

    [Fact]
    public void A_device_with_no_state_and_no_descriptor_declares_nothing_and_has_no_payload()
    {
        var source = new DeviceSource(Guid.NewGuid(), "ext-bare", "Light", "1.0", Now);
        var reading = HelperDeviceReading.Of(new LogicalDevice(Guid.NewGuid(), "Light", "Bare", null, source, Now));

        reading.DeclaredKeys.Should().BeEmpty();
        reading.Values.Should().BeEmpty();
        reading.Raw.Should().BeNull();
    }

    [Fact]
    public void The_scope_names_only_live_devices_and_not_a_name_two_of_them_share()
    {
        var unique = Light("Unique", declared: ["light.isOn"]);
        var retired = Light("Replaced", declared: ["light.isOn"]);
        typeof(LogicalDevice).GetProperty(nameof(LogicalDevice.RetiredAtUtc))!.SetValue(retired, Now);
        var devices = new[]
        {
            unique, retired, Light("Replaced", declared: ["light.isOn"]),
            Light("Twin", declared: ["light.isOn"]), Light("Twin", declared: ["light.isOn"]),
        };

        var readings = HelperDeviceReading.ByLiveName(devices);

        readings.Keys.Should().BeEquivalentTo("Unique", "Replaced");
        var typing = new ReeveWorkflow.Core.Expressions.ExpressionTypingScope.Builder()
            .Namespace(HelperDeviceNamespaces.Device(readings)).Namespace(HelperDeviceNamespaces.Raw(readings)).Build();
        ReeveWorkflow.Core.Expressions.ExpressionTyper.Type("${device.Unique.light.isOn} && ${device.Replaced.light.isOn}", typing)
            .Tree.Should().NotBeNull();
        ReeveWorkflow.Core.Expressions.ExpressionTyper.Type("${device.Twin.light.isOn}", typing).Tree.Should().BeNull();
        ReeveWorkflow.Core.Expressions.ExpressionTyper.Type("${deviceRaw.Twin}", typing).Tree.Should().BeNull();
        ReeveWorkflow.Core.Expressions.ExpressionTyper.Type("${device.Absent.light.isOn}", typing).Tree.Should().BeNull();
    }
}
