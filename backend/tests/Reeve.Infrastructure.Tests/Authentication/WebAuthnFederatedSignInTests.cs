using AwesomeAssertions;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class WebAuthnFederatedSignInTests
{
    public static TheoryData<FederatedSessionLink?> Links =>
        [new FederatedSessionLink(Guid.NewGuid(), "idp-refresh-token", DateTimeOffset.UtcNow.AddMinutes(5)), null];

    [Theory]
    [MemberData(nameof(Links))]
    public async Task A_passkey_answer_hands_back_the_provider_link_its_challenge_carried(FederatedSessionLink? link)
    {
        using var fixture = await WebAuthnFixture.CreateWithRegisteredCredentialAsync();
        var challenge = fixture.ChallengeStore.CreateChallenge(
            fixture.UserId, link is null ? "password" : "oidc", ChallengeBinding.Compute(fixture.Verifier), link);
        var begin = await fixture.Sut.BeginAssertionAsync(challenge, fixture.Verifier);
        var assertion = fixture.Authenticator.CreateAssertionResponse(begin.OptionsJson, fixture.RpId, fixture.Origin, userVerified: true);

        var result = await fixture.Sut.VerifyAssertionAsync(challenge, fixture.Verifier, assertion);

        result.Federation.Should().Be(link);
    }
}
