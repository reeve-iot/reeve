using AwesomeAssertions;
using Reeve.Application.Abstractions;

namespace Reeve.Application.Tests.Abstractions;

public sealed class EnumGuardsTests
{
    private enum Color
    {
        Red = 0,
        Green = 1,
        Blue = 2,
    }

    [Flags]
    private enum Permissions
    {
        None = 0,
        Read = 1,
        Write = 2,
        Delete = 4,
    }

    [Flags]
    private enum UlongFlags : ulong
    {
        None = 0,
        Low = 1,
        Mid = 1UL << 32,
        High = 1UL << 63,
    }

    [Fact]
    public void EnsureDefined_ReturnsValue_WhenDefined()
    {
        foreach (var value in new[] { Color.Red, Color.Green, Color.Blue })
        {
            EnumGuards.EnsureDefined(value, nameof(value)).Should().Be(value);
        }
    }

    [Fact]
    public void EnsureDefined_Throws_WhenOrdinalUndefined()
    {
        var undefined = (Color)99;

        var act = () => EnumGuards.EnsureDefined(undefined, "color");

        act.Should().Throw<ArgumentOutOfRangeException>()
            .Which.ParamName.Should().Be("color");
    }

    [Fact]
    public void EnsureDefined_Throws_WhenNegativeOrdinalUndefined()
    {
        var undefined = (Color)(-1);

        var act = () => EnumGuards.EnsureDefined(undefined, "color");

        act.Should().Throw<ArgumentOutOfRangeException>()
            .Which.ParamName.Should().Be("color");
    }

    [Fact]
    public void EnsureDefined_IncludesActualValueInMessage()
    {
        var undefined = (Color)99;

        var act = () => EnumGuards.EnsureDefined(undefined, "color");

        act.Should().Throw<ArgumentOutOfRangeException>()
            .Which.Message.Should().Contain("99");
    }

    [Fact]
    public void EnsureDefined_ReturnsValue_ForDefinedFlagMember()
    {
        var result = EnumGuards.EnsureDefined(Permissions.Write, "perm");

        result.Should().Be(Permissions.Write);
    }

    [Fact]
    public void EnsureDefined_Throws_ForUndefinedFlagCombination()
    {
        var combined = Permissions.Read | Permissions.Write;

        var act = () => EnumGuards.EnsureDefined(combined, "perm");

        act.Should().Throw<ArgumentOutOfRangeException>()
            .Which.ParamName.Should().Be("perm");
    }

    [Fact]
    public void EnsureDefinedFlags_ReturnsValue_ForValidFlagCombination()
    {
        var combined = Permissions.Read | Permissions.Write | Permissions.Delete;

        var result = EnumGuards.EnsureDefinedFlags(combined, "perm");

        result.Should().Be(combined);
    }

    [Fact]
    public void EnsureDefinedFlags_ReturnsValue_ForZero()
    {
        var result = EnumGuards.EnsureDefinedFlags(Permissions.None, "perm");

        result.Should().Be(Permissions.None);
    }

    [Fact]
    public void EnsureDefinedFlags_Throws_WhenBitOutsideDeclaredFlags()
    {
        var withStrayBit = Permissions.Read | (Permissions)8;

        var act = () => EnumGuards.EnsureDefinedFlags(withStrayBit, "perm");

        act.Should().Throw<ArgumentOutOfRangeException>()
            .Which.ParamName.Should().Be("perm");
    }

    [Fact]
    public void EnsureDefinedFlags_Throws_WhenAppliedToNonFlagEnum()
    {
        var act = () => EnumGuards.EnsureDefinedFlags(Color.Red, "color");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void EnsureDefinedFlags_ReturnsValue_ForHighBitFlagOnUlongEnum()
    {
        var result = EnumGuards.EnsureDefinedFlags(UlongFlags.High, "flags");

        result.Should().Be(UlongFlags.High);
    }

    [Fact]
    public void EnsureDefinedFlags_ReturnsValue_ForHighBitCompositeOnUlongEnum()
    {
        var composite = UlongFlags.High | UlongFlags.Low | UlongFlags.Mid;

        var result = EnumGuards.EnsureDefinedFlags(composite, "flags");

        result.Should().Be(composite);
    }

    [Fact]
    public void EnsureDefinedFlags_Throws_WhenBitOutsideDeclaredFlagsOnUlongEnum()
    {
        var withStrayBit = (UlongFlags)((ulong)UlongFlags.High | (1UL << 62));

        var act = () => EnumGuards.EnsureDefinedFlags(withStrayBit, "flags");

        act.Should().Throw<ArgumentOutOfRangeException>()
            .Which.ParamName.Should().Be("flags");
    }

    [Fact]
    public void ParseDefined_ReturnsValue_ForDeclaredName()
    {
        var result = EnumGuards.ParseDefined<Color>("Green", "color");

        result.Should().Be(Color.Green);
    }

    [Fact]
    public void ParseDefined_IsCaseInsensitive_ByDefault()
    {
        var result = EnumGuards.ParseDefined<Color>("green", "color");

        result.Should().Be(Color.Green);
    }

    [Fact]
    public void ParseDefined_Throws_ForUnknownName()
    {
        var act = () => EnumGuards.ParseDefined<Color>("Purple", "color");

        act.Should().Throw<ArgumentOutOfRangeException>()
            .Which.ParamName.Should().Be("color");
    }

    [Fact]
    public void ParseDefined_Throws_ForNumericStringMappingToUndefinedValue()
    {
        var act = () => EnumGuards.ParseDefined<Color>("99", "color");

        act.Should().Throw<ArgumentOutOfRangeException>()
            .Which.ParamName.Should().Be("color");
    }

    [Fact]
    public void ParseDefined_Throws_ForNumericStringMappingToDefinedValue()
    {
        var act = () => EnumGuards.ParseDefined<Color>("1", "color");

        act.Should().Throw<ArgumentOutOfRangeException>()
            .Which.ParamName.Should().Be("color");
    }

    [Fact]
    public void ParseDefined_Throws_WithNotDefinedMessage_ForNonAsciiDigitString()
    {
        var act = () => EnumGuards.ParseDefined<Color>("٩", "color");

        act.Should().Throw<ArgumentOutOfRangeException>()
            .Which.Message.Should().Contain("not a defined value");
    }

    [Fact]
    public void ParseDefined_Throws_WithNumericMessage_ForAsciiDigitString()
    {
        var act = () => EnumGuards.ParseDefined<Color>("1", "color");

        act.Should().Throw<ArgumentOutOfRangeException>()
            .Which.Message.Should().Contain("is a numeric value");
    }

    [Fact]
    public void ParseDefined_Throws_ForCommaSeparatedFlagsName()
    {
        var act = () => EnumGuards.ParseDefined<Permissions>("Read, Write", "perm");

        act.Should().Throw<ArgumentOutOfRangeException>()
            .Which.ParamName.Should().Be("perm");
    }

    [Fact]
    public void ParseDefined_Throws_ForNullOrWhitespace()
    {
        var actNull = () => EnumGuards.ParseDefined<Color>(null!, "color");
        var actEmpty = () => EnumGuards.ParseDefined<Color>("   ", "color");

        actNull.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("color");
        actEmpty.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("color");
    }
}
