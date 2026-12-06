using System.Text.Json;
using AwesomeAssertions;
using Fido2NetLib;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class VirtualAuthenticatorTests
{
    [Fact]
    public async Task An_assertion_it_produces_is_accepted_by_the_real_verifier()
    {
        using var f = await WebAuthnFixture.CreateWithRegisteredCredentialAsync();

        var begin = await f.Sut.BeginAssertionAsync(f.LoginChallengeToken, WebAuthnFixture.Verifier);
        var assertion = f.Authenticator.CreateAssertionResponse(
            begin.OptionsJson, WebAuthnFixture.RpId, WebAuthnFixture.Origin, userVerified: true);

        var result = await f.Sut.VerifyAssertionAsync(f.LoginChallengeToken, WebAuthnFixture.Verifier, assertion);

        result.UserId.Should().Be(f.UserId);
    }

    [Theory]
    [InlineData(false, 0x01)]
    [InlineData(true, 0x05)]
    public async Task It_can_produce_an_assertion_with_the_user_verified_flag_either_way(bool userVerified, int expectedFlags)
    {
        using var f = await WebAuthnFixture.CreateWithRegisteredCredentialAsync();
        var begin = await f.Sut.BeginAssertionAsync(f.LoginChallengeToken, WebAuthnFixture.Verifier);

        var assertion = f.Authenticator.CreateAssertionResponse(
            begin.OptionsJson, WebAuthnFixture.RpId, WebAuthnFixture.Origin, userVerified: userVerified);

        FlagsByteOf(assertion).Should().Be((byte)expectedFlags);
    }

    [Fact]
    public async Task The_signature_counter_it_reports_increases()
    {
        using var f = await WebAuthnFixture.CreateWithRegisteredCredentialAsync();

        await f.AssertOnceAsync();
        var second = await f.AssertOnceAsync();

        second.Should().NotBeNull();
        (await f.SignCountAsync()).Should().Be(2,
            "the stored counter is what the strictness check compares against, so a helper whose "
            + "counter never reached the database would leave the check untested");
    }

    [Fact]
    public async Task A_step_up_challenge_can_be_begun_through_the_fixture()
    {
        using var f = await WebAuthnFixture.CreateWithRegisteredCredentialAsync();

        var begin = await f.BeginStepUpAssertionAsync();

        begin.OptionsJson.Should().NotBeNullOrWhiteSpace();
        Fido2NetLib.AssertionOptions.FromJson(begin.OptionsJson).AllowCredentials.Should().ContainSingle()
            .Which.Id.Should().BeEquivalentTo(f.Authenticator.CredentialId,
                "the allow-list must name the credential the fixture registered, or an assertion "
                + "signed by it could never be offered");
    }

    private static byte FlagsByteOf(string assertionJson)
    {
        var response = JsonSerializer.Deserialize<AuthenticatorAssertionRawResponse>(assertionJson);
        return response!.Response!.AuthenticatorData[32];
    }
}
