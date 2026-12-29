using DeviceRef = Reeve.Contracts.Devices.DeviceRef;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class RawDevicePropertyBlocksTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-04T10:00:00Z");
    private static readonly Guid PluginInstanceId = Guid.NewGuid();

    private const string OthersPresent = "others-present";
    private const string EmptyList = "empty-list";
    private const string NoneDeclared = "none-declared";
    private const string Absent = "<absent>";
    private const string ValidDevice = "<valid-device>";
    private const string GuidString = "<guid-string>";

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public async Task GetRaw_returns_current_value_of_the_named_unmapped_property()
    {
        var deviceId = Guid.NewGuid();
        var light = LightWithUnmapped(deviceId,
            Prop("vendor_quirk", "wobble"));

        using var db = CreateDb();
        SeedDevice(db, deviceId, "Light", SerializeLikeSink(light));

        var result = await new GetRawDevicePropertyBlock().ExecuteAsync(
            GetInputs(deviceId, "vendor_quirk"),
            CreateContext(db), CancellationToken.None);

        result.Should().ContainKey("Value");
        result["Value"].Should().Be("wobble");
    }

    [Theory]
    [InlineData(OthersPresent, "absent_key")]
    [InlineData(EmptyList, "anything")]
    [InlineData(NoneDeclared, "vendor_quirk")]
    public async Task GetRaw_throws_KeyNotFound_when_the_property_is_absent(string unmapped, string key)
    {
        var deviceId = Guid.NewGuid();
        CanonicalContracts.LightDevice light = unmapped switch
        {
            OthersPresent => LightWithUnmapped(deviceId, Prop("present_one", "a"), Prop("present_two", "b")),
            EmptyList => LightWithUnmapped(deviceId),
            _ => new CanonicalContracts.LightDevice(
                deviceId, "ext-light", "Lamp", Online: true, LastUpdateUtc: Now, IsOn: true),
        };

        using var db = CreateDb();
        SeedDevice(db, deviceId, "Light", SerializeLikeSink(light));

        var act = async () => await new GetRawDevicePropertyBlock().ExecuteAsync(
            GetInputs(deviceId, key),
            CreateContext(db), CancellationToken.None);

        await act.Should().ThrowAsync<KeyNotFoundException>().WithMessage($"*{key}*");
    }

    [Fact]
    public async Task GetRaw_returns_null_value_for_present_property_with_null_current_value()
    {
        var deviceId = Guid.NewGuid();
        var light = LightWithUnmapped(deviceId,
            Prop("unset_quirk", currentValue: null));

        using var db = CreateDb();
        SeedDevice(db, deviceId, "Light", SerializeLikeSink(light));

        var result = await new GetRawDevicePropertyBlock().ExecuteAsync(
            GetInputs(deviceId, "unset_quirk"),
            CreateContext(db), CancellationToken.None);

        result.Should().ContainKey("Value");
        result["Value"].Should().BeNull();
    }

    [Fact]
    public async Task GetRaw_key_match_is_case_sensitive()
    {
        var deviceId = Guid.NewGuid();
        var light = LightWithUnmapped(deviceId,
            Prop("VendorQuirk", "value"));

        using var db = CreateDb();
        SeedDevice(db, deviceId, "Light", SerializeLikeSink(light));

        var act = async () => await new GetRawDevicePropertyBlock().ExecuteAsync(
            GetInputs(deviceId, "vendorquirk"),
            CreateContext(db), CancellationToken.None);

        await act.Should().ThrowAsync<KeyNotFoundException>(
            "Ordinal comparison must not match a differently-cased key");
    }

    [Fact]
    public async Task GetRaw_selects_the_matching_property_among_several()
    {
        var deviceId = Guid.NewGuid();
        var light = LightWithUnmapped(deviceId,
            Prop("first_key", "one"),
            Prop("second_key", "two"),
            Prop("third_key", "three"));

        using var db = CreateDb();
        SeedDevice(db, deviceId, "Light", SerializeLikeSink(light));

        var result = await new GetRawDevicePropertyBlock().ExecuteAsync(
            GetInputs(deviceId, "second_key"),
            CreateContext(db), CancellationToken.None);

        result["Value"].Should().Be("two");
    }

    [Fact]
    public async Task GetRaw_answers_a_device_the_workflow_owner_may_not_view_as_not_found()
    {
        var deviceId = Guid.NewGuid();
        using var db = CreateDb();
        SeedDevice(db, deviceId, "Light", SerializeLikeSink(LightWithUnmapped(deviceId, Prop("vendor_quirk", "wobble"))));
        var context = BuildContext(db, _ => { }, Guid.NewGuid(), hiddenFromOwner: deviceId);

        var act = async () => await new GetRawDevicePropertyBlock().ExecuteAsync(
            GetInputs(deviceId, "vendor_quirk"), context, CancellationToken.None);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(Reeve.Contracts.Devices.WorkflowDeviceTargetCodes.DeviceNotFound);
    }

    [Fact]
    public async Task GetRaw_throws_when_device_not_found()
    {
        using var db = CreateDb();
        var missingDeviceId = Guid.NewGuid();

        var act = async () => await new GetRawDevicePropertyBlock().ExecuteAsync(
            GetInputs(missingDeviceId, "vendor_quirk"),
            CreateContext(db), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not found*");
    }

    [Fact]
    public async Task GetRaw_throws_when_device_has_no_canonical_state()
    {
        var deviceId = Guid.NewGuid();
        using var db = CreateDb();
        SeedDevice(db, deviceId, "Cover", typedStateJson: null);

        var act = async () => await new GetRawDevicePropertyBlock().ExecuteAsync(
            GetInputs(deviceId, "vendor_quirk"),
            CreateContext(db), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no canonical state*");
    }

    [Theory]
    [InlineData(Absent, "vendor_quirk", "Device")]
    [InlineData(null, "vendor_quirk", "Device")]
    [InlineData(12345, "vendor_quirk", "Device")]
    [InlineData(GuidString, "vendor_quirk", "Device")]
    [InlineData(ValidDevice, Absent, "PropertyKey")]
    [InlineData(ValidDevice, "", "PropertyKey")]
    [InlineData(ValidDevice, "   ", "PropertyKey")]
    [InlineData(ValidDevice, 42, "PropertyKey")]
    public async Task GetRaw_refuses_a_missing_or_mistyped_input_naming_the_port(object? device, object? propertyKey, string port)
    {
        var deviceId = Guid.NewGuid();
        var light = LightWithUnmapped(deviceId, Prop("vendor_quirk", "wobble"));
        using var db = CreateDb();
        SeedDevice(db, deviceId, "Light", SerializeLikeSink(light));

        var inputs = new Dictionary<string, object?>();
        if (!Equals(device, Absent))
        {
            inputs["Device"] = device switch
            {
                ValidDevice => new DeviceRef(deviceId),
                GuidString => deviceId.ToString(),
                _ => device,
            };
        }

        if (!Equals(propertyKey, Absent))
        {
            inputs["PropertyKey"] = propertyKey;
        }

        var act = async () => await new GetRawDevicePropertyBlock().ExecuteAsync(
            inputs, CreateContext(db), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage($"*{port}*");
    }

    [Fact]
    public async Task GetRaw_accepts_Device_as_a_GetDevices_element()
    {
        var deviceId = Guid.NewGuid();
        var light = LightWithUnmapped(deviceId, Prop("vendor_quirk", "wobble"));
        using var db = CreateDb();
        SeedDevice(db, deviceId, "Light", SerializeLikeSink(light));

        var device = new DeviceRef(deviceId);

        var result = await new GetRawDevicePropertyBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Device"] = device, ["PropertyKey"] = "vendor_quirk" },
            CreateContext(db), CancellationToken.None);

        result["Value"].Should().Be("wobble");
    }

    [Theory]
    [InlineData("wobble", JsonValueKind.String)]
    [InlineData(42, JsonValueKind.Number)]
    [InlineData(null, JsonValueKind.Null)]
    public async Task SetRaw_writes_the_uncoerced_value_through_the_device_service_as_the_run_owner(object? value, JsonValueKind kind)
    {
        var deviceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var service = AcceptingDeviceService(deviceId, out var sent);

        var result = await new SetRawDevicePropertyBlock().ExecuteAsync(
            SetInputs(deviceId, "vendor_quirk", value),
            CreateSetContext(service, deviceId, new CapturingInputPlugin(), userId), CancellationToken.None);

        await service.Received(1).SetRawPropertiesAsync(userId, deviceId, Arg.Any<IReadOnlyDictionary<string, JsonElement>>(), Arg.Any<CancellationToken>());
        sent.Should().ContainSingle().Which.Key.Should().Be("vendor_quirk");
        sent!["vendor_quirk"].ValueKind.Should().Be(kind);
        if (value is not null)
            sent["vendor_quirk"].GetRawText().Should().Be(JsonSerializer.Serialize(value));
        result["Status"].Should().Be(CommandExecutionStatus.Accepted.ToString());
        result["CommandLogId"].Should().NotBeNull();
    }

    [Fact]
    public async Task SetRaw_fails_the_node_when_the_command_was_not_carried_out()
    {
        var deviceId = Guid.NewGuid();
        var service = Substitute.For<Reeve.Application.Devices.IDeviceService>();
        service.SetRawPropertiesAsync(Arg.Any<Guid>(), deviceId, Arg.Any<IReadOnlyDictionary<string, JsonElement>>(), Arg.Any<CancellationToken>())
            .Returns(Response(deviceId, CommandExecutionStatus.Failed, "device offline"));

        var act = async () => await new SetRawDevicePropertyBlock().ExecuteAsync(
            SetInputs(deviceId, "vendor_quirk", "wobble"),
            CreateSetContext(service, deviceId, new CapturingInputPlugin()), CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("device offline");
    }

    [Theory]
    [InlineData("not-found", Reeve.Contracts.Devices.WorkflowDeviceTargetCodes.DeviceNotFound)]
    [InlineData("offline", Reeve.Contracts.Devices.WorkflowDeviceTargetCodes.DeviceOffline)]
    public async Task SetRaw_reports_a_missing_or_offline_device_with_its_target_code(string refusal, string code)
    {
        var deviceId = Guid.NewGuid();
        Exception thrown = refusal == "not-found" ? new DeviceNotFoundException(deviceId) : new DeviceOfflineCommandException();
        var service = Substitute.For<Reeve.Application.Devices.IDeviceService>();
        service.SetRawPropertiesAsync(Arg.Any<Guid>(), deviceId, Arg.Any<IReadOnlyDictionary<string, JsonElement>>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeviceCommandResponse>>(_ => throw thrown);

        var act = async () => await new SetRawDevicePropertyBlock().ExecuteAsync(
            SetInputs(deviceId, "vendor_quirk", "wobble"),
            CreateSetContext(service, deviceId, new CapturingInputPlugin()), CancellationToken.None);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(code);
    }

    [Fact]
    public async Task SetRaw_answers_a_device_hidden_from_the_owner_as_not_found()
    {
        var deviceId = Guid.NewGuid();
        var service = Substitute.For<Reeve.Application.Devices.IDeviceService>();
        service.SetRawPropertiesAsync(Arg.Any<Guid>(), deviceId, Arg.Any<IReadOnlyDictionary<string, JsonElement>>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeviceCommandResponse>>(_ => throw new DeviceAccessDeniedException(deviceId));

        var act = async () => await new SetRawDevicePropertyBlock().ExecuteAsync(
            SetInputs(deviceId, "vendor_quirk", "wobble"),
            CreateSetContext(service, deviceId, new CapturingInputPlugin(), hiddenFromOwner: true), CancellationToken.None);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(Reeve.Contracts.Devices.WorkflowDeviceTargetCodes.DeviceNotFound);
    }

    [Fact]
    public async Task SetRaw_keeps_the_access_refusal_for_a_device_the_owner_may_view_but_not_control()
    {
        var deviceId = Guid.NewGuid();
        var service = Substitute.For<Reeve.Application.Devices.IDeviceService>();
        service.SetRawPropertiesAsync(Arg.Any<Guid>(), deviceId, Arg.Any<IReadOnlyDictionary<string, JsonElement>>(), Arg.Any<CancellationToken>())
            .Returns<Task<DeviceCommandResponse>>(_ => throw new DeviceAccessDeniedException(deviceId));

        var act = async () => await new SetRawDevicePropertyBlock().ExecuteAsync(
            SetInputs(deviceId, "vendor_quirk", "wobble"),
            CreateSetContext(service, deviceId, new CapturingInputPlugin()), CancellationToken.None);

        await act.Should().ThrowAsync<DeviceAccessDeniedException>();
    }

    [Theory]
    [InlineData("DeviceId")]
    [InlineData("PropertyKey")]
    [InlineData("Value")]
    public async Task SetRaw_throws_when_a_required_input_is_missing(string missing)
    {
        var deviceId = Guid.NewGuid();
        var service = AcceptingDeviceService(deviceId, out _);

        var inputs = SetInputs(deviceId, "vendor_quirk", "wobble");
        inputs.Remove(missing);

        var act = async () => await new SetRawDevicePropertyBlock().ExecuteAsync(
            inputs, CreateSetContext(service, deviceId, new CapturingInputPlugin()), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage($"*{missing}*");
        await service.DidNotReceiveWithAnyArgs().SetRawPropertiesAsync(default, default, default!, default);
    }

    [Fact]
    public async Task GetRaw_fails_as_offline_when_no_source_is_online()
    {
        var deviceId = Guid.NewGuid();
        using var db = CreateDb();
        var source = SeedControllableDevice(db, deviceId, "Light");
        db.LogicalDevices.Include(d => d.Sources).Single(d => d.Id == deviceId)
            .RecordSourceHealth(source.Id, SourceHealth.Offline, Now);
        db.SaveChanges();

        var act = async () => await new GetRawDevicePropertyBlock().ExecuteAsync(
            GetInputs(deviceId, "vendor_quirk"), CreateContext(db), CancellationToken.None);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(Reeve.Contracts.Devices.WorkflowDeviceTargetCodes.DeviceOffline);
    }

    private static CanonicalContracts.CanonicalUnmappedProperty Prop(string key, string? currentValue) =>
        new(key, CanonicalContracts.UnmappedPropertyValueType.String, currentValue, Writable: true);

    private static CanonicalContracts.LightDevice LightWithUnmapped(
        Guid deviceId, params CanonicalContracts.CanonicalUnmappedProperty[] props) =>
        new(deviceId, "ext-light", "Lamp", Online: true, LastUpdateUtc: Now, IsOn: true,
            UnmappedProperties: props.Length == 0 ? Array.Empty<CanonicalContracts.CanonicalUnmappedProperty>() : props);

    private static JsonDocument SerializeLikeSink(CanonicalContracts.CanonicalDevice canonical) =>
        JsonSerializer.SerializeToDocument(canonical, canonical.GetType(), SinkOptions);

    private static Dictionary<string, object?> GetInputs(Guid deviceId, string propertyKey) =>
        new() { ["Device"] = new DeviceRef(deviceId), ["PropertyKey"] = propertyKey };

    private static Dictionary<string, object?> SetInputs(Guid deviceId, string propertyKey, object? value) =>
        new() { ["DeviceId"] = new DeviceRef(deviceId), ["PropertyKey"] = propertyKey, ["Value"] = value };

    private static Reeve.Application.Devices.IDeviceService AcceptingDeviceService(
        Guid deviceId, out IReadOnlyDictionary<string, JsonElement>? sent)
    {
        var holder = new Dictionary<string, JsonElement>();
        sent = holder;
        var service = Substitute.For<Reeve.Application.Devices.IDeviceService>();
        service.SetRawPropertiesAsync(Arg.Any<Guid>(), deviceId, Arg.Any<IReadOnlyDictionary<string, JsonElement>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                foreach (var (key, value) in call.Arg<IReadOnlyDictionary<string, JsonElement>>())
                    holder[key] = value.Clone();
                return Response(deviceId, CommandExecutionStatus.Accepted, null);
            });
        return service;
    }

    private static DeviceCommandResponse Response(Guid deviceId, CommandExecutionStatus status, string? failureReason) =>
        new(Guid.NewGuid(), deviceId, "vendor_quirk", status.ToString(), failureReason, Now, Now);

    private static WorkflowBlockContext CreateSetContext(
        Reeve.Application.Devices.IDeviceService service, Guid deviceId, IInputPlugin plugin, Guid? userId = null, bool hiddenFromOwner = false)
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(Arg.Any<Guid>()).Returns(plugin);
        var db = CreateDb();
        SeedControllableDevice(db, deviceId, "Light");
        return BuildContext(db, services =>
        {
            services.GetService(typeof(IPluginInstanceManager)).Returns(manager);
            services.GetService(typeof(Reeve.Application.Devices.IDeviceService)).Returns(service);
        }, userId ?? Guid.NewGuid(), hiddenFromOwner ? [deviceId] : []);
    }

    private static ReeveDbContext CreateDb() => new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private static void SeedDevice(ReeveDbContext db, Guid deviceId, string deviceType, JsonDocument? typedStateJson)
    {
        var source = new DeviceSource(PluginInstanceId, $"ext-{deviceId:N}", deviceType, "1.0", Now);
        var device = new LogicalDevice(deviceId, deviceType, $"Device {deviceId:N}", roomId: null, source, Now);
        db.LogicalDevices.Add(device);
        db.SaveChanges();

        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id, JsonDocument.Parse("{\"garbage\":123}"), Now, Now, typedStateJson));
        db.SaveChanges();
    }

    private static DeviceSource SeedControllableDevice(ReeveDbContext db, Guid deviceId, string deviceType)
    {
        var source = new DeviceSource(PluginInstanceId, $"ext-{deviceId:N}", deviceType, "1.0", Now);
        var device = new LogicalDevice(deviceId, deviceType, $"Device {deviceId:N}", roomId: null, source, Now);
        db.LogicalDevices.Add(device);
        db.SaveChanges();
        return source;
    }

    private static WorkflowBlockContext CreateContext(ReeveDbContext db) =>
        BuildContext(db, services => { }, Guid.NewGuid());

    private static WorkflowBlockContext BuildContext(
        ReeveDbContext db, Action<IServiceProvider> configure, Guid userId, params Guid[] hiddenFromOwner)
    {
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(ReeveDbContext)).Returns(db);
        var authorization = PropertyBlockTestSupport.OwnerAccess(hiddenFromOwner);
        services.GetService(typeof(Reeve.Application.Authorization.IAuthorizationService)).Returns(authorization);
        var liveStates = new FakeLiveDeviceStates();
        services.GetService(typeof(Reeve.Infrastructure.Devices.Grains.ILiveDeviceStates)).Returns(liveStates);
        configure(services);
        return new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = userId,
            Logger = Substitute.For<ILogger>(),
            Services = services,
        };
    }

    private sealed class CapturingInputPlugin : IInputPlugin
    {
        public string? DeviceSourceId { get; private set; }
        public string? CommandName { get; private set; }
        public string? PayloadJson { get; private set; }

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
        {
            DeviceSourceId = deviceSourceId;
            CommandName = commandName;
            PayloadJson = payloadJson;
            return Task.CompletedTask;
        }

        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, Now);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
