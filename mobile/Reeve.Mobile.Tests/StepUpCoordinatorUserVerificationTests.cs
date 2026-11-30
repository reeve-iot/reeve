using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class StepUpCoordinatorUserVerificationTests
{
    private const string WireDetail = "user_verification_required";

    private const string ExpectedCopy =
        "Your device didn't check it was you. Unlock it with your fingerprint, face or screen lock, "
        + "then try again.";

    private static (StepUpCoordinator Sut, FakeAuthApiClient AuthApi, FakePasskeyAuthenticator Authenticator) Build()
    {
        var authApi = new FakeAuthApiClient();
        var authenticator = new FakePasskeyAuthenticator();
        var binding = new ChallengeBinding();
        var session = new SessionService(
            authApi, new FakeApiConfigurationStore(), new FakeCookieSessionStore(), binding);

        return (new StepUpCoordinator(authApi, session, binding, authenticator), authApi, authenticator);
    }

    [Fact]
    public async Task An_unverified_assertion_tells_the_user_to_unlock_the_phone()
    {
        var h = Build();
        h.AuthApi.StepUpBeginHandler = (_, _, _) => Task.FromResult(
            new StepUpBeginResponse("tok", ["webauthn"]));
        h.AuthApi.StepUpVerifyAssertionHandler = (_, _, _) =>
            throw new ApiException(400, WireDetail);

        var result = await h.Sut.ConfirmWithPasskeyAsync(StepUpPurpose.DisableTwoFactor);

        result.Status.Should().Be(StepUpStatus.Refused);
        result.Token.Should().BeNull();
        result.ErrorCode.Should().Be(StepUpCoordinator.UserVerificationRequiredCode);

        result.Message.Should().Be(ExpectedCopy);
        StepUpCopy.UserVerificationRequired.Should().Be(ExpectedCopy);
    }

    [Fact]
    public void The_unlock_sentence_says_nothing_about_checking_a_code()
    {
        StepUpCopy.UserVerificationRequired.Should().NotContain("code");
        StepUpCopy.UserVerificationRequired.Should().NotBe(StepUpCopy.Refused);

        StepUpCopy.UserVerificationRequired.Should().NotContain(WireDetail);
    }

    [Fact]
    public async Task An_ordinary_refusal_is_still_the_generic_one()
    {
        var h = Build();
        h.AuthApi.StepUpBeginHandler = (_, _, _) => Task.FromResult(
            new StepUpBeginResponse("tok", ["webauthn"]));
        h.AuthApi.StepUpVerifyAssertionHandler = (_, _, _) =>
            throw new ApiException(401, "expired_challenge");

        var result = await h.Sut.ConfirmWithPasskeyAsync(StepUpPurpose.DisableTwoFactor);

        result.Status.Should().Be(StepUpStatus.Refused);
        result.ErrorCode.Should().Be(StepUpCoordinator.RefusedCode);
        result.Message.Should().Be(StepUpCopy.Refused);
    }
}
