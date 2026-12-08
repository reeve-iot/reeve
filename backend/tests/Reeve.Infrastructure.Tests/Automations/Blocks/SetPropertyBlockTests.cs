using AwesomeAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using static Reeve.Infrastructure.Tests.Automations.Blocks.PropertyBlockTestSupport;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class SetPropertyBlockTests
{
    private readonly Guid deviceId = Guid.NewGuid();
    private readonly Guid commandLogId = Guid.NewGuid();
    private readonly IDeviceService deviceService = Substitute.For<IDeviceService>();
    private CanonicalDeviceCommandRequest? sent;

    public SetPropertyBlockTests()
    {
        deviceService.SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(call =>
            {
                sent = call.ArgAt<CanonicalDeviceCommandRequest>(2);
                return Respond(CommandExecutionStatus.Accepted);
            });
    }

    private DeviceCommandResponse Respond(CommandExecutionStatus status, string? failure = null) =>
        new(commandLogId, deviceId, "key", status.ToString(), failure, Now, Now);

    private Task<IReadOnlyDictionary<string, object?>> Run(ReeveDbContext db, string key, object? value) =>
        new SetPropertyBlock().ExecuteAsync(
            new Dictionary<string, object?>(Target(deviceId, key)) { ["Value"] = value },
            Context(db, deviceService), CancellationToken.None);

    private ReeveDbContext Seeded(string deviceType)
    {
        var db = CreateDb();
        SeedDevice(db, deviceId, state: null, deviceType: deviceType);
        return db;
    }

    public static TheoryData<string, string, object, DeviceCommandValue> Commands() => new()
    {
        { "Light", "light.isOn", true, DeviceCommandValue.Toggle("light.isOn", true) },
        { "Light", "light.brightness", 65d, DeviceCommandValue.Number("light.brightness", 65) },
        { "Lock", "lock.lockState", "locked", DeviceCommandValue.Enum("lock.lockState", "locked") },
        { "Lock", "lock.changedBy", "keypad", DeviceCommandValue.Text("lock.changedBy", "keypad") },
        { "Light", "light.effect", "rainbow", DeviceCommandValue.OpenEnum("light.effect", "rainbow") },
        { "Switch", "switch.channels[2].isOn", false, DeviceCommandValue.Toggle("switch.channels[2].isOn", false) },
        { "Outlet", "outlet.channels[0].isOn", true, DeviceCommandValue.Toggle("outlet.channels[0].isOn", true) },
    };

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task It_sends_the_command_of_the_keys_catalogue_kind(string deviceType, string key, object value, DeviceCommandValue expected)
    {
        using var db = Seeded(deviceType);

        var result = await Run(db, key, value);

        sent!.DeviceType.Should().Be(Enum.Parse<DeviceType>(deviceType));
        sent.Values.Should().ContainSingle().Which.Should().BeEquivalentTo(expected);
        await deviceService.Received(1).SendCanonicalCommandAsync(
            Arg.Any<Guid>(), deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>(), Arg.Any<string?>());
        result["Status"].Should().Be(CommandExecutionStatus.Accepted.ToString());
        result["CommandLogId"].Should().Be(commandLogId.ToString("D"));
    }

    [Theory]
    [InlineData("Kitchen,Hall")]
    [InlineData("")]
    public async Task A_token_set_is_sent_as_its_tokens_and_the_empty_set_as_empty(string joined)
    {
        var tokens = joined.Split(',', StringSplitOptions.RemoveEmptyEntries);
        using var db = Seeded("Vacuum");

        await Run(db, "vacuum.selectedAreas", new List<string>(tokens));

        var command = sent!.Values.Should().ContainSingle().Which;
        (command.Key, command.Kind).Should().Be(("vacuum.selectedAreas", CapabilityKind.TokenSet));
        command.TokensValue.Should().Equal(tokens);
    }

    [Theory]
    [InlineData("light.isOn", "true")]
    [InlineData("light.isOn", 1L)]
    [InlineData("light.brightness", 65L)]
    [InlineData("light.brightness", "65")]
    [InlineData("lock.lockState", true)]
    [InlineData("vacuum.selectedAreas", "Kitchen")]
    [InlineData("light.isOn", null)]
    public async Task A_value_off_the_CLR_type_of_the_keys_term_is_refused_naming_the_port(string key, object? value)
    {
        using var db = Seeded("Light");

        var act = () => Run(db, key, value);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*'Value'*");
        sent.Should().BeNull();
    }

    [Theory]
    [InlineData("light.color")]
    [InlineData("switch.channels")]
    [InlineData("scenecontroller.channels[1].isOn")]
    [InlineData("light.nonexistent")]
    public async Task A_key_the_catalogue_gives_no_term_fails_with_its_code_and_sends_nothing(string key)
    {
        using var db = Seeded("Light");

        var act = () => Run(db, key, true);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.PropertyKeyNotInCatalogue);
        sent.Should().BeNull();
    }

    [Fact]
    public async Task An_id_naming_no_device_fails_as_not_found_and_sends_nothing()
    {
        using var db = CreateDb();

        var act = () => Run(db, "light.isOn", true);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.DeviceNotFound);
        sent.Should().BeNull();
    }

    [Theory]
    [InlineData("device.channel.missing")]
    [InlineData("device.capability.missing")]
    [InlineData("device.target.unsupported-by-source")]
    [InlineData("device.capability.controllability-lost")]
    [InlineData("device.capability.value-domain-changed")]
    public async Task A_refusal_naming_a_code_fails_the_node_with_that_code(string code)
    {
        using var db = Seeded("Light");
        var refusal = new InvalidDeviceCommandException("no such target", code);
        deviceService.SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .ThrowsAsync(refusal);

        var act = () => Run(db, "light.isOn", true);

        var failure = (await act.Should().ThrowAsync<DeviceTargetException>()).Which;
        failure.Code.Should().Be(code);
        failure.InnerException.Should().BeSameAs(refusal);
    }

    [Fact]
    public async Task A_device_hidden_from_the_owner_fails_as_not_found_like_a_missing_one()
    {
        using var db = Seeded("Light");
        deviceService.SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .ThrowsAsync(new DeviceAccessDeniedException(deviceId));

        var act = () => new SetPropertyBlock().ExecuteAsync(
            new Dictionary<string, object?>(Target(deviceId, "light.isOn")) { ["Value"] = true },
            Context(db, deviceService, hiddenFromOwner: [deviceId]), CancellationToken.None);

        (await act.Should().ThrowAsync<DeviceTargetException>()).Which.Code.Should().Be(WorkflowDeviceTargetCodes.DeviceNotFound);
    }

    [Fact]
    public async Task A_device_the_owner_may_view_but_not_control_keeps_the_access_refusal()
    {
        using var db = Seeded("Light");
        deviceService.SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .ThrowsAsync(new DeviceAccessDeniedException(deviceId));

        var act = () => Run(db, "light.isOn", true);

        await act.Should().ThrowAsync<DeviceAccessDeniedException>();
    }

    [Fact]
    public async Task A_refusal_with_no_code_is_left_as_it_is()
    {
        using var db = Seeded("Light");
        deviceService.SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .ThrowsAsync(new InvalidDeviceCommandException("This device is retired."));

        var act = () => Run(db, "light.isOn", true);

        await act.Should().ThrowAsync<InvalidDeviceCommandException>().WithMessage("This device is retired.");
    }

    [Fact]
    public async Task A_command_the_device_reports_failed_fails_the_node()
    {
        using var db = Seeded("Light");
        deviceService.SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Respond(CommandExecutionStatus.Failed, "plugin offline"));

        var act = () => Run(db, "light.isOn", true);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*plugin offline*");
    }

    [Fact]
    public async Task A_target_that_is_not_a_property_ref_is_refused_naming_the_port()
    {
        using var db = Seeded("Light");

        var act = () => new SetPropertyBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Target"] = new DevicePortValue(deviceId), ["Value"] = true },
            Context(db, deviceService), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*'Target'*");
        sent.Should().BeNull();
    }

    [Theory]
    [InlineData("Boolean", true)]
    [InlineData("Number", 21.5)]
    [InlineData("String", "locked")]
    public void A_node_with_a_literal_target_and_value_compiles(string typeArgument, object value)
    {
        var result = Compile(new SetPropertyBlockFactory(), typeArgument, deviceId, "light.isOn",
            new Dictionary<string, object?> { ["Value"] = value });

        result.Diagnostics.Should().BeEmpty();
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public void A_repeated_set_is_declared_safe_to_retry()
    {
        new SetPropertyBlockFactory().IsIdempotent.Should().BeTrue();
    }
}
