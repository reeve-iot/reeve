using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class AuthServiceOidcCallbackTests : IAsyncDisposable
{
    private const string NativeVerifier = "native-binding-verifier";
    private const string Issuer = "https://auth.example.com/application/o/reeve/";
    private readonly Guid providerId = Guid.NewGuid();
    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly TestClock clock = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
    private readonly IOidcBackchannelClient backchannel = Substitute.For<IOidcBackchannelClient>();
    private readonly ITotpService totp = Substitute.For<ITotpService>();
    private readonly IBackupCodeService backupCodes = Substitute.For<IBackupCodeService>();
    private readonly InMemoryOidcHandoffStore handoffs;
    private OidcConfig config;

    public AuthServiceOidcCallbackTests()
    {
        handoffs = new InMemoryOidcHandoffStore(clock);
        config = ConfigWith(Provider());
        db.Roles.Add(new Role(SeedIds.HouseholdMemberRoleId, "Household Member", "role", true));
        db.SaveChanges();
    }

    public ValueTask DisposeAsync() => db.DisposeAsync();

    private OidcProviderConfig Provider(bool autoProvision = false, bool trustEmail = false, bool skipTwoFactor = false) => new(
        providerId, "Authentik", Issuer, Issuer + ".well-known/openid-configuration", Issuer + "authorize/", Issuer + "token/",
        "reeve-client", "secret", "openid profile email", "/api/auth/oidc/callback", autoProvision, false, null, trustEmail, skipTwoFactor);

    private static OidcConfig ConfigWith(OidcProviderConfig provider) => new(true, false, [provider]);

    private AuthService Service(bool logSensitiveData = true)
    {
        var jwt = new JwtOptions { Issuer = "Reeve.Tests", Audience = "Reeve.Tests.Clients", SigningKey = "test-signing-key-change-before-production-1234567890" };
        var settings = Substitute.For<IOidcSettingsReader>();
        settings.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => config);
        return new AuthService(
            db, new Pbkdf2PasswordHasher(), new PasswordPolicyValidator(), new JwtTokenService(Options.Create(jwt)), clock, settings,
            Options.Create(new OidcOptions { StateSigningKey = "test-oidc-state-signing-key-for-unit-tests-only-1234", CallbackBaseUrl = "http://localhost:5000" }),
            new LoginAttemptGate(clock,
                Options.Create(new LoginLockoutOptions()), Microsoft.Extensions.Logging.Abstractions.NullLogger<LoginAttemptGate>.Instance), backchannel, TestDomainMetrics.Create(),
            totp, Substitute.For<IWebAuthnService>(), backupCodes, authorizationService: null!,
            handoffs, Options.Create(new BabyMonitorOptions()), ManagedFeatureSet.None, DeploymentCapabilities.All, SignInAudits.With(logSensitiveData), Substitute.For<Reeve.Application.Authentication.ISessionStore>());
    }

    private void IdpAnswers(string subject, string? email, bool emailVerified, string? userName = "idp-user")
    {
        var user = new OidcAuthenticatedUser(subject, email, emailVerified, "Idp User", userName, "Authentik");
        backchannel.ExchangeCodeForUserAsync(Arg.Any<OidcBackchannelRequest>(), Arg.Any<CancellationToken>())
            .Returns(new OidcExchangeResult(user, "refresh", clock.UtcNow.AddHours(1)));
    }

    private async Task<OidcCallbackResponse> CallbackAsync(AuthService service, string? error = null, string? errorDescription = null, bool native = false)
    {
        var challenge = native
            ? await service.CreateNativeOidcChallengeAsync(new OidcChallengeRequest(providerId), ChallengeBinding.Compute(NativeVerifier))
            : await service.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId) { BindingVerifier = "web-binding-verifier" });
        return await service.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code", error, errorDescription), challenge.SignedPkcePayload);
    }

    private async Task<User> SeedUserAsync(string name, string email, bool withPassword = false, UserStatus status = UserStatus.Active)
    {
        var user = new User(Guid.NewGuid(), name, name, email, status, false);
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, clock.UtcNow));
        if (withPassword)
            db.LocalCredentials.Add(new LocalCredential(user.Id, "hash", false, false, clock.UtcNow, null));
        await db.SaveChangesAsync();
        return user;
    }

    private string? MetadataOf(string eventType, Guid userId) =>
        db.AuditEntries.Should().ContainSingle(entry => entry.EventType == eventType && entry.UserId == userId).Which.MetadataJson;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_linked_identity_is_recorded_with_its_subject_only_when_sign_in_data_is_logged(bool logged)
    {
        config = ConfigWith(Provider(trustEmail: true));
        var existing = await SeedUserAsync("alice", "alice@example.com", withPassword: true);
        IdpAnswers("subject-linked", "alice@example.com", emailVerified: true);

        await CallbackAsync(Service(logged));

        var subject = logged ? ",\"Subject\":\"subject-linked\"" : "";
        MetadataOf("auth.oidc.user_linked", existing.Id).Should().Be("{\"provider\":\"Authentik\"" + subject + "}");
        MetadataOf("auth.oidc.login", existing.Id).Should().Be("{\"provider\":\"Authentik\",\"Issuer\":\"" + Issuer + "\"" + subject + "}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_provisioned_identity_is_recorded_with_its_subject_only_when_sign_in_data_is_logged(bool logged)
    {
        config = ConfigWith(Provider(autoProvision: true));
        IdpAnswers("subject-new", "fresh@example.com", emailVerified: true);

        await CallbackAsync(Service(logged));

        var created = await db.Users.SingleAsync();
        MetadataOf("auth.oidc.user_created", created.Id).Should()
            .Be("{\"provider\":\"Authentik\"" + (logged ? ",\"Subject\":\"subject-new\"" : "") + "}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refused_link_is_recorded_with_its_subject_and_email_only_when_sign_in_data_is_logged(bool logged)
    {
        var existing = await SeedUserAsync("alice", "alice@example.com", withPassword: true);
        IdpAnswers("subject-refused", "alice@example.com", emailVerified: true);

        var act = () => CallbackAsync(Service(logged));

        await act.Should().ThrowAsync<InvalidOidcCallbackException>();
        var metadata = MetadataOf("auth.oidc.link_refused", existing.Id);
        metadata.Should().Contain("local_credential_email_not_trusted").And.Contain(Issuer);
        using var parsed = JsonDocument.Parse(metadata!);
        parsed.RootElement.TryGetProperty("Subject", out _).Should().Be(logged);
        parsed.RootElement.TryGetProperty("Email", out _).Should().Be(logged);
        metadata!.Contains("subject-refused", StringComparison.Ordinal).Should().Be(logged);
        metadata.Contains("alice@example.com", StringComparison.Ordinal).Should().Be(logged);
    }

    [Fact]
    public async Task A_callback_for_a_disabled_provider_is_refused()
    {
        var service = Service();
        var challenge = await service.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));
        config = new OidcConfig(false, false, [Provider()]);

        var act = () => service.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code", null, null), challenge.SignedPkcePayload);

        await act.Should().ThrowAsync<OidcProviderNotFoundException>();
    }

    [Fact]
    public async Task A_callback_for_a_provider_that_was_removed_is_refused()
    {
        var service = Service();
        var challenge = await service.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));
        config = new OidcConfig(true, false, []);

        var act = () => service.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code", null, null), challenge.SignedPkcePayload);

        await act.Should().ThrowAsync<OidcProviderNotFoundException>();
    }

    [Theory]
    [InlineData("access_denied", null)]
    [InlineData("access_denied", "The user declined.")]
    public async Task An_error_returned_by_the_provider_is_refused_without_calling_the_token_endpoint(string error, string? description)
    {
        var act = () => CallbackAsync(Service(), error, description);

        await act.Should().ThrowAsync<InvalidOidcCallbackException>();
        await backchannel.DidNotReceiveWithAnyArgs().ExchangeCodeForUserAsync(default!, default);
    }

    [Fact]
    public async Task A_verified_email_attaches_the_identity_to_the_existing_account()
    {
        config = ConfigWith(Provider(trustEmail: true));
        var existing = await SeedUserAsync("alice", "alice@example.com", withPassword: true);
        IdpAnswers("subject-1", "Alice@Example.com", emailVerified: true);

        var response = await CallbackAsync(Service());

        response.UserLinked.Should().BeTrue();
        response.UserCreated.Should().BeFalse();
        db.ExternalIdentityLinks.Should().ContainSingle(link => link.UserId == existing.Id && link.Subject == "subject-1");
        db.AuditEntries.Should().Contain(entry => entry.EventType == "auth.oidc.user_linked");
    }

    [Fact]
    public async Task Two_accounts_on_one_email_refuse_the_link_and_record_why()
    {
        await SeedUserAsync("alice", "shared@example.com");
        await SeedUserAsync("bob", "shared@example.com");
        IdpAnswers("subject-2", "shared@example.com", emailVerified: true);

        var act = () => CallbackAsync(Service());

        await act.Should().ThrowAsync<InvalidOidcCallbackException>();
        db.ExternalIdentityLinks.Should().BeEmpty();
        db.AuditEntries.Should().ContainSingle(entry => entry.EventType == "auth.oidc.link_refused")
            .Which.MetadataJson.Should().Contain("duplicate_email_accounts");
    }

    [Fact]
    public async Task A_password_account_is_not_taken_over_by_a_provider_that_is_not_trusted_for_email()
    {
        await SeedUserAsync("alice", "alice@example.com", withPassword: true);
        IdpAnswers("subject-3", "alice@example.com", emailVerified: true);

        var act = () => CallbackAsync(Service());

        await act.Should().ThrowAsync<InvalidOidcCallbackException>();
        db.ExternalIdentityLinks.Should().BeEmpty();
        db.AuditEntries.Should().ContainSingle(entry => entry.EventType == "auth.oidc.link_refused")
            .Which.MetadataJson.Should().Contain("local_credential_email_not_trusted");
    }

    [Fact]
    public async Task An_unknown_identity_is_refused_when_the_provider_does_not_provision_users()
    {
        IdpAnswers("subject-4", "new@example.com", emailVerified: true);

        var act = () => CallbackAsync(Service());

        await act.Should().ThrowAsync<InvalidOidcCallbackException>();
        db.Users.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unverified_email_never_attaches_and_never_duplicates_an_existing_account()
    {
        config = ConfigWith(Provider(autoProvision: true));
        await SeedUserAsync("alice", "alice@example.com");
        IdpAnswers("subject-5", "alice@example.com", emailVerified: false);

        var act = () => CallbackAsync(Service());

        await act.Should().ThrowAsync<InvalidOidcCallbackException>();
        db.Users.Should().ContainSingle();
        db.AuditEntries.Should().ContainSingle(entry => entry.EventType == "auth.oidc.link_refused")
            .Which.MetadataJson.Should().Contain("would_duplicate_existing_email");
    }

    [Fact]
    public async Task A_new_identity_is_provisioned_as_a_household_member()
    {
        config = ConfigWith(Provider(autoProvision: true));
        IdpAnswers("subject-6", "fresh@example.com", emailVerified: true);

        var response = await CallbackAsync(Service());

        response.UserCreated.Should().BeTrue();
        var created = await db.Users.SingleAsync(user => user.Email == "fresh@example.com");
        response.User.Roles.Should().ContainSingle().Which.Should().Be("Household Member");
        db.ExternalIdentityLinks.Should().ContainSingle(link => link.UserId == created.Id);
        db.AuditEntries.Should().Contain(entry => entry.EventType == "auth.oidc.user_created");
    }

    [Fact]
    public async Task A_provisioned_account_keeps_no_email_the_provider_did_not_vouch_for()
    {
        config = ConfigWith(Provider(autoProvision: true));
        IdpAnswers("subject-7", "unverified@example.com", emailVerified: false, userName: null);

        await CallbackAsync(Service());

        var created = await db.Users.SingleAsync();
        created.Email.Should().BeNull();
        created.UserName.Should().Be("unverified");
    }

    [Fact]
    public async Task A_known_identity_of_a_disabled_account_is_refused()
    {
        var disabled = await SeedUserAsync("alice", "alice@example.com", status: UserStatus.Disabled);
        db.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), disabled.Id, Issuer, "subject-8", "Authentik", clock.UtcNow));
        await db.SaveChangesAsync();
        IdpAnswers("subject-8", "alice@example.com", emailVerified: true);

        var act = () => CallbackAsync(Service());

        await act.Should().ThrowAsync<InvalidOidcCallbackException>();
    }

    [Fact]
    public async Task A_known_identity_with_a_second_factor_gets_a_challenge_listing_the_methods_it_can_answer()
    {
        var user = await SeedUserAsync("alice", "alice@example.com");
        db.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), user.Id, Issuer, "subject-9", "Authentik", clock.UtcNow));
        await db.SaveChangesAsync();
        IdpAnswers("subject-9", "alice@example.com", emailVerified: true);
        totp.HasConfirmedEnrollmentAsync(user.Id, Arg.Any<CancellationToken>()).Returns(true);
        backupCodes.HasUnusedCodesAsync(user.Id, Arg.Any<CancellationToken>()).Returns(true);
        totp.CreateChallengeAsync(default, default!, default, default, default).ReturnsForAnyArgs("challenge-token");

        var response = await CallbackAsync(Service());

        response.TotpChallengeToken.Should().Be("challenge-token");
        response.AvailableMethods.Should().Equal("totp", "backup_code");
    }

    [Fact]
    public async Task A_provider_that_vouches_for_the_second_factor_skips_the_challenge()
    {
        config = ConfigWith(Provider(skipTwoFactor: true));
        var user = await SeedUserAsync("alice", "alice@example.com");
        db.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), user.Id, Issuer, "subject-10", "Authentik", clock.UtcNow));
        await db.SaveChangesAsync();
        IdpAnswers("subject-10", "alice@example.com", emailVerified: true);
        totp.HasConfirmedEnrollmentAsync(user.Id, Arg.Any<CancellationToken>()).Returns(true);

        var response = await CallbackAsync(Service());

        response.TotpChallengeToken.Should().BeNull();
        response.AvailableMethods.Should().BeNull();
    }

    [Fact]
    public async Task A_second_factor_account_without_a_binding_challenge_is_refused()
    {
        var user = await SeedUserAsync("alice", "alice@example.com");
        db.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), user.Id, Issuer, "subject-11", "Authentik", clock.UtcNow));
        await db.SaveChangesAsync();
        IdpAnswers("subject-11", "alice@example.com", emailVerified: true);
        totp.HasConfirmedEnrollmentAsync(user.Id, Arg.Any<CancellationToken>()).Returns(true);
        var service = Service();
        var challenge = await service.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var act = () => service.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code", null, null), challenge.SignedPkcePayload);

        await act.Should().ThrowAsync<TwoFactorBindingRequiredException>();
    }

    [Fact]
    public async Task A_native_callback_issues_a_handoff_ticket_for_the_signed_in_user()
    {
        var user = await SeedUserAsync("alice", "alice@example.com");
        db.ExternalIdentityLinks.Add(new ExternalIdentityLink(Guid.NewGuid(), user.Id, Issuer, "subject-12", "Authentik", clock.UtcNow));
        await db.SaveChangesAsync();
        IdpAnswers("subject-12", "alice@example.com", emailVerified: true);

        var response = await CallbackAsync(Service(), native: true);

        response.NativeClient.Should().BeTrue();
        var ticket = await handoffs.ResolveAndConsumeAsync(response.NativeHandoffToken!, NativeVerifier);
        ticket.UserId.Should().Be(user.Id);
    }
}
