using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class PluginWireTests
{
    private static readonly Guid InstanceId = Guid.Parse("0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68");
    private static readonly DateTimeOffset Observed = new(2026, 12, 2, 9, 15, 0, TimeSpan.Zero);

    public static TheoryData<string> DiscoveredKinds => new(DiscoveredSamples().Keys.OrderBy(name => name));

    [Fact]
    public void A_type_descriptor_round_trips_with_schema_options_and_matchers()
    {
        var descriptor = new PluginTypeDescriptor("reeve.demo", new PluginFactoryDescriptor(
            "Demo", "A demo plugin", PluginCategory.InputOutput,
            [
                new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, "localhost", "The host"),
                new PluginConfigField("mode", "Mode", PluginConfigFieldType.Select, false, false, "a", null)
                {
                    Options = [new PluginConfigFieldOption("a", "Alpha"), new PluginConfigFieldOption("b", "Beta")],
                },
                new PluginConfigField("token", "Token", PluginConfigFieldType.Password, true, true, null, null),
            ],
            [new PluginDiscoveryMatcher("mdns", new Dictionary<string, string> { ["service"] = "_demo._tcp" }, new Dictionary<string, string> { ["host"] = "x" })],
            ["network"], ["Light"], ["*.example.com"], true), new PluginPartsDescriptor([], [], []));

        var read = RoundTrip(descriptor);

        read.Should().BeEquivalentTo(descriptor, options => options.ComparingRecordsByMembers());
        read.Factory!.ConfigurationSchema[2].Sensitive.Should().BeTrue();
        read.Factory.ConfigurationSchema[1].Options.Should().HaveCount(2);
    }

    [Fact]
    public void A_block_only_descriptor_round_trips_without_a_factory()
    {
        var descriptor = PluginWireSamples.Entries()["PluginTypeDescriptor/blocks-only"].Value;

        var read = RoundTrip((PluginTypeDescriptor)descriptor);

        read.Factory.Should().BeNull();
        read.Parts.Should().BeEquivalentTo(((PluginTypeDescriptor)descriptor).Parts, options => options.ComparingRecordsByMembers());
        read.Parts.Blocks.Single().Inputs.Single().Sensitive.Should().BeTrue();
    }

    [Fact]
    public void Triggers_and_alert_subscribers_round_trip_with_their_schema()
    {
        var descriptor = (PluginTypeDescriptor)PluginWireSamples.Entries()["PluginTypeDescriptor/populated"].Value;

        var read = RoundTrip(descriptor);

        read.Parts.Triggers.Should().ContainSingle().Which.Should().BeEquivalentTo(descriptor.Parts.Triggers.Single(), options => options.ComparingRecordsByMembers());
        read.Parts.Triggers[0].ConfigurationSchema[1].Options.Should().ContainSingle();
        read.Parts.Triggers[0].FirePayloadSchema.Should().ContainSingle().Which.Name.Should().Be("deviceId");
        read.Parts.AlertSubscribers.Should().ContainSingle().Which.TypeName.Should().Be("Demo.AlertSubscriber");
    }

    [Theory]
    [MemberData(nameof(DiscoveredKinds))]
    public void Every_discovered_device_kind_round_trips(string kind)
    {
        var original = DiscoveredSamples()[kind];

        var read = RoundTrip<TypedDiscoveredDevice>(original);

        read.Should().BeOfType(original.GetType());
        read.Should().BeEquivalentTo(original, options => options.ComparingRecordsByMembers());
    }

    [Fact]
    public void Discovered_device_samples_cover_every_kind_the_sdk_declares()
    {
        var declared = typeof(TypedDiscoveredDevice)
            .GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonDerivedTypeAttribute), false)
            .Cast<System.Text.Json.Serialization.JsonDerivedTypeAttribute>()
            .Select(attribute => attribute.DerivedType.Name);

        DiscoveredSamples().Keys.Should().BeEquivalentTo(declared);
    }

    [Fact]
    public void A_typed_command_round_trips()
    {
        var command = new DeviceCommand(DeviceType.Light,
        [
            DeviceCommandValue.Toggle("isOn", true),
            DeviceCommandValue.Enum("mode", "heat"),
            DeviceCommandValue.Number("brightness", 42.5),
            DeviceCommandValue.Text("label", "hello"),
            DeviceCommandValue.OpenEnum("effect", "rainbow"),
            DeviceCommandValue.TokenSet("areas", ["kitchen", "hall"]),
            DeviceCommandValue.Color("color", new ColorValue(10, 20, 30)),
        ]);
        var request = new TypedCommandRequest(InstanceId, "src", command, false);

        var read = RoundTrip(request);

        read.Should().BeEquivalentTo(request, options => options.ComparingRecordsByMembers());
        read.Command.Values.Select(value => value.Kind).Should().Equal(command.Values.Select(value => value.Kind));
    }

    [Theory]
    [InlineData(DeviceEventRequest.Discovered)]
    [InlineData(DeviceEventRequest.Removed)]
    [InlineData(DeviceEventRequest.RawState)]
    [InlineData(DeviceEventRequest.State)]
    [InlineData(DeviceEventRequest.Capabilities)]
    [InlineData(DeviceEventRequest.Availability)]
    [InlineData(DeviceEventRequest.Occurred)]
    public void A_device_event_request_round_trips_for_every_kind(string kind)
    {
        var request = kind switch
        {
            DeviceEventRequest.Discovered => DeviceEventRequest.Create(InstanceId, kind, "src", observedAtUtc: Observed, device: DiscoveredSamples()["DiscoveredUnknownDevice"]),
            DeviceEventRequest.RawState => DeviceEventRequest.Create(InstanceId, kind, "src", observedAtUtc: Observed, rawPayload: "{\"on\":true}"),
            DeviceEventRequest.State => DeviceEventRequest.Create(InstanceId, kind, "src", observedAtUtc: Observed, stateJson: "{\"isOn\":true}", canonicalState: PoolCanonicalStates.ToWire(
                    new FanDevice(InstanceId, "src", "Fan", true, Observed, true) { ReportedKeys = new HashSet<string> { "isOn" } })),
            DeviceEventRequest.Capabilities => DeviceEventRequest.Create(InstanceId, kind, "src", observedAtUtc: Observed, descriptor: new CapabilityAvailabilityDescriptor(DeviceType.Fan,
                    [new CapabilityAvailability("isOn", CapabilityKind.Toggle, true, "Power")])),
            DeviceEventRequest.Availability => DeviceEventRequest.Create(InstanceId, kind, "src", observedAtUtc: Observed, online: false),
            DeviceEventRequest.Occurred => DeviceEventRequest.Create(InstanceId, kind, "src", observedAtUtc: Observed, @event: new DeviceEventOccurredEvent(InstanceId, DeviceEventTypeTokens.ButtonSingleClick, new DeviceEventPayload(ButtonIndex: 2), Observed)),
            _ => DeviceEventRequest.Create(InstanceId, kind, "src", observedAtUtc: Observed),
        };

        var read = RoundTrip(request);

        read.Should().BeEquivalentTo(request, options => options.Excluding(r => r.CanonicalState).ComparingRecordsByMembers());
        read.Kind.Should().Be(kind);
        if (request.CanonicalState is not null)
        {
            var expectedState = PoolCanonicalStates.FromWire(request.CanonicalState);
            PoolCanonicalStates.FromWire(read.CanonicalState!).Should().BeEquivalentTo(expectedState, options => options.ComparingRecordsByMembers());
            read.CanonicalState!.ReportedKeys.Should().Equal("isOn");
        }
    }

    [Fact]
    public void Protected_bytes_round_trip()
    {
        var request = new ProtectRequest(InstanceId, [0x00, 0xFF, 0x10]);

        var read = RoundTrip(request);

        read.Data.Should().Equal(0x00, 0xFF, 0x10);
    }

    [Fact]
    public void An_issue_request_round_trips_with_json_metadata()
    {
        using var document = JsonDocument.Parse("{\"count\":3,\"nested\":{\"a\":[1,2]}}");
        var metadata = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        var request = new RaiseIssueRequest(InstanceId, "code", IssueSeverity.Error, "message", "hint", "flow", metadata, "subject", "https://example.com/docs");

        var read = RoundTrip(request);

        read.Severity.Should().Be(IssueSeverity.Error);
        read.Metadata!["count"].GetInt32().Should().Be(3);
        read.Metadata["nested"].GetProperty("a").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public void A_redescribe_answer_round_trips_with_devices_and_replacements()
    {
        var answer = new RedescribeAnswer(RedescribeAnswer.Described, [DiscoveredSamples()["DiscoveredUnknownDevice"]], ["old"],
            [new SourceChannelReplacement("old", null, "new", 2) { OldChannelNumber = 1 }], null);

        var read = RoundTrip(answer);

        read.Should().BeEquivalentTo(answer, options => options.ComparingRecordsByMembers());
    }

    [Fact]
    public void A_health_report_and_a_notification_result_round_trip()
    {
        var report = new PluginHealthReport(PluginHealthStatus.Degraded, "slow", Observed);
        var results = new TestNotifyResponse([new NotificationChannelResult("push", false, "refused")]);

        RoundTrip(report).Should().BeEquivalentTo(report);
        RoundTrip(results).Should().BeEquivalentTo(results, options => options.ComparingRecordsByMembers());
    }

    [Fact]
    public void The_contract_names_and_facts_of_an_instance_round_trip()
    {
        var created = new CreateInstanceResponse(new InstanceCapabilities(
            [InstanceContracts.Input, InstanceContracts.InputTypedCommands, InstanceContracts.Onboarding, InstanceContracts.Observation, InstanceContracts.Drain],
            new InstanceFacts("mdns", "matter", "Matter", ["alpha", "beta"], 5, "1.2.3")));
        var bare = new CreateInstanceResponse(new InstanceCapabilities([], new InstanceFacts(null, null, null, null, null, null)));

        RoundTrip(created).Should().BeEquivalentTo(created, options => options.ComparingRecordsByMembers());
        RoundTrip(bare).Should().BeEquivalentTo(bare, options => options.ComparingRecordsByMembers());
    }

    [Fact]
    public void A_start_answer_round_trips_with_the_menu_and_with_lists_that_could_not_be_read()
    {
        var health = new PluginHealthReport(PluginHealthStatus.Healthy, null, Observed);
        var full = new StartInstanceResponse(
            health,
            new InstanceMenu(
                [new PluginViewDescriptor("status", "Status")],
                [new MenuNavEntry("Status", "status", null), new MenuNavEntry("Logs", "logs", "list")],
                [new ActionFlowEntry("pair", "Pair", "camera")],
                []));
        var unread = new StartInstanceResponse(health, new InstanceMenu(null, null, [], [new MenuFailure(MenuFailure.Views, "TimeoutException")]));

        var readFull = RoundTrip(full);
        var readUnread = RoundTrip(unread);

        readFull.Should().BeEquivalentTo(full, options => options.ComparingRecordsByMembers());
        readFull.Menu.Navigation![0].Icon.Should().BeNull();
        readUnread.Menu.Views.Should().BeNull();
        readUnread.Menu.Actions.Should().BeEmpty();
        readUnread.Menu.Failures.Should().Equal(unread.Menu.Failures);
    }

    [Fact]
    public void A_payload_without_a_member_that_has_a_value_in_code_is_refused()
    {
        var id = Guid.Parse("0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68");
        var command = new DeviceCommand(DeviceType.Light, [DeviceCommandValue.Toggle("isOn", true)]);

        RefusedWithout("forwarded", new ResyncRequest(id, false), PoolPluginJson.Default.ResyncRequest);
        RefusedWithout("forwarded", new RawCommandRequest(id, "s", "c", "{}", false), PoolPluginJson.Default.RawCommandRequest);
        RefusedWithout("forwarded", new TypedCommandRequest(id, "s", command, false), PoolPluginJson.Default.TypedCommandRequest);
    }

    private static void RefusedWithout<T>(string member, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(value, info))!.AsObject();
        node.Remove(member).Should().BeTrue();

        var act = () => JsonSerializer.Deserialize(node.ToJsonString(), info);

        act.Should().Throw<JsonException>($"{typeof(T).Name} without {member} is malformed");
    }

    [Fact]
    public void A_forwarded_flag_survives_the_round_trip_on_the_three_input_calls()
    {
        var id = Guid.Parse("0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68");
        var command = new DeviceCommand(DeviceType.Light, [DeviceCommandValue.Toggle("isOn", true)]);

        RoundTrip(new ResyncRequest(id, true)).Forwarded.Should().BeTrue();
        RoundTrip(new RawCommandRequest(id, "s", "c", "{}", true)).Forwarded.Should().BeTrue();
        RoundTrip(new TypedCommandRequest(id, "s", command, true)).Forwarded.Should().BeTrue();
        RoundTrip(new ResyncRequest(id, false)).Forwarded.Should().BeFalse();
    }

    [Fact]
    public void An_unknown_member_is_refused()
    {
        var json = "{\"instanceId\":\"0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68\",\"extra\":1}";

        var act = () => JsonSerializer.Deserialize(json, PoolPluginJson.Default.InstanceRef);

        act.Should().Throw<JsonException>();
    }

    private static T RoundTrip<T>(T value)
    {
        var info = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)PoolPluginJson.Default.GetTypeInfo(typeof(T))!;
        var json = JsonSerializer.Serialize(value, info);
        return JsonSerializer.Deserialize(json, info)!;
    }

    private static Dictionary<string, TypedDiscoveredDevice> DiscoveredSamples()
    {
        var toggle = new DiscoveredToggleFeature("isOn", "Power", true);
        var numeric = new DiscoveredNumericFeature("level", "Level", true, 0, 100, 1, "%");
        var options = new DiscoveredEnumFeature("mode", "Mode", true, ["a", "b"]) { Options = [new CapabilityOption("a", "src-a", ["x"])] };
        var channels = new[] { new DiscoveredSwitchChannel(1, "One", "state_l1", true) { SourceId = "ch1" } };
        IReadOnlyCollection<DiscoveredUnmappedProperty> unmapped =
            [new DiscoveredUnmappedProperty("vendor", "Vendor", false, "string", "x", ["x", "y"], "u", "d")];
        var replacements = new[] { new SourceChannelReplacement("old", "oldCh", "new", 3) };

        return new TypedDiscoveredDevice[]
        {
            new DiscoveredSwitchDevice("s", "n", "t", channels, toggle, options, unmapped) { Replacements = replacements },
            new DiscoveredLightDevice("s", "n", "t", toggle, numeric, numeric, new DiscoveredColorFeature("r", "g", "b", "Color", true), options, unmapped) { MusicMode = toggle },
            new DiscoveredOutletDevice("s", "n", "t", channels, numeric, UnmappedProperties: unmapped),
            new DiscoveredSensorDevice("s", "n", "t", numeric, numeric, UnmappedProperties: unmapped) { Flow = numeric },
            new DiscoveredClimateDevice("s", "n", "t", numeric, numeric, options, UnmappedProperties: unmapped),
            new DiscoveredCoverDevice("s", "n", "t", numeric, options, UnmappedProperties: unmapped),
            new DiscoveredLockDevice("s", "n", "t", options, numeric, UnmappedProperties: unmapped),
            new DiscoveredFanDevice("s", "n", "t", toggle, options, UnmappedProperties: unmapped),
            new DiscoveredSmokeCoDetectorDevice("s", "n", "t", toggle, UnmappedProperties: unmapped),
            new DiscoveredGasDetectorDevice("s", "n", "t", toggle, UnmappedProperties: unmapped),
            new DiscoveredValveDevice("s", "n", "t", toggle, options, UnmappedProperties: unmapped),
            new DiscoveredHumidifierDevice("s", "n", "t", toggle, numeric, UnmappedProperties: unmapped),
            new DiscoveredWaterHeaterDevice("s", "n", "t", toggle, numeric, UnmappedProperties: unmapped),
            new DiscoveredSirenDevice("s", "n", "t", toggle, options, UnmappedProperties: unmapped, WarningComposite: true),
            new DiscoveredMediaPlayerDevice("s", "n", "t", options, numeric, toggle, UnmappedProperties: unmapped),
            new DiscoveredAlarmControlPanelDevice("s", "n", "t", options, toggle, unmapped),
            new DiscoveredSceneControllerDevice("s", "n", "t", ["button.singleClick"], unmapped, Channels: [new DiscoveredSceneControllerChannel(1, "Top", ["button.singleClick"])]),
            new DiscoveredCoordinatorDevice("s", "n", "t", new DiscoveredTextFeature("fw", "Firmware", false), UnmappedProperties: unmapped),
            new DiscoveredVacuumDevice("s", "n", "t", options, UnmappedProperties: unmapped) { SelectedAreas = new DiscoveredTokenSetFeature("areas", "Areas", true, ["kitchen"]) },
            new DiscoveredCameraDevice("s", "n", "t", options, toggle),
            new DiscoveredChimeDevice("s", "n", "t", options, options, toggle, unmapped),
            new DiscoveredApplianceDevice("s", "n", "t", options, options, options, options, RemainingTime: numeric, IsOn: toggle, UnmappedProperties: unmapped),
            new DiscoveredUnknownDevice("s", "n", "t", unmapped),
        }.ToDictionary(device => device.GetType().Name);
    }
}
