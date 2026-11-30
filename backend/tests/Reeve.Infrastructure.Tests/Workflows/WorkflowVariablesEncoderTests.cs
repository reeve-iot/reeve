using AwesomeAssertions;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows;

public sealed class WorkflowVariablesEncoderTests
{
    [Fact]
    public void Encode_EmptyDictionary_ReturnsEmptyObject()
    {
        var result = WorkflowVariablesEncoder.Encode(new Dictionary<string, object?>());
        result.Should().Be("{}");
    }

    [Fact]
    public void Encode_NullDictionary_ReturnsEmptyObject()
    {
        var result = WorkflowVariablesEncoder.Encode(null);
        result.Should().Be("{}");
    }

    [Fact]
    public void Encode_IsDeterministic_KeysAreSorted()
    {
        var dict1 = new Dictionary<string, object?>
        {
            ["z_key"] = "last",
            ["a_key"] = "first",
            ["m_key"] = 42
        };
        var dict2 = new Dictionary<string, object?>
        {
            ["m_key"] = 42,
            ["a_key"] = "first",
            ["z_key"] = "last"
        };

        var json1 = WorkflowVariablesEncoder.Encode(dict1);
        var json2 = WorkflowVariablesEncoder.Encode(dict2);

        json1.Should().Be(json2);
        json1.Should().Be("{\"a_key\":\"first\",\"m_key\":42,\"z_key\":\"last\"}");
    }

    [Fact]
    public void Encode_BooleanValues_CorrectRepresentation()
    {
        var dict = new Dictionary<string, object?> { ["flag"] = true, ["other"] = false };
        var json = WorkflowVariablesEncoder.Encode(dict);
        json.Should().Contain("\"flag\":true");
        json.Should().Contain("\"other\":false");
    }

    [Fact]
    public void Encode_NullValue_SerializesAsNull()
    {
        var dict = new Dictionary<string, object?> { ["key"] = null };
        var json = WorkflowVariablesEncoder.Encode(dict);
        json.Should().Be("{\"key\":null}");
    }

    [Fact]
    public void Encode_DateTimeOffset_UsesIso8601Utc()
    {
        var dto = new DateTimeOffset(2026, 1, 15, 10, 30, 0, TimeSpan.Zero);
        var dict = new Dictionary<string, object?> { ["ts"] = dto };
        var json = WorkflowVariablesEncoder.Encode(dict);
        json.Should().Contain("2026-01-15");
        json.Should().Contain("10:30:00");
    }

    [Fact]
    public void Decode_EmptyJson_ReturnsEmptyDictionary()
    {
        var result = WorkflowVariablesEncoder.Decode("{}");
        result.Should().BeEmpty();
    }

    [Fact]
    public void Decode_EncodedDict_RoundTrips()
    {
        var original = new Dictionary<string, object?> { ["x"] = 1L, ["y"] = "hello" };
        var json = WorkflowVariablesEncoder.Encode(original);
        var decoded = WorkflowVariablesEncoder.Decode(json);

        decoded.Should().ContainKey("x");
        decoded.Should().ContainKey("y");
        decoded["y"].Should().Be("hello");
    }

    [Fact]
    public void Encode_100Times_ProducesIdenticalOutput()
    {
        var dict = new Dictionary<string, object?>
        {
            ["alpha"] = "a",
            ["beta"] = 42,
            ["gamma"] = true
        };

        var firstResult = WorkflowVariablesEncoder.Encode(dict);
        for (var i = 0; i < 100; i++)
        {
            var result = WorkflowVariablesEncoder.Encode(dict);
            result.Should().Be(firstResult, $"iteration {i} produced different output");
        }
    }
}
