using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class UtilityEnumTests
{
    [Theory]
    [InlineData("Electricity", UtilityType.Electricity)]
    [InlineData("Heat", UtilityType.Heat)]
    [InlineData("0", UtilityType.Electricity)]
    [InlineData("4", UtilityType.Heat)]
    public void Parse_DefinedValue_ReturnsMember(string value, UtilityType expected)
    {
        UtilityEnum.Parse<UtilityType>(value, "UtilityType").Should().Be(expected);
    }

    [Theory]
    [InlineData("999")]
    [InlineData("5")]
    [InlineData("-1")]
    [InlineData("Electron")]
    [InlineData("electricity")]
    [InlineData("")]
    [InlineData(" ")]
    public void Parse_InvalidValue_ThrowsArgumentException(string value)
    {
        var act = () => UtilityEnum.Parse<UtilityType>(value, "UtilityType");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*is not a valid UtilityType*");
    }

    [Fact]
    public void Parse_ErrorMessage_IsControlled_NoLeakedBclTextOrParameterSuffix()
    {
        var act = () => UtilityEnum.Parse<UtilityType>("999", "UtilityType");

        var ex = act.Should().Throw<ArgumentException>().Which;
        ex.Message.Should().Be("'999' is not a valid UtilityType.");
        ex.Message.Should().NotContain("Requested value", "the BCL parse message must not leak");
        ex.Message.Should().NotContain("(Parameter", "single-arg ctor must not append a parameter suffix");
    }

    [Fact]
    public void Parse_WorksAcrossTheOtherUtilityEnums()
    {
        UtilityEnum.Parse<MeasurementKind>("InstantaneousPower", "MeasurementKind").Should().Be(MeasurementKind.InstantaneousPower);
        UtilityEnum.Parse<TariffMode>("AdvancedFormula", "Mode").Should().Be(TariffMode.AdvancedFormula);
        UtilityEnum.Parse<TariffVariableKind>("Constant", "Kind").Should().Be(TariffVariableKind.Constant);
        UtilityEnum.Parse<TariffComponentType>("FixedPerDay", "ComponentType").Should().Be(TariffComponentType.FixedPerDay);

        var act = () => UtilityEnum.Parse<TariffComponentType>("17", "ComponentType");
        act.Should().Throw<ArgumentException>().WithMessage("*not a valid ComponentType*");
    }
}
