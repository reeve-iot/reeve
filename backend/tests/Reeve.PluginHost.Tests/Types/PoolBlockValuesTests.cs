using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;
using ReeveWorkflow.Abstractions;
using Xunit;
using static Reeve.PluginHost.Tests.Types.BlockRig;

namespace Reeve.PluginHost.Tests.Types;

public sealed class PoolBlockValuesTests
{
    public static TheoryData<string, string, string, string> Rows => new()
    {
        { "Text", "\"a\"", "System.String", "a" },
        { "Number", "2.5", "System.Double", "2.5" },
        { "Number", "3", "System.Double", "3" },
        { "Count", "7", "System.Int64", "7" },
        { "Flag", "true", "System.Boolean", "True" },
        { "When", "\"2026-03-05T10:00:00+01:00\"", "System.DateTimeOffset", "2026-03-05T10:00:00.0000000+01:00" },
        { "MaybeCount", "null", "null", "null" },
        { "MaybeCount", "4", "System.Int64", "4" },
        { "MaybeText", "null", "null", "null" },
        { "MaybeText", "\"x\"", "System.String", "x" },
        { "Counts", "[1,null,3]", "System.Collections.Generic.List`1[System.Nullable`1[System.Int64]]", "[1,null,3]" },
        { "Lookup", """{"a":["x","y"],"b":[]}""", "System.Collections.Generic.Dictionary`2[System.String,System.Collections.Generic.List`1[System.String]]", "{a:[x,y],b:[]}" },
        { "Target", "\"b9d1c2a0-0000-0000-0000-000000000001\"", "Reeve.Contracts.Devices.DeviceRef", "DeviceRef { Id = b9d1c2a0-0000-0000-0000-000000000001 }" },
        { "Targets", "[\"b9d1c2a0-0000-0000-0000-000000000002\"]", "System.Collections.Generic.List`1[Reeve.Contracts.Devices.DeviceRef]", "[DeviceRef { Id = b9d1c2a0-0000-0000-0000-000000000002 }]" },
        { "Scores", """{"a":1,"b":2.5}""", "System.Collections.Generic.Dictionary`2[System.String,System.Double]", "{a:1,b:2.5}" },
        { "Instants", "[\"2026-03-05T10:00:00Z\"]", "System.Collections.Generic.List`1[System.DateTimeOffset]", "[2026-03-05T10:00:00.0000000+00:00]" },
    };

    public static TheoryData<string, string, string> Keys => new()
    {
        { "Suffix", "\"!\"", "System.String" },
        { "Limit", "3", "System.Int64" },
        { "Ratio", "1.5", "System.Double" },
        { "Enabled", "false", "System.Boolean" },
        { "Settings", """{"a":1}""", "System.Text.Json.JsonElement" },
        { "Tags", """["a","b"]""", "System.Text.Json.JsonElement" },
        { "Missing", "null", "null" },
    };

    public static TheoryData<string> NotDates => new()
    {
        "\"tomorrow\"",
        "\"2026-03-05T10:00:00\"",
        "\"2026-03-05\"",
        "12345",
        "true",
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task Inputs_arrive_in_the_clr_shape_of_their_declared_type(string input, string rawJson, string clrType, string text)
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var outputs = await rig.OutputsAsync(binding, Request("pool-fixture.probe", (input, rawJson)));

        outputs["Report"].GetProperty(input).GetString().Should().Be(clrType);
        outputs["Values"].GetProperty(input).GetString().Should().Be(text);
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public async Task A_configuration_key_without_a_port_arrives_as_its_json_shape(string key, string rawJson, string clrType)
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var outputs = await rig.OutputsAsync(binding, Request("pool-fixture.probe", (key, rawJson)));

        outputs["Report"].GetProperty(key).GetString().Should().Be(clrType);
    }

    [Fact]
    public async Task A_date_arrives_as_the_instant_its_text_names()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var outputs = await rig.OutputsAsync(binding, Request("pool-fixture.probe", ("When", "\"2026-03-05T23:30:00-05:00\""), ("Instants", "[\"2026-03-06T04:30:00Z\"]")));

