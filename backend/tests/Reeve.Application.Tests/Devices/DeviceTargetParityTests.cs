using AwesomeAssertions;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Application.Tests.Devices;

public sealed class DeviceTargetParityTests
{
    private const string Unsupported = "device.target.unsupported-by-source";
    private const string ValueDomain = "device.capability.value-domain-changed";
    private const string ReadOnly = "device.capability.controllability-lost";

    private static readonly string[] Keys =
    [
        "light.isOn", "LIGHT.ISON", "light.brightness", "switch.backlight",
        "switch.channels[0].isOn", "switch.channels[1].isOn", "SWITCH.CHANNELS[0].isOn", "Switch.channels[0].isOn",
    ];

    [Fact]
    public void A_write_resolves_in_the_scan_exactly_when_the_commanded_or_another_source_resolves_it()
    {
        var disagreements = new List<string>();
        foreach (var (name, commanded, others) in Cases())
            foreach (var key in Keys)
            {
                var finding = Finding(Sources(commanded, others), key);
                var command = DeviceCommandTargetCodes.Decide(commanded, others, key);
                var resolvedSomewhere = command is null or Unsupported;
                if ((finding is null) != resolvedSomewhere) disagreements.Add($"{name} / {key}: finding={finding ?? "none"} command={command ?? "none"}");
            }

        disagreements.Should().BeEmpty();
    }

    [Fact]
    public void A_refusal_code_is_the_code_of_the_finding_when_no_source_resolves_the_target()
    {
        var disagreements = new List<string>();
        foreach (var (name, commanded, others) in Cases())
            foreach (var key in Keys)
            {
                var finding = Finding(Sources(commanded, others), key);
                var command = DeviceCommandTargetCodes.Decide(commanded, others, key);
                if (finding is not null && command != finding) disagreements.Add($"{name} / {key}: finding={finding} command={command ?? "none"}");
            }

        disagreements.Should().BeEmpty();
    }

    [Fact]
    public void A_value_domain_never_changes_the_code_of_a_target_no_source_resolves()
    {
        var disagreements = new List<string>();
        foreach (var (name, commanded, others) in Cases())
            foreach (var key in Keys)
            {
                if (Finding(Sources(commanded, others), key) is null) continue;
                var bare = DeviceCommandTargetCodes.Decide(commanded, others, key);
                var rejecting = DeviceCommandTargetCodes.Decide(commanded, others, key, _ => false);
                if (bare != rejecting) disagreements.Add($"{name} / {key}: bare={bare ?? "none"} rejecting={rejecting ?? "none"}");
            }

        disagreements.Should().BeEmpty();
    }

    [Fact]
    public void A_value_no_source_accepts_is_refused_for_its_domain_or_for_a_read_only_target_wherever_the_scan_finds_none()
    {
        var disagreements = new List<string>();
        foreach (var (name, commanded, others) in Cases())
            foreach (var key in Keys.Where(key => !CanonicalPropertyKey.TryParse(key, out _, out _, out _)))
            {
                if (Finding(Sources(commanded, others), key) is not null) continue;
                var code = DeviceCommandTargetCodes.Decide(commanded, others, key, _ => false);
                if (code is not (ValueDomain or ReadOnly)) disagreements.Add($"{name} / {key}: command={code ?? "none"}");
            }

        disagreements.Should().BeEmpty();
    }

    private static string? Finding(IReadOnlyList<CapabilityAvailabilityDescriptor?> sources, string key) =>
        DeviceTargetResolver.Resolve(sources.Select(source => new DeviceSourceModel(source, (source?.DeviceType ?? DeviceType.Light).ToString(), HostOwned: false)).ToArray(),
            new DeviceReference("scene", Guid.NewGuid(), key, Guid.NewGuid(), key, null, null, DeviceReferenceKind.Write),
            RevalidationMode.Structural)?.Code;

    private static IReadOnlyList<CapabilityAvailabilityDescriptor?> Sources(
        CapabilityAvailabilityDescriptor? commanded, IReadOnlyList<CapabilityAvailabilityDescriptor?> others) =>
        [commanded, .. others];

    private static IEnumerable<(string Name, CapabilityAvailabilityDescriptor? Commanded, IReadOnlyList<CapabilityAvailabilityDescriptor?> Others)> Cases()
    {
        foreach (var type in new[] { DeviceType.Light, DeviceType.Switch })
        {
            var states = States(type).ToArray();
            foreach (var (name, descriptor) in states)
            {
                yield return ($"{type}: {name}", descriptor, []);
                foreach (var (otherName, other) in states)
                    yield return ($"{type}: {name} | {otherName}", descriptor, [other]);
            }
            yield return ($"{type}: null | null | all ok", null, [null, Descriptor(type, Toggle("light.isOn"))]);
        }
    }

    private static IEnumerable<(string Name, CapabilityAvailabilityDescriptor? Descriptor)> States(DeviceType type)
    {
        yield return ("no descriptor", null);
        yield return ("empty", Descriptor(type));
        yield return ("toggle", Descriptor(type, Toggle("light.isOn")));
        yield return ("read-only toggle", Descriptor(type, Toggle("light.isOn", controllable: false)));
        yield return ("kind changed", Descriptor(type, new CapabilityAvailability("light.isOn", CapabilityKind.Number, true, "On")));
        yield return ("kind changed and read-only", Descriptor(type, new CapabilityAvailability("light.isOn", CapabilityKind.Number, false, "On")));
        yield return ("shouted toggle key", Descriptor(type, Toggle("LIGHT.ISON")));
        yield return ("brightness", Descriptor(type, new CapabilityAvailability("light.brightness", CapabilityKind.Number, true, "B")));
        yield return ("backlight", Descriptor(type, Toggle("switch.backlight")));
        yield return ("backlight kind changed", Descriptor(type, new CapabilityAvailability("switch.backlight", CapabilityKind.Number, true, "B")));
        yield return ("channels 0 controllable", Descriptor(type, Channels(true, [(0, true)])));
        yield return ("channels 0 read-only entry", Descriptor(type, Channels(true, [(0, false)])));
        yield return ("channels 0,1 mixed", Descriptor(type, Channels(true, [(0, true), (1, false)])));
        yield return ("read-only list, controllable entry", Descriptor(type, Channels(false, [(0, true)])));
        yield return ("read-only list, read-only entry", Descriptor(type, Channels(false, [(0, false)])));
        yield return ("read-only list, channel labels", Descriptor(type, new CapabilityAvailability("switch.channels", CapabilityKind.Channel, false, "Channels")
        {
            ChannelLabels = [new ChannelLabel(0, "Left")],
        }));
        yield return ("list of the wrong kind", Descriptor(type, Toggle("switch.channels")));
        yield return ("empty list", Descriptor(type, Channels(true, [])));
        yield return ("shouted list key", Descriptor(type, Channels(true, [(0, true)]) with { Key = "SWITCH.CHANNELS" }));
    }

    private static CapabilityAvailability Toggle(string key, bool controllable = true) =>
        new(key, CapabilityKind.Toggle, controllable, key);

    private static CapabilityAvailability Channels(bool listControllable, (int Number, bool Controllable)[] channels) =>
        new("switch.channels", CapabilityKind.Channel, listControllable, "Channels")
        {
            Channels = channels.Select(channel => new ChannelDeclaration(channel.Number, $"s{channel.Number}", $"Ch {channel.Number}", channel.Controllable)).ToArray(),
        };

    private static CapabilityAvailabilityDescriptor Descriptor(DeviceType type, params CapabilityAvailability[] capabilities) =>
        new(type, capabilities);
}
