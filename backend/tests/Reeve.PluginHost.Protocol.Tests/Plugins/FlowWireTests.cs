using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class FlowWireTests
{
    public static TheoryData<string> Records => new(FlowWireSamples.Entries().Keys.OrderBy(name => name));

    [Theory]
    [MemberData(nameof(Records))]
    public void Every_flow_record_round_trips(string name)
    {
        var (value, info) = FlowWireSamples.Entries()[name];

        var written = JsonSerializer.Serialize(value, info);

        var read = JsonSerializer.Deserialize(written, info);

        read.Should().BeOfType(value.GetType());
        JsonSerializer.Serialize(read, info).Should().Be(written);
    }

    [Theory]
    [MemberData(nameof(Records))]
    public void No_flow_record_prints_an_answer_a_token_or_a_client_secret(string name)
    {
        var (value, _) = FlowWireSamples.Entries()[name];

        var text = value.ToString()!;

        text.Should().NotBeNullOrEmpty();
        text.Should().NotContain(FlowWireSamples.Marker);
    }

    [Fact]
    public void A_submit_request_prints_its_step_and_the_names_of_its_answers()
    {
        var (value, _) = FlowWireSamples.Entries()["ConfigSubmitRequest/populated"];

        var text = value.ToString()!;

        text.Should().Contain("start").And.Contain("password").And.Contain("count");
    }

    [Fact]
    public void A_result_prints_its_kind_its_step_and_the_names_of_the_final_configuration()
    {
        var (value, _) = FlowWireSamples.Entries()["FlowResultWire/finish"];

        var text = value.ToString()!;

        text.Should().Contain("Finish").And.Contain("password").And.NotContain(FlowWireSamples.Marker);
    }

    [Theory]
    [InlineData("{\"kind\":\"Next\"}")]
    [InlineData("{\"kind\":\"next\",\"step\":null,\"finalConfig\":null,\"message\":null,\"stepId\":null,\"intervalMs\":null}")]
    [InlineData("{\"kind\":\"3\",\"step\":null,\"finalConfig\":null,\"message\":null,\"stepId\":null,\"intervalMs\":null}")]
    [InlineData("{\"kind\":3,\"step\":null,\"finalConfig\":null,\"message\":null,\"stepId\":null,\"intervalMs\":null}")]
    public void A_result_with_a_missing_member_or_a_kind_that_is_not_a_name_is_refused(string json)
    {
        var act = () => JsonSerializer.Deserialize(json, PoolPluginJson.Default.FlowResultWire);

        act.Should().Throw<JsonException>();
    }
}
