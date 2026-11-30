using AwesomeAssertions;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Tests;

public class OnboardingLogRedactionTests
{
    [Theory]
    [InlineData("12345678", "[code length: 8]")]
    [InlineData("20202021", "[code length: 8]")]
    [InlineData("1", "[code length: 1]")]
    public void Redact_ReturnsCodeLengthToken(string code, string expected)
    {
        OnboardingLogRedaction.Redact(code).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Redact_NullOrEmpty_ReturnsSafeToken(string? code)
    {
        OnboardingLogRedaction.Redact(code).Should().Be("[code length: 0]");
    }

    [Fact]
    public void Redact_NeverReturnsTheRawCode()
    {
        const string secret = "98765432";

        var redacted = OnboardingLogRedaction.Redact(secret);

        redacted.Should().NotContain(secret, "the raw code must never appear in the redacted form");
        redacted.Should().Be("[code length: 8]");
    }
}
