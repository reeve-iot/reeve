using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginDev;

namespace Reeve.PluginDev.Tests;

public sealed class SchemaEvaluatorTests
{
    private const string BoundedNumber = """
        {"type":"object","properties":{"n":{"type":"number","minimum":-9007199254740991,"maximum":9007199254740991}}}
        """;

    private const string Integer = """{"type":"object","properties":{"n":{"type":"integer"}}}""";

    [Theory]
    [InlineData(BoundedNumber, "1e400", false)]
    [InlineData(BoundedNumber, "1e2147483647", false)]
    [InlineData(BoundedNumber, "1e9999999999", false)]
    [InlineData(BoundedNumber, "-1e9999999999", false)]
    [InlineData(BoundedNumber, "1.5e-9999999999", true)]
    [InlineData(BoundedNumber, "1E+00000000000000000002", true)]
    [InlineData(BoundedNumber, "9007199254740991", true)]
    [InlineData(BoundedNumber, "9007199254740992", false)]
    [InlineData(Integer, "1e9999999999", true)]
    [InlineData(Integer, "1.5e9999999999", true)]
    [InlineData(Integer, "1.5e-9999999999", false)]
    [InlineData(Integer, "10e-1", true)]
    [InlineData(Integer, "0e-9999999999", true)]
    public void A_number_is_judged_by_its_value_whatever_the_size_of_its_exponent(string schema, string literal, bool valid)
    {
        using var instance = JsonDocument.Parse($$"""{"n":{{literal}}}""");

        SchemaEvaluator.Build(schema).Evaluate(instance.RootElement).IsValid.Should().Be(valid, "n = {0}", literal);
    }

    [Theory]
    [InlineData("^a$", "a", true)]
    [InlineData("^a$", "a\n", false)]
    [InlineData("^literal:.*$", "literal:a\rb", false)]
    [InlineData("^literal:.*$", "literal:a\u2028b", false)]
    [InlineData("\\S", "\u00a0\u2003", false)]
    [InlineData("\\S", " x ", true)]
    [InlineData("^\\d$", "\u0663", false)]
    [InlineData("^.$", "\ud83d\ude00", true)]
    public void A_pattern_is_an_ECMA_262_regular_expression(string pattern, string value, bool valid)
    {
        var schema = $$"""{"type":"string","pattern":{{JsonSerializer.Serialize(pattern)}}}""";
        using var instance = JsonDocument.Parse(JsonSerializer.Serialize(value));

        SchemaEvaluator.Build(schema).Evaluate(instance.RootElement).IsValid.Should().Be(valid, "{0} against {1}", JsonSerializer.Serialize(value), pattern);
    }

    [Theory]
    [InlineData("""{"a":1e9999999999,"b":[2E-12345678901, 3e+0000000000000000005],"c":"1e9999999999"}""",
        """{"a":1e1000000000,"b":[2E-1000000000, 3e+0000000000000000005],"c":"1e9999999999"}""")]
    [InlineData("""{"a":1e999999999,"b":1.5e-10}""", """{"a":1e999999999,"b":1.5e-10}""")]
    public void Only_an_exponent_past_a_billion_is_rewritten(string json, string expected)
    {
        SchemaEvaluator.WithExponentsInRange(json).Should().Be(expected);
    }
}
