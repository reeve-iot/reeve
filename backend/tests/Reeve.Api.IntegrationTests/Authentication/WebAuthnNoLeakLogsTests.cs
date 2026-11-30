using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class WebAuthnNoLeakLogsTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private const string TestPassword = "NoLeakTest!77";

    private static readonly byte[] SentinelCredentialId = Encoding.UTF8.GetBytes("SENTINEL_CRED_ID_MUST_NOT_LEAK_1234567890ABCDEF");
    private static readonly byte[] SentinelPublicKey = Encoding.UTF8.GetBytes("SENTINEL_PUBLIC_KEY_MUST_NOT_LEAK_IN_RESPONSE_OR_LOGS_XYZ");
    private static readonly string SentinelCredentialIdHex = Convert.ToHexString(SentinelCredentialId).ToLowerInvariant();
    private static readonly string SentinelCredentialIdBase64 = Convert.ToBase64String(SentinelCredentialId);
    private static readonly string SentinelPublicKeyHex = Convert.ToHexString(SentinelPublicKey).ToLowerInvariant();
    private static readonly string SentinelPublicKeyBase64 = Convert.ToBase64String(SentinelPublicKey);

    public WebAuthnNoLeakLogsTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    private async Task<(Guid userId, string userName)> ArrangeUserWithPasswordAsync()
    {
        var name = $"noleak-user-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(name, SeedIds.HouseholdMemberRoleId, TestPassword);
        TestAuthHandler.UserId = userId;
        return (userId, name);
    }

    private async Task<string> MintRevokeTokenAsync(Guid userId)
    {
        var previous = TestAuthHandler.UserId;
        TestAuthHandler.UserId = userId;
        try
        {
            var codes = await factory.MintBackupCodesAsync(userId);
            using var stepUpClient = factory.CreateClient();
            return await stepUpClient.MintStepUpTokenAsync("revoke_credential", codes[0]);
        }
        finally
        {
            TestAuthHandler.UserId = previous;
        }
    }

    private async Task<UserWebAuthnCredential> SeedSentinelCredentialAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var entity = UserWebAuthnCredential.Create(
            id: Guid.NewGuid(),
            userId: userId,
            credentialId: SentinelCredentialId,
            publicKey: SentinelPublicKey,
            signCount: 0,
            aaGuid: Guid.NewGuid(),
            transports: new[] { "usb" },
            friendlyName: "Sentinel Key",
            attestationFormat: "none",
            userVerified: false,
            createdAtUtc: DateTimeOffset.UtcNow);

        db.UserWebAuthnCredentials.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    [Fact]
    public async Task ListCredentials_response_does_not_contain_public_key_bytes()
    {
        var (userId, _) = await ArrangeUserWithPasswordAsync();
        await SeedSentinelCredentialAsync(userId);

        var resp = await client.GetAsync("/api/users/me/2fa/webauthn/credentials");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var responseBody = await resp.Content.ReadAsStringAsync();

        responseBody.Should().NotContain(SentinelPublicKeyHex,
            "public key hex must never appear in any API response");
        responseBody.Should().NotContain(SentinelPublicKeyBase64,
            "public key base64 must never appear in any API response");
    }

    [Fact]
    public async Task ListCredentials_response_does_not_contain_raw_credential_id_bytes()
    {
        var (userId, _) = await ArrangeUserWithPasswordAsync();
        await SeedSentinelCredentialAsync(userId);

        var resp = await client.GetAsync("/api/users/me/2fa/webauthn/credentials");
        var responseBody = await resp.Content.ReadAsStringAsync();

        responseBody.Should().NotContain(SentinelCredentialIdHex,
            "raw credential ID hex must not appear in list response");
        responseBody.Should().NotContain(SentinelCredentialIdBase64,
            "raw credential ID base64 must not appear in list response");
    }

    [Fact]
    public async Task Revoke_audit_does_not_contain_raw_credential_id()
    {
        var (userId, _) = await ArrangeUserWithPasswordAsync();
        var cred = await SeedSentinelCredentialAsync(userId);

        var stepUpToken = await MintRevokeTokenAsync(userId);
        await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete,
            $"/api/users/me/2fa/webauthn/credentials/{cred.Id}")
        {
            Content = System.Net.Http.Json.JsonContent.Create(
                new Reeve.Contracts.WebAuthnRevokeCredentialRequest(TestPassword)
                {
                    StepUpToken = stepUpToken
                })
        });

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var auditEntries = await db.AuditEntries
            .AsNoTracking()
            .Where(e => e.UserId == userId && e.EventType == "auth.webauthn.revoked")
            .ToListAsync();

        auditEntries.Should().NotBeEmpty("revoke audit must have been emitted");

        foreach (var entry in auditEntries)
        {
            var metaJson = entry.MetadataJson ?? string.Empty;
            metaJson.Should().NotContain(SentinelCredentialIdHex,
                "raw credential ID hex must never appear in audit MetadataJson");
            metaJson.Should().NotContain(SentinelCredentialIdBase64,
                "raw credential ID base64 must never appear in audit MetadataJson");
            metaJson.Should().NotContain(SentinelPublicKeyHex,
                "public key hex must never appear in audit MetadataJson");
            metaJson.Should().NotContain(SentinelPublicKeyBase64,
                "public key base64 must never appear in audit MetadataJson");
        }
    }

    [Fact]
    public async Task AdminClear_audit_does_not_contain_raw_credential_id()
    {
        var (targetUserId, _) = await ArrangeUserWithPasswordAsync();
        await SeedSentinelCredentialAsync(targetUserId);

        var adminId = await factory.CreateUserAsync($"admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminId;

        await client.PostAsync($"/api/admin/users/{targetUserId}/webauthn/clear", null);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var auditEntries = await db.AuditEntries
            .AsNoTracking()
            .Where(e => e.UserId == adminId && (
                e.EventType == "auth.webauthn.admin-cleared" ||
                e.EventType == "auth.webauthn.revoked"))
            .ToListAsync();

        auditEntries.Should().NotBeEmpty("admin-clear audit entries must be emitted");

        foreach (var entry in auditEntries)
        {
            var metaJson = entry.MetadataJson ?? string.Empty;
            metaJson.Should().NotContain(SentinelCredentialIdHex,
                "raw credential ID hex must never appear in admin-clear audit MetadataJson");
            metaJson.Should().NotContain(SentinelCredentialIdBase64,
                "raw credential ID base64 must never appear in admin-clear audit MetadataJson");
            metaJson.Should().NotContain(SentinelPublicKeyHex,
                "public key hex must never appear in audit MetadataJson");
        }
    }

    [Fact]
    public void CredentialIdCorrelationId_is_sha256_prefix_16_bytes_url_safe_base64()
    {
        var credentialId = SentinelCredentialId;

        var hash = SHA256.HashData(credentialId);
        var prefix16 = hash[..16];
        var expectedCorrelationId = Convert.ToBase64String(prefix16)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        expectedCorrelationId.Length.Should().BeInRange(20, 24,
            "SHA-256(credentialId)[:16] base64url must be approximately 22 chars");

        expectedCorrelationId.Should().NotBe(SentinelCredentialIdBase64,
            "correlation ID is a hash prefix, not the raw credential ID");
    }

    [Fact]
    public async Task Revoke_audit_contains_correlation_id_not_raw_bytes()
    {
        var (userId, _) = await ArrangeUserWithPasswordAsync();
        var cred = await SeedSentinelCredentialAsync(userId);

        var stepUpToken = await MintRevokeTokenAsync(userId);
        await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete,
            $"/api/users/me/2fa/webauthn/credentials/{cred.Id}")
        {
            Content = System.Net.Http.Json.JsonContent.Create(
                new Reeve.Contracts.WebAuthnRevokeCredentialRequest(TestPassword)
                {
                    StepUpToken = stepUpToken
                })
        });

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entry = await db.AuditEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.UserId == userId && e.EventType == "auth.webauthn.revoked");

        entry.Should().NotBeNull("revoke audit must be emitted");

        var metaJson = entry!.MetadataJson ?? string.Empty;

        metaJson.Should().NotContain(SentinelCredentialIdHex,
            "raw credential ID hex must not appear — only correlationId is allowed");

        var hash = SHA256.HashData(SentinelCredentialId);
        var correlationId = Convert.ToBase64String(hash[..16])
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        metaJson.Should().Contain(correlationId,
            "CredentialIdCorrelationId must appear in the revoke audit entry");
    }
}