        var values = outputs["Values"];
        var offset = DateTimeOffset.Parse(values.GetProperty("When").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        offset.Offset.Should().Be(TimeSpan.FromHours(-5));
        offset.UtcDateTime.Should().Be(new DateTime(2026, 3, 6, 4, 30, 0, DateTimeKind.Utc));
        values.GetProperty("Instants").GetString().Should().Be("[2026-03-06T04:30:00.0000000+00:00]");
    }

    [Theory]
    [MemberData(nameof(NotDates))]
    public async Task A_text_that_is_not_a_date_with_an_offset_is_refused_naming_the_port(string rawJson)
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.probe", ("When", rawJson)));

        failure.Code.Should().Be(PluginCallCodes.PluginArgumentInvalid);
        failure.Message.Should().Contain("When");
        failure.Message.Should().NotContain("tomorrow").And.NotContain("2026-03-05").And.NotContain("12345");
    }

    [Theory]
    [InlineData("Text", "null")]
    [InlineData("Count", "null")]
    [InlineData("Flag", "null")]
    [InlineData("Lookup", """{"a":[null]}""")]
    [InlineData("Scores", """{"a":null}""")]
    public async Task A_null_on_a_non_nullable_port_is_refused_naming_the_port(string input, string rawJson)
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.probe", (input, rawJson)));

        failure.Code.Should().Be(PluginCallCodes.PluginArgumentInvalid);
        failure.Message.Should().Contain(input);
    }

    [Theory]
    [InlineData("Count", "\"seven\"")]
    [InlineData("Count", "7.5")]
    [InlineData("Text", "5")]
    [InlineData("Flag", "\"true\"")]
    [InlineData("Number", "\"1\"")]
    [InlineData("Counts", "5")]
    [InlineData("Lookup", """["a"]""")]
    [InlineData("Target", "\"seven\"")]
    [InlineData("Target", "7")]
    [InlineData("Targets", "[\"seven\"]")]
    public async Task A_value_that_does_not_fit_its_declared_type_is_refused_naming_the_port_and_no_value(string input, string rawJson)
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.probe", (input, rawJson)));

        failure.Code.Should().Be(PluginCallCodes.PluginArgumentInvalid);
        failure.Message.Should().Contain(input).And.NotContain("seven").And.NotContain("7.5");
    }

    public static TheoryData<string, string, string, string> TypedRows => new()
    {
        { "Device", "\"b9d1c2a0-0000-0000-0000-000000000001\"", "Reeve.Contracts.Devices.DeviceRef", "DeviceRef { Id = b9d1c2a0-0000-0000-0000-000000000001 }" },
        { "Room?", "\"b9d1c2a0-0000-0000-0000-000000000003\"", "Reeve.Contracts.Household.RoomRef", "RoomRef { Id = b9d1c2a0-0000-0000-0000-000000000003 }" },
        { "Room?", "null", "null", "null" },
        { "Scene", "\"b9d1c2a0-0000-0000-0000-000000000004\"", "System.Guid", "b9d1c2a0-0000-0000-0000-000000000004" },
        { "Collection<Room>", "[\"b9d1c2a0-0000-0000-0000-000000000003\"]", "System.Collections.Generic.List`1[Reeve.Contracts.Household.RoomRef]", "[RoomRef { Id = b9d1c2a0-0000-0000-0000-000000000003 }]" },
        { "Int", "4", "System.Int64", "4" },
        { "Number", "4", "System.Double", "4" },
    };

    [Theory]
    [MemberData(nameof(TypedRows))]
    public async Task An_input_the_block_does_not_declare_arrives_in_the_shape_of_the_type_the_request_names(
        string declaration, string rawJson, string clrType, string text)
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var outputs = await rig.OutputsAsync(binding, Request("pool-fixture.probe", ("Extra", rawJson)).Typed(("Extra", declaration)));

        outputs["Report"].GetProperty("Extra").GetString().Should().Be(clrType);
        outputs["Values"].GetProperty("Extra").GetString().Should().Be(text);
    }

    [Theory]
    [InlineData("Device", "\" b9d1c2a0-0000-0000-0000-000000000001 \"")]
    [InlineData("Room", "\"b9d1c2a0000000000000000000000001\"")]
    [InlineData("Scene", "\"kitchen\"")]
    [InlineData("Device", "null")]
    public async Task A_reference_that_is_not_an_id_in_its_canonical_form_is_refused_naming_the_port(string declaration, string rawJson)
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.probe", ("Extra", rawJson)).Typed(("Extra", declaration)));

        failure.Code.Should().Be(PluginCallCodes.PluginArgumentInvalid);
        failure.Message.Should().Contain("Extra").And.NotContain("kitchen");
    }

    [Fact]
    public async Task Outputs_cross_as_json_and_a_date_as_its_iso_text()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var outputs = await rig.OutputsAsync(binding, Request("pool-fixture.outputs"));

        outputs["Text"].GetString().Should().Be("typed");
        outputs["Count"].GetInt64().Should().Be(5);
        outputs["When"].GetString().Should().Be("2026-03-05T10:00:00+01:00");
        outputs["Items"].GetRawText().Should().Be("[1,2]");
        outputs["Nothing"].ValueKind.Should().Be(JsonValueKind.Null);
        outputs["Payload"].GetRawText().Should().Be("""{"a":1,"b":["x","y"]}""");
    }

    [Fact]
    public async Task An_output_without_a_port_crosses_as_json()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var outputs = await rig.OutputsAsync(binding, Request("pool-fixture.outputs", ("Mode", "\"extra\"")));

        outputs["Undeclared"].GetInt64().Should().Be(7);
    }

    [Fact]
    public async Task An_output_that_cannot_be_carried_names_the_output_and_its_type_and_no_value()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await rig.OpenBlockScopeAsync();

        var failure = await rig.FailureAsync(binding, Request("pool-fixture.outputs", ("Mode", "\"unserializable\"")));

        failure.Code.Should().Be(BlockFaults.OutputNotCarried);
        failure.Data[BlockFaults.OutputKey].Should().Be("Text");
        failure.Data[BlockFaults.ExceptionTypeKey].Should().Be("Action");
        failure.Message.Should().Contain("Text").And.Contain("System.Action");
    }

    [Fact]
    public void A_json_port_arrives_as_a_cloned_element()
    {
        using var document = JsonDocument.Parse("""{"a":[1,2]}""");
        var factory = new InputOnlyFactory(new BlockPortDefinition("Payload", "Payload", PortValueType.Json, false));

        var read = PoolBlockValues.ReadInputs(factory, new Dictionary<string, JsonElement> { ["Payload"] = document.RootElement }, null);

        document.Dispose();
        read["Payload"].Should().BeOfType<JsonElement>().Which.GetRawText().Should().Be("""{"a":[1,2]}""");
    }

    [Fact]
    public void A_device_subtype_port_the_block_declares_arrives_as_a_device_reference()
    {
        var lamp = Guid.NewGuid();
        var factory = new InputOnlyFactory(new BlockPortDefinition("Lamp", "Lamp", PortValueType.Of("LightDevice"), false));

        var read = PoolBlockValues.ReadInputs(factory, new Dictionary<string, JsonElement> { ["Lamp"] = Json($"\"{lamp:D}\"") }, null);

        read["Lamp"].Should().Be(new Reeve.Contracts.Devices.DeviceRef(lamp));
    }

    [Fact]
    public void A_null_on_a_json_port_is_refused_naming_the_port()
    {
        var factory = new InputOnlyFactory(new BlockPortDefinition("Payload", "Payload", PortValueType.Json, false));

        var act = () => PoolBlockValues.ReadInputs(factory, new Dictionary<string, JsonElement> { ["Payload"] = Json("null") }, null);

        act.Should().Throw<PoolCallException>().Which.Should().Match<PoolCallException>(failure =>
            failure.Code == PluginCallCodes.PluginArgumentInvalid && failure.Message.Contains("Payload", StringComparison.Ordinal));
    }

    private sealed class InputOnlyFactory(params BlockPortDefinition[] inputs) : IWorkflowBlockFactory
    {
        public string BlockTypeId => "test.inputs";

        public string DisplayName => "Inputs";

        public string Description => "Declares inputs only.";

        public string Category => "Test";

        public IReadOnlyCollection<BlockPortDefinition> Inputs => inputs;

        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }
}
