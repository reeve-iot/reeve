using AwesomeAssertions;
using Reeve.Application.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using Xunit;

namespace Reeve.Application.Tests.Automations;

public sealed class ClockExpressionSchemaTests
{
    public static TheoryData<string> OfferedFields() => [.. ClockExpressionSchema.Now.Children!.Select(field => field.Name)];

    [Theory]
    [MemberData(nameof(OfferedFields))]
    public void A_clock_field_the_editor_offers_types_as_the_term_it_shows(string name)
    {
        var offered = ClockExpressionSchema.Now.Children!.Single(field => field.Name == name);

        var typed = ExpressionTyper.Type($"${{now.{name}}}", new ExpressionTypingScope.Builder().Build());

        typed.Tree.Should().NotBeNull(typed.Refusal?.Message);
        typed.Tree!.Term.Should().Be(PortTerm.Parse(offered.Type, PortTermGrammar.Document));
    }
}
