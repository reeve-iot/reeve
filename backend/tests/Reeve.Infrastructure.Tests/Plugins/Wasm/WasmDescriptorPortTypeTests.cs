using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Wasm;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmDescriptorPortTypeTests
{
    [Theory]
    [InlineData("\"String\"", "String")]
    [InlineData("\"Device\"", "Device")]
    [InlineData("\"Collection<Device>\"", "Collection<Device>")]
    public void A_named_type_is_read_as_that_name(string valueType, string expected) =>
        FirstInput(valueType).Type.Should().Be(PortValueType.Of(expected));

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    [InlineData("\" String \"")]
    public void A_port_that_declares_no_type_is_refused_by_name(string valueType)
    {
        var parse = () => FirstInput(valueType);

        parse.Should().Throw<JsonException>().WithMessage("*'weather.forecast'*'p'*valueType*");
    }

    [Fact]
    public void A_port_whose_type_is_absent_altogether_is_refused_by_name()
    {
        var parse = () => WasmDescriptorJson.Parse(
            """{"schemaVersion":"1.0.0","workflowBlocks":[{"blockTypeId":"b","outputs":[{"name":"q"}]}]}""");

        parse.Should().Throw<JsonException>().WithMessage("*'b'*'q'*valueType*");
    }

    [Fact]
    public void A_name_beginning_with_Collection_is_reserved_and_refused_with_the_grammar_s_own_message()
    {
        var parse = () => FirstInput("\"CollectionDevice\"");

        var refusal = parse.Should().Throw<JsonException>().Which;
        var syntax = refusal.InnerException.Should().BeOfType<PortTypeSyntaxException>().Which;
        refusal.Message.Should().Contain("'weather.forecast'").And.Contain("'p'").And.Contain(syntax.Message)
            .And.Contain("Collection<T>");
        syntax.Error.Fault.Should().Be(PortTypeSyntaxFault.ReservedCollectionPrefix);
    }

    [Fact]
    public void An_ordinal_is_refused_by_name_rather_than_guessed()
    {
        var parse = () => FirstInput("6");

        parse.Should().Throw<JsonException>()
            .WithMessage("*'weather.forecast'*'p'*valueType*name*");
    }

    private static BlockPortDefinition FirstInput(string valueType) =>
        WasmDescriptorJson.Parse(
                $$"""
                  {"schemaVersion":"1.0.0","workflowBlocks":[{"blockTypeId":"weather.forecast",
                  "inputs":[{"name":"p","valueType":{{valueType}}}]}]}
                  """)
            .WorkflowBlocks[0].Inputs[0];
}
