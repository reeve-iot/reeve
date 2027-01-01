using System.Net;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authentication;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Applications;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared.Fakes;
using Reeve.Workloads.Abstractions.Domain;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class AuthServiceTests
{
    private static readonly IPAddress Home = IPAddress.Parse("198.51.100.20");
    private static readonly IPAddress Away = IPAddress.Parse("203.0.113.7");
    private const int MaxAttempts = 5;

    [Fact]
    public async Task LoginAsync_returns_bootstrap_password_change_token_when_rotation_is_required()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_returns_bootstrap_password_change_token_when_rotation_is_required));
        var context = await SeedUserAsync(dbContext, "admin", "ChangeMeNow!123", mustChangePassword: true, SeedIds.AdministratorRoleId);
        var service = context.CreateAuthService();

        var response = await service.LoginAsync(new LoginRequest("admin", "ChangeMeNow!123"), Home);

        response.RequiresPasswordChange.Should().BeTrue();
        response.ChangePasswordToken.Should().NotBeNullOrWhiteSpace();
        response.Session.Should().BeNull();
        dbContext.AuditEntries.Should().ContainSingle(entry => entry.EventType == "auth.login.password_change_required");
    }

    [Fact]
    public async Task LoginAsync_asks_for_the_second_factor_before_the_bootstrap_rotation_of_an_account_that_enrolled_one()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_asks_for_the_second_factor_before_the_bootstrap_rotation_of_an_account_that_enrolled_one));
        var context = await SeedUserAsync(dbContext, "admin", "ChangeMeNow!123", mustChangePassword: true, SeedIds.AdministratorRoleId);
        var totp = Substitute.For<ITotpService>();
        totp.HasConfirmedEnrollmentAsync(context.User.Id, Arg.Any<CancellationToken>()).Returns(true);
        totp.CreateChallengeAsync(default, default!, default, default, default).ReturnsForAnyArgs("second-factor-challenge");
        var service = context.CreateAuthService(totpService: totp);

        var response = await service.LoginAsync(new LoginRequest("admin", "ChangeMeNow!123") { BindingVerifier = "binding-verifier" }, Home);

        response.RequiresPasswordChange.Should().BeFalse("the bootstrap password alone must not open a rotation on an account with a second factor");
        response.ChangePasswordToken.Should().BeNull();
        response.Session.Should().BeNull();
        response.TotpChallengeToken.Should().Be("second-factor-challenge");
        dbContext.AuditEntries.Should().NotContain(entry => entry.EventType == "auth.login.password_change_required");
    }

    [Fact]
    public async Task LoginAsync_returns_session_when_password_change_is_not_required()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_returns_session_when_password_change_is_not_required));
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var service = context.CreateAuthService();

        var response = await service.LoginAsync(new LoginRequest("member", "Secret!123"), Home);

        response.RequiresPasswordChange.Should().BeFalse();
        response.Session.Should().NotBeNull();
        response.Session!.User.UserName.Should().Be("member");
        response.Session.User.Permissions.Should().Contain(new[] { "devices.view", "devices.control" });
    }

    [Fact]
    public async Task LoginAsync_throws_when_password_is_invalid()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_throws_when_password_is_invalid));
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var service = context.CreateAuthService();
        var action = () => service.LoginAsync(new LoginRequest("member", "Wrong!123"), Home);

        await action.Should().ThrowAsync<InvalidCredentialsException>();
    }

    [Fact]
    public async Task LoginAsync_throws_when_user_is_disabled()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_throws_when_user_is_disabled));
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId, status: UserStatus.Disabled);
        var service = context.CreateAuthService();
        var action = () => service.LoginAsync(new LoginRequest("member", "Secret!123"), Home);

        await action.Should().ThrowAsync<InvalidCredentialsException>();
    }

    [Fact]
    public async Task ChangeBootstrapPasswordAsync_updates_credential_and_issues_session()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ChangeBootstrapPasswordAsync_updates_credential_and_issues_session));
        var context = await SeedUserAsync(dbContext, "admin", "ChangeMeNow!123", mustChangePassword: true, SeedIds.AdministratorRoleId);
        var authService = context.CreateAuthService();
        var loginResponse = await authService.LoginAsync(new LoginRequest("admin", "ChangeMeNow!123"), Home);

        var session = await authService.ChangeBootstrapPasswordAsync(loginResponse.ChangePasswordToken!, "ChangeMeNow!123", "NewPassword!456");
        var credential = dbContext.LocalCredentials.Single();

        credential.MustChangePassword.Should().BeFalse();
        credential.IsBootstrapCredential.Should().BeFalse();
        context.PasswordHasher.VerifyPassword("NewPassword!456", credential.PasswordHash).Should().BeTrue();
        session.AccessToken.Should().NotBeNullOrWhiteSpace();
        session.User.MustChangePassword.Should().BeFalse();
    }

    [Theory]
    [InlineData("x")]
    [InlineData("short1!")]
    [InlineData("alllowercaseletters")]
    public async Task ChangeBootstrapPasswordAsync_holds_the_new_password_to_the_password_policy(string weak)
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ChangeBootstrapPasswordAsync_holds_the_new_password_to_the_password_policy) + weak.Length);
        var context = await SeedUserAsync(dbContext, "admin", "ChangeMeNow!123", mustChangePassword: true, SeedIds.AdministratorRoleId);
        var authService = context.CreateAuthService();
        var loginResponse = await authService.LoginAsync(new LoginRequest("admin", "ChangeMeNow!123"), Home);

        var action = () => authService.ChangeBootstrapPasswordAsync(loginResponse.ChangePasswordToken!, "ChangeMeNow!123", weak);

        await action.Should().ThrowAsync<PasswordPolicyViolationException>();
        dbContext.LocalCredentials.Single().MustChangePassword.Should().BeTrue();
    }

    [Fact]
    public async Task ChangeBootstrapPasswordAsync_throws_for_invalid_change_token()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ChangeBootstrapPasswordAsync_throws_for_invalid_change_token));
        var context = await SeedUserAsync(dbContext, "admin", "ChangeMeNow!123", mustChangePassword: true, SeedIds.AdministratorRoleId);
        var authService = context.CreateAuthService();
        var action = () => authService.ChangeBootstrapPasswordAsync("invalid", "ChangeMeNow!123", "NewPassword!456");

        await action.Should().ThrowAsync<InvalidBootstrapPasswordChangeTokenException>();
    }

    [Fact]
    public async Task ChangeBootstrapPasswordAsync_throws_when_rotation_is_not_required()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ChangeBootstrapPasswordAsync_throws_when_rotation_is_not_required));
        var context = await SeedUserAsync(dbContext, "admin", "ChangeMeNow!123", mustChangePassword: false, SeedIds.AdministratorRoleId);
        var authService = context.CreateAuthService();
        var token = context.TokenService.IssueBootstrapPasswordChangeToken(context.User, context.Clock.UtcNow);
        var action = () => authService.ChangeBootstrapPasswordAsync(token.Token, "ChangeMeNow!123", "NewPassword!456");

        await action.Should().ThrowAsync<BootstrapPasswordChangeNotRequiredException>();
    }

    [Fact]
    public async Task ChangeBootstrapPasswordAsync_throws_when_new_password_matches_current_password()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ChangeBootstrapPasswordAsync_throws_when_new_password_matches_current_password));
        var context = await SeedUserAsync(dbContext, "admin", "ChangeMeNow!123", mustChangePassword: true, SeedIds.AdministratorRoleId);
        var authService = context.CreateAuthService();
        var loginResponse = await authService.LoginAsync(new LoginRequest("admin", "ChangeMeNow!123"), Home);
        var action = () => authService.ChangeBootstrapPasswordAsync(loginResponse.ChangePasswordToken!, "ChangeMeNow!123", "ChangeMeNow!123");

        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task ChangeBootstrapPasswordAsync_throws_when_current_password_is_invalid()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ChangeBootstrapPasswordAsync_throws_when_current_password_is_invalid));
        var context = await SeedUserAsync(dbContext, "admin", "ChangeMeNow!123", mustChangePassword: true, SeedIds.AdministratorRoleId);
        var authService = context.CreateAuthService();
        var loginResponse = await authService.LoginAsync(new LoginRequest("admin", "ChangeMeNow!123"), Home);
        var action = () => authService.ChangeBootstrapPasswordAsync(loginResponse.ChangePasswordToken!, "Wrong!123", "NewPassword!456");

        await action.Should().ThrowAsync<InvalidCredentialsException>();
    }

    [Theory]
    [InlineData("change")]
    [InlineData("bootstrap")]
    [InlineData("create")]
    [InlineData("create behind a gate")]
    public async Task A_password_change_whose_sessions_cannot_be_ended_is_not_made(string change)
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_password_change_whose_sessions_cannot_be_ended_is_not_made) + change);
        var context = await SeedSignedInAccountAsync(dbContext, change);
        var held = await dbContext.LocalCredentials.AsNoTracking().Select(credential => credential.PasswordHash).ToListAsync();
        await RefusingTrigger.RefuseAsync(dbContext, "DELETE", "auth.user_sessions");
        var sessionStore = Substitute.For<ISessionStore>();

        await RefusingTrigger.ShouldBeRefusedAsync(() => ChangeOwnPasswordAsync(context, sessionStore, change));

        dbContext.ChangeTracker.Clear();
        (await dbContext.LocalCredentials.Select(credential => credential.PasswordHash).ToListAsync()).Should().Equal(held);
        (await dbContext.UserSessions.CountAsync()).Should().Be(1);
        await sessionStore.DidNotReceive().AnnounceUserSessionsEndedAsync(Arg.Any<Guid>());
    }

    [Theory]
    [InlineData("change")]
    [InlineData("bootstrap")]
    [InlineData("create")]
    [InlineData("create behind a gate")]
    public async Task A_password_change_removes_the_session_rows_and_announces_them(string change)
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_password_change_removes_the_session_rows_and_announces_them) + change);
        var context = await SeedSignedInAccountAsync(dbContext, change);
        var sessionStore = Substitute.For<ISessionStore>();

        await ChangeOwnPasswordAsync(context, sessionStore, change);

        dbContext.ChangeTracker.Clear();
        var credential = await dbContext.LocalCredentials.SingleAsync();
        context.PasswordHasher.VerifyPassword("NewPassword!456", credential.PasswordHash).Should().BeTrue();
        (await dbContext.UserSessions.AnyAsync()).Should().BeFalse();
        await sessionStore.Received(1).AnnounceUserSessionsEndedAsync(context.User.Id);
    }

    private static async Task<SeededAuthContext> SeedSignedInAccountAsync(ReeveDbContext dbContext, string change)
    {
        var password = change is "change" or "bootstrap" ? "ChangeMeNow!123" : null;
        var context = await SeedUserAsync(dbContext, "member", password, mustChangePassword: change == "bootstrap", SeedIds.HouseholdMemberRoleId);
        dbContext.UserSessions.Add(new UserSession
        {
            Key = Guid.NewGuid().ToString("N"),
            UserId = context.User.Id,
            UserName = context.User.UserName,
            CreatedAt = context.Clock.UtcNow,
            ExpiresAt = context.Clock.UtcNow.AddDays(1),
        });
        await dbContext.SaveChangesAsync();
        return context;
    }

    private static Task ChangeOwnPasswordAsync(SeededAuthContext context, ISessionStore sessionStore, string change)
    {
        var service = context.CreateAuthService(sessionStore: sessionStore);
        return change switch
        {
            "change" => service.ChangePasswordAsync(context.User.Id, "ChangeMeNow!123", "NewPassword!456"),
            "bootstrap" => service.ChangeBootstrapPasswordAsync(
                context.TokenService.IssueBootstrapPasswordChangeToken(context.User, context.Clock.UtcNow).Token, "ChangeMeNow!123", "NewPassword!456"),
            "create" => service.CreatePasswordAsync(context.User.Id, "NewPassword!456"),
            "create behind a gate" => service.CreatePasswordAsync(context.User.Id, "NewPassword!456", _ => Task.FromResult(true)),
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
        };
    }

    [Fact]
    public async Task LogoutAsync_records_audit_entry_for_current_user()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LogoutAsync_records_audit_entry_for_current_user));
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var authService = context.CreateAuthService();
        await authService.LoginAsync(new LoginRequest("member", "Secret!123"), Home);

        await authService.LogoutAsync(context.User.Id);

        dbContext.AuditEntries.Should().ContainSingle(entry => entry.UserId == context.User.Id && entry.EventType == "auth.logout");
    }

    [Fact]
    public async Task GetCurrentUserAsync_returns_roles_and_permissions_for_authenticated_user()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetCurrentUserAsync_returns_roles_and_permissions_for_authenticated_user));
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var authService = context.CreateAuthService();

        var currentUser = await authService.GetCurrentUserAsync(context.User.Id);

        currentUser.Roles.Should().ContainSingle().Which.Should().Be("Household Member");
        currentUser.Permissions.Should().Contain(new[] { "devices.view", "devices.control", "rooms.view" });
    }

    [Fact]
    public async Task The_current_user_sees_the_Matter_bridge_as_deployed_only_while_its_application_exists()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(The_current_user_sees_the_Matter_bridge_as_deployed_only_while_its_application_exists));
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var authService = context.CreateAuthService();

        var before = await authService.GetCurrentUserAsync(context.User.Id);
        var application = new WorkloadApplication(
            Guid.NewGuid(), MatterBridgeWellKnownIds.ApplicationTypeId, "Matter bridge",
            new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)),
            null, DateTimeOffset.UtcNow);
        dbContext.WorkloadApplications.Add(application);
        await dbContext.SaveChangesAsync();
        var deployed = await authService.GetCurrentUserAsync(context.User.Id);
        dbContext.WorkloadApplications.Remove(application);
        await dbContext.SaveChangesAsync();
        var removed = await authService.GetCurrentUserAsync(context.User.Id);

        before.Features!.MatterBridge.Should().BeFalse();
        deployed.Features!.MatterBridge.Should().BeTrue();
        removed.Features!.MatterBridge.Should().BeFalse();
    }

    [Fact]
    public async Task GetOidcProvidersAsync_returns_enabled_provider_descriptors()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetOidcProvidersAsync_returns_enabled_provider_descriptors));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false);
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var authService = context.CreateAuthService();

        var providers = await authService.GetOidcProvidersAsync();

        var provider = providers.Should().ContainSingle().Subject;
        provider.Id.Should().Be(providerId);
        provider.Name.Should().Be("Authentik");
    }

    [Fact]
    public async Task CreateNativeOidcChallengeAsync_forces_the_idp_to_reauthenticate()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateNativeOidcChallengeAsync_forces_the_idp_to_reauthenticate));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false);
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var authService = context.CreateAuthService();

        var challenge = await authService.CreateNativeOidcChallengeAsync(
            new OidcChallengeRequest(providerId),
            "0123456789012345678901234567890123456789012");

        QueryParameter(challenge.AuthorizationUrl, "prompt").Should().Be("login",
            "an app that opens the system browser must not be able to complete a sign-in off a live SSO cookie");
    }

    [Fact]
    public async Task CreateNativeOidcChallengeAsync_yields_to_a_prompt_the_operator_already_configured()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateNativeOidcChallengeAsync_yields_to_a_prompt_the_operator_already_configured));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false,
            authorizationEndpoint: "https://auth.example.com/application/o/authorize/?prompt=consent");
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var authService = context.CreateAuthService();

        var challenge = await authService.CreateNativeOidcChallengeAsync(
            new OidcChallengeRequest(providerId),
            "0123456789012345678901234567890123456789012");

        QueryParameterCount(challenge.AuthorizationUrl, "prompt").Should().Be(1,
            "a repeated request parameter is an invalid_request at the IdP, so ours must yield rather than duplicate");
        QueryParameter(challenge.AuthorizationUrl, "prompt").Should().Be("consent",
            "the operator's own value is the one that survives");
    }

    [Fact]
    public async Task CreateOidcChallengeAsync_leaves_the_web_flow_without_a_prompt_parameter()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateOidcChallengeAsync_leaves_the_web_flow_without_a_prompt_parameter));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false);
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var authService = context.CreateAuthService();

        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        QueryParameter(challenge.AuthorizationUrl, "prompt").Should().BeNull(
            "prompt=login belongs to the native branch only — the SPA must keep completing off SSO");
    }

    [Fact]
    public async Task CreateStepUpOidcChallengeAsync_overrides_a_prompt_the_operator_configured()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateStepUpOidcChallengeAsync_overrides_a_prompt_the_operator_configured));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false,
            authorizationEndpoint: "https://auth.example.com/application/o/authorize/?prompt=consent");
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var authService = context.CreateAuthService();

        var challenge = await authService.CreateStepUpOidcChallengeAsync(
            providerId, context.User.Id, StepUpPurpose.AddFactor, "step-up-challenge-token");

        QueryParameterCount(challenge.AuthorizationUrl, "prompt").Should().Be(1);
        QueryParameter(challenge.AuthorizationUrl, "prompt").Should().Be("login",
            "the ceremony exists to force a fresh login — the operator's `consent` cannot be allowed to stand here");
        QueryParameterCount(challenge.AuthorizationUrl, "max_age").Should().Be(1);
        QueryParameter(challenge.AuthorizationUrl, "max_age").Should().Be("0");
    }

    [Fact]
    public async Task CreateStepUpOidcChallengeAsync_overrides_a_max_age_the_operator_configured()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateStepUpOidcChallengeAsync_overrides_a_max_age_the_operator_configured));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false,
            authorizationEndpoint: "https://auth.example.com/application/o/authorize/?max_age=3600");
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var authService = context.CreateAuthService();

        var challenge = await authService.CreateStepUpOidcChallengeAsync(
            providerId, context.User.Id, StepUpPurpose.AddFactor, "step-up-challenge-token");

        QueryParameterCount(challenge.AuthorizationUrl, "max_age").Should().Be(1);
        QueryParameter(challenge.AuthorizationUrl, "max_age").Should().Be("0");
        QueryParameterCount(challenge.AuthorizationUrl, "prompt").Should().Be(1);
        QueryParameter(challenge.AuthorizationUrl, "prompt").Should().Be("login");
    }

    [Fact]
    public async Task CreateStepUpOidcChallengeAsync_keeps_every_other_parameter_the_operator_wrote()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateStepUpOidcChallengeAsync_keeps_every_other_parameter_the_operator_wrote));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false,
            authorizationEndpoint:
                "https://auth.example.com/application/o/authorize/?acr_values=urn%3Amace%3Aincommon%3Aiap%3Asilver"
                + "&prompt=consent&ui_locales=de-DE&max_age=3600&kc_idp_hint=corp");
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var authService = context.CreateAuthService();

        var challenge = await authService.CreateStepUpOidcChallengeAsync(
            providerId, context.User.Id, StepUpPurpose.AddFactor, "step-up-challenge-token");

        QueryParameter(challenge.AuthorizationUrl, "kc_idp_hint").Should().Be("corp");
        QueryParameter(challenge.AuthorizationUrl, "ui_locales").Should().Be("de-DE");
        challenge.AuthorizationUrl.Should().Contain(
            "acr_values=urn%3Amace%3Aincommon%3Aiap%3Asilver",
            "the operator's own encoding must survive untouched");
        QueryParameterCount(challenge.AuthorizationUrl, "prompt").Should().Be(1);
        QueryParameter(challenge.AuthorizationUrl, "prompt").Should().Be("login");
    }

    [Fact]
    public async Task CreateStepUpOidcChallengeAsync_forces_a_plain_endpoint_too()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateStepUpOidcChallengeAsync_forces_a_plain_endpoint_too));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false);
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var authService = context.CreateAuthService();

        var challenge = await authService.CreateStepUpOidcChallengeAsync(
            providerId, context.User.Id, StepUpPurpose.AddFactor, "step-up-challenge-token");

        QueryParameterCount(challenge.AuthorizationUrl, "prompt").Should().Be(1);
        QueryParameter(challenge.AuthorizationUrl, "prompt").Should().Be("login");
        QueryParameterCount(challenge.AuthorizationUrl, "max_age").Should().Be(1);
        QueryParameter(challenge.AuthorizationUrl, "max_age").Should().Be("0");
        challenge.AuthorizationUrl.Should().NotContain("?&").And.NotContain("&&");
    }

    private static string? QueryParameter(string url, string name)
    {
        foreach (var pair in new Uri(url).Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            var parameter = separator < 0 ? pair : pair[..separator];
            if (string.Equals(parameter, name, StringComparison.Ordinal))
            {
                return separator < 0 ? string.Empty : Uri.UnescapeDataString(pair[(separator + 1)..]);
            }
        }

        return null;
    }

    private static int QueryParameterCount(string url, string name)
        => new Uri(url).Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Count(pair =>
            {
                var separator = pair.IndexOf('=', StringComparison.Ordinal);
                return string.Equals(separator < 0 ? pair : pair[..separator], name, StringComparison.Ordinal);
            });

    [Fact]
    public async Task HandleOidcCallbackAsync_links_existing_user_by_email()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_links_existing_user_by_email));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false);
        var context = await SeedUserAsync(dbContext, "member", null, mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser("subject-123", context.User.Email, true, context.User.DisplayName, context.User.UserName, "Authentik");
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var response = await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-123", null, null), challenge.SignedPkcePayload);

        response.UserLinked.Should().BeTrue();
        response.UserCreated.Should().BeFalse();
        response.User.Id.Should().Be(context.User.Id);
        dbContext.ExternalIdentityLinks.Should().ContainSingle(link => link.UserId == context.User.Id && link.Subject == "subject-123");
        dbContext.AuditEntries.Should().Contain(entry => entry.EventType == "auth.oidc.user_linked");
        dbContext.AuditEntries.Should().Contain(entry => entry.EventType == "auth.oidc.login");
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_auto_provisions_new_household_member_when_enabled()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_auto_provisions_new_household_member_when_enabled));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true);
        var passwordHasher = new Pbkdf2PasswordHasher();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var tokenService = new JwtTokenService(Options.Create(new JwtOptions
        {
            Issuer = "Reeve.Tests",
            Audience = "Reeve.Tests.Clients",
            SigningKey = "test-signing-key-change-before-production-1234567890",
            AccessTokenLifetimeMinutes = 15,
            RefreshTokenLifetimeDays = 30,
            BootstrapChangeTokenLifetimeMinutes = 10
        }));
        var oidcBackchannelClient = new FakeOidcBackchannelClient
        {
            AuthenticatedUser = new OidcAuthenticatedUser("subject-456", "new-user@example.com", true, "New User", "new-user", "Authentik")
        };
        var authService = new AuthService(dbContext, passwordHasher, new PasswordPolicyValidator(), tokenService, clock, new Reeve.Tests.Shared.OidcConfigFromStore(Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance)), Options.Create(new OidcOptions
        {
            StateSigningKey = "test-oidc-state-signing-key-for-unit-tests-only-1234",
            CallbackBaseUrl = "http://localhost:5000"
        }), new LoginAttemptGate(clock, Options.Create(new LoginLockoutOptions()), NullLogger<LoginAttemptGate>.Instance), oidcBackchannelClient, TestDomainMetrics.Create(), Substitute.For<ITotpService>(), Substitute.For<IWebAuthnService>(), Substitute.For<IBackupCodeService>(), new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), clock), new InMemoryOidcHandoffStore(clock), Options.Create(new BabyMonitorOptions()), Reeve.Infrastructure.Configuration.Managed.ManagedFeatureSet.None, DeploymentCapabilities.All, SignInAudits.Recorded, Substitute.For<Reeve.Application.Authentication.ISessionStore>());
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var response = await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-456", null, null), challenge.SignedPkcePayload);

        response.UserLinked.Should().BeTrue();
        response.UserCreated.Should().BeTrue();
        response.User.UserName.Should().Be("new-user");
        dbContext.ExternalIdentityLinks.Should().ContainSingle(link => link.Subject == "subject-456");
        dbContext.UserRoles.Should().ContainSingle(role => role.UserId == response.User.Id && role.RoleId == SeedIds.HouseholdMemberRoleId);
        dbContext.AuditEntries.Should().Contain(entry => entry.EventType == "auth.oidc.user_created");
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_refuses_to_auto_provision_a_second_account_on_an_existing_email()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_refuses_to_auto_provision_a_second_account_on_an_existing_email));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true);
        var context = await SeedUserAsync(dbContext, "admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId, email: "owner@example.com");
        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-dup", "owner@example.com", false, "Owner", "owner", "Authentik");
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var act = () => authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-dup", null, null), challenge.SignedPkcePayload);

        await act.Should().ThrowAsync<InvalidOidcCallbackException>();
        dbContext.Users.Should().ContainSingle().Which.Id.Should().Be(context.User.Id);
        dbContext.ExternalIdentityLinks.Should().BeEmpty();
        dbContext.AuditEntries.Should().Contain(entry => entry.EventType == "auth.oidc.link_refused");
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_links_a_password_account_when_the_provider_is_trusted_for_email()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_links_a_password_account_when_the_provider_is_trusted_for_email));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true, trustEmailForLinking: true);
        var context = await SeedUserAsync(dbContext, "admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId, email: "owner@example.com");
        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-trusted", "owner@example.com", false, "Owner", "owner", "Authentik");
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var response = await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-trusted", null, null), challenge.SignedPkcePayload);

        response.UserCreated.Should().BeFalse();
        response.User.Id.Should().Be(context.User.Id);
        dbContext.Users.Should().ContainSingle();
        dbContext.ExternalIdentityLinks.Should().ContainSingle(link => link.UserId == context.User.Id && link.Subject == "subject-trusted");
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_does_not_let_the_trust_flag_override_an_explicit_unverified_claim()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_does_not_let_the_trust_flag_override_an_explicit_unverified_claim));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true, trustEmailForLinking: true);
        var context = await SeedUserAsync(dbContext, "admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId, email: "owner@example.com");
        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-explicit-false", "owner@example.com", false, "Impostor", "impostor", "Authentik")
        {
            EmailVerifiedClaimPresent = true,
        };
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var act = () => authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-explicit-false", null, null), challenge.SignedPkcePayload);

        await act.Should().ThrowAsync<InvalidOidcCallbackException>();
        dbContext.Users.Should().ContainSingle();
        dbContext.ExternalIdentityLinks.Should().BeEmpty();
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_never_links_the_verified_owner_of_an_address_into_an_account_provisioned_from_an_unverified_claim()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_never_links_the_verified_owner_of_an_address_into_an_account_provisioned_from_an_unverified_claim));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true);
        var context = await SeedUserAsync(dbContext, "admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId, email: "admin@example.com");
        var authService = context.CreateAuthService();

        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-squatter", "owner@example.com", false, "Squatter", "squatter", "Authentik")
        {
            EmailVerifiedClaimPresent = true,
        };
        var squatterChallenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));
        var squatter = await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(squatterChallenge.State, "code-squatter", null, null), squatterChallenge.SignedPkcePayload);

        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-owner", "owner@example.com", true, "Owner", "owner", "Authentik");
        var ownerChallenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));
        var owner = await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(ownerChallenge.State, "code-owner", null, null), ownerChallenge.SignedPkcePayload);

        owner.UserCreated.Should().BeTrue();
        owner.User.Id.Should().NotBe(squatter.User.Id);
        dbContext.ChangeTracker.Clear();
        (await dbContext.Users.SingleAsync(user => user.Id == squatter.User.Id)).Email.Should().BeNull();
        (await dbContext.Users.SingleAsync(user => user.Id == owner.User.Id)).Email.Should().Be("owner@example.com");
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_does_not_echo_the_email_address_to_the_caller()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_does_not_echo_the_email_address_to_the_caller));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true);
        var context = await SeedUserAsync(dbContext, "admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId, email: "owner@example.com");
        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-quiet", "owner@example.com", false, "Owner", "owner", "Authentik");
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var act = () => authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-quiet", null, null), challenge.SignedPkcePayload);

        (await act.Should().ThrowAsync<InvalidOidcCallbackException>())
            .Which.Message.Should().NotContain("owner@example.com");
        dbContext.AuditEntries.Should().Contain(entry =>
            entry.EventType == "auth.oidc.link_refused" && entry.MetadataJson!.Contains("owner@example.com"));
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_puts_the_provider_link_into_the_second_factor_challenge()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_puts_the_provider_link_into_the_second_factor_challenge));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true);
        var context = await SeedUserAsync(dbContext, "member", null, mustChangePassword: false, SeedIds.HouseholdMemberRoleId, email: "member@example.com");
        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-2fa", "member@example.com", true, "Member", "member", "Authentik");
        var totp = Substitute.For<ITotpService>();
        totp.HasConfirmedEnrollmentAsync(context.User.Id, Arg.Any<CancellationToken>()).Returns(true);
        totp.CreateChallengeAsync(default, default!, default, default, default).ReturnsForAnyArgs("second-factor-challenge");
        var authService = context.CreateAuthService(totpService: totp);
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId) { BindingVerifier = "binding-verifier" });

        await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-2fa", null, null), challenge.SignedPkcePayload);

        await totp.Received(1).CreateChallengeAsync(
            context.User.Id, "oidc", Arg.Any<string?>(), Arg.Is<FederatedSessionLink?>(link => link != null && link.ProviderId == providerId
                && link.RefreshToken == "fake-refresh-token" && link.AccessTokenExpiresAt != null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_matches_the_email_claim_case_insensitively()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_matches_the_email_claim_case_insensitively));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true);
        var context = await SeedUserAsync(dbContext, "member", null, mustChangePassword: false, SeedIds.HouseholdMemberRoleId, email: "Member@Example.com");
        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-case", "member@example.com", true, "Member", "somebody-else", "Authentik");
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var response = await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-case", null, null), challenge.SignedPkcePayload);

        response.UserCreated.Should().BeFalse();
        response.User.Id.Should().Be(context.User.Id);
        dbContext.Users.Should().ContainSingle();
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_still_refuses_a_password_account_when_email_is_not_trusted()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_still_refuses_a_password_account_when_email_is_not_trusted));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true);
        var context = await SeedUserAsync(dbContext, "admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId, email: "owner@example.com");
        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-verified", "owner@example.com", true, "Owner", "owner", "Authentik");
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var act = () => authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-verified", null, null), challenge.SignedPkcePayload);

        await act.Should().ThrowAsync<InvalidOidcCallbackException>();
        dbContext.Users.Should().ContainSingle();
        dbContext.ExternalIdentityLinks.Should().BeEmpty();
    }

    public enum PasswordlessAccount
    {
        PasskeyOnly,
        LinkedToAnotherIssuer,
    }

    [Theory]
    [InlineData(PasswordlessAccount.PasskeyOnly)]
    [InlineData(PasswordlessAccount.LinkedToAnotherIssuer)]
    public async Task HandleOidcCallbackAsync_never_signs_in_to_a_passwordless_account_that_only_shares_the_provider_username(PasswordlessAccount account)
    {
        using var dbContext = TestDbContextFactory.Create($"{nameof(HandleOidcCallbackAsync_never_signs_in_to_a_passwordless_account_that_only_shares_the_provider_username)}_{account}");
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false);
        var context = await SeedPasswordlessAdministratorAsync(dbContext, account);
        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-chosen-name", "stranger@example.com", true, "Stranger", context.User.UserName, "Authentik");
        var linksBefore = await dbContext.ExternalIdentityLinks.AsNoTracking().CountAsync();
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var act = () => authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-chosen-name", null, null), challenge.SignedPkcePayload);

        await act.Should().ThrowAsync<InvalidOidcCallbackException>();
        dbContext.Users.AsNoTracking().Should().ContainSingle().Which.Id.Should().Be(context.User.Id);
        (await dbContext.ExternalIdentityLinks.AsNoTracking().CountAsync()).Should().Be(linksBefore);
        dbContext.AuditEntries.AsNoTracking().Should().NotContain(entry => entry.EventType == "auth.oidc.login" || entry.EventType == "auth.oidc.user_linked");
    }

    [Theory]
    [InlineData(PasswordlessAccount.PasskeyOnly)]
    [InlineData(PasswordlessAccount.LinkedToAnotherIssuer)]
    public async Task HandleOidcCallbackAsync_auto_provisions_a_distinct_account_when_a_passwordless_account_holds_the_provider_username(PasswordlessAccount account)
    {
        using var dbContext = TestDbContextFactory.Create($"{nameof(HandleOidcCallbackAsync_auto_provisions_a_distinct_account_when_a_passwordless_account_holds_the_provider_username)}_{account}");
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true);
        var context = await SeedPasswordlessAdministratorAsync(dbContext, account);
        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-chosen-name", "stranger@example.com", true, "Stranger", context.User.UserName, "Authentik");
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var response = await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-chosen-name", null, null), challenge.SignedPkcePayload);

        response.UserCreated.Should().BeTrue();
        response.User.Id.Should().NotBe(context.User.Id);
        User.NormalizeUserName(response.User.UserName).Should().NotBe(context.User.NormalizedUserName);
        response.User.Roles.Should().NotContain("Administrator");
        dbContext.ExternalIdentityLinks.AsNoTracking()
            .Where(link => link.Subject == "subject-chosen-name")
            .Should().ContainSingle().Which.UserId.Should().Be(response.User.Id);
        dbContext.ExternalIdentityLinks.AsNoTracking()
            .Where(link => link.UserId == context.User.Id && link.Issuer == "https://auth.example.com/application/o/reeve/")
            .Should().BeEmpty();
    }

    private static async Task<SeededAuthContext> SeedPasswordlessAdministratorAsync(ReeveDbContext dbContext, PasswordlessAccount account)
    {
        var context = await SeedUserAsync(dbContext, "owner", null, mustChangePassword: false, SeedIds.AdministratorRoleId, email: "owner@example.com");
        if (account == PasswordlessAccount.PasskeyOnly)
        {
            dbContext.UserWebAuthnCredentials.Add(UserWebAuthnCredential.Create(
                Guid.NewGuid(), context.User.Id, [1, 2, 3, 4], [5, 6, 7, 8], 0, null, [], "Phone", "none", true, context.Clock.UtcNow));
        }
        else
        {
            dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(
                Guid.NewGuid(), context.User.Id, "https://other-idp.example.com/", "owner-elsewhere", "Other IdP", context.Clock.UtcNow));
        }

        await dbContext.SaveChangesAsync();
        return context;
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task LoginAsync_reads_the_loaded_settings_and_the_database_only_while_none_are_loaded(bool loaded, bool refusedByTheNewSetting)
    {
        using var dbContext = TestDbContextFactory.Create($"{nameof(LoginAsync_reads_the_loaded_settings_and_the_database_only_while_none_are_loaded)}-{loaded}");
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false);
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var settings = Reeve.Infrastructure.Integrations.OidcSettingsResolver.ToConfig(await StoreOf(dbContext).GetOidcAsync());
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false, disableLocalLogin: true);
        var service = context.CreateAuthService(oidcReader: ReaderOver(dbContext, loaded ? settings : null));

        var action = () => service.LoginAsync(new LoginRequest("member", "Secret!123"), Home);

        if (refusedByTheNewSetting) await action.Should().ThrowAsync<LocalLoginDisabledException>();
        else await action.Should().NotThrowAsync();
    }

    private static OidcSettingsReader ReaderOver(ReeveDbContext dbContext, Reeve.Application.Configuration.OidcConfig? loaded)
    {
        var feature = Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.OidcConfig>>();
        feature.TryGet().Returns(loaded);
        return new OidcSettingsReader(StoreOf(dbContext), feature, new ManagedOidcLocalLogin());
    }

    private static IntegrationSettingsStore StoreOf(ReeveDbContext dbContext) =>
        Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance);

    [Fact]
    public async Task LoginAsync_throws_LocalLoginDisabledException_when_local_login_disabled()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_throws_LocalLoginDisabledException_when_local_login_disabled));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false, disableLocalLogin: true);
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var service = context.CreateAuthService();
        var action = () => service.LoginAsync(new LoginRequest("member", "Secret!123"), Home);

        await action.Should().ThrowAsync<LocalLoginDisabledException>();
    }

    [Fact]
    public async Task LoginAsync_with_administrator_password_sign_in_refuses_a_member_password_while_local_login_is_disabled()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_with_administrator_password_sign_in_refuses_a_member_password_while_local_login_is_disabled));
        await ConfigureOidcAsync(dbContext, Guid.NewGuid(), autoProvisionUsers: false, disableLocalLogin: true);
        await SeedUserAsync(dbContext, "some-admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId, isBuiltInAdministrator: false);
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var service = context.CreateAuthService(administratorPasswordSignIn: true);

        var action = () => service.LoginAsync(new LoginRequest("member", "Secret!123"), Home);

        await action.Should().ThrowAsync<LocalLoginDisabledException>();
        dbContext.AuditEntries.Should().ContainSingle(entry => entry.EventType == "auth.login.administrator_password_refused" && entry.UserId == context.User.Id);
        dbContext.AuditEntries.Should().NotContain(entry => entry.EventType == "auth.login.succeeded");
    }

    [Fact]
    public async Task LoginAsync_with_administrator_password_sign_in_refusing_members_counts_nothing_against_their_address()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_with_administrator_password_sign_in_refusing_members_counts_nothing_against_their_address));
        await ConfigureOidcAsync(dbContext, Guid.NewGuid(), autoProvisionUsers: false, disableLocalLogin: true);
        await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var admin = await SeedUserAsync(dbContext, "some-admin", "Admin!123", mustChangePassword: false, SeedIds.AdministratorRoleId, isBuiltInAdministrator: false);
        var service = admin.CreateAuthService(administratorPasswordSignIn: true);

        for (var attempt = 0; attempt <= MaxAttempts; attempt++)
        {
            var action = () => service.LoginAsync(new LoginRequest("member", "Wrong!123"), Home);
            await action.Should().ThrowAsync<LocalLoginDisabledException>();
        }

        (await service.LoginAsync(new LoginRequest("some-admin", "Admin!123"), Home)).Session.Should().NotBeNull();
    }

    [Fact]
    public async Task LoginAsync_with_administrator_password_sign_in_never_counts_a_refused_member()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_with_administrator_password_sign_in_never_counts_a_refused_member));
        await ConfigureOidcAsync(dbContext, Guid.NewGuid(), autoProvisionUsers: false, disableLocalLogin: true);
        var member = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var service = member.CreateAuthService(administratorPasswordSignIn: true);

        for (var attempt = 0; attempt <= MaxAttempts; attempt++)
        {
            var action = () => service.LoginAsync(new LoginRequest("member", "Secret!123"), Home);
            await action.Should().ThrowAsync<LocalLoginDisabledException>();
        }
    }

    [Fact]
    public async Task LoginAsync_with_administrator_password_sign_in_wrong_passwords_block_the_address_and_never_the_administrator()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_with_administrator_password_sign_in_wrong_passwords_block_the_address_and_never_the_administrator));
        await ConfigureOidcAsync(dbContext, Guid.NewGuid(), autoProvisionUsers: false, disableLocalLogin: true);
        var admin = await SeedUserAsync(dbContext, "admin", "Admin!123", mustChangePassword: false, SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var service = admin.CreateAuthService(administratorPasswordSignIn: true);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var guess = () => service.LoginAsync(new LoginRequest("admin", "Guess!123"), Away);
            await guess.Should().ThrowAsync<InvalidCredentialsException>();
        }

        var memberFromAway = () => service.LoginAsync(new LoginRequest("member", "Secret!123"), Away);
        var adminFromAway = () => service.LoginAsync(new LoginRequest("admin", "Admin!123"), Away);

        await memberFromAway.Should().ThrowAsync<LocalLoginDisabledException>();
        await adminFromAway.Should().ThrowAsync<LoginAddressBlockedException>();
        (await service.LoginAsync(new LoginRequest("admin", "Admin!123"), Home)).Session.Should().NotBeNull();
    }

    [Fact]
    public async Task LoginAsync_with_administrator_password_sign_in_refuses_a_role_carrying_every_administrator_permission_but_not_the_role()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_with_administrator_password_sign_in_refuses_a_role_carrying_every_administrator_permission_but_not_the_role));
        await ConfigureOidcAsync(dbContext, Guid.NewGuid(), autoProvisionUsers: false, disableLocalLogin: true);
        var lookalikeRoleId = Guid.NewGuid();
        dbContext.Roles.Add(new Role(lookalikeRoleId, "Operators", "Every Administrator permission, another role.", isSystem: false));
        var administratorPermissionIds = await dbContext.RolePermissions.AsNoTracking()
            .Where(entity => entity.RoleId == SeedIds.AdministratorRoleId).Select(entity => entity.PermissionId).ToListAsync();
        administratorPermissionIds.Should().NotBeEmpty();
        dbContext.RolePermissions.AddRange(administratorPermissionIds.Select(permissionId => new RolePermission(lookalikeRoleId, permissionId)));
        await dbContext.SaveChangesAsync();
        var context = await SeedUserAsync(dbContext, "operator", "Secret!123", mustChangePassword: false, lookalikeRoleId);
        var service = context.CreateAuthService(administratorPasswordSignIn: true);

        var action = () => service.LoginAsync(new LoginRequest("operator", "Secret!123"), Home);

        await action.Should().ThrowAsync<LocalLoginDisabledException>();
        dbContext.AuditEntries.Should().ContainSingle(entry => entry.EventType == "auth.login.administrator_password_refused" && entry.UserId == context.User.Id);
    }

    [Fact]
    public async Task LoginAsync_with_administrator_password_sign_in_refuses_an_unknown_name_the_same_way_as_a_member()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_with_administrator_password_sign_in_refuses_an_unknown_name_the_same_way_as_a_member));
        await ConfigureOidcAsync(dbContext, Guid.NewGuid(), autoProvisionUsers: false, disableLocalLogin: true);
        var context = await SeedUserAsync(dbContext, "admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId);
        var service = context.CreateAuthService(administratorPasswordSignIn: true);

        var action = () => service.LoginAsync(new LoginRequest("nobody", "Secret!123"), Home);

        await action.Should().ThrowAsync<LocalLoginDisabledException>();
    }

    [Fact]
    public async Task LoginAsync_with_administrator_password_sign_in_response_time_is_similar_for_a_member_and_an_unknown_name()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_with_administrator_password_sign_in_response_time_is_similar_for_a_member_and_an_unknown_name));
        await ConfigureOidcAsync(dbContext, Guid.NewGuid(), autoProvisionUsers: false, disableLocalLogin: true);
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var service = context.CreateAuthService(administratorPasswordSignIn: true);

        async Task<double> MeasureMemberAsync()
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await service.LoginAsync(new LoginRequest("member", "Secret!123"), Home);
            }
            catch (LocalLoginDisabledException) { }
            stopwatch.Stop();
            return stopwatch.Elapsed.TotalMilliseconds;
        }

        async Task<double> MeasureUnknownNameAsync()
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await service.LoginAsync(new LoginRequest("nobody", "Secret!123"), Home);
            }
            catch (LocalLoginDisabledException) { }
            stopwatch.Stop();
            return stopwatch.Elapsed.TotalMilliseconds;
        }

        await MeasureMemberAsync();
        await MeasureUnknownNameAsync();

        var closestGap = double.MaxValue;
        var memberTime = 0d;
        var unknownNameTime = 0d;

        for (var attempt = 0; attempt < AttemptCount && closestGap > MaxRelativeGap; attempt++)
        {
            var memberSamples = new List<double>();
            var unknownNameSamples = new List<double>();
            for (var sample = 0; sample < SampleCount; sample++)
            {
                memberSamples.Add(await MeasureMemberAsync());
                unknownNameSamples.Add(await MeasureUnknownNameAsync());
            }

            var fastestMember = memberSamples.Min();
            var fastestUnknownName = unknownNameSamples.Min();
            var gap = Math.Abs(fastestMember - fastestUnknownName) / Math.Max(fastestMember, fastestUnknownName);

            if (gap < closestGap)
            {
                closestGap = gap;
                memberTime = fastestMember;
                unknownNameTime = fastestUnknownName;
            }
        }

        closestGap.Should().BeLessThan(MaxRelativeGap, "a refusal should cost a member's name and an unknown name the same lookup, but a member took {0:F1} ms against {1:F1} ms for an unknown name", memberTime, unknownNameTime);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoginAsync_with_administrator_password_sign_in_lets_an_administrator_in_and_audits_the_use(bool isBuiltInAdministrator)
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_with_administrator_password_sign_in_lets_an_administrator_in_and_audits_the_use) + isBuiltInAdministrator);
        await ConfigureOidcAsync(dbContext, Guid.NewGuid(), autoProvisionUsers: false, disableLocalLogin: true);
        var context = await SeedUserAsync(dbContext, "some-admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId, isBuiltInAdministrator: isBuiltInAdministrator);
        var service = context.CreateAuthService(administratorPasswordSignIn: true);

        var response = await service.LoginAsync(new LoginRequest("some-admin", "Secret!123"), Home);

        response.Session.Should().NotBeNull();
        response.Session!.User.UserName.Should().Be("some-admin");
        dbContext.AuditEntries.Should().ContainSingle(entry => entry.EventType == "auth.login.administrator_password_used" && entry.UserId == context.User.Id);
        dbContext.AuditEntries.Should().NotContain(entry => entry.EventType == "auth.login.administrator_password_refused");
    }

    [Fact]
    public async Task LoginAsync_with_administrator_password_sign_in_admits_an_administrator_who_also_holds_another_role()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_with_administrator_password_sign_in_admits_an_administrator_who_also_holds_another_role));
        await ConfigureOidcAsync(dbContext, Guid.NewGuid(), autoProvisionUsers: false, disableLocalLogin: true);
        var context = await SeedUserAsync(dbContext, "dual-role-admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId, isBuiltInAdministrator: false);
        dbContext.UserRoles.Add(new UserRole(context.User.Id, SeedIds.HouseholdMemberRoleId, context.Clock.UtcNow));
        await dbContext.SaveChangesAsync();
        var service = context.CreateAuthService(administratorPasswordSignIn: true);

        var response = await service.LoginAsync(new LoginRequest("dual-role-admin", "Secret!123"), Home);

        response.Session.Should().NotBeNull();
        dbContext.AuditEntries.Should().ContainSingle(entry => entry.EventType == "auth.login.administrator_password_used" && entry.UserId == context.User.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoginAsync_with_administrator_password_sign_in_still_checks_an_administrators_password(bool isBuiltInAdministrator)
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_with_administrator_password_sign_in_still_checks_an_administrators_password) + isBuiltInAdministrator);
        await ConfigureOidcAsync(dbContext, Guid.NewGuid(), autoProvisionUsers: false, disableLocalLogin: true);
        var context = await SeedUserAsync(dbContext, "some-admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId, isBuiltInAdministrator: isBuiltInAdministrator);
        var service = context.CreateAuthService(administratorPasswordSignIn: true);

        var action = () => service.LoginAsync(new LoginRequest("some-admin", "Wrong!123"), Home);

        await action.Should().ThrowAsync<InvalidCredentialsException>();
        dbContext.AuditEntries.Should().NotContain(entry => entry.EventType == "auth.login.administrator_password_used");
    }

    [Fact]
    public async Task LoginAsync_with_administrator_password_sign_in_refuses_a_disabled_administrator_with_the_right_password()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_with_administrator_password_sign_in_refuses_a_disabled_administrator_with_the_right_password));
        await ConfigureOidcAsync(dbContext, Guid.NewGuid(), autoProvisionUsers: false, disableLocalLogin: true);
        var context = await SeedUserAsync(dbContext, "disabled-admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId, UserStatus.Disabled, isBuiltInAdministrator: false);
        var service = context.CreateAuthService(administratorPasswordSignIn: true);

        var action = () => service.LoginAsync(new LoginRequest("disabled-admin", "Secret!123"), Home);

        await action.Should().ThrowAsync<InvalidCredentialsException>();
        dbContext.AuditEntries.Should().NotContain(entry => entry.EventType == "auth.login.administrator_password_used" || entry.EventType == "auth.login.succeeded");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task GetLoginOptionsAsync_offers_the_password_form_beside_the_providers_only_with_administrator_password_sign_in(bool administratorPasswordSignIn, bool offered)
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetLoginOptionsAsync_offers_the_password_form_beside_the_providers_only_with_administrator_password_sign_in) + offered);
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false, disableLocalLogin: true);
        var context = await SeedUserAsync(dbContext, "admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId);

        var options = await context.CreateAuthService(administratorPasswordSignIn: administratorPasswordSignIn).GetLoginOptionsAsync();

        options.LocalLoginEnabled.Should().Be(offered);
        options.OidcProviders.Should().ContainSingle(provider => provider.Id == providerId);
    }

    [Fact]
    public async Task LoginAsync_with_administrator_password_sign_in_still_asks_for_the_second_factor()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_with_administrator_password_sign_in_still_asks_for_the_second_factor));
        await ConfigureOidcAsync(dbContext, Guid.NewGuid(), autoProvisionUsers: false, disableLocalLogin: true);
        var context = await SeedUserAsync(dbContext, "admin", "Secret!123", mustChangePassword: false, SeedIds.AdministratorRoleId);
        var totpService = Substitute.For<ITotpService>();
        totpService.HasConfirmedEnrollmentAsync(context.User.Id, Arg.Any<CancellationToken>()).Returns(true);
        totpService.CreateChallengeAsync(default, default!, default!, default).ReturnsForAnyArgs("challenge");
        var service = context.CreateAuthService(administratorPasswordSignIn: true, totpService: totpService);

        var response = await service.LoginAsync(new LoginRequest("admin", "Secret!123") { BindingVerifier = "verifier" }, Home);

        response.Session.Should().BeNull();
        response.TotpChallengeToken.Should().Be("challenge");
    }

    [Fact]
    public async Task LoginAsync_with_administrator_password_sign_in_lets_a_member_in_when_local_login_is_enabled()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_with_administrator_password_sign_in_lets_a_member_in_when_local_login_is_enabled));
        await ConfigureOidcAsync(dbContext, Guid.NewGuid(), autoProvisionUsers: false, disableLocalLogin: false);
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var service = context.CreateAuthService(administratorPasswordSignIn: true);

        var response = await service.LoginAsync(new LoginRequest("member", "Secret!123"), Home);

        response.Session.Should().NotBeNull();
        dbContext.AuditEntries.Should().NotContain(entry => entry.EventType == "auth.login.administrator_password_used");
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_syncs_roles_from_idp_when_UseIdpRoles_is_true()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_syncs_roles_from_idp_when_UseIdpRoles_is_true));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true, useIdpRoles: true, rolesClaimName: "roles");
        var context = await SeedUserAsync(dbContext, "member", null, mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-123",
            context.User.Email,
            true,
            context.User.DisplayName,
            context.User.UserName,
            "Authentik",
            [ "Administrator" ]);
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var response = await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-123", null, null), challenge.SignedPkcePayload);

        response.User.Roles.Should().ContainSingle().Which.Should().Be("Administrator");
        dbContext.UserRoles.Should().ContainSingle(role => role.UserId == context.User.Id && role.RoleId == SeedIds.AdministratorRoleId);
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_falls_back_to_household_member_when_no_idp_roles_match()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_falls_back_to_household_member_when_no_idp_roles_match));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true, useIdpRoles: true, rolesClaimName: "roles");
        var context = await SeedUserAsync(dbContext, "member", null, mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-123",
            context.User.Email,
            true,
            context.User.DisplayName,
            context.User.UserName,
            "Authentik",
            [ "UnknownRole" ]);
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var response = await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-123", null, null), challenge.SignedPkcePayload);

        response.User.Roles.Should().ContainSingle().Which.Should().Be("Household Member");
        dbContext.UserRoles.Should().ContainSingle(role => role.UserId == context.User.Id && role.RoleId == SeedIds.HouseholdMemberRoleId);
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_does_not_change_roles_when_UseIdpRoles_is_false()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_does_not_change_roles_when_UseIdpRoles_is_false));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true, useIdpRoles: false);
        var context = await SeedUserAsync(dbContext, "admin", null, mustChangePassword: false, SeedIds.AdministratorRoleId);
        context.OidcBackchannelClient.AuthenticatedUser = new OidcAuthenticatedUser(
            "subject-123",
            context.User.Email,
            true,
            context.User.DisplayName,
            context.User.UserName,
            "Authentik",
            [ "Household Member" ]);
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var response = await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-123", null, null), challenge.SignedPkcePayload);

        response.User.Roles.Should().ContainSingle().Which.Should().Be("Administrator");
        dbContext.UserRoles.Should().ContainSingle(role => role.UserId == context.User.Id && role.RoleId == SeedIds.AdministratorRoleId);
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_audits_a_demotion_the_claim_never_explained()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_audits_a_demotion_the_claim_never_explained));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true, useIdpRoles: true, rolesClaimName: "reeve_roles");
        var context = await SeedUserAsync(dbContext, "admin", null, mustChangePassword: false, SeedIds.AdministratorRoleId, isBuiltInAdministrator: false);
        context.OidcBackchannelClient.AuthenticatedUser = OidcUser(context, []);
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-123", null, null), challenge.SignedPkcePayload);

        var metadata = RoleSyncAuditMetadata(dbContext, context.User.Id);
        metadata.GetProperty("outcome").GetString().Should().Be("claim_empty");
        metadata.GetProperty("claimValueCount").GetInt32().Should().Be(0);
        metadata.GetProperty("rolesClaimName").GetString().Should().Be("reeve_roles");
        StringsOf(metadata, "rolesBefore").Should().Equal("Administrator");
        StringsOf(metadata, "rolesAfter").Should().Equal("Household Member");
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_audits_an_unmatched_claim_differently_from_an_empty_one()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_audits_an_unmatched_claim_differently_from_an_empty_one));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true, useIdpRoles: true, rolesClaimName: "roles");
        var context = await SeedUserAsync(dbContext, "admin", null, mustChangePassword: false, SeedIds.AdministratorRoleId, isBuiltInAdministrator: false);
        context.OidcBackchannelClient.AuthenticatedUser = OidcUser(context, [ "warehouse-staff", "offline_access" ]);
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var response = await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-123", null, null), challenge.SignedPkcePayload);

        response.User.Roles.Should().ContainSingle().Which.Should().Be("Household Member");

        var metadata = RoleSyncAuditMetadata(dbContext, context.User.Id);
        metadata.GetProperty("outcome").GetString().Should().Be("no_match");
        metadata.GetProperty("claimValueCount").GetInt32().Should().Be(2);
        StringsOf(metadata, "claimValues").Should().Equal("warehouse-staff", "offline_access");
        StringsOf(metadata, "rolesAfter").Should().Equal("Household Member");
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_audits_the_roles_it_did_apply()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_audits_the_roles_it_did_apply));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true, useIdpRoles: true, rolesClaimName: "roles");
        var context = await SeedUserAsync(dbContext, "member", null, mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        context.OidcBackchannelClient.AuthenticatedUser = OidcUser(context, [ "Administrator" ]);
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-123", null, null), challenge.SignedPkcePayload);

        var metadata = RoleSyncAuditMetadata(dbContext, context.User.Id);
        metadata.GetProperty("outcome").GetString().Should().Be("applied");
        StringsOf(metadata, "rolesBefore").Should().Equal("Household Member");
        StringsOf(metadata, "rolesAfter").Should().Equal("Administrator");
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_keeps_Administrator_on_a_linked_built_in_administrator_the_idp_names_no_role_for()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_keeps_Administrator_on_a_linked_built_in_administrator_the_idp_names_no_role_for));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true, useIdpRoles: true, rolesClaimName: "reeve_roles");
        var context = await SeedUserAsync(dbContext, "admin", null, mustChangePassword: false, SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        context.OidcBackchannelClient.AuthenticatedUser = OidcUser(context, []);
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var response = await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-123", null, null), challenge.SignedPkcePayload);

        response.User.Roles.Should().Contain("Administrator");
        response.User.Permissions.Should().Contain(PermissionCodes.HomeManage);
        dbContext.UserRoles.AsNoTracking().Should().Contain(role => role.UserId == context.User.Id && role.RoleId == SeedIds.AdministratorRoleId);
        var metadata = RoleSyncAuditMetadata(dbContext, context.User.Id);
        metadata.GetProperty("builtInAdministratorKept").GetBoolean().Should().BeTrue();
        StringsOf(metadata, "rolesAfter").Should().Contain("Administrator");
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_writes_no_role_sync_audit_when_the_role_set_is_unchanged()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_writes_no_role_sync_audit_when_the_role_set_is_unchanged));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true, useIdpRoles: true, rolesClaimName: "roles");
        var context = await SeedUserAsync(dbContext, "member", null, mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        context.OidcBackchannelClient.AuthenticatedUser = OidcUser(context, [ "UnknownRole" ]);
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-123", null, null), challenge.SignedPkcePayload);

        dbContext.AuditEntries.Where(entry => entry.EventType == OidcRoleSyncAudit.EventType).Should().BeEmpty();
    }

    [Fact]
    public async Task HandleOidcCallbackAsync_writes_no_role_sync_audit_when_UseIdpRoles_is_false()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(HandleOidcCallbackAsync_writes_no_role_sync_audit_when_UseIdpRoles_is_false));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: true, useIdpRoles: false);
        var context = await SeedUserAsync(dbContext, "admin", null, mustChangePassword: false, SeedIds.AdministratorRoleId);
        context.OidcBackchannelClient.AuthenticatedUser = OidcUser(context, [ "Household Member" ]);
        var authService = context.CreateAuthService();
        var challenge = await authService.CreateOidcChallengeAsync(new OidcChallengeRequest(providerId));

        var response = await authService.HandleOidcCallbackAsync(new OidcCallbackQuery(challenge.State, "code-123", null, null), challenge.SignedPkcePayload);

        response.User.Roles.Should().ContainSingle().Which.Should().Be("Administrator");
        dbContext.UserRoles.Should().ContainSingle(role => role.UserId == context.User.Id && role.RoleId == SeedIds.AdministratorRoleId);
        dbContext.AuditEntries.Where(entry => entry.EventType == OidcRoleSyncAudit.EventType).Should().BeEmpty();
    }

    private static OidcAuthenticatedUser OidcUser(SeededAuthContext context, IReadOnlyCollection<string> idpRoles)
    {
        return new OidcAuthenticatedUser(
            "subject-123",
            context.User.Email,
            true,
            context.User.DisplayName,
            context.User.UserName,
            "Authentik",
            idpRoles);
    }

    private static JsonElement RoleSyncAuditMetadata(ReeveDbContext dbContext, Guid userId)
    {
        var entry = dbContext.AuditEntries
            .Where(candidate => candidate.EventType == OidcRoleSyncAudit.EventType && candidate.UserId == userId)
            .ToList()
            .Should().ContainSingle().Subject;
        entry.MetadataJson.Should().NotBeNullOrWhiteSpace();
        return JsonElement.Parse(entry.MetadataJson!);
    }

    private static string[] StringsOf(JsonElement metadata, string propertyName)
    {
        return metadata.GetProperty(propertyName).EnumerateArray().Select(value => value.GetString()!).ToArray();
    }

    [Fact]
    public async Task GetLoginOptionsAsync_returns_localLoginEnabled_false_when_disabled()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetLoginOptionsAsync_returns_localLoginEnabled_false_when_disabled));
        var providerId = Guid.NewGuid();
        await ConfigureOidcAsync(dbContext, providerId, autoProvisionUsers: false, disableLocalLogin: true);
        var context = await SeedUserAsync(dbContext, "member", null, mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var authService = context.CreateAuthService();

        var options = await authService.GetLoginOptionsAsync();

        options.LocalLoginEnabled.Should().BeFalse();
        options.OidcProviders.Should().HaveCount(1);
    }

    private static async Task FailAsync(AuthService service, string userName, IPAddress address, int times)
    {
        for (var attempt = 0; attempt < times; attempt++)
        {
            var action = () => service.LoginAsync(new LoginRequest(userName, "Wrong!123"), address);
            await action.Should().ThrowAsync<InvalidCredentialsException>();
        }
    }

    [Fact]
    public async Task Wrong_passwords_block_the_address_and_the_account_still_signs_in_from_another()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Wrong_passwords_block_the_address_and_the_account_still_signs_in_from_another));
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        await FailAsync(context.CreateAuthService(), "member", Away, MaxAttempts);

        var fromAway = () => context.CreateAuthService().LoginAsync(new LoginRequest("member", "Secret!123"), Away);

        (await fromAway.Should().ThrowAsync<LoginAddressBlockedException>()).Which.RetryAfter.Should().Be(TimeSpan.FromSeconds(900));
        dbContext.AuditEntries.Should().ContainSingle(entry => entry.EventType == "auth.login.blocked" && entry.UserId == null);
        (await context.CreateAuthService().LoginAsync(new LoginRequest("member", "Secret!123"), Home)).Session.Should().NotBeNull();
    }

    [Fact]
    public async Task A_blocked_address_gets_one_answer_whatever_the_name_or_password()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_blocked_address_gets_one_answer_whatever_the_name_or_password));
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var service = context.CreateAuthService();
        await FailAsync(service, "nobody", Away, MaxAttempts);

        foreach (var request in new[] { new LoginRequest("member", "Secret!123"), new LoginRequest("member", "Wrong!123"), new LoginRequest("nobody", "Wrong!123") })
        {
            var action = () => service.LoginAsync(request, Away);
            await action.Should().ThrowAsync<LoginAddressBlockedException>();
        }

        dbContext.AuditEntries.Count(entry => entry.EventType == "auth.login.failed").Should().Be(MaxAttempts);
    }

    [Fact]
    public async Task Right_passwords_never_block_their_address()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Right_passwords_never_block_their_address));
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var service = context.CreateAuthService();

        for (var attempt = 0; attempt <= MaxAttempts * 2; attempt++)
        {
            (await service.LoginAsync(new LoginRequest("member", "Secret!123"), Home)).Session.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task A_right_password_does_not_wipe_the_failures_before_it()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_right_password_does_not_wipe_the_failures_before_it));
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var service = context.CreateAuthService();
        await FailAsync(service, "member", Away, MaxAttempts - 1);
        await service.LoginAsync(new LoginRequest("member", "Secret!123"), Away);
        await FailAsync(service, "member", Away, 1);

        var action = () => service.LoginAsync(new LoginRequest("member", "Secret!123"), Away);

        await action.Should().ThrowAsync<LoginAddressBlockedException>();
    }

    [Fact]
    public async Task A_blocked_address_signs_in_again_once_its_window_ends()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_blocked_address_signs_in_again_once_its_window_ends));
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var service = context.CreateAuthService();
        await FailAsync(service, "member", Away, MaxAttempts);

        context.Clock.UtcNow = context.Clock.UtcNow.AddSeconds(900);

        (await service.LoginAsync(new LoginRequest("member", "Secret!123"), Away)).Session.Should().NotBeNull();
    }

    [Fact]
    public async Task A_disabled_lock_never_blocks()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_disabled_lock_never_blocks));
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var service = context.CreateAuthService(lockout: new LoginLockoutOptions { Enabled = false });
        await FailAsync(service, "member", Away, MaxAttempts * 2);

        (await service.LoginAsync(new LoginRequest("member", "Secret!123"), Away)).Session.Should().NotBeNull();
    }

    [Fact]
    public async Task LoginAsync_response_time_is_similar_for_nonexistent_user_and_bad_password()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(LoginAsync_response_time_is_similar_for_nonexistent_user_and_bad_password));
        var context = await SeedUserAsync(dbContext, "member", "Secret!123", mustChangePassword: false, SeedIds.HouseholdMemberRoleId);
        var authService = context.CreateAuthService(lockout: new LoginLockoutOptions { Enabled = false });

        async Task<double> MeasureBadPasswordAsync()
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await authService.LoginAsync(new LoginRequest("member", "Wrong!123"), Home);
            }
            catch (InvalidCredentialsException) { }
            stopwatch.Stop();
            return stopwatch.Elapsed.TotalMilliseconds;
        }

        async Task<double> MeasureNonexistentUserAsync()
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await authService.LoginAsync(new LoginRequest("nonexistent", "SomePassword!123"), Home);
            }
            catch (InvalidCredentialsException) { }
            stopwatch.Stop();
            return stopwatch.Elapsed.TotalMilliseconds;
        }

        await MeasureBadPasswordAsync();
        await MeasureNonexistentUserAsync();

        var closestGap = double.MaxValue;
        var badPasswordTime = 0d;
        var nonexistentUserTime = 0d;

        for (var attempt = 0; attempt < AttemptCount && closestGap > MaxRelativeGap; attempt++)
        {
            var badPasswordSamples = new List<double>();
            var nonexistentUserSamples = new List<double>();
            for (var sample = 0; sample < SampleCount; sample++)
            {
                badPasswordSamples.Add(await MeasureBadPasswordAsync());
                nonexistentUserSamples.Add(await MeasureNonexistentUserAsync());
            }

            var fastestBadPassword = badPasswordSamples.Min();
            var fastestNonexistentUser = nonexistentUserSamples.Min();
            var gap = Math.Abs(fastestBadPassword - fastestNonexistentUser) / Math.Max(fastestBadPassword, fastestNonexistentUser);

            if (gap < closestGap)
            {
                closestGap = gap;
                badPasswordTime = fastestBadPassword;
                nonexistentUserTime = fastestNonexistentUser;
            }
        }

        closestGap.Should().BeLessThan(MaxRelativeGap, "response times should be similar to prevent user enumeration (password hashing should run for both existing and non-existing users), but a bad password took {0:F1} ms against {1:F1} ms for a nonexistent user", badPasswordTime, nonexistentUserTime);
    }

    private const int SampleCount = 5;
    private const int AttemptCount = 3;
    private const double MaxRelativeGap = 0.4;

    private static async Task<SeededAuthContext> SeedUserAsync(ReeveDbContext dbContext, string userName, string? password, bool mustChangePassword, Guid roleId, UserStatus status = UserStatus.Active, string? email = null, bool? isBuiltInAdministrator = null)
    {
        var passwordHasher = new Pbkdf2PasswordHasher();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var tokenService = new JwtTokenService(Options.Create(new JwtOptions
        {
            Issuer = "Reeve.Tests",
            Audience = "Reeve.Tests.Clients",
            SigningKey = "test-signing-key-change-before-production-1234567890",
            AccessTokenLifetimeMinutes = 15,
            RefreshTokenLifetimeDays = 30,
            BootstrapChangeTokenLifetimeMinutes = 10
        }));

        var user = new User(Guid.NewGuid(), userName, userName, email ?? $"{userName}@example.com", status, isBuiltInAdministrator ?? roleId == SeedIds.AdministratorRoleId);

        if (password != null)
        {
            var credential = new LocalCredential(user.Id, passwordHasher.HashPassword(password), mustChangePassword, mustChangePassword, clock.UtcNow, null);
            dbContext.LocalCredentials.Add(credential);
        }

        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, roleId, clock.UtcNow));
        await dbContext.SaveChangesAsync();

        return new SeededAuthContext(dbContext, user, passwordHasher, clock, tokenService, new FakeOidcBackchannelClient());
    }

    private static Task ConfigureOidcAsync(
        ReeveDbContext dbContext,
        Guid providerId,
        bool autoProvisionUsers,
        bool disableLocalLogin = false,
        bool useIdpRoles = false,
        string? rolesClaimName = null,
        bool trustEmailForLinking = false,
        string authorizationEndpoint = "https://auth.example.com/application/o/authorize/")
    {
        return Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance).SaveOidcAsync(
            new UpdateOidcSettingsRequest(
                true,
                disableLocalLogin,
                [
                    new OidcProviderConfigurationRequest(
                        providerId,
                        "Authentik",
                        "https://auth.example.com/application/o/reeve/",
                        "https://auth.example.com/application/o/reeve/.well-known/openid-configuration",
                        authorizationEndpoint,
                        "https://auth.example.com/application/o/token/",
                        "reeve-client",
                        "super-secret",
                        "openid profile email",
                        "/api/auth/oidc/callback",
                        autoProvisionUsers,
                        useIdpRoles,
                        rolesClaimName)
                    {
                        TrustEmailForLinking = trustEmailForLinking
                    }
                ]),
            DateTimeOffset.UtcNow);
    }

    private sealed record SeededAuthContext(
        ReeveDbContext DbContext,
        User User,
        Pbkdf2PasswordHasher PasswordHasher,
        TestClock Clock,
        JwtTokenService TokenService,
        FakeOidcBackchannelClient OidcBackchannelClient)
    {
        private readonly LoginAttemptGate loginGate = LoginAttemptGates.InMemory(Clock, new LoginLockoutOptions { MaxAttempts = MaxAttempts });

        public AuthService CreateAuthService(bool administratorPasswordSignIn = false, LoginLockoutOptions? lockout = null, Reeve.Application.Configuration.IOidcSettingsReader? oidcReader = null, ITotpService? totpService = null, ISessionStore? sessionStore = null)
        {
            return new AuthService(DbContext, PasswordHasher, new PasswordPolicyValidator(), TokenService, Clock, oidcReader ?? new Reeve.Tests.Shared.OidcConfigFromStore(StoreOf(DbContext)), Options.Create(new OidcOptions
            {
                StateSigningKey = "test-oidc-state-signing-key-for-unit-tests-only-1234",
                CallbackBaseUrl = "http://localhost:5000",
                AdministratorPasswordSignIn = administratorPasswordSignIn
            }), lockout is null ? loginGate : LoginAttemptGates.InMemory(Clock, lockout), OidcBackchannelClient, TestDomainMetrics.Create(), totpService ?? Substitute.For<ITotpService>(), Substitute.For<IWebAuthnService>(), Substitute.For<IBackupCodeService>(), new AuthorizationService(DbContext, AccessViews.Over(DbContext), HomeConfigs.Over(DbContext), Clock), new InMemoryOidcHandoffStore(Clock), Options.Create(new BabyMonitorOptions()), Reeve.Infrastructure.Configuration.Managed.ManagedFeatureSet.None, DeploymentCapabilities.All, SignInAudits.Recorded, sessionStore ?? Substitute.For<ISessionStore>());
        }
    }

    private sealed class FakeOidcBackchannelClient : IOidcBackchannelClient
    {
        public OidcAuthenticatedUser? AuthenticatedUser { get; set; }

        public Task<OidcExchangeResult> ExchangeCodeForUserAsync(OidcBackchannelRequest request, CancellationToken cancellationToken = default)
        {
            AuthenticatedUser.Should().NotBeNull();
            request.Code.Should().NotBeNullOrWhiteSpace();
            request.CodeVerifier.Should().NotBeNullOrWhiteSpace();
            request.ExpectedNonce.Should().NotBeNullOrWhiteSpace();
            return Task.FromResult(new OidcExchangeResult(AuthenticatedUser!, "fake-refresh-token", DateTimeOffset.UtcNow.AddHours(1)));
        }

        public Task<OidcRefreshAnswer> RefreshTokensAsync(OidcRefreshRequest request, CancellationToken cancellationToken = default)
        {
            AuthenticatedUser.Should().NotBeNull();
            request.RefreshToken.Should().NotBeNullOrWhiteSpace();
            return Task.FromResult(new OidcRefreshAnswer("stub-id-token", "new-fake-refresh-token", 3600));
        }

        public Task<OidcExchangeResult> ValidateRefreshAsync(OidcRefreshRequest request, OidcRefreshAnswer answer, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new OidcExchangeResult(AuthenticatedUser!, "new-fake-refresh-token", DateTimeOffset.UtcNow.AddHours(1)));
        }
    }
}
