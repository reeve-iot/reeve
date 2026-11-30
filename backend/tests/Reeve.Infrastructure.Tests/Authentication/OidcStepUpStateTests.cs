using AwesomeAssertions;
using Reeve.Infrastructure.Configuration.Managed;
using Microsoft.Extensions.Options;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class OidcStepUpStateTests
{
    [Fact]
    public void A_step_up_state_carries_the_user_and_the_purpose()
    {
        var f = AuthServiceFixture.Create();

        var state = f.CreateStepUpState(f.ProviderId, f.UserId, StepUpPurpose.AddFactor, f.ChallengeToken);
        var payload = f.ValidateState(state);

        payload.StepUpUserId.Should().Be(f.UserId);
        payload.StepUpPurpose.Should().Be(nameof(StepUpPurpose.AddFactor));
        payload.StepUpChallengeToken.Should().Be(f.ChallengeToken);
    }

    [Theory]
    [InlineData("""{{"providerId":"{0}","issuedAtUtc":"{1}"}}""")]
    [InlineData("""{{"providerId":"{0}","issuedAtUtc":"{1}","native":false,"bindingChallenge":null}}""")]
    public void A_state_without_the_step_up_members_deserialises_with_their_defaults(string payloadFormat)
    {
        var f = AuthServiceFixture.Create();

        var memberlessState = f.SignPayload(string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            payloadFormat,
            f.ProviderId,
            f.Clock.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));

        var payload = f.ValidateState(memberlessState);

        payload.ProviderId.Should().Be(f.ProviderId, "the fields it DID carry must survive");
        payload.Native.Should().BeFalse();
        payload.StepUpUserId.Should().BeNull();
        payload.StepUpPurpose.Should().BeNull();
        payload.StepUpChallengeToken.Should().BeNull();
    }

    [Fact]
    public void The_purpose_travels_as_its_NAME_not_its_ordinal()
    {
        var f = AuthServiceFixture.Create();

        var payload = f.ValidateState(
            f.CreateStepUpState(f.ProviderId, f.UserId, StepUpPurpose.CreatePassword, f.ChallengeToken));

        payload.StepUpPurpose.Should().Be("CreatePassword");
        payload.StepUpPurpose.Should().NotBe(((int)StepUpPurpose.CreatePassword).ToString(
            System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void A_state_whose_payload_was_edited_no_longer_verifies()
    {
        var f = AuthServiceFixture.Create();
        var state = f.CreateStepUpState(f.ProviderId, f.UserId, StepUpPurpose.AddFactor, f.ChallengeToken);

        var forged = f.ForgeStateUserId(state, Guid.NewGuid());

        var act = () => f.ValidateState(forged);
        act.Should().Throw<InvalidOidcStateException>();
    }

    [Fact]
    public void A_step_up_state_older_than_ten_minutes_is_refused()
    {
        var f = AuthServiceFixture.Create();
        var state = f.CreateStepUpState(f.ProviderId, f.UserId, StepUpPurpose.AddFactor, f.ChallengeToken);

        f.Clock.Advance(TimeSpan.FromMinutes(10).Add(TimeSpan.FromSeconds(1)));

        var act = () => f.ValidateState(state);
        act.Should().Throw<InvalidOidcStateException>();
    }

    private sealed class AuthServiceFixture
    {
        private const string SigningKey = "oidc-step-up-state-signing-key!!";

        private readonly AuthService authService;

        private AuthServiceFixture(AuthService authService, MovableClock clock)
        {
            this.authService = authService;
            Clock = clock;
        }

        public MovableClock Clock { get; }

        public Guid ProviderId { get; } = Guid.NewGuid();

        public Guid UserId { get; } = Guid.NewGuid();

        public string ChallengeToken { get; } = $"challenge-{Guid.NewGuid():N}";

        public static AuthServiceFixture Create()
        {
            var clock = new MovableClock(new DateTimeOffset(2026, 8, 14, 12, 0, 0, TimeSpan.Zero));

            var authService = new AuthService(
                dbContext: null!,
                passwordHasher: null!,
                passwordPolicyValidator: null!,
                tokenService: null!,
                systemClock: clock,
                oidcSettings: null!,
                jwtOptionsAccessor: Options.Create(new JwtOptions()),
                oidcOptionsAccessor: Options.Create(new OidcOptions { StateSigningKey = SigningKey }),
                loginAttemptGate: null!,
                clientFeaturesOptionsAccessor: Options.Create(new ClientFeaturesOptions()),
                oidcBackchannelClient: null!,
                domainMetrics: null!,
                totpService: null!,
                webAuthnService: null!,
                backupCodeService: null!,
                safeModeState: null!,
                authorizationService: null!,
                oidcHandoffStore: null!,
                babyMonitorOptionsAccessor: Options.Create(new BabyMonitorOptions()),
                managedFeatures: Reeve.Infrastructure.Configuration.Managed.ManagedFeatureSet.None, DeploymentCapabilities.All);

            return new AuthServiceFixture(authService, clock);
        }

        public string CreateStepUpState(Guid providerId, Guid userId, StepUpPurpose purpose, string challengeToken) =>
            authService.CreateSignedState(
                providerId,
                Clock.UtcNow,
                stepUpUserId: userId,
                stepUpPurpose: purpose.ToString(),
                stepUpChallengeToken: challengeToken);

        public string SignPayload(string json) =>
            authService.SignPayload(System.Text.Encoding.UTF8.GetBytes(json));

        public AuthService.OidcStatePayload ValidateState(string state) => authService.ValidateSignedState(state);

        public string ForgeStateUserId(string state, Guid replacement)
        {
            var parts = state.Split('.');
            var payload = System.Text.Encoding.UTF8.GetString(
                Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(parts[0]));

            var forged = payload.Replace(
                UserId.ToString(), replacement.ToString(), StringComparison.OrdinalIgnoreCase);
            forged.Should().NotBe(payload, "the forgery is meaningless if it changed nothing");

            return $"{Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(System.Text.Encoding.UTF8.GetBytes(forged))}.{parts[1]}";
        }
    }

    private sealed class MovableClock(DateTimeOffset start) : Reeve.Application.Abstractions.ISystemClock
    {
        private DateTimeOffset now = start;

        public DateTimeOffset UtcNow => now;

        public void Advance(TimeSpan by) => now = now.Add(by);
    }
}
