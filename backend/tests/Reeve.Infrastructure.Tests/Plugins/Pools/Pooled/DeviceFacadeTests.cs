using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Contracts;
using Reeve.Application.Plugins;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class DeviceFacadeTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    private static readonly Guid DeviceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid UserId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public async Task Visible_devices_reach_the_plugin_as_the_facade_returned_them()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "devices.visible"));
        var read = Grant<IDeviceReadAccess>(instance);
        IReadOnlyCollection<DeviceSummary> devices = [Summary("Lamp", "a"), Summary("Fan", 1.5)];
        read.GetVisibleDevicesAsync(Arg.Any<CancellationToken>()).Returns(devices);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = Outcomes(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse();
        outcome.Json.Should().Be(JsonSerializer.Serialize(devices, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task Visible_devices_for_a_user_pass_the_user_id()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "devices.visible"), ("facade-user", UserId.ToString()));
        var read = Grant<IDeviceReadAccess>(instance);
        IReadOnlyCollection<DeviceSummary> devices = [Summary("Lamp", "a")];
        read.GetVisibleDevicesForUserAsync(UserId, Arg.Any<CancellationToken>()).Returns(devices);

        await instance.Plugin.StartAsync(CancellationToken.None);

        Outcomes(probe).Should().ContainSingle().Which.Json.Should().Be(JsonSerializer.Serialize(devices, JsonSerializerOptions.Web));
        await read.DidNotReceive().GetVisibleDevicesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unmapped_values_of_visible_devices_and_of_details_arrive_as_clr_values()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var id = Guid.NewGuid();
        var instance = rig.NewInstance(
            ("probe", probe.Path),
            ("facade", "devices.visible-types,devices.details-types"),
            ("facade-user", UserId.ToString()),
            ("facade-arg", id.ToString()));
        var read = Grant<IDeviceReadAccess>(instance);
        IReadOnlyCollection<DeviceSummary> summaries = [Summary("Lamp", "a"), Summary("Fan", 1.5), Summary("Plug", true)];
        IReadOnlyCollection<DeviceDetail> details = [Detail(id, "a", 1.5, true)];
        read.GetVisibleDevicesAsync(Arg.Any<CancellationToken>()).Returns(summaries);
        read.GetVisibleDevicesForUserAsync(UserId, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(details);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcomes = Outcomes(probe);
        outcomes.Should().HaveCount(2);
        outcomes[0].Json.Should().Be("[\"String\",\"Double\",\"Boolean\"]");
        outcomes[1].Json.Should().Be("[\"String\",\"Double\",\"Boolean\"]");
    }

    [Fact]
    public async Task Device_details_pass_the_user_and_the_ids_in_order()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var instance = rig.NewInstance(
            ("probe", probe.Path),
            ("facade", "devices.details"),
            ("facade-user", UserId.ToString()),
            ("facade-arg", string.Join(',', ids)));
        var read = Grant<IDeviceReadAccess>(instance);
        IReadOnlyCollection<Guid>? received = null;
        IReadOnlyCollection<DeviceDetail> details = [Detail(ids[0], "a")];
        read.GetVisibleDevicesForUserAsync(UserId, Arg.Do<IReadOnlyCollection<Guid>>(value => received = value.ToList()), Arg.Any<CancellationToken>()).Returns(details);

        await instance.Plugin.StartAsync(CancellationToken.None);

        received.Should().Equal(ids);
        Outcomes(probe).Should().ContainSingle().Which.Json.Should().Be(JsonSerializer.Serialize(details, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task A_device_that_is_not_visible_is_null_in_the_plugin()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "devices.get"), ("facade-device", DeviceId.ToString()));
        var read = Grant<IDeviceReadAccess>(instance);
        read.GetDeviceAsync(DeviceId, Arg.Any<CancellationToken>()).Returns((DeviceDetail?)null);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = Outcomes(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse();
        outcome.Json.Should().Be("null");
    }

    [Fact]
    public async Task An_unmapped_property_value_arrives_as_a_clr_value()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "devices.unmapped-types"), ("facade-device", DeviceId.ToString()));
        var read = Grant<IDeviceReadAccess>(instance);
        read.GetDeviceAsync(DeviceId, Arg.Any<CancellationToken>()).Returns(Detail(DeviceId, "a", 1.5, true));

        await instance.Plugin.StartAsync(CancellationToken.None);

        Outcomes(probe).Should().ContainSingle().Which.Json.Should().Be("[\"String\",\"Double\",\"Boolean\"]");
    }

    [Fact]
    public async Task Metadata_set_get_all_and_delete_reach_the_facade_with_the_same_json()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        const string Stored = "{\"room\":\"hall\",\"level\":3}";
        var instance = rig.NewInstance(
            ("probe", probe.Path),
            ("facade", "devices.metadata"),
            ("facade-device", DeviceId.ToString()),
            ("facade-arg", Stored));
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        Grant<IDeviceReadAccess>(instance).DeviceMetadata.Returns(metadata);
        string? written = null;
        metadata.SetAsync(DeviceId, Arg.Do<JsonDocument?>(document => written = document?.RootElement.GetRawText()), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        metadata.GetAsync(DeviceId, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<JsonDocument?>(JsonDocument.Parse("{\"read\":true}")));
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?> { [DeviceId] = JsonDocument.Parse("[1,2]"), [UserId] = null }));

        await instance.Plugin.StartAsync(CancellationToken.None);

        written.Should().Be(Stored);
        await metadata.Received(1).DeleteAsync(DeviceId, Arg.Any<CancellationToken>());
        var outcome = Outcomes(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse();
        outcome.Json.Should().Be($"{{\"afterSet\":{JsonSerializer.Serialize(Stored)},\"get\":{{\"read\":true}},\"all\":{{\"{DeviceId}\":[1,2],\"{UserId}\":null}}}}");
    }

    [Fact]
    public async Task A_canonical_command_reaches_the_facade_with_the_same_values_and_its_answer_comes_back()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var command = new CanonicalDeviceCommandRequest(DeviceType.Light, [DeviceCommandValue.Toggle("power", true)]);
        var instance = rig.NewInstance(
            ("probe", probe.Path),
            ("facade", "devices.command"),
            ("facade-device", DeviceId.ToString()),
            ("facade-arg", JsonSerializer.Serialize(command, JsonSerializerOptions.Web)));
        var control = Grant<IDeviceControlAccess>(instance);
        var answer = Answer();
        CanonicalDeviceCommandRequest? received = null;
        control.SendCanonicalCommandAsync(DeviceId, Arg.Do<CanonicalDeviceCommandRequest>(value => received = value), Arg.Any<CancellationToken>()).Returns(answer);

        await instance.Plugin.StartAsync(CancellationToken.None);

        JsonSerializer.Serialize(received, JsonSerializerOptions.Web).Should().Be(JsonSerializer.Serialize(command, JsonSerializerOptions.Web));
        Outcomes(probe).Should().ContainSingle().Which.Json.Should().Be(JsonSerializer.Serialize(answer, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task A_canonical_command_for_a_user_passes_the_user_id()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var command = new CanonicalDeviceCommandRequest(DeviceType.Light, [DeviceCommandValue.Toggle("power", false)]);
        var instance = rig.NewInstance(
            ("probe", probe.Path),
            ("facade", "devices.command"),
            ("facade-device", DeviceId.ToString()),
            ("facade-user", UserId.ToString()),
            ("facade-arg", JsonSerializer.Serialize(command, JsonSerializerOptions.Web)));
        var control = Grant<IDeviceControlAccess>(instance);
        var answer = Answer();
        control.SendCanonicalCommandForUserAsync(UserId, DeviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>()).Returns(answer);

        await instance.Plugin.StartAsync(CancellationToken.None);

        Outcomes(probe).Should().ContainSingle().Which.Json.Should().Be(JsonSerializer.Serialize(answer, JsonSerializerOptions.Web));
        await control.DidNotReceive().SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Raw_properties_reach_the_facade_as_json_values()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(
            ("probe", probe.Path),
            ("facade", "devices.raw"),
            ("facade-device", DeviceId.ToString()),
            ("facade-arg", "{\"brightness\":50,\"name\":\"x\",\"nested\":{\"a\":[1]}}"));
        var control = Grant<IDeviceControlAccess>(instance);
        var answer = Answer();
        Dictionary<string, string>? received = null;
        control.SetRawPropertiesAsync(
                DeviceId,
                Arg.Do<IReadOnlyDictionary<string, JsonElement>>(value => received = value.ToDictionary(pair => pair.Key, pair => pair.Value.GetRawText())),
                Arg.Any<CancellationToken>())
            .Returns(answer);

        await instance.Plugin.StartAsync(CancellationToken.None);

        received.Should().BeEquivalentTo(new Dictionary<string, string> { ["brightness"] = "50", ["name"] = "\"x\"", ["nested"] = "{\"a\":[1]}" });
        Outcomes(probe).Should().ContainSingle().Which.Json.Should().Be(JsonSerializer.Serialize(answer, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task Controlling_a_device_outside_the_grant_throws_permission_denied_with_the_permission_code()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var command = new CanonicalDeviceCommandRequest(DeviceType.Light, [DeviceCommandValue.Toggle("power", true)]);
        var instance = rig.NewInstance(
            ("probe", probe.Path),
            ("facade", "devices.command"),
            ("facade-device", DeviceId.ToString()),
            ("facade-arg", JsonSerializer.Serialize(command, JsonSerializerOptions.Web)));
        var control = Grant<IDeviceControlAccess>(instance);
        control.SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginPermissionDeniedException(PluginPermissions.DevicesControl));

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = Outcomes(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().Be(nameof(PluginPermissionDeniedException));
        outcome.Field("code").Should().Be(PluginPermissions.DevicesControl);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_contributed_event_reaches_the_facade_and_its_answer_comes_back(bool accepted)
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var occurred = new DeviceEventOccurredEvent(DeviceId, "button", new DeviceEventPayload(ButtonIndex: 2), DateTimeOffset.UnixEpoch);
        var observed = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var instance = rig.NewInstance(
            ("probe", probe.Path),
            ("facade", "devices.contribute"),
            ("facade-device", DeviceId.ToString()),
            ("facade-observed", observed.ToString("O", System.Globalization.CultureInfo.InvariantCulture)),
            ("facade-arg", JsonSerializer.Serialize(occurred, JsonSerializerOptions.Web)));
        var contribution = Grant<IDeviceEventContribution>(instance);
        DeviceEventOccurredEvent? received = null;
        DateTimeOffset? receivedObserved = null;
        contribution.ContributeEventAsync(DeviceId, Arg.Do<DeviceEventOccurredEvent>(value => received = value), Arg.Do<DateTimeOffset?>(value => receivedObserved = value), Arg.Any<CancellationToken>()).Returns(accepted);

        await instance.Plugin.StartAsync(CancellationToken.None);

        received.Should().Be(occurred);
        receivedObserved.Should().Be(observed);
        Outcomes(probe).Should().ContainSingle().Which.Json.Should().Be(accepted ? "true" : "false");
    }

    [Theory]
    [InlineData("devices.feed", FeedKind.State)]
    [InlineData("devices.feed-typed", FeedKind.Typed)]
    public async Task Subscribing_to_a_state_feed_registers_a_subscription_of_that_kind_with_the_backend(string action, FeedKind kind)
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", action));
        Grant<IDeviceReadAccess>(instance);

        await instance.Plugin.StartAsync(CancellationToken.None);

        Outcomes(probe).Should().ContainSingle().Which.Failed.Should().BeFalse();
        var request = rig.FeedSubscribes.Should().ContainSingle().Which;
        request.InstanceId.Should().Be(instance.InstanceId);
        request.Kind.Should().Be(kind);
    }

    [Fact]
    public async Task A_device_list_larger_than_a_frame_fails_with_a_message_that_names_the_limit()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(
            ("probe", probe.Path),
            ("facade", "devices.visible,devices.get"),
            ("facade-device", DeviceId.ToString()));
        var read = Grant<IDeviceReadAccess>(instance);
        IReadOnlyCollection<DeviceSummary> huge = [Summary(new string('x', 1_100_000), "a")];
        read.GetVisibleDevicesAsync(Arg.Any<CancellationToken>()).Returns(huge);
        read.GetDeviceAsync(DeviceId, Arg.Any<CancellationToken>()).Returns(Detail(DeviceId, "a"));

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcomes = Outcomes(probe);
        outcomes.Should().HaveCount(2);
        outcomes[0].Failed.Should().BeTrue();
        outcomes[0].Field("type").Should().Be("HostCallFailedException");
        outcomes[0].Field("message").Should().Contain("1048576");
        outcomes[1].Failed.Should().BeFalse();
    }

    [Fact]
    public async Task A_plugin_without_devices_read_gets_null()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "devices.has-read,devices.visible"));
        var read = Substitute.For<IDeviceReadAccess>();
        instance.Host.TryGet<IDeviceReadAccess>().Returns(read);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcomes = Outcomes(probe);
        outcomes.Should().HaveCount(2);
        outcomes[0].Json.Should().Be("false");
        outcomes[1].Failed.Should().BeTrue();
        read.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancelled_read_cancels_the_facade_call()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        using var gateDirectory = new TemporaryDirectory();
        var gate = Path.Combine(gateDirectory.Path, "cancel");
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "devices.visible"), ("facade-cancel-after", gate));
        var read = Grant<IDeviceReadAccess>(instance);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        read.GetVisibleDevicesAsync(Arg.Any<CancellationToken>()).Returns(async call =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }

            return (IReadOnlyCollection<DeviceSummary>)[];
        });

        try
        {
            var starting = instance.Plugin.StartAsync(CancellationToken.None);
            await WaitAsync(entered.Task, "the backend device read to be entered");
            File.WriteAllText(gate, "cancel");
            await WaitAsync(cancelled.Task, "the backend device read to see its cancellation");
            await WaitAsync(starting, "the plugin start to finish after the cancelled read");
        }
        finally
        {
            File.WriteAllText(gate, "cancel");
        }

        var outcome = Outcomes(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().BeOneOf(nameof(OperationCanceledException), nameof(TaskCanceledException));
    }

    private static async Task WaitAsync(Task task, string waitedFor)
    {
        try
        {
            await task.WaitAsync(Guard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The test waited {Guard.TotalSeconds:0} s for {waitedFor}.");
        }
    }

    private static T Grant<T>(PooledRig.RigInstance instance)
        where T : class
    {
        var facade = Substitute.For<T>();
        instance.Host.Has<T>().Returns(true);
        instance.Host.TryGet<T>().Returns(facade);
        return facade;
    }

    private static IReadOnlyList<Outcome> Outcomes(ProbeFile probe) =>
        probe.Lines()
            .Where(line => line.StartsWith(Outcome.ResultPrefix, StringComparison.Ordinal) || line.StartsWith(Outcome.ErrorPrefix, StringComparison.Ordinal))
            .Select(Outcome.Parse)
            .ToList();

    private static EffectiveDeviceAccessResponse Access(Guid id) => new(id, true, true, "role", null);

    private static DeviceCommandResult Answer() =>
        PluginFacadeRecordMapper.ToRecord(
            new DeviceCommandResponse(Guid.NewGuid(), DeviceId, "power", "Completed", null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));

    private static DeviceSummary Summary(string name, object? value) =>
        PluginFacadeRecordMapper.ToRecord(new TypedDeviceSummaryResponse(
            Guid.NewGuid(), "src", name, "Light", "Online", null, null, null, null, null, null, null, "Fresh", true, Access(DeviceId),
            [new UnmappedPropertyResponse("k", "K", "string", value, null, null, null, false, null, null)]));

    private static DeviceDetail Detail(Guid id, params object?[] values) =>
        PluginFacadeRecordMapper.ToRecord(new TypedDeviceDetailResponse(
            id, "src", "Lamp", "Light", "Online", null, null, null, null, null, null, null, "Fresh", null, true, [], Access(id),
            values.Select((value, index) => new UnmappedPropertyResponse($"k{index}", "K", "string", value, null, null, null, false, null, null)).ToList(),
            []));

    private sealed record Outcome(bool Failed, string Json)
    {
        public const string ResultPrefix = "facade-result:";
        public const string ErrorPrefix = "facade-error:";

        public static Outcome Parse(string line) =>
            line.StartsWith(ResultPrefix, StringComparison.Ordinal)
                ? new Outcome(false, line[ResultPrefix.Length..])
                : new Outcome(true, line[ErrorPrefix.Length..]);

        public string? Field(string name)
        {
            using var document = JsonDocument.Parse(Json);
            return document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("pool-gate-").FullName;

        public void Dispose() => Directory.Delete(Path, true);
    }
}
