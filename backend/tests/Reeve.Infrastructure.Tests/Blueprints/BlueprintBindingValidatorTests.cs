using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Blueprints;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintBindingValidatorTests
{
    private readonly Guid _homeId = Guid.NewGuid();

    [Fact]
    public async Task DeviceSelector_ExistingDevice_NoCapabilityFilter_Passes()
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: new[] { (deviceId, "Light") },
            rooms: [],
            capabilities: [(deviceId, new[] { "state", "brightness" })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition> { DeviceDef("sensor") };
        var bindings = new Dictionary<string, object?> { ["sensor"] = deviceId.ToString("D") };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeTrue();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task DeviceSelector_MissingDevice_ProducesDeviceMissingError()
    {
        var resolver = BuildResolver(devices: [], rooms: [], capabilities: []);
        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition> { DeviceDef("sensor") };
        var bindings = new Dictionary<string, object?> { ["sensor"] = Guid.NewGuid().ToString("D") };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.InputName == "sensor" && e.ErrorCode == "device.missing");
    }

    [Fact]
    public async Task DeviceSelector_RequiredCapabilityPresent_IsValid()
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Climate")],
            rooms: [],
            capabilities: [(deviceId, new[] { "climate.targetTemperature", "climate.mode" })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new()
            {
                Name = "thermostat",
                Label = "Thermostat",
                Required = true,
                Selector = new DeviceSelector
                {
                    Capability = "climate.targetTemperature",
                    DeviceType = "Climate",
                },
            }
        };
        var bindings = new Dictionary<string, object?> { ["thermostat"] = deviceId.ToString("D") };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.Errors.Should().BeEmpty(
            "the bound device has the declared capability — its capability set must be batch-fetched " +
            "for DeviceSelector inputs too, not only for CapabilitySelector dependencies");
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task DeviceSelector_RequiredCapabilityMissing_ProducesCapabilityError()
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Light")],
            rooms: [],
            capabilities: [(deviceId, new[] { "state" })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new()
            {
                Name = "light",
                Label = "Light",
                Required = true,
                Selector = new DeviceSelector { Capability = "brightness" },
            }
        };
        var bindings = new Dictionary<string, object?> { ["light"] = deviceId.ToString("D") };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.InputName == "light" && e.ErrorCode == "device.capability.missing");
    }

    [Fact]
    public async Task DeviceSelector_DeviceTypeMismatch_ProducesTypeMismatchError()
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Sensor")],
            rooms: [],
            capabilities: [(deviceId, new[] { "state" })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new()
            {
                Name = "targetLight",
                Label = "Light",
                Required = true,
                Selector = new DeviceSelector { DeviceType = "Light" },
            }
        };
        var bindings = new Dictionary<string, object?> { ["targetLight"] = deviceId.ToString("D") };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.InputName == "targetLight" && e.ErrorCode == "device.type.mismatch");
    }

    [Fact]
    public async Task RoomSelector_ExistingRoom_Passes()
    {
        var roomId = Guid.NewGuid();
        var resolver = BuildResolver(devices: [], rooms: [roomId], capabilities: []);
        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "r", Label = "Room", Required = true, Selector = new RoomSelector() }
        };
        var bindings = new Dictionary<string, object?> { ["r"] = roomId.ToString("D") };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task RoomSelector_MissingRoom_ProducesRoomMissingError()
    {
        var resolver = BuildResolver(devices: [], rooms: [], capabilities: []);
        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "r", Label = "Room", Required = true, Selector = new RoomSelector() }
        };
        var bindings = new Dictionary<string, object?> { ["r"] = Guid.NewGuid().ToString("D") };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.ErrorCode == "room.missing");
    }

    [Fact]
    public async Task CapabilitySelector_CapabilityPresentOnDevice_Passes()
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Light")],
            rooms: [],
            capabilities: [(deviceId, new[] { "brightness", "state" })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "light", Label = "Light", Required = true, Selector = new DeviceSelector() },
            new() { Name = "cap", Label = "Capability", Required = true, Selector = new CapabilitySelector { DeviceInputName = "light" } },
        };
        var bindings = new Dictionary<string, object?>
        {
            ["light"] = deviceId.ToString("D"),
            ["cap"] = "brightness",
        };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task CapabilitySelector_CapabilityMissingOnDevice_ProducesError()
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Light")],
            rooms: [],
            capabilities: [(deviceId, new[] { "state" })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "light", Label = "Light", Required = true, Selector = new DeviceSelector() },
            new() { Name = "cap", Label = "Capability", Required = true, Selector = new CapabilitySelector { DeviceInputName = "light" } },
        };
        var bindings = new Dictionary<string, object?>
        {
            ["light"] = deviceId.ToString("D"),
            ["cap"] = "colorTemp",
        };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.InputName == "cap" && e.ErrorCode == "device.capability.missing");
    }

    [Fact]
    public async Task CapabilitySelector_PerGangChannelKey_ChannelListPresentOnDevice_Passes()
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Outlet")],
            rooms: [],
            capabilities: [(deviceId, new[] { "outlet.channels" })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "socket", Label = "Socket", Required = true, Selector = new DeviceSelector() },
            new() { Name = "cap", Label = "Capability", Required = true, Selector = new CapabilitySelector { DeviceInputName = "socket" } },
        };
        var bindings = new Dictionary<string, object?>
        {
            ["socket"] = deviceId.ToString("D"),
            ["cap"] = "outlet.channels[1].isOn",
        };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeTrue();
        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task CapabilitySelector_PerGangChannelKey_ChannelListMissingOnDevice_ProducesError()
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Outlet")],
            rooms: [],
            capabilities: [(deviceId, new[] { "outlet.isOn" })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "socket", Label = "Socket", Required = true, Selector = new DeviceSelector() },
            new() { Name = "cap", Label = "Capability", Required = true, Selector = new CapabilitySelector { DeviceInputName = "socket" } },
        };
        var bindings = new Dictionary<string, object?>
        {
            ["socket"] = deviceId.ToString("D"),
            ["cap"] = "outlet.channels[0].isOn",
        };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.InputName == "cap" && e.ErrorCode == "device.capability.missing");
    }

    [Theory]
    [InlineData("appliance.channels[1].targetTemperature", true)]
    [InlineData("appliance.channels[1].isOn", false)]
    public async Task CapabilitySelector_ChannelMember_MustBeDeclaredByTheDevice(string capabilityKey, bool admitted)
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Appliance")],
            rooms: [],
            capabilities: [(deviceId, new[] { "appliance.channels", "appliance.channels[1].targetTemperature", "appliance.channels[1].currentTemperature" })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "socket", Label = "Socket", Required = true, Selector = new DeviceSelector() },
            new() { Name = "cap", Label = "Capability", Required = true, Selector = new CapabilitySelector { DeviceInputName = "socket" } },
        };
        var bindings = new Dictionary<string, object?> { ["socket"] = deviceId.ToString("D"), ["cap"] = capabilityKey };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().Be(admitted);
        if (!admitted)
            result.Errors.Should().Contain(e => e.InputName == "cap" && e.ErrorCode == "device.capability.missing");
    }

    [Theory]
    [InlineData("outlet.channels[0].power")]
    [InlineData("outlet.channels[x].isOn")]
    [InlineData("outlet.channels[0.isOn")]
    [InlineData(".channels[0].isOn")]
    public async Task CapabilitySelector_MalformedChannelKey_IsNotTreatedAsChannelMember(string capabilityKey)
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Outlet")],
            rooms: [],
            capabilities: [(deviceId, new[] { "outlet.channels" })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "socket", Label = "Socket", Required = true, Selector = new DeviceSelector() },
            new() { Name = "cap", Label = "Capability", Required = true, Selector = new CapabilitySelector { DeviceInputName = "socket" } },
        };
        var bindings = new Dictionary<string, object?>
        {
            ["socket"] = deviceId.ToString("D"),
            ["cap"] = capabilityKey,
        };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.InputName == "cap" && e.ErrorCode == "device.capability.missing");
    }

    [Fact]
    public async Task RequiredInput_MissingBinding_ProducesRequiredError()
    {
        var resolver = BuildResolver(devices: [], rooms: [], capabilities: []);
        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "sensor", Label = "Sensor", Required = true, Selector = new DeviceSelector() }
        };
        var bindings = new Dictionary<string, object?>();

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.InputName == "sensor" && e.ErrorCode == "input.required");
    }

    [Fact]
    public async Task OptionalInput_MissingBinding_Passes()
    {
        var resolver = BuildResolver(devices: [], rooms: [], capabilities: []);
        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "opt", Label = "Optional", Required = false, Default = 0.0, Selector = new NumberSelector() }
        };
        var bindings = new Dictionary<string, object?>();

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Validate_ManyInputs_CallsResolverAtMostThreeTimes()
    {
        var deviceIds = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();
        var roomIds = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();

        var getDevicesCallCount = 0;
        var getRoomsCallCount = 0;
        var getCapsCallCount = 0;

        var resolver = Substitute.For<IBlueprintEntityResolver>();

        resolver.GetDevicesByIdsAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlySet<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                getDevicesCallCount++;
                var ids = callInfo.Arg<IReadOnlySet<Guid>>();
                return Task.FromResult<IReadOnlyDictionary<Guid, DeviceInfo>>(
                    ids.ToDictionary(id => id, id => new DeviceInfo(id, "Light")));
            });

        resolver.GetRoomsByIdsAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlySet<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                getRoomsCallCount++;
                var ids = callInfo.Arg<IReadOnlySet<Guid>>();
                return Task.FromResult<IReadOnlyDictionary<Guid, bool>>(
                    ids.ToDictionary(id => id, _ => true));
            });

        resolver.GetDeviceCapabilitiesAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlySet<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                getCapsCallCount++;
                return Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, CapabilityKind?>>>(
                    new Dictionary<Guid, IReadOnlyDictionary<string, CapabilityKind?>>());
            });

        var validator = new BlueprintBindingValidator(resolver);

        var defs = deviceIds.Select((_, i) =>
            new BlueprintInputDefinition
            {
                Name = $"device{i}",
                Label = $"Device {i}",
                Required = true,
                Selector = new DeviceSelector()
            })
            .Concat(roomIds.Select((_, i) => new BlueprintInputDefinition
            {
                Name = $"room{i}",
                Label = $"Room {i}",
                Required = true,
                Selector = new RoomSelector()
            }))
            .ToList();

        var bindings = deviceIds
            .Select((id, i) => (Key: $"device{i}", Value: (object?)id.ToString("D")))
            .Concat(roomIds.Select((id, i) => (Key: $"room{i}", Value: (object?)id.ToString("D"))))
            .ToDictionary(x => x.Key, x => x.Value);

        await validator.ValidateAsync("bp", defs, bindings, _homeId);

        getDevicesCallCount.Should().Be(1, "device IDs must be batch-fetched in a single call");
        getRoomsCallCount.Should().Be(1, "room IDs must be batch-fetched in a single call");
        getCapsCallCount.Should().Be(1, "capability lookups must be batch-fetched in a single call");

        var totalCalls = getDevicesCallCount + getRoomsCallCount + getCapsCallCount;
        totalCalls.Should().BeLessThanOrEqualTo(3, "total resolver calls must be ≤ 3 regardless of input count");
    }

    [Fact]
    public async Task CapabilitySelector_RequiredToggle_BoundToNumberMeteringCapability_ProducesKindMismatch()
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Outlet")],
            rooms: [],
            capabilities: [(deviceId, new[] { "outlet.voltage", "outlet.channels" })],
            capabilityKinds: [(deviceId, new (string, CapabilityKind)[] { ("outlet.voltage", CapabilityKind.Number), ("outlet.channels", CapabilityKind.Channel) })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "device", Label = "Outlet", Required = true, Selector = new DeviceSelector() },
            new() { Name = "cap", Label = "Socket", Required = true, Selector = new CapabilitySelector { DeviceInputName = "device", RequiredCapabilityKinds = [CapabilityKind.Toggle] } },
        };
        var bindings = new Dictionary<string, object?> { ["device"] = deviceId.ToString("D"), ["cap"] = "outlet.voltage" };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.InputName == "cap" && e.ErrorCode == "device.capability.kind_mismatch");
    }

    [Fact]
    public async Task CapabilitySelector_RequiredToggle_BoundToChannelGang_Passes()
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Outlet")],
            rooms: [],
            capabilities: [(deviceId, new[] { "outlet.channels" })],
            capabilityKinds: [(deviceId, new (string, CapabilityKind)[] { ("outlet.channels", CapabilityKind.Channel) })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "device", Label = "Outlet", Required = true, Selector = new DeviceSelector() },
            new() { Name = "cap", Label = "Socket", Required = true, Selector = new CapabilitySelector { DeviceInputName = "device", RequiredCapabilityKinds = [CapabilityKind.Toggle] } },
        };
        var bindings = new Dictionary<string, object?> { ["device"] = deviceId.ToString("D"), ["cap"] = "outlet.channels[2].isOn" };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task CapabilitySelector_RequiredToggle_BoundToToggleCapability_Passes()
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Light")],
            rooms: [],
            capabilities: [(deviceId, new[] { "light.isOn" })],
            capabilityKinds: [(deviceId, new (string, CapabilityKind)[] { ("light.isOn", CapabilityKind.Toggle) })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "device", Label = "Light", Required = true, Selector = new DeviceSelector() },
            new() { Name = "cap", Label = "Capability", Required = true, Selector = new CapabilitySelector { DeviceInputName = "device", RequiredCapabilityKinds = [CapabilityKind.Toggle] } },
        };
        var bindings = new Dictionary<string, object?> { ["device"] = deviceId.ToString("D"), ["cap"] = "light.isOn" };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task CapabilitySelector_NoRequiredKind_AcceptsAnyKind()
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Outlet")],
            rooms: [],
            capabilities: [(deviceId, new[] { "outlet.voltage" })],
            capabilityKinds: [(deviceId, new (string, CapabilityKind)[] { ("outlet.voltage", CapabilityKind.Number) })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "device", Label = "Outlet", Required = true, Selector = new DeviceSelector() },
            new() { Name = "cap", Label = "Capability", Required = true, Selector = new CapabilitySelector { DeviceInputName = "device" } },
        };
        var bindings = new Dictionary<string, object?> { ["device"] = deviceId.ToString("D"), ["cap"] = "outlet.voltage" };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task CapabilitySelector_RequiredKind_ButBoundKindUnknown_FailsOpen()
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Unknown")],
            rooms: [],
            capabilities: [(deviceId, new[] { "custom.thing" })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "device", Label = "Device", Required = true, Selector = new DeviceSelector() },
            new() { Name = "cap", Label = "Capability", Required = true, Selector = new CapabilitySelector { DeviceInputName = "device", RequiredCapabilityKinds = [CapabilityKind.Toggle] } },
        };
        var bindings = new Dictionary<string, object?> { ["device"] = deviceId.ToString("D"), ["cap"] = "custom.thing" };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("lock.lockState", CapabilityKind.Enum, true)]
    [InlineData("lock.lockState", CapabilityKind.Text, true)]
    [InlineData("lock.lockState", CapabilityKind.OpenEnum, true)]
    [InlineData("lock.lockState", CapabilityKind.Number, false)]
    public async Task CapabilitySelector_RequiredKindSet_AdmitsEveryKindInTheSetOnly(string key, CapabilityKind bound, bool admitted)
    {
        var deviceId = Guid.NewGuid();
        var resolver = BuildResolver(
            devices: [(deviceId, "Lock")],
            rooms: [],
            capabilities: [(deviceId, new[] { key })],
            capabilityKinds: [(deviceId, new (string, CapabilityKind)[] { (key, bound) })]);

        var validator = new BlueprintBindingValidator(resolver);
        var defs = new List<BlueprintInputDefinition>
        {
            new() { Name = "device", Label = "Lock", Required = true, Selector = new DeviceSelector() },
            new() { Name = "cap", Label = "Capability", Required = true, Selector = new CapabilitySelector { DeviceInputName = "device", RequiredCapabilityKinds = [CapabilityKind.Enum, CapabilityKind.Text, CapabilityKind.OpenEnum] } },
        };
        var bindings = new Dictionary<string, object?> { ["device"] = deviceId.ToString("D"), ["cap"] = key };

        var result = await validator.ValidateAsync("bp", defs, bindings, _homeId);

        result.IsValid.Should().Be(admitted);
        if (!admitted)
            result.Errors.Should().ContainSingle(e => e.InputName == "cap" && e.ErrorCode == "device.capability.kind_mismatch");
    }

    private static BlueprintInputDefinition DeviceDef(string name) =>
        new() { Name = name, Label = name, Required = true, Selector = new DeviceSelector() };

    private static IBlueprintEntityResolver BuildResolver(
        IEnumerable<(Guid Id, string DeviceType)> devices,
        IEnumerable<Guid> rooms,
        IEnumerable<(Guid DeviceId, IEnumerable<string> Caps)> capabilities,
        IEnumerable<(Guid DeviceId, IEnumerable<(string Key, CapabilityKind Kind)> Kinds)>? capabilityKinds = null)
    {
        var resolver = Substitute.For<IBlueprintEntityResolver>();

        var deviceDict = devices.ToDictionary(
            d => d.Id,
            d => new DeviceInfo(d.Id, d.DeviceType));

        var roomDict = rooms.ToDictionary(id => id, _ => true);

        var kindLookup = (capabilityKinds ?? [])
            .ToDictionary(
                k => k.DeviceId,
                k => k.Kinds.ToDictionary(x => x.Key, x => x.Kind, StringComparer.OrdinalIgnoreCase));

        var capsDict = capabilities.ToDictionary(
            c => c.DeviceId,
            c =>
            {
                var deviceKinds = kindLookup.TryGetValue(c.DeviceId, out var dk) ? dk : null;
                var map = new Dictionary<string, CapabilityKind?>(StringComparer.OrdinalIgnoreCase);
                foreach (var key in c.Caps)
                    map[key] = deviceKinds != null && deviceKinds.TryGetValue(key, out var kind) ? kind : null;
                return (IReadOnlyDictionary<string, CapabilityKind?>)map;
            });

        resolver.GetDevicesByIdsAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlySet<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var requestedIds = callInfo.Arg<IReadOnlySet<Guid>>();
                return Task.FromResult<IReadOnlyDictionary<Guid, DeviceInfo>>(
                    deviceDict.Where(kv => requestedIds.Contains(kv.Key))
                              .ToDictionary(kv => kv.Key, kv => kv.Value));
            });

        resolver.GetRoomsByIdsAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlySet<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var requestedIds = callInfo.Arg<IReadOnlySet<Guid>>();
                return Task.FromResult<IReadOnlyDictionary<Guid, bool>>(
                    roomDict.Where(kv => requestedIds.Contains(kv.Key))
                            .ToDictionary(kv => kv.Key, kv => kv.Value));
            });

        resolver.GetDeviceCapabilitiesAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlySet<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var requestedIds = callInfo.Arg<IReadOnlySet<Guid>>();
                return Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, CapabilityKind?>>>(
                    capsDict.Where(kv => requestedIds.Contains(kv.Key))
                            .ToDictionary(kv => kv.Key, kv => kv.Value));
            });

        return resolver;
    }
}
