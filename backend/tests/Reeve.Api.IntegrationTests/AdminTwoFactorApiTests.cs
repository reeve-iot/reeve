using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OtpNet;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class AdminTwoFactorApiTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient adminClient;

    private const string TargetUserPassword = "AdminClearTest!42";

    public AdminTwoFactorApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        adminClient = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    private async Task<Guid> ArrangeAdminUserAsync()
    {
        var adminUserId = await factory.CreateUserAsync($"admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminUserId;
        return adminUserId;
    }

    private async Task<(Guid UserId, string UserName, string Secret)> ArrangeTargetUserWith2FaAsync()
    {
        var userName = $"target-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(userName, SeedIds.HouseholdMemberRoleId, TargetUserPassword);

        TestAuthHandler.UserId = userId;
        var targetClient = factory.CreateClient();

        var stepUpToken = await targetClient.MintStepUpTokenWithPasswordAsync("add_factor", TargetUserPassword);

        var enrollResponse = await targetClient.PostAsJsonAsync("/api/users/me/2fa/enroll", new { stepUpToken });
        enrollResponse.EnsureSuccessStatusCode();
        var enrollPayload = await enrollResponse.Content.ReadFromJsonAsync<TotpEnrollClientResponse>();
        enrollPayload.Should().NotBeNull();

        var secretBytes = Base32Encoding.ToBytes(enrollPayload!.Secret);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);
        var verifyResponse = await targetClient.PostAsJsonAsync(
            "/api/users/me/2fa/verify-enrollment",
            new TotpVerifyEnrollmentRequest(code) { StepUpToken = stepUpToken });
        verifyResponse.EnsureSuccessStatusCode();

        return (userId, userName, enrollPayload.Secret);
    }

    private async Task<bool> EnrollmentExistsAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await dbContext.UserTotpEnrollments.AsNoTracking().AnyAsync(e => e.UserId == userId);
    }

    [Fact]
    public async Task Admin_clears_enrolled_users_2fa_returns_204_and_removes_enrollment()
    {
        var (targetUserId, _, _) = await ArrangeTargetUserWith2FaAsync();
        (await EnrollmentExistsAsync(targetUserId)).Should().BeTrue("precondition: enrollment exists");

        await ArrangeAdminUserAsync();

        var response = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/2fa");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await EnrollmentExistsAsync(targetUserId)).Should().BeFalse("enrollment row must be hard-deleted");
    }

    [Fact]
    public async Task Admin_clear_emits_auth_2fa_admin_cleared_audit_with_admin_actor_and_target_in_body()
    {
        var (targetUserId, _, _) = await ArrangeTargetUserWith2FaAsync();

        var adminUserId = await ArrangeAdminUserAsync();

        var response = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/2fa");
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entry = await dbContext.AuditEntries
            .AsNoTracking()
            .SingleOrDefaultAsync(e => e.EventType == "auth.2fa.admin_cleared" && e.UserId == adminUserId);

        entry.Should().NotBeNull("audit entry must be emitted with the admin as ActorUserId");
        entry!.MetadataJson.Should().NotBeNull("audit metadata must be populated");

        using var doc = JsonDocument.Parse(entry.MetadataJson!);
        doc.RootElement.GetProperty("targetUserId").GetString().Should().Be(targetUserId.ToString());
        doc.RootElement.GetProperty("hadEnrollment").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("wasConfirmed").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Admin_clear_audit_metadata_does_not_contain_secret_or_backup_codes()
    {
        var (targetUserId, _, secret) = await ArrangeTargetUserWith2FaAsync();

        var adminUserId = await ArrangeAdminUserAsync();
        var response = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/2fa");
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entry = await dbContext.AuditEntries
            .AsNoTracking()
            .SingleOrDefaultAsync(e => e.EventType == "auth.2fa.admin_cleared" && e.UserId == adminUserId);

        entry.Should().NotBeNull();
        entry!.MetadataJson.Should().NotContain(secret, "TOTP secret must never appear in audit metadata");
        entry.MetadataJson!.Length.Should().BeLessThan(300);
    }

    [Fact]
    public async Task After_admin_clear_target_user_logs_in_with_password_only_no_2fa_required()
    {
        var (targetUserId, userName, _) = await ArrangeTargetUserWith2FaAsync();

        var preClearClient = factory.CreateClient();
        var preLogin = await preClearClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(userName, TargetUserPassword)
            {
                BindingVerifier = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
                    .Replace('+', '-').Replace('/', '_').TrimEnd('=')
            });
        preLogin.EnsureSuccessStatusCode();
        var prePayload = await preLogin.Content.ReadFromJsonAsync<LoginClientResponse>();
        prePayload!.Requires2Fa.Should().BeTrue("precondition: target user has confirmed 2FA so login is challenged");

        await ArrangeAdminUserAsync();
        var clearResponse = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/2fa");
        clearResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var postClient = factory.CreateClient();
        var postLogin = await postClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(userName, TargetUserPassword));
        postLogin.StatusCode.Should().Be(HttpStatusCode.OK);
        var postPayload = await postLogin.Content.ReadFromJsonAsync<LoginClientResponse>();
        postPayload!.Requires2Fa.Should().BeFalse("admin cleared the enrollment so login must complete without a 2FA challenge");
        postPayload.ChallengeToken.Should().BeNull("no challenge token should be issued when no enrollment exists");
        postPayload.User.Should().NotBeNull("a session must be issued directly on password-only login");
    }

    [Fact]
    public async Task Admin_clear_on_user_with_no_enrollment_returns_204_and_emits_audit_with_hadEnrollment_false()
    {
        var targetUserId = await factory.CreateUserAsync($"plain-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        (await EnrollmentExistsAsync(targetUserId)).Should().BeFalse("precondition: no enrollment");

        var adminUserId = await ArrangeAdminUserAsync();

        var response = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/2fa");
        response.StatusCode.Should().Be(HttpStatusCode.NoContent, "operation is idempotent on known users");

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entry = await dbContext.AuditEntries
            .AsNoTracking()
            .SingleOrDefaultAsync(e => e.EventType == "auth.2fa.admin_cleared" && e.UserId == adminUserId);
        entry.Should().NotBeNull();
        using var doc = JsonDocument.Parse(entry!.MetadataJson!);
        doc.RootElement.GetProperty("hadEnrollment").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Admin_clear_unknown_user_returns_404()
    {
        await ArrangeAdminUserAsync();

        var response = await adminClient.DeleteAsync($"/api/admin/users/{Guid.NewGuid()}/2fa");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Non_admin_user_cannot_clear_another_users_2fa()
    {
        var (targetUserId, _, _) = await ArrangeTargetUserWith2FaAsync();

        var nonAdminId = await factory.CreateUserAsync($"nonadmin-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = nonAdminId;

        var response = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/2fa");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await EnrollmentExistsAsync(targetUserId)).Should().BeTrue("non-admin must not be able to remove enrollment");
    }

    [Fact]
    public async Task Bearer_PAT_caller_cannot_use_admin_clear_endpoint()
    {
        var (targetUserId, _, _) = await ArrangeTargetUserWith2FaAsync();

        var adminUserId = await factory.CreateUserAsync($"admin-pat-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminUserId;

        var patIssuingClient = factory.CreateClient();
        var createResp = await patIssuingClient.PostAsJsonAsync(
            "/api/users/me/tokens",
            new CreatePersonalAccessTokenRequest("admin-clear-attempt", null));
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var issued = await createResp.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
        var rawToken = issued!.Token;

        var patClient = factory.CreateClient();
        patClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {rawToken}");

        var response = await patClient.DeleteAsync($"/api/admin/users/{targetUserId}/2fa");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await EnrollmentExistsAsync(targetUserId)).Should().BeTrue("Bearer PAT caller must not be able to clear 2FA");
    }
}
