using AwesomeAssertions;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class WebAuthnFederatedSignInTests
{
    public static TheoryData<FederatedSessionLink?> Links =>
        [new FederatedSessionLink(Guid.NewGuid(), "idp-refresh-token", DateTimeOffset.UtcNow.AddMinutes(5)), null!];

    [Theory]
    [MemberData(nameof(Links))]
    public async Task A_passkey_answer_hands_back_the_provider_link_its_challenge_carried(FederatedSessionLink? link)
    {
        using var fixture = await WebAuthnFixture.CreateWithRegisteredCredentialAsync();
        var challenge = await fixture.ChallengeStore.CreateChallengeAsync(
            fixture.UserId, link is null ? "password" : "oidc", ChallengeBinding.Compute(WebAuthnFixture.Verifier), link);
        var begin = await fixture.Sut.BeginAssertionAsync(challenge, WebAuthnFixture.Verifier);
        var assertion = fixture.Authenticator.CreateAssertionResponse(begin.OptionsJson, WebAuthnFixture.RpId, WebAuthnFixture.Origin, userVerified: true);

        var result = await fixture.Sut.VerifyAssertionAsync(challenge, WebAuthnFixture.Verifier, assertion);

        result.Federation.Should().Be(link);
    }
}
