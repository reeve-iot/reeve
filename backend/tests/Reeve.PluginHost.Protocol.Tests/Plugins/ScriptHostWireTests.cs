using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class ScriptHostWireTests
{
    private const string Subject = "4d0c2a5e-91b7-4f3a-8e26-7c1b5d9a0f34";

    public static TheoryData<string> Records => new(ScriptHostWireSamples.Entries().Keys.OrderBy(name => name));

    [Theory]
    [MemberData(nameof(Records))]
    public void Every_script_host_record_round_trips(string name)
    {
        var (value, info) = ScriptHostWireSamples.Entries()[name];

        var read = JsonSerializer.Deserialize(JsonSerializer.Serialize(value, info), info);

        read.Should().BeOfType(value.GetType());
        JsonSerializer.Serialize(read, info).Should().Be(JsonSerializer.Serialize(value, info));
    }

    [Fact]
    public void A_refusal_reason_travels_by_name_and_a_number_is_refused()
    {
        var info = PoolScriptJson.Default.ScriptTriggerResponse;
        var refused = new ScriptTriggerResponse(null, new ScriptStartRefusal(Guid.Parse(Subject), WorkflowStartRefusalReason.NotAdmitted, "not admitted", null), null);

        var written = JsonSerializer.Serialize(refused, info);
        var numbered = written.Replace("\"NotAdmitted\"", "8", StringComparison.Ordinal);

        written.Should().Contain("\"NotAdmitted\"");
        var act = () => JsonSerializer.Deserialize(numbered, info);
        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void An_unknown_member_is_refused()
    {
        var act = () => JsonSerializer.Deserialize($"{{\"subjectId\":\"{Subject}\",\"ownerUserId\":\"{Subject}\"}}", PoolScriptJson.Default.ScriptSubjectRequest);

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_request_names_its_subject_and_target_ids_but_no_value()
    {
        var request = new ScriptTriggerRequest(Guid.Parse(Subject), Guid.NewGuid(), new Dictionary<string, JsonElement> { ["Level"] = JsonElement.Parse("\"secret-level\"") });

        var text = request.ToString();

        text.Should().Contain(Subject).And.Contain("Level");
        text.Should().NotContain("secret-level");
    }

    [Fact]
    public void A_helper_increment_names_the_helper_but_not_the_delta()
    {
        var helper = Guid.NewGuid();
        var request = new ScriptHelperIncrementRequest(Guid.Parse(Subject), helper, 987654321);

        var text = request.ToString();

        text.Should().Contain(helper.ToString());
        text.Should().NotContain("987654321");
    }
}
