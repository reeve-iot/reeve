using Reeve.Infrastructure.Configuration.Managed;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Tests.Shared.Fakes;
using NSubstitute;
using OtpNet;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Xunit;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class WebAuthnChallengeConsumeTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_900_000_005L / 30 * 30 + 15);

    [Fact]
    public async Task A_totp_answer_and_a_passkey_answer_to_one_challenge_sign_in_once()
    {
        Func<Task> rival = () => Task.CompletedTask;
        using var fixture = await WebAuthnFixture.CreateWithRegisteredCredentialAsync(
            rivalBeforeConsume: () => rival());
        using var totpContext = fixture.NewDbContext();
        var totp = TotpOver(totpContext, fixture.ChallengeStore);
        var secret = await EnrollTotpAsync(totp, fixture.UserId);

        var challenge = fixture.LoginChallengeToken;
        var totpSignedIn = false;
        rival = async () =>
        {
            await totp.VerifyForLoginAsync(challenge, WebAuthnFixture.Verifier, CodeAt(secret, Now.AddSeconds(30)), backupCode: null);
            totpSignedIn = true;
        };
        var begin = await fixture.Sut.BeginAssertionAsync(challenge, WebAuthnFixture.Verifier);
        var assertion = fixture.Authenticator.CreateAssertionResponse(begin.OptionsJson, WebAuthnFixture.RpId, WebAuthnFixture.Origin, userVerified: true);

        var passkeySignIn = () => fixture.Sut.VerifyAssertionAsync(challenge, WebAuthnFixture.Verifier, assertion);

        (await passkeySignIn.Should().ThrowAsync<WebAuthnVerificationException>(
            "the TOTP answer already turned the challenge into a session")).Which.Reason.Should().Be("expired_challenge");
        totpSignedIn.Should().BeTrue();
    }

    [Fact]
    public async Task An_assertion_begun_again_while_the_first_verifies_signs_in_once()
    {
        Func<Task> rival = () => Task.CompletedTask;
        using var fixture = await WebAuthnFixture.CreateWithRegisteredCredentialAsync(
            rivalBeforeConsume: () => rival());
        var challenge = fixture.LoginChallengeToken;
        var begin = await fixture.Sut.BeginAssertionAsync(challenge, WebAuthnFixture.Verifier);
        var first = fixture.Authenticator.CreateAssertionResponse(begin.OptionsJson, WebAuthnFixture.RpId, WebAuthnFixture.Origin, userVerified: true);

        var secondSignedIn = false;
        rival = async () =>
        {
            var again = await fixture.Sut.BeginAssertionAsync(challenge, WebAuthnFixture.Verifier);
            var second = fixture.Authenticator.CreateAssertionResponse(again.OptionsJson, WebAuthnFixture.RpId, WebAuthnFixture.Origin, userVerified: true);
            await fixture.Sut.VerifyAssertionAsync(challenge, WebAuthnFixture.Verifier, second);
            secondSignedIn = true;
        };

        var firstSignIn = () => fixture.Sut.VerifyAssertionAsync(challenge, WebAuthnFixture.Verifier, first);

        await firstSignIn.Should().ThrowAsync<WebAuthnVerificationException>();
        secondSignedIn.Should().BeTrue();
    }

    private static async Task<string> EnrollTotpAsync(TotpService totp, Guid userId)
    {
        var enrollment = await totp.BeginEnrollmentAsync(userId);
        await totp.ConfirmEnrollmentAsync(userId, CodeAt(enrollment.Secret, Now));
        return enrollment.Secret;
    }

    private static string CodeAt(string base32Secret, DateTimeOffset at) =>
        new Totp(Base32Encoding.ToBytes(base32Secret), step: 30, OtpHashMode.Sha1, totpSize: 6).ComputeTotp(at.UtcDateTime);

    private static TotpService TotpOver(ReeveDbContext context, ITotpChallengeStore challenges)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var audit = Substitute.For<IAuditWriter>();
        return new TotpService(
            context,
            new TotpSecretEncryptor(new EphemeralDataProtectionProvider()),
            challenges,
            new Pbkdf2PasswordHasher(),
            clock,
            audit,
            new BackupCodeService(context, clock, DeploymentCapabilities.All),
            Substitute.For<IWebAuthnService>(),
            DeploymentCapabilities.All,
            LoginAttemptGates.InMemory(clock),
            NullLogger<TotpService>.Instance);
    }
}
