using AwesomeAssertions;
using Reeve.Application.Globalization;
using Xunit;

namespace Reeve.Application.Tests.Globalization;

public class CurrencyCodesTests
{
    [Theory]
    [InlineData("USD")]
    [InlineData("EUR")]
    [InlineData("PLN")]
    [InlineData("GBP")]
    public void Accepts_real_uppercase_iso_4217_codes(string code)
    {
        CurrencyCodes.IsValid(code).Should().BeTrue();
    }

    [Theory]
    [InlineData("usd")]
    [InlineData("Eur")]
    [InlineData("uSd")]
    public void Rejects_lowercase_codes(string code)
    {
        CurrencyCodes.IsValid(code).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("US")]
    [InlineData("USDD")]
    [InlineData("US1")]
    [InlineData("12 ")]
    [InlineData(null)]
    public void Rejects_malformed_codes(string? code)
    {
        CurrencyCodes.IsValid(code).Should().BeFalse();
    }

    [Theory]
    [InlineData("XYZ")]
    [InlineData("QQQ")]
    [InlineData("ZZZ")]
    public void Rejects_well_formed_but_fake_codes(string code)
    {
        if (CurrencyCodes.IsValid("USD"))
        {
            CurrencyCodes.IsValid(code).Should().BeFalse();
        }
    }
}
