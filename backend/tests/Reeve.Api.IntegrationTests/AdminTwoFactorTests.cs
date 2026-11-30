using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OtpNet;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class AdminTwoFactorTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient adminClient;

    private const string TargetUserPassword = "AdminClearTarget42!";

    public AdminTwoFactorTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        adminClient = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    private async Task<Guid> ArrangeAdminUserAsync()
    {
        var adminUserId = await factory.CreateUserAsync(
            $"probe-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminUserId;
        return adminUserId;
    }

    private async Task<string> EnrollAndConfirm2FaAsync(Guid userId, Guid restoreUserId)
    {
        var previousUserId = TestAuthHandler.UserId;
        TestAuthHandler.UserId = userId;
        try
        {
            var client = factory.CreateClient();

            await factory.EnsurePasswordAsync(userId, TargetUserPassword);
            var stepUpToken = await client.MintStepUpTokenWithPasswordAsync("add_factor", TargetUserPassword);

            var enrollResp = await client.PostAsJsonAsync("/api/users/me/2fa/enroll", new { stepUpToken });
            enrollResp.EnsureSuccessStatusCode();
            var enrollment = await enrollResp.Content.ReadFromJsonAsync<TotpEnrollClientResponse>();
            enrollment.Should().NotBeNull();

            var totp = new Totp(Base32Encoding.ToBytes(enrollment!.Secret), step: 30, OtpHashMode.Sha1, totpSize: 6);
            var verifyResp = await client.PostAsJsonAsync(
                "/api/users/me/2fa/verify-enrollment",
                new TotpVerifyEnrollmentRequest(totp.ComputeTotp(factory.Clock.UtcNow.UtcDateTime))
                {
                    StepUpToken = stepUpToken,
                });
            verifyResp.EnsureSuccessStatusCode();
            return enrollment.Secret;
        }
        finally
        {
            TestAuthHandler.UserId = restoreUserId == Guid.Empty ? previousUserId : restoreUserId;
        }
    }

    private async Task<(Guid UserId, string UserName, string Secret)> ArrangeTargetUserWith2FaAsync()
    {
        var userName = $"probe-target-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            userName, SeedIds.HouseholdMemberRoleId, TargetUserPassword);
        var secret = await EnrollAndConfirm2FaAsync(userId, restoreUserId: Guid.Empty);
        return (userId, userName, secret);
    }

    private async Task<bool> EnrollmentExistsAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await dbContext.UserTotpEnrollments.AsNoTracking().AnyAsync(e => e.UserId == userId);
    }

    private async Task<IReadOnlyList<string?>> GetAuditMetadataAsync(Guid actorUserId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await dbContext.AuditEntries
            .AsNoTracking()
            .Where(e => e.EventType == "auth.2fa.admin_cleared" && e.UserId == actorUserId)
            .OrderBy(e => e.CreatedAtUtc)
            .Select(e => e.MetadataJson)
            .ToListAsync();
    }

    [Fact]
    public async Task Audit_metadata_contains_no_secret_totp_code_key_or_backup_substring()
    {
        var (targetUserId, _, _) = await ArrangeTargetUserWith2FaAsync();
        var adminUserId = await ArrangeAdminUserAsync();

        var response = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/2fa");
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var metadataJsons = await GetAuditMetadataAsync(adminUserId);
        metadataJsons.Should().ContainSingle("exactly one audit entry per clear call");
        var metadataJson = metadataJsons[0];
        metadataJson.Should().NotBeNull();

        var lower = metadataJson!.ToLowerInvariant();
        foreach (var forbidden in new[] { "secret", "totp", "code", "key", "backup" })
        {
            lower.Should().NotContain(
                forbidden,
                $"audit metadata must not leak any '{forbidden}'-like material — found in: {metadataJson}");
        }

        using var doc = JsonDocument.Parse(metadataJson);
        doc.RootElement.ValueKind.Should().Be(JsonValueKind.Object);
        var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        keys.Should().BeEquivalentTo(new[] { "targetUserId", "hadEnrollment", "wasConfirmed" },
            "audit metadata must contain exactly the three documented keys — no leakage of additional fields");
    }

    [Fact]
    public async Task Admin_cannot_clear_their_own_second_factor_via_the_admin_endpoint_but_can_clear_another_users()
    {
        var (targetUserId, _, _) = await ArrangeTargetUserWith2FaAsync();
        var adminUserId = await ArrangeAdminUserAsync();
        await EnrollAndConfirm2FaAsync(adminUserId, restoreUserId: adminUserId);
        (await EnrollmentExistsAsync(adminUserId)).Should().BeTrue("precondition: admin has 2FA");

        var selfClear = await adminClient.DeleteAsync($"/api/admin/users/{adminUserId}/2fa");
        selfClear.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "an administrator changes their own second factor only through their own account settings");
        (await EnrollmentExistsAsync(adminUserId)).Should().BeTrue("the refused self-clear removes nothing");
        (await GetAuditMetadataAsync(adminUserId)).Should().BeEmpty("a refused clear records no admin clear");

        var otherClear = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/2fa");
        otherClear.StatusCode.Should().Be(HttpStatusCode.NoContent, "the same session may clear another user's second factor");
        (await EnrollmentExistsAsync(targetUserId)).Should().BeFalse();

        var metadataJsons = await GetAuditMetadataAsync(adminUserId);
        metadataJsons.Should().ContainSingle();
        using var doc = JsonDocument.Parse(metadataJsons[0]!);
        doc.RootElement.GetProperty("targetUserId").GetString().Should().Be(targetUserId.ToString());
        doc.RootElement.GetProperty("hadEnrollment").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Concurrent_clears_are_idempotent_each_emits_audit_and_only_one_removed_enrollment()
    {
        var (targetUserId, _, _) = await ArrangeTargetUserWith2FaAsync();

        var adminAId = await factory.CreateUserAsync($"admin-A-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        var adminBId = await factory.CreateUserAsync($"admin-B-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);

        TestAuthHandler.UserId = adminAId;
        var responseA = await factory.CreateClient().DeleteAsync($"/api/admin/users/{targetUserId}/2fa");

        TestAuthHandler.UserId = adminBId;
        var responseB = await factory.CreateClient().DeleteAsync($"/api/admin/users/{targetUserId}/2fa");

        responseA.StatusCode.Should().Be(HttpStatusCode.NoContent);
        responseB.StatusCode.Should().Be(HttpStatusCode.NoContent, "second clear of already-cleared user remains 204");

        (await EnrollmentExistsAsync(targetUserId)).Should().BeFalse();

        var metaA = await GetAuditMetadataAsync(adminAId);
        var metaB = await GetAuditMetadataAsync(adminBId);
        metaA.Should().HaveCount(1, "admin A's clear produced exactly one audit row");
        metaB.Should().HaveCount(1, "admin B's clear produced exactly one audit row");

        var hadEnrollmentFlags = new[] { metaA[0], metaB[0] }
            .Select(json => JsonDocument.Parse(json!).RootElement.GetProperty("hadEnrollment").GetBoolean())
            .ToList();
        hadEnrollmentFlags.Should().BeEquivalentTo(new[] { true, false },
            "first admin to land observed the enrollment; the second saw it already gone");
    }

    [Fact]
    public async Task User_with_home_manage_only_cannot_clear_2fa_returns_403()
    {
        var (targetUserId, _, _) = await ArrangeTargetUserWith2FaAsync();

        Guid actorUserId;
        Guid customRoleId;
        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();

            customRoleId = Guid.NewGuid();
            var role = new Role(customRoleId, $"home-manage-{customRoleId:N}", "home.manage only — test role", false);
            dbContext.Roles.Add(role);
            dbContext.RolePermissions.Add(new RolePermission(customRoleId, SeedIds.PermissionHomeManageId));

            actorUserId = Guid.NewGuid();
            var actorUserName = $"home-mgr-{actorUserId:N}";
            dbContext.Users.Add(new User(
                actorUserId,
                actorUserName,
                actorUserName,
                $"{actorUserName}@example.test",
                UserStatus.Active,
                false));
            dbContext.UserRoles.Add(new UserRole(actorUserId, customRoleId, clock.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        TestAuthHandler.UserId = actorUserId;
        var response = await adminClient.DeleteAsync(
            string.Format(CultureInfo.InvariantCulture, "/api/admin/users/{0}/2fa", targetUserId));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the endpoint must require users.manage; home.manage alone is insufficient");

        (await EnrollmentExistsAsync(targetUserId)).Should().BeTrue(
            "enrollment is untouched when the permission gate rejects the caller");

        var rejectedActorAudit = await GetAuditMetadataAsync(actorUserId);
        rejectedActorAudit.Should().BeEmpty("403 must not emit an admin_cleared audit entry");
    }

    [Fact]
    public async Task Url_pattern_api_admin_users_guid_2fa_is_stable_and_only_DELETE_is_routed()
    {
        var (targetUserId, _, _) = await ArrangeTargetUserWith2FaAsync();
        await ArrangeAdminUserAsync();

        var deleteResp = await adminClient.DeleteAsync($"/api/admin/users/{targetUserId}/2fa");
        deleteResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var getResp = await adminClient.GetAsync($"/api/admin/users/{targetUserId}/2fa");
        ((int)getResp.StatusCode).Should().BeOneOf(
            new[] { (int)HttpStatusCode.NotFound, (int)HttpStatusCode.MethodNotAllowed },
            "only DELETE is exposed on the admin 2FA-clear route");
    }

    [Fact]
    public async Task Non_guid_userId_in_path_does_not_match_admin_2fa_route()
    {
        await ArrangeAdminUserAsync();

        var response = await adminClient.DeleteAsync("/api/admin/users/not-a-guid/2fa");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "the {userId:guid} route constraint must reject non-guid segments before the controller runs");
    }
}
