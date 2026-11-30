using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PasswordPolicyTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public PasswordPolicyTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        factory.Clock.Reset();
    }


    [Theory]
    [InlineData("a")]
    [InlineData("123")]
    [InlineData("password")]
    [InlineData("12345678")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task AdminCreateUser_WeakPassword_Returns400(string weakPassword)
    {
        var adminId = await factory.CreateUserAsync("password-admin-create", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PostAsJsonAsync("/api/admin/users", new CreateAdminUserRequest(
            UserName: $"password-weak-{Guid.NewGuid():N}",
            DisplayName: "Weak Password User",
            Email: null,
            Status: "Active",
            Password: weakPassword,
            RoleIds: null));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: $"password '{weakPassword}' should be rejected by the policy");
    }

    [Fact]
    public async Task AdminCreateUser_WeakPassword_DoesNotPersistUser()
    {
        var adminId = await factory.CreateUserAsync("password-admin-persist", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var userName = $"password-shouldnot-exist-{Guid.NewGuid():N}";
        var createResponse = await client.PostAsJsonAsync("/api/admin/users", new CreateAdminUserRequest(
            UserName: userName,
            DisplayName: "Should Not Exist",
            Email: null,
            Status: "Active",
            Password: "a",
            RoleIds: null));

        createResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var usersResponse = await client.GetAsync("/api/admin/users");
        usersResponse.EnsureSuccessStatusCode();
        var users = await usersResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<AdminUserResponse>>();
        users.Should().NotContain(u => u.UserName == userName, "the user must not have been persisted");
    }

    [Fact]
    public async Task AdminCreateUser_StrongPassword_Succeeds()
    {
        var adminId = await factory.CreateUserAsync("password-admin-strong", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PostAsJsonAsync("/api/admin/users", new CreateAdminUserRequest(
            UserName: $"password-strong-{Guid.NewGuid():N}",
            DisplayName: "Strong Password User",
            Email: null,
            Status: "Active",
            Password: "Str0ng!Pass",
            RoleIds: null));

        response.StatusCode.Should().Be(HttpStatusCode.OK, "a strong password must be accepted");
    }


    [Theory]
    [InlineData("a")]
    [InlineData("123")]
    [InlineData("alllower")]
    public async Task AdminResetPassword_WeakPassword_Returns400(string weakPassword)
    {
        var adminId = await factory.CreateUserAsync("password-admin-reset", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var memberId = await factory.CreateUserAsync("password-target-reset", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = adminId;

        var response = await client.PutAsJsonAsync($"/api/admin/users/{memberId}", new UpdateAdminUserRequest(
            DisplayName: "Target Reset User",
            Email: null,
            Status: "Active",
            Password: weakPassword));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: $"weak password '{weakPassword}' must be rejected even on admin reset");
    }

    [Fact]
    public async Task AdminResetPassword_StrongPassword_Succeeds()
    {
        var adminId = await factory.CreateUserAsync("password-admin-resetok", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var memberId = await factory.CreateUserAsync("password-target-resetok", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = adminId;

        var response = await client.PutAsJsonAsync($"/api/admin/users/{memberId}", new UpdateAdminUserRequest(
            DisplayName: "Target Reset User",
            Email: null,
            Status: "Active",
            Password: "N3wStr0ng!Pass"));

        response.StatusCode.Should().Be(HttpStatusCode.OK, "a strong password must be accepted on reset");
    }


    [Fact]
    public async Task SelfServiceChange_WrongCurrentPassword_Returns401()
    {
        const string originalPassword = "Orig1nal!Pass";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"password-wrongpw-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId, originalPassword);
        TestAuthHandler.UserId = userId;

        var response = await client.PostAsJsonAsync("/api/users/me/password", new ChangePasswordRequest(
            CurrentPassword: "wrong-password-entirely",
            NewPassword: "N3wStr0ng!Pass",
            ConfirmNewPassword: "N3wStr0ng!Pass"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "the wrong current password must be rejected");
    }


    [Theory]
    [InlineData("a")]
    [InlineData("short")]
    [InlineData("alllowercase")]
    [InlineData("12345678")]
    public async Task SelfServiceChange_WeakNewPassword_Returns400(string weakNewPassword)
    {
        const string originalPassword = "Orig1nal!Pass";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"password-weaknew-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId, originalPassword);
        TestAuthHandler.UserId = userId;

        var response = await client.PostAsJsonAsync("/api/users/me/password", new ChangePasswordRequest(
            CurrentPassword: originalPassword,
            NewPassword: weakNewPassword,
            ConfirmNewPassword: weakNewPassword));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: $"weak new password '{weakNewPassword}' must be rejected by the policy");
    }


    [Fact]
    public async Task SelfServiceChange_MismatchedConfirmation_Returns400()
    {
        const string originalPassword = "Orig1nal!Pass";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"password-mismatch-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId, originalPassword);
        TestAuthHandler.UserId = userId;

        var response = await client.PostAsJsonAsync("/api/users/me/password", new ChangePasswordRequest(
            CurrentPassword: originalPassword,
            NewPassword: "N3wStr0ng!Pass",
            ConfirmNewPassword: "DifferentStr0ng!Pass"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "mismatched confirmation must be rejected before reaching the service layer");
    }


    [Fact]
    public async Task SelfServiceChange_ValidChange_Succeeds_AndNewPasswordWorks()
    {
        const string originalPassword = "Orig1nal!Pass";
        const string newPassword = "N3wStr0ng!Passw0rd";
        var userName = $"password-validchange-{Guid.NewGuid():N}";

        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            userName, SeedIds.HouseholdMemberRoleId, originalPassword);
        TestAuthHandler.UserId = userId;

        var changeResponse = await client.PostAsJsonAsync("/api/users/me/password", new ChangePasswordRequest(
            CurrentPassword: originalPassword,
            NewPassword: newPassword,
            ConfirmNewPassword: newPassword));

        changeResponse.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "a valid password change should return 204 No Content");

        var loginWithNewPw = await client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(userName, newPassword));
        loginWithNewPw.StatusCode.Should().Be(HttpStatusCode.OK,
            "authentication with the new password must succeed");

        var loginWithOldPw = await client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(userName, originalPassword));
        loginWithOldPw.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "authentication with the old password must be rejected after the change");
    }


    [Fact]
    public async Task SelfServiceChange_ViaBearerPat_IsForbidden_AndPasswordUnchanged()
    {
        const string originalPassword = "Orig1nal!Pass";
        const string attemptedNewPassword = "N3wStr0ng!Passw0rd";
        var userName = $"password-patpw-{Guid.NewGuid():N}";

        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            userName, SeedIds.HouseholdMemberRoleId, originalPassword);

        TestAuthHandler.UserId = userId;
        var createTokenResponse = await client.PostAsJsonAsync(
            "/api/users/me/tokens", new CreatePersonalAccessTokenRequest("pw-change-attempt", null));
        createTokenResponse.StatusCode.Should().Be(HttpStatusCode.Created,
            "minting a PAT via the cookie session must succeed (precondition)");
        var issued = await createTokenResponse.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        var rawToken = issued!.Token;

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var changeResponse = await patClient.PostAsJsonAsync("/api/users/me/password", new ChangePasswordRequest(
            CurrentPassword: originalPassword,
            NewPassword: attemptedNewPassword,
            ConfirmNewPassword: attemptedNewPassword));

        changeResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a Bearer PAT must not be able to change the account password — interactive auth required");

        var loginWithOriginal = await client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(userName, originalPassword));
        loginWithOriginal.StatusCode.Should().Be(HttpStatusCode.OK,
            "the original password must still work — the PAT-driven change must have been rejected");

        var loginWithAttempted = await client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(userName, attemptedNewPassword));
        loginWithAttempted.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "the attempted new password must NOT have been set, since the PAT-driven change was rejected");
    }
}
