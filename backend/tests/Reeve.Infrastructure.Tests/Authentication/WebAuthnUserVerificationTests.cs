using System.Text.Json;
using AwesomeAssertions;
using Fido2NetLib;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class WebAuthnUserVerificationTests
{
    private const string LibraryUserVerificationMessage =
        "User Verified flag not set in authenticator data and user verification was required";

    private const string UserVerificationReason = "user_verification_required";

    [Fact]
    public async Task A_step_up_asks_for_user_verification_even_when_the_global_says_preferred()
    {
        using var f = await WebAuthnFixture.CreateWithRegisteredCredentialAsync(
            globalUv: WebAuthnUserVerificationRequirement.Preferred);

        var begin = await f.Sut.BeginAssertionAsync(
            f.StepUpChallengeToken, WebAuthnFixture.Verifier, requireUserVerification: true);

        begin.OptionsJson.Should().Contain("\"userVerification\":\"required\"");
    }

    [Fact]
    public async Task The_login_door_keeps_the_configured_global()
    {
        using var f = await WebAuthnFixture.CreateWithRegisteredCredentialAsync(
            globalUv: WebAuthnUserVerificationRequirement.Preferred);

        var begin = await f.Sut.BeginAssertionAsync(
            f.LoginChallengeToken, WebAuthnFixture.Verifier, requireUserVerification: false);

        begin.OptionsJson.Should().Contain("\"userVerification\":\"preferred\"");
    }

    [Fact]
    public async Task A_step_up_assertion_without_user_verification_is_now_REFUSED()
    {
        using var f = await WebAuthnFixture.CreateWithRegisteredCredentialAsync(
            globalUv: WebAuthnUserVerificationRequirement.Preferred);

        var begin = await f.BeginStepUpAssertionAsync();

        var assertion = f.Authenticator.CreateAssertionResponse(
            begin.OptionsJson, WebAuthnFixture.RpId, WebAuthnFixture.Origin, userVerified: false);

        FlagsByteOf(assertion).Should().Be(0x01);

        var refusal = await FluentActions
            .Awaiting(() => f.Sut.VerifyAssertionAsync(
                f.StepUpChallengeToken, WebAuthnFixture.Verifier, assertion, allowStepUpChallenge: true))
            .Should().ThrowAsync<WebAuthnVerificationException>();

        refusal.Which.Message.Should().Be(LibraryUserVerificationMessage);

        refusal.Which.Reason.Should().Be(UserVerificationReason);
    }

    [Fact]
    public async Task A_step_up_assertion_WITH_user_verification_is_accepted()
    {
        using var f = await WebAuthnFixture.CreateWithRegisteredCredentialAsync(
            globalUv: WebAuthnUserVerificationRequirement.Preferred);

        var begin = await f.BeginStepUpAssertionAsync();

        var assertion = f.Authenticator.CreateAssertionResponse(
            begin.OptionsJson, WebAuthnFixture.RpId, WebAuthnFixture.Origin, userVerified: true);

        FlagsByteOf(assertion).Should().Be(0x05);

        var result = await f.Sut.VerifyAssertionAsync(
            f.StepUpChallengeToken, WebAuthnFixture.Verifier, assertion, allowStepUpChallenge: true);

        result.UserId.Should().Be(f.UserId);
    }

    [Fact]
    public async Task The_login_door_still_accepts_an_unverified_assertion()
    {
        using var f = await WebAuthnFixture.CreateWithRegisteredCredentialAsync(
            globalUv: WebAuthnUserVerificationRequirement.Preferred);

        var begin = await f.Sut.BeginAssertionAsync(f.LoginChallengeToken, WebAuthnFixture.Verifier);

        var assertion = f.Authenticator.CreateAssertionResponse(
            begin.OptionsJson, WebAuthnFixture.RpId, WebAuthnFixture.Origin, userVerified: false);
        FlagsByteOf(assertion).Should().Be(0x01);

        var result = await f.Sut.VerifyAssertionAsync(f.LoginChallengeToken, WebAuthnFixture.Verifier, assertion);

        result.UserId.Should().Be(f.UserId);
    }

    [Fact]
    public async Task A_refused_assertion_leaves_the_signature_counter_where_it_was()
    {
        using var f = await WebAuthnFixture.CreateWithRegisteredCredentialAsync(
            globalUv: WebAuthnUserVerificationRequirement.Preferred);

        await f.AssertOnceAsync();
        var before = await f.SignCountAsync();
        before.Should().BeGreaterThan(0);

        var begin = await f.BeginStepUpAssertionAsync();
        var assertion = f.Authenticator.CreateAssertionResponse(
            begin.OptionsJson, WebAuthnFixture.RpId, WebAuthnFixture.Origin, userVerified: false);

        var refusal = await FluentActions
            .Awaiting(() => f.Sut.VerifyAssertionAsync(
                f.StepUpChallengeToken, WebAuthnFixture.Verifier, assertion, allowStepUpChallenge: true))
            .Should().ThrowAsync<WebAuthnVerificationException>();

        refusal.Which.Message.Should().Be(LibraryUserVerificationMessage);

        (await f.SignCountAsync()).Should().Be(before);
    }

    [Fact]
    public void A_user_verification_failure_is_not_reported_as_a_bad_signature()
    {
        var ex = new Fido2VerificationException(LibraryUserVerificationMessage);

        Classify(ex).Should().Be(UserVerificationReason);
    }

    [Theory]
    [InlineData("Origin https://evil.example is not a valid origin", "wrong_origin")]
    [InlineData("Hash mismatch RPID", "wrong_rpid")]
    [InlineData("Signature did not match", "signature_invalid")]
    public void The_existing_classifications_are_untouched(string message, string expected)
    {
        Classify(new Fido2VerificationException(message)).Should().Be(expected);
    }

    private static string Classify(Fido2VerificationException ex) =>
        WebAuthnService.ClassifyVerificationFailure(ex);

    private static byte FlagsByteOf(string assertionJson)
    {
        var response = JsonSerializer.Deserialize<AuthenticatorAssertionRawResponse>(assertionJson);
        return response!.Response!.AuthenticatorData[32];
    }
}
