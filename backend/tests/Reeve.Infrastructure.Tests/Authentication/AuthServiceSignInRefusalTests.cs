using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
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
using Reeve.Infrastructure.Tests.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class AuthServiceSignInRefusalTests : IAsyncDisposable
{
    private const string Password = "Secret!123-pass";
    private static readonly IPAddress Home = IPAddress.Parse("198.51.100.20");

    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly TestClock clock = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
    private readonly Pbkdf2PasswordHasher hasher = new();
    private readonly ITotpService totp = Substitute.For<ITotpService>();

    public ValueTask DisposeAsync() => db.DisposeAsync();

    private AuthService Service(bool disableLocalLogin = false, bool administratorPasswordSignIn = false, int maxAttempts = 5)
    {
        var jwt = new JwtOptions { Issuer = "Reeve.Tests", Audience = "Reeve.Tests.Clients", SigningKey = "test-signing-key-change-before-production-1234567890" };
        var settings = Substitute.For<IOidcSettingsReader>();
        settings.ReadAsync(Arg.Any<CancellationToken>()).Returns(new OidcConfig(false, disableLocalLogin, []));
        return new AuthService(
            db, hasher, new PasswordPolicyValidator(), new JwtTokenService(Options.Create(jwt)), clock, settings,
            Options.Create(jwt), Options.Create(new OidcOptions { StateSigningKey = "test-oidc-state-signing-key-for-unit-tests-only-1234", AdministratorPasswordSignIn = administratorPasswordSignIn }),
            new LoginAttemptGate(new InMemoryRateLimitStorage(clock), Options.Create(new RateLimitingStorageOptions()),
                Options.Create(new LoginLockoutOptions { MaxAttempts = maxAttempts }), NullLogger<LoginAttemptGate>.Instance), Substitute.For<IOidcBackchannelClient>(), TestDomainMetrics.Create(),
            totp, Substitute.For<IWebAuthnService>(), Substitute.For<IBackupCodeService>(),
            authorizationService: null!,
            new InMemoryOidcHandoffStore(clock), Options.Create(new BabyMonitorOptions()),
            ManagedFeatureSet.None, DeploymentCapabilities.All);
    }

    private async Task<User> SeedAsync(string name, Guid roleId, bool administrator, UserStatus status = UserStatus.Active)
    {
        var user = new User(Guid.NewGuid(), name, name, $"{name}@example.com", status, administrator);
        if (!await db.Roles.AnyAsync(role => role.Id == roleId))
            db.Roles.Add(new Role(roleId, roleId == Role.AdministratorId ? "Administrator" : "Household Member", "role", true));
        db.LocalCredentials.Add(new LocalCredential(user.Id, hasher.HashPassword(Password), false, false, clock.UtcNow, null));
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole(user.Id, roleId, clock.UtcNow));
        await db.SaveChangesAsync();
        return user;
    }

    [Fact]
    public async Task A_member_is_refused_a_password_sign_in_while_only_administrators_may_use_one()
    {
        var member = await SeedAsync("member", SeedIds.HouseholdMemberRoleId, administrator: false);

        var act = () => Service(disableLocalLogin: true, administratorPasswordSignIn: true).LoginAsync(new LoginRequest("member", Password), Home);

        await act.Should().ThrowAsync<LocalLoginDisabledException>();
        db.AuditEntries.Should().ContainSingle(entry => entry.EventType == "auth.login.administrator_password_refused" && entry.UserId == member.Id);
    }

    [Fact]
    public async Task An_unknown_name_is_refused_a_password_sign_in_while_only_administrators_may_use_one()
    {
        var act = () => Service(disableLocalLogin: true, administratorPasswordSignIn: true).LoginAsync(new LoginRequest("ghost", Password), Home);

        await act.Should().ThrowAsync<LocalLoginDisabledException>();
        db.AuditEntries.Should().ContainSingle(entry => entry.EventType == "auth.login.administrator_password_refused" && entry.UserId == null);
    }

    [Fact]
    public async Task An_administrator_signs_in_with_a_password_while_only_administrators_may_use_one()
    {
        await SeedAsync("root", SeedIds.AdministratorRoleId, administrator: true);

        var response = await Service(disableLocalLogin: true, administratorPasswordSignIn: true).LoginAsync(new LoginRequest("root", Password), Home);

        response.Session.Should().NotBeNull();
        db.AuditEntries.Should().Contain(entry => entry.EventType == "auth.login.administrator_password_used");
    }

    [Fact]
    public async Task Local_login_is_refused_to_everybody_when_the_operator_disabled_it()
    {
        await SeedAsync("root", SeedIds.AdministratorRoleId, administrator: true);

        var act = () => Service(disableLocalLogin: true, administratorPasswordSignIn: false).LoginAsync(new LoginRequest("root", Password), Home);

        await act.Should().ThrowAsync<LocalLoginDisabledException>();
    }

    [Fact]
    public async Task A_wrong_password_is_refused_and_audited_against_the_account()
    {
        var member = await SeedAsync("member", SeedIds.HouseholdMemberRoleId, administrator: false);

        var act = () => Service().LoginAsync(new LoginRequest("member", "Wrong!Pass-1"), Home);

        await act.Should().ThrowAsync<InvalidCredentialsException>();
        db.AuditEntries.Should().ContainSingle(entry => entry.EventType == "auth.login.failed" && entry.UserId == member.Id);
    }

    [Fact]
    public async Task A_disabled_account_is_refused_even_with_the_right_password()
    {
        await SeedAsync("member", SeedIds.HouseholdMemberRoleId, administrator: false, UserStatus.Disabled);

        var act = () => Service().LoginAsync(new LoginRequest("member", Password), Home);

        await act.Should().ThrowAsync<InvalidCredentialsException>();
    }

    [Fact]
    public async Task An_address_that_keeps_failing_is_blocked_and_the_block_is_audited()
    {
        await SeedAsync("member", SeedIds.HouseholdMemberRoleId, administrator: false);
        var service = Service(maxAttempts: 2);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var failing = () => service.LoginAsync(new LoginRequest("member", "Wrong!Pass-1"), Home);
            await failing.Should().ThrowAsync<InvalidCredentialsException>();
        }

        var act = () => service.LoginAsync(new LoginRequest("member", Password), Home);

        await act.Should().ThrowAsync<LoginAddressBlockedException>();
        db.AuditEntries.Should().Contain(entry => entry.EventType == "auth.login.blocked");
    }

    [Fact]
    public async Task An_account_with_a_second_factor_cannot_start_a_sign_in_without_a_binding_verifier()
    {
        var member = await SeedAsync("member", SeedIds.HouseholdMemberRoleId, administrator: false);
        totp.HasConfirmedEnrollmentAsync(member.Id, Arg.Any<CancellationToken>()).Returns(true);

        var act = () => Service().LoginAsync(new LoginRequest("member", Password), Home);

        await act.Should().ThrowAsync<TwoFactorBindingRequiredException>();
    }
}
