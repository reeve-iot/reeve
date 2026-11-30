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

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class AdminCredentialAdminTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient adminClient;
    private const string TargetUserPassword = "CredAdminTest!99";

    public AdminCredentialAdminTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        adminClient = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    private async Task<Guid> ArrangeAdminUserAsync()
    {
        var adminId = await factory.CreateUserAsync($"admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminId;
        return adminId;
    }

    private async Task<Guid> ArrangeTargetUserAsync()
    {
        return await factory.CreateUserAsync($"target-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
    }

    private async Task<(Guid userId, List<Guid> tokenIds)> ArrangeTargetUserWithPatsAsync(int count)
    {
        var userId = await ArrangeTargetUserAsync();
        var targetClient = factory.CreateClient();
        TestAuthHandler.UserId = userId;

        var tokenIds = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var resp = await targetClient.PostAsJsonAsync(
                "/api/users/me/tokens",
                new CreatePersonalAccessTokenRequest($"revoke-all-test-{i}", null));
            resp.StatusCode.Should().Be(HttpStatusCode.Created);
            var r = await resp.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();
            tokenIds.Add(r!.Id);
        }

        return (userId, tokenIds);
    }

    private async Task<(Guid userId, string secret)> ArrangeUserWithTotpAsync()
    {
        var userName = $"totp-target-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(userName, SeedIds.HouseholdMemberRoleId, TargetUserPassword);
        TestAuthHandler.UserId = userId;
        var targetClient = factory.CreateClient();

        var stepUpToken = await targetClient.MintStepUpTokenWithPasswordAsync("add_factor", TargetUserPassword);

        var enrollResp = await targetClient.PostAsJsonAsync("/api/users/me/2fa/enroll", new { stepUpToken });
        enrollResp.EnsureSuccessStatusCode();
        var payload = await enrollResp.Content.ReadFromJsonAsync<TotpEnrollClientResponse>();
        var secretBytes = Base32Encoding.ToBytes(payload!.Secret);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);
        var verifyResp = await targetClient.PostAsJsonAsync(
            "/api/users/me/2fa/verify-enrollment",
            new TotpVerifyEnrollmentRequest(code) { StepUpToken = stepUpToken });
        verifyResp.EnsureSuccessStatusCode();

        return (userId, payload.Secret);
    }

    private async Task<bool> TotpEnrollmentExistsAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.UserTotpEnrollments.AnyAsync(e => e.UserId == userId);
    }

    [Fact]
    public async Task RevokeAll_revokes_all_active_pats_and_returns_count()
    {
        var (targetUserId, tokenIds) = await ArrangeTargetUserWithPatsAsync(3);
        await ArrangeAdminUserAsync();

        var resp = await adminClient.PostAsync($"/api/admin/users/{targetUserId}/tokens/revoke-all", null);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<AdminRevokeAllTokensResponse>();
        body!.RevokedCount.Should().Be(3);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var revokedCount = await db.PersonalAccessTokens
            .CountAsync(t => t.UserId == targetUserId && t.RevokedAtUtc != null);
        revokedCount.Should().Be(3, "all tokens must be revoked");
    }

    [Fact]
    public async Task RevokeAll_emits_audit_admin_revoked_all()
    {
        var (targetUserId, _) = await ArrangeTargetUserWithPatsAsync(2);
        var adminId = await ArrangeAdminUserAsync();

        await adminClient.PostAsync($"/api/admin/users/{targetUserId}/tokens/revoke-all", null);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entry = await db.AuditEntries
            .AsNoTracking()
            .SingleOrDefaultAsync(e => e.EventType == "auth.pat.admin-revoked-all" && e.UserId == adminId);

        entry.Should().NotBeNull("audit entry auth.pat.admin-revoked-all must be emitted");
        entry!.MetadataJson.Should().NotBeNull();
        using var doc = JsonDocument.Parse(entry.MetadataJson!);
        doc.RootElement.GetProperty("targetUserId").GetString().Should().Be(targetUserId.ToString());
        doc.RootElement.GetProperty("revokedCount").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task RevokeAll_non_admin_returns_403()
    {
        var (targetUserId, _) = await ArrangeTargetUserWithPatsAsync(1);
        var nonAdminId = await factory.CreateUserAsync($"nonadmin-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = nonAdminId;

        var resp = await adminClient.PostAsync($"/api/admin/users/{targetUserId}/tokens/revoke-all", null);

        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RevokeAll_unknown_user_returns_404()
    {
        await ArrangeAdminUserAsync();

        var resp = await adminClient.PostAsync($"/api/admin/users/{Guid.NewGuid()}/tokens/revoke-all", null);

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RevokeAll_bearer_pat_caller_returns_403_session_cookie_only_guard()
    {
        var (targetUserId, _) = await ArrangeTargetUserWithPatsAsync(1);
        TestAuthHandler.UserId = targetUserId;
        var patClient = factory.CreateClient();
        var createResp = await patClient.PostAsJsonAsync("/api/users/me/tokens", new CreatePersonalAccessTokenRequest("guard-test", null));
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var issueResult = await createResp.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();

        var bearerClient = factory.CreateClient();
        bearerClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {issueResult!.Token}");

        var resp = await bearerClient.PostAsync($"/api/admin/users/{targetUserId}/tokens/revoke-all", null);

        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RevokeAll_idempotent_when_user_has_no_active_tokens()
    {
        var (targetUserId, tokenIds) = await ArrangeTargetUserWithPatsAsync(1);
        await ArrangeAdminUserAsync();
        await adminClient.PostAsync($"/api/admin/users/{targetUserId}/tokens/revoke-all", null);

        var resp = await adminClient.PostAsync($"/api/admin/users/{targetUserId}/tokens/revoke-all", null);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<AdminRevokeAllTokensResponse>();
        body!.RevokedCount.Should().Be(0);
    }

    [Fact]
    public async Task ClearTotp_removes_enrollment_and_returns_204()
    {
        var (targetUserId, _) = await ArrangeUserWithTotpAsync();
        (await TotpEnrollmentExistsAsync(targetUserId)).Should().BeTrue("precondition");

        await ArrangeAdminUserAsync();

        var resp = await adminClient.PostAsync($"/api/admin/users/{targetUserId}/totp/clear", null);

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await TotpEnrollmentExistsAsync(targetUserId)).Should().BeFalse("enrollment must be removed");
    }

    [Fact]
    public async Task ClearTotp_emits_audit_totp_admin_cleared()
    {
        var (targetUserId, _) = await ArrangeUserWithTotpAsync();
        var adminId = await ArrangeAdminUserAsync();

        await adminClient.PostAsync($"/api/admin/users/{targetUserId}/totp/clear", null);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entry = await db.AuditEntries
            .AsNoTracking()
            .SingleOrDefaultAsync(e => e.EventType == "auth.totp.admin-cleared" && e.UserId == adminId);

        entry.Should().NotBeNull("audit entry auth.totp.admin-cleared must be emitted");
        entry!.MetadataJson.Should().NotBeNull();
        using var doc = JsonDocument.Parse(entry.MetadataJson!);
        doc.RootElement.GetProperty("targetUserId").GetString().Should().Be(targetUserId.ToString());
        doc.RootElement.GetProperty("hadEnrollment").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("wasConfirmed").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task ClearTotp_non_admin_returns_403()
    {
        var (targetUserId, _) = await ArrangeUserWithTotpAsync();
        var nonAdminId = await factory.CreateUserAsync($"nonadmin2-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = nonAdminId;

        var resp = await adminClient.PostAsync($"/api/admin/users/{targetUserId}/totp/clear", null);

        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ClearTotp_unknown_user_returns_404()
    {
        await ArrangeAdminUserAsync();

        var resp = await adminClient.PostAsync($"/api/admin/users/{Guid.NewGuid()}/totp/clear", null);

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ClearTotp_idempotent_when_no_enrollment()
    {
        var targetUserId = await ArrangeTargetUserAsync();
        await ArrangeAdminUserAsync();

        var resp = await adminClient.PostAsync($"/api/admin/users/{targetUserId}/totp/clear", null);

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent, "must succeed even when no enrollment exists");
    }

    [Fact]
    public async Task ClearTotp_after_clear_user_login_requires_no_2fa_challenge()
    {
        var (targetUserId, _) = await ArrangeUserWithTotpAsync();
        await ArrangeAdminUserAsync();
        await adminClient.PostAsync($"/api/admin/users/{targetUserId}/totp/clear", null);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var user = await db.Users.SingleAsync(u => u.Id == targetUserId);

        var loginClient = factory.CreateClient();
        var loginResp = await loginClient.PostAsJsonAsync("/api/auth/login", new LoginRequest(user.UserName, TargetUserPassword));
        loginResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await loginResp.Content.ReadFromJsonAsync<LoginClientResponse>();
        payload!.Requires2Fa.Should().BeFalse("TOTP enrollment cleared — no 2FA challenge expected");
    }

    [Fact]
    public async Task Generic_route_totp_method_is_accepted()
    {
        var (targetUserId, _) = await ArrangeUserWithTotpAsync();
        await ArrangeAdminUserAsync();

        var resp = await adminClient.PostAsync($"/api/admin/users/{targetUserId}/credentials/totp/clear", null);

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Generic_route_webauthn_method_returns_204_after_pm_j6()
    {
        var targetUserId = await ArrangeTargetUserAsync();
        await ArrangeAdminUserAsync();

        var resp = await adminClient.PostAsync($"/api/admin/users/{targetUserId}/credentials/webauthn/clear", null);

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "the generic credential clear route returns 204 for the webauthn method");
    }

    [Fact]
    public async Task Generic_route_unknown_method_returns_400_with_helpful_message()
    {
        var targetUserId = await ArrangeTargetUserAsync();
        await ArrangeAdminUserAsync();

        var resp = await adminClient.PostAsync($"/api/admin/users/{targetUserId}/credentials/unknown-method/clear", null);

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await resp.Content.ReadAsStringAsync();
        body.Contains("unknown-method", StringComparison.OrdinalIgnoreCase).Should().BeTrue("the unsupported method name must appear in the error");
    }
}
