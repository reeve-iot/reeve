using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Helpers;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperResultTypesTests
{
    [Theory]
    [InlineData("Boolean")]
    [InlineData("Int")]
    [InlineData("Number")]
    [InlineData("String")]
    [InlineData("DateTime")]
    [InlineData("Boolean?")]
    [InlineData("Int?")]
    [InlineData("Number?")]
    [InlineData("String?")]
    [InlineData("DateTime?")]
    [InlineData("Collection<Int>")]
    [InlineData("Collection<String>?")]
    [InlineData("Collection<DateTime>")]
    [InlineData("Collection<Int?>")]
    [InlineData("Collection<String?>?")]
    public void A_library_scalar_term_or_a_collection_of_one_is_a_result_type(string text)
    {
        HelperResultTypes.TryParse(text, out var term).Should().BeTrue();
        term!.ToString().Should().Be(text);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" Int")]
    [InlineData("Int ")]
    [InlineData("int")]
    [InlineData("collection<Int>")]
    [InlineData("Json")]
    [InlineData("Json?")]
    [InlineData("Collection<Json>")]
    [InlineData("Collection<Collection<Int>>")]
    [InlineData("Collection<Json?>")]
    [InlineData("Device")]
    [InlineData("LightDevice")]
    [InlineData("Float")]
    [InlineData("Any")]
    [InlineData("$T")]
    [InlineData("Int??")]
    [InlineData("Collection<>")]
    public void Anything_else_is_not_a_result_type(string text) =>
        HelperResultTypes.TryParse(text, out _).Should().BeFalse();

    [Fact]
    public void No_text_is_not_a_result_type() => HelperResultTypes.TryParse(null, out _).Should().BeFalse();

    [Theory]
    [InlineData("Number", "Number", true)]
    [InlineData("Number?", "Number", true)]
    [InlineData("Number?", "Number?", true)]
    [InlineData("Number", "Number?", false)]
    [InlineData("Number", "Int", false)]
    [InlineData("Number?", "Int", false)]
    [InlineData("Int", "Number", false)]
    [InlineData("String", "Json?", false)]
    [InlineData("Collection<Int>", "Collection<Int>", true)]
    [InlineData("Collection<Int>?", "Collection<Int>", true)]
    [InlineData("Collection<Int>", "Collection<Number>", false)]
    [InlineData("Boolean", "Null", false)]
    public void The_expression_result_must_be_the_declared_term_or_its_non_null_form(
        string declared, string result, bool admitted)
    {
        var declaredTerm = PortTerm.Parse(declared, PortTermGrammar.Document);
        var resultTerm = result == "Null" ? PortTerm.Null : PortTerm.Parse(result, PortTermGrammar.Document);

        HelperResultTypes.Admits(declaredTerm, resultTerm).Should().Be(admitted);
    }

    [Theory]
    [InlineData("Boolean", "true", typeof(bool), true)]
    [InlineData("Int", "5", typeof(long), 5L)]
    [InlineData("Number", "2.5", typeof(double), 2.5)]
    [InlineData("Number", "3", typeof(double), 3.0)]
    [InlineData("String", "\"warm\"", typeof(string), "warm")]
    public void A_stored_value_reads_in_the_CLR_type_of_its_term(string term, string stored, Type clr, object expected)
    {
        HelperResultTypes.TryRead(stored, PortTerm.Parse(term, PortTermGrammar.Document), out var value).Should().BeTrue();

        value.Should().BeOfType(clr).And.Be(expected);
    }

    [Fact]
    public void A_stored_instant_reads_as_a_DateTimeOffset()
    {
        HelperResultTypes.TryRead("\"2026-10-18T10:30:00+00:00\"", PortTerm.Parse("DateTime", PortTermGrammar.Document), out var value)
            .Should().BeTrue();

        value.Should().BeOfType<DateTimeOffset>().Which.Should().Be(new DateTimeOffset(2026, 10, 18, 10, 30, 0, TimeSpan.Zero));
    }

    [Fact]
    public void A_stored_array_reads_as_a_list_of_the_element_CLR_type()
    {
        HelperResultTypes.TryRead("[1,2,3]", PortTerm.Parse("Collection<Int>", PortTermGrammar.Document), out var ints).Should().BeTrue();
        ints.Should().BeAssignableTo<IReadOnlyList<long>>().Which.Should().Equal(1L, 2L, 3L);

        HelperResultTypes.TryRead("[\"a\",\"b\"]", PortTerm.Parse("Collection<String>", PortTermGrammar.Document), out var texts).Should().BeTrue();
        texts.Should().BeAssignableTo<IReadOnlyList<string>>().Which.Should().Equal("a", "b");

        HelperResultTypes.TryRead("[]", PortTerm.Parse("Collection<Number>", PortTermGrammar.Document), out var none).Should().BeTrue();
        none.Should().BeAssignableTo<IReadOnlyList<double>>().Which.Should().BeEmpty();
    }

    [Fact]
    public void A_nullable_element_reads_with_its_nulls()
    {
        HelperResultTypes.TryRead("[1,null,3]", PortTerm.Parse("Collection<Int?>", PortTermGrammar.Document), out var ints).Should().BeTrue();
        ints.Should().BeAssignableTo<IReadOnlyList<long?>>().Which.Should().Equal(1L, null, 3L);

        HelperResultTypes.TryRead("[\"a\",null]", PortTerm.Parse("Collection<String?>", PortTermGrammar.Document), out var texts).Should().BeTrue();
        texts.Should().BeAssignableTo<IReadOnlyList<string?>>().Which.Should().Equal("a", null);
    }

    [Fact]
    public void A_stored_null_reads_as_null_under_a_nullable_term_and_not_at_all_under_another()
    {
        HelperResultTypes.TryRead("null", PortTerm.Parse("Int?", PortTermGrammar.Document), out var value).Should().BeTrue();
        value.Should().BeNull();

        HelperResultTypes.TryRead("null", PortTerm.Parse("Int", PortTermGrammar.Document), out _).Should().BeFalse();
        HelperResultTypes.TryRead("null", PortTerm.Parse("Collection<String>", PortTermGrammar.Document), out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("Int", "\"5\"")]
    [InlineData("Int", "5.5")]
    [InlineData("Int", "true")]
    [InlineData("Number", "\"2.5\"")]
    [InlineData("Boolean", "\"true\"")]
    [InlineData("Boolean", "1")]
    [InlineData("String", "5")]
    [InlineData("String", "null")]
    [InlineData("DateTime", "5")]
    [InlineData("DateTime", "\"yesterday\"")]
    [InlineData("Collection<Int>", "[1,\"2\"]")]
    [InlineData("Collection<Int>", "5")]
    [InlineData("Collection<String>", "[\"a\",null]")]
    [InlineData("Collection<Int>", "[1,null]")]
    [InlineData("Int", "")]
    [InlineData("Int", "{")]
    public void A_stored_value_off_its_term_does_not_read(string term, string stored) =>
        HelperResultTypes.TryRead(stored, PortTerm.Parse(term, PortTermGrammar.Document), out _).Should().BeFalse();

    [Fact]
    public void An_evaluated_value_is_written_as_the_JSON_that_reads_back_as_itself()
    {
        var instant = new DateTimeOffset(2026, 10, 18, 10, 30, 0, TimeSpan.Zero);
        var cases = new (string Term, object Value)[]
        {
            ("Boolean", true), ("Int", 7L), ("Number", 2.5), ("Number", 3.0), ("String", "warm"),
            ("DateTime", instant), ("Collection<Int>", new List<long> { 1, 2 }), ("Collection<String>", new List<string> { "a" }),
        };

        foreach (var (term, value) in cases)
        {
            var json = HelperJsonText.Write(value);
            json.Should().NotBeNull();
            JsonDocument.Parse(json!).Dispose();
            HelperResultTypes.TryRead(json!, PortTerm.Parse(term, PortTermGrammar.Document), out var back).Should().BeTrue(term);
            if (value is System.Collections.IEnumerable and not string)
                ((System.Collections.IEnumerable)back!).Cast<object>().Should().Equal(((System.Collections.IEnumerable)value).Cast<object>());
            else
                back.Should().Be(value);
        }
    }
}
