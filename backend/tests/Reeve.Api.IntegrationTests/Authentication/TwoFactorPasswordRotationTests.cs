using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OtpNet;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class TwoFactorPasswordRotationTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    private const string TestPassword = "RotationTestPass!123";
    private const string BindingVerifier = "rotation-test-binding-verifier";

    public TwoFactorPasswordRotationTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Verify_for_a_user_who_owes_a_password_rotation_issues_no_session()
    {
        var userId = await ArrangeUserOwingARotationAsync();
        var secret = await ArrangeConfirmedTotpAsync();
        var challengeToken = await MintChallengeTokenAsync(userId);

        var response = await client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(challengeToken, ComputeTotp(secret)) { BindingVerifier = BindingVerifier });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<LoginClientResponse>();

        payload!.RequiresPasswordChange.Should().BeTrue(
            "the account still carries MustChangePassword, and the response must not claim otherwise");
        payload.User.Should().BeNull(
            "the login route withholds the user payload until the rotation is done; this route must agree");

        SetCookies(response).Should().NotContain(
            cookie => cookie.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
            "a proven second factor must not buy a full session that the password alone would not have bought");
    }

    [Fact]
    public async Task Verify_hands_back_the_same_rotation_token_the_login_route_would()
    {
        var userId = await ArrangeUserOwingARotationAsync();
        var secret = await ArrangeConfirmedTotpAsync();
        var challengeToken = await MintChallengeTokenAsync(userId);

        var verifyResponse = await client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(challengeToken, ComputeTotp(secret)) { BindingVerifier = BindingVerifier });
        verifyResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var verifyCookie = BootstrapCookie(verifyResponse);
        verifyCookie.Should().NotBeNull("the route must hand back the scoped rotation token");

        var claims = DecodeJwtClaims(CookieValue(verifyCookie!));
        claims[AuthenticationConstants.TokenTypeClaim].Should().Be(
            AuthenticationConstants.BootstrapPasswordChangeTokenType,
            "the cookie must carry a genuine rotation token, not a session or an access token");
        claims["sub"].Should().Be(userId.ToString(), "the token must be bound to the verifying user");

        var passwordOnly = await factory.CreateClient().PostAsJsonAsync(
            "/api/auth/login", new LoginRequest(await UserNameOfAsync(userId), TestPassword) { BindingVerifier = BindingVerifier });
        passwordOnly.EnsureSuccessStatusCode();
        BootstrapCookie(passwordOnly).Should().BeNull(
            "the password alone must not open the rotation on an account with a second factor; the factor comes first");

        var noFactorUserId = await ArrangeUserOwingARotationAsync();
        var loginResponse = await factory.CreateClient().PostAsJsonAsync(
            "/api/auth/login", new LoginRequest(await UserNameOfAsync(noFactorUserId), TestPassword));
        loginResponse.EnsureSuccessStatusCode();

        var loginCookie = BootstrapCookie(loginResponse);
        loginCookie.Should().NotBeNull();
        CookieAttributes(verifyCookie!).Should().Equal(CookieAttributes(loginCookie!),
            "the two routes that can end a login must scope the rotation cookie identically");
    }

    [Fact]
    public async Task Verify_for_a_user_who_owes_nothing_still_issues_a_session()
    {
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"2fa-no-rotation-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId, TestPassword);
        TestAuthHandler.UserId = userId;

        var secret = await ArrangeConfirmedTotpAsync();
        var challengeToken = await MintChallengeTokenAsync(userId);

        var response = await client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(challengeToken, ComputeTotp(secret)) { BindingVerifier = BindingVerifier });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<LoginClientResponse>();

        payload!.RequiresPasswordChange.Should().BeFalse();
        payload.User.Should().NotBeNull();
        SetCookies(response).Should().Contain(
            cookie => cookie.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
            "a user who owes no rotation must still be signed in by a correct second factor");
    }

    private async Task<Guid> ArrangeUserOwingARotationAsync()
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var passwordHasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher>();

        var userId = Guid.NewGuid();
        var userName = $"2fa-rotation-{Guid.NewGuid():N}";
        dbContext.Users.Add(new User(userId, userName, userName, $"{userName}@example.com", UserStatus.Active, false));
        dbContext.UserRoles.Add(new UserRole(userId, SeedIds.HouseholdMemberRoleId, clock.UtcNow));
        dbContext.LocalCredentials.Add(new LocalCredential(
            userId,
            passwordHasher.HashPassword(TestPassword),
            isBootstrapCredential: false,
            mustChangePassword: true,
            clock.UtcNow,
            null));
        await dbContext.SaveChangesAsync();

        TestAuthHandler.UserId = userId;
        return userId;
    }

    private async Task<string> ArrangeConfirmedTotpAsync()
    {
        var stepUpToken = await client.MintStepUpTokenWithPasswordAsync("add_factor", TestPassword);

        var enrollResponse = await client.PostAsJsonAsync("/api/users/me/2fa/enroll", new { stepUpToken });
        enrollResponse.EnsureSuccessStatusCode();
        var enrollment = await enrollResponse.Content.ReadFromJsonAsync<TotpEnrollClientResponse>();

        var confirmResponse = await client.PostAsJsonAsync(
            "/api/users/me/2fa/verify-enrollment",
            new TotpVerifyEnrollmentRequest(ComputeTotp(enrollment!.Secret)) { StepUpToken = stepUpToken });
        confirmResponse.EnsureSuccessStatusCode();

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await dbContext.UserTotpEnrollments.SingleAsync(e => e.UserId == TestAuthHandler.UserId);
        row.RecordUsedStep(1L, DateTimeOffset.UtcNow.AddYears(-1));
        await dbContext.SaveChangesAsync();

        return enrollment.Secret;
    }

    private async Task<string> MintChallengeTokenAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var totpService = scope.ServiceProvider.GetRequiredService<ITotpService>();
        return await totpService.CreateChallengeAsync(
            userId, "password", ChallengeBinding.Compute(BindingVerifier));
    }

    private async Task<string> UserNameOfAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await dbContext.Users.Where(u => u.Id == userId).Select(u => u.UserName).SingleAsync();
    }

    private static IReadOnlyList<string> SetCookies(HttpResponseMessage response)
        => response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];

    private static string? BootstrapCookie(HttpResponseMessage response)
        => SetCookies(response).SingleOrDefault(c => c.StartsWith("reeve_bootstrap=", StringComparison.Ordinal));

    private static string CookieValue(string setCookie)
        => setCookie.Split(';')[0].Split('=', 2)[1];

    private static IReadOnlyList<string> CookieAttributes(string setCookie)
        => setCookie.Split(';')
            .Skip(1)
            .Select(part => part.Trim())
            .Where(part => !part.StartsWith("expires=", StringComparison.OrdinalIgnoreCase))
            .ToArray();

    private static IReadOnlyDictionary<string, string> DecodeJwtClaims(string jwt)
    {
        var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        var padded = payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=');
        using var document = JsonDocument.Parse(Convert.FromBase64String(padded));
        return document.RootElement.EnumerateObject()
            .ToDictionary(property => property.Name.Split('/')[^1], property => property.Value.ToString());
    }

    private string ComputeTotp(string base32Secret)
        => new Totp(Base32Encoding.ToBytes(base32Secret), step: 30, OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);
}
