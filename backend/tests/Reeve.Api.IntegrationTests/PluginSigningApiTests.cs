using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSec.Cryptography;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginSigningApiTests : IDisposable
{
    private static readonly SignatureAlgorithm Ed25519 = SignatureAlgorithm.Ed25519;

    private static readonly byte[] TestKeySeed = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    private const string FixtureDllAssetName = "HelloWorldPlugin.dll";

    private readonly string fixturePluginTypeId = $"signing-hello-world-{Guid.NewGuid():N}";

    private readonly Key testPrivateKey;
    private readonly string testPublicKeyBase64;

    public PluginSigningApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();

        testPrivateKey = Key.Import(Ed25519, TestKeySeed, KeyBlobFormat.RawPrivateKey, new KeyCreationParameters
        {
            ExportPolicy = KeyExportPolicies.AllowPlaintextExport,
        });
        testPublicKeyBase64 = Convert.ToBase64String(testPrivateKey.PublicKey.Export(KeyBlobFormat.RawPublicKey));
    }

    public void Dispose()
    {
        testPrivateKey.Dispose();
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
        factory.GitHubHttpResponder = null;
    }

    private async Task<Guid> SeedAdministratorAsync(string userName = "signing-test-admin")
    {
        var adminId = await factory.CreateUserAsync(userName, SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminId;
        return adminId;
    }

    private string SignDll(byte[] dllBytes)
    {
        var hashBytes = SHA256.HashData(dllBytes);
        var hexHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
        var payload = Encoding.UTF8.GetBytes(hexHash);
        var sig = Ed25519.Sign(testPrivateKey, payload);
        return Convert.ToBase64String(sig);
    }

    private async Task<(Guid RepoId, string Version, byte[] DllBytes, string ActualSha256)>
        SeedSignedRepoAsync(bool includeSignatureInManifest = true, bool useWrongPublicKey = false)
    {
        var dllPath = Path.Combine(AppContext.BaseDirectory, "Resources", "PluginRepository", FixtureDllAssetName);
        if (!File.Exists(dllPath))
            throw new FileNotFoundException($"Test fixture DLL not found at {dllPath}.");

        var dllBytes = await File.ReadAllBytesAsync(dllPath);
        var actualSha = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();
        var signature = includeSignatureInManifest ? SignDll(dllBytes) : null;

        string storedPublicKey;
        if (useWrongPublicKey)
        {
            using var wrongKey = Key.Create(Ed25519, new KeyCreationParameters
            {
                ExportPolicy = KeyExportPolicies.AllowPlaintextExport,
            });
            storedPublicKey = Convert.ToBase64String(wrongKey.PublicKey.Export(KeyBlobFormat.RawPublicKey));
        }
        else
        {
            storedPublicKey = testPublicKeyBase64;
        }

        var repoId = Guid.NewGuid();
        const string version = "1.0.0";

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();

        var repo = new PluginRepository(
            repoId, "test-org/signed-plugin", "Test Signed Repo", null, true,
            PluginRepositoryProvider.GitHub, TestAuthHandler.UserId, clock.UtcNow);
        repo.SetSigningKey(storedPublicKey, "test-signer");
        db.PluginRepositories.Add(repo);

        var manifest = CreateManifest(actualSha, signature, includeSignatureInManifest ? "test-signer" : null);
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(),
            repoId,
            version,
            clock.UtcNow,
            manifest,
            $"https://github.com/test-org/signed-plugin/releases/download/v{version}/{FixtureDllAssetName}",
            actualSha,
            isYanked: false,
            clock.UtcNow));

        await db.SaveChangesAsync();
        return (repoId, version, dllBytes, actualSha);
    }

    private void ConfigureGitHubResponder(byte[] dllBytes)
    {
        factory.GitHubHttpResponder = (request, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(dllBytes),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            response.Content.Headers.ContentLength = dllBytes.LongLength;
            return Task.FromResult(response);
        };
    }

    private string CreateManifest(string sha256, string? signature, string? signedBy) =>
        JsonSerializer.Serialize(new
        {
            pluginTypeId = fixturePluginTypeId,
            version = "1.0.0",
            displayName = "Hello World Plugin",
            dllAssetName = FixtureDllAssetName,
            sha256,
            signature,
            signedBy,
            declared = HelloWorldManifest.Section(),
        });

    [Fact]
    public async Task test_install_with_valid_signature_persists_status_verified()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes, _) = await SeedSignedRepoAsync(includeSignatureInManifest: true);
        ConfigureGitHubResponder(dllBytes);

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Signed Plugin", IsEnabled: false));

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            because: "a validly-signed plugin must install when RequireSignature is false (default)");

        var result = await response.Content.ReadFromJsonAsync<InstallPluginFromRepositoryResponse>();
        result.Should().NotBeNull();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installation = await db.PluginInstallations.FirstOrDefaultAsync(i => i.PluginTypeId == fixturePluginTypeId);
        installation.Should().NotBeNull(
            because: "install writes the durable record, not an instance — the operator adds instances afterwards");
        installation!.SignatureStatus.Should().Be(SignatureStatus.Verified,
            because: "a valid signature must result in Verified status");
        installation.VerifyingPublicKeyEd25519.Should().Be(testPublicKeyBase64,
            because: "the verifying public key must be stored for the trust badge");
    }

    [Fact]
    public async Task test_install_with_unsigned_allowed_when_require_signature_false()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes, _) = await SeedSignedRepoAsync(includeSignatureInManifest: false);
        ConfigureGitHubResponder(dllBytes);

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Unsigned Plugin", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            because: "unsigned plugins must be allowed when RequireSignature is false (default)");

        var result = await response.Content.ReadFromJsonAsync<InstallPluginFromRepositoryResponse>();
        result.Should().NotBeNull();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installation = await db.PluginInstallations.FirstOrDefaultAsync(i => i.PluginTypeId == fixturePluginTypeId);
        installation.Should().NotBeNull(
            because: "install writes the durable record, not an instance — the operator adds instances afterwards");
        installation!.SignatureStatus.Should().Be(SignatureStatus.Unsigned,
            because: "an unsigned plugin must have Unsigned status persisted");
        installation.VerifyingPublicKeyEd25519.Should().BeNull(
            because: "the verifying key must only be set when Verified");
    }

    [Fact]
    public async Task test_install_with_unsigned_blocked_when_require_signature_true()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes, _) = await SeedSignedRepoAsync(includeSignatureInManifest: false);
        ConfigureGitHubResponder(dllBytes);

        await using var strictFactory = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Plugins:RequireSignature", "true"));
        using var strictClient = strictFactory.CreateClient();

        var response = await strictClient.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Unsigned Plugin", IsEnabled: false));

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity,
            because: "unsigned plugin must be refused (HTTP 422) when RequireSignature is true");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("signature_required",
            because: "error reason must be 'signature_required'");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instances = await db.PluginInstances
            .Where(p => p.PluginTypeId == fixturePluginTypeId)
            .ToListAsync();
        instances.Should().BeEmpty(because: "no PluginInstance row must be created when install is refused");
        (await db.PluginInstallations.AnyAsync(i => i.PluginTypeId == fixturePluginTypeId))
            .Should().BeFalse(because: "a refused install leaves no durable installation record either");
    }

    [Fact]
    public async Task test_install_with_tampered_dll_blocked_when_require_signature_true()
    {
        await SeedAdministratorAsync();

        var (repoId, version, dllBytes, _) = await SeedSignedRepoAsync(includeSignatureInManifest: true);

        var tamperedBytes = new byte[dllBytes.Length + 4];
        Array.Copy(dllBytes, tamperedBytes, dllBytes.Length);
        tamperedBytes[dllBytes.Length] = 0xDE;
        tamperedBytes[dllBytes.Length + 1] = 0xAD;
        tamperedBytes[dllBytes.Length + 2] = 0xBE;
        tamperedBytes[dllBytes.Length + 3] = 0xEF;

        var tamperedSha = Convert.ToHexString(SHA256.HashData(tamperedBytes)).ToLowerInvariant();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
            var release = await db.PluginRepositoryReleases
                .FirstOrDefaultAsync(r => r.RepositoryId == repoId && r.Version == version);
            release.Should().NotBeNull();

            var originalManifest = JsonSerializer.Deserialize<JsonElement>(release!.ManifestJson);
            var originalSignature = originalManifest.GetProperty("signature").GetString();
            var updatedManifest = CreateManifest(tamperedSha, originalSignature, "test-signer");
            release.Update(updatedManifest, release.AssetDownloadUrl, tamperedSha, clock.UtcNow, false);
            await db.SaveChangesAsync();
        }

        ConfigureGitHubResponder(tamperedBytes);

        await using var strictFactory = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Plugins:RequireSignature", "true"));
        using var strictClient = strictFactory.CreateClient();

        var response = await strictClient.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Tampered Plugin", IsEnabled: false));

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity,
            because: "a tampered DLL must be refused when RequireSignature is true");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("signature_required",
            because: "error reason must be 'signature_required' when verification fails");
    }

    [Fact]
    public async Task test_audit_entries_emitted_for_valid_signature()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes, _) = await SeedSignedRepoAsync(includeSignatureInManifest: true);
        ConfigureGitHubResponder(dllBytes);

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Signed Plugin Audit", IsEnabled: false));

        response.StatusCode.Should().Be(HttpStatusCode.Created);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var sigAudit = await db.AuditEntries
            .Where(a => a.EventType == "plugin.signature.verified")
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync();

        sigAudit.Should().NotBeNull(because: "plugin.signature.verified audit must be emitted on verified install");
    }

    [Fact]
    public async Task test_audit_entries_emitted_for_unsigned_plugin()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes, _) = await SeedSignedRepoAsync(includeSignatureInManifest: false);
        ConfigureGitHubResponder(dllBytes);

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Unsigned Plugin Audit", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));

        response.StatusCode.Should().Be(HttpStatusCode.Created);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var sigAudit = await db.AuditEntries
            .Where(a => a.EventType == "plugin.signature.unsigned")
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync();

        sigAudit.Should().NotBeNull(because: "plugin.signature.unsigned audit must be emitted on unsigned install");
    }

    [Fact]
    public async Task test_install_with_valid_signature_sets_signing_key_endpoint_first()
    {
        await SeedAdministratorAsync();

        var repoId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
            db.PluginRepositories.Add(new PluginRepository(
                repoId, "test-org/no-key-repo", "No Key Repo", null, true,
                PluginRepositoryProvider.GitHub, TestAuthHandler.UserId, clock.UtcNow));
            await db.SaveChangesAsync();
        }

        var setKeyResponse = await client.PutAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/signing-key",
            new SetPluginRepositorySigningKeyRequest(testPublicKeyBase64, "test-signer"));
        setKeyResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "setting a valid Ed25519 public key must succeed");

        var repoDto = await setKeyResponse.Content.ReadFromJsonAsync<PluginRepositoryDto>();
        repoDto.Should().NotBeNull();
        repoDto!.PublicKeyEd25519.Should().Be(testPublicKeyBase64);
        repoDto.SignedByIdentifier.Should().Be("test-signer");
    }

    [Fact]
    public async Task test_set_signing_key_rejects_malformed_public_key()
    {
        await SeedAdministratorAsync();

        var repoId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
            db.PluginRepositories.Add(new PluginRepository(
                repoId, "test-org/bad-key-repo", "Bad Key Repo", null, true,
                PluginRepositoryProvider.GitHub, TestAuthHandler.UserId, clock.UtcNow));
            await db.SaveChangesAsync();
        }

        var shortKey = Convert.ToBase64String(new byte[16]);
        var response = await client.PutAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/signing-key",
            new SetPluginRepositorySigningKeyRequest(shortKey, null));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "a public key shorter than 32 bytes must be rejected");
    }
}
