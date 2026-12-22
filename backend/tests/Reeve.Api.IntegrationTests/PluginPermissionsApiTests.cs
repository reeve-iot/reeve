using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginPermissionsApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    private readonly string fixturePluginTypeId = $"permissions-hello-world-{Guid.NewGuid():N}";

    public PluginPermissionsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
        factory.GitHubHttpResponder = null;
        factory.PoolsAcceptEveryBuild = false;
    }

    private async Task SeedAdministratorAsync()
        => TestAuthHandler.UserId = await factory.CreateUserAsync("plugin-perm-admin", SeedIds.AdministratorRoleId);

    private async Task<(Guid RepoId, string Version, byte[] DllBytes)> SeedRepoWithPermissionManifestAsync(
        string[] permissions, string[]? deviceTypes = null, string[]? requiredCodes = null)
    {
        var dllPath = HelloWorldManifest.DllPath;
        var dllBytes = await File.ReadAllBytesAsync(dllPath);
        var sha = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();

        var repoId = Guid.NewGuid();
        const string version = "1.0.0";
        var required = new HashSet<string>(requiredCodes ?? Array.Empty<string>(), StringComparer.Ordinal);
        var hosts = permissions.Contains(PluginPermissions.HttpOutbound) ? new[] { "*" } : Array.Empty<string>();
        var manifest = JsonSerializer.Serialize(new
        {
            pluginTypeId = fixturePluginTypeId,
            version,
            displayName = "Hello World Plugin",
            dllAssetName = HelloWorldManifest.DllAssetName,
            minSdkVersion = DeclaredManifests.MinSdkVersion,
            sha256 = sha,
            permissions = permissions.Select(p => required.Contains(p)
                ? (object)new { code = p, required = true }
                : p).ToArray(),
            deviceTypes = deviceTypes ?? Array.Empty<string>(),
            hosts,
            declared = HelloWorldManifest.Section(),
        });

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        db.PluginRepositories.Add(new PluginRepository(
            repoId, "octocat/perm-plugin", "Perm Plugin", null, true, PluginRepositoryProvider.GitHub,
            TestAuthHandler.UserId, clock.UtcNow, null));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, version, clock.UtcNow, manifest,
            $"https://github.com/octocat/perm-plugin/releases/download/v1.0.0/{HelloWorldManifest.DllAssetName}",
            sha, isYanked: false, clock.UtcNow));
        await db.SaveChangesAsync();
        return (repoId, version, dllBytes);
    }

    private void ConfigureAssetDownload(byte[] dllBytes)
        => factory.GitHubHttpResponder = (req, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new ByteArrayContent(dllBytes),
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            resp.Content.Headers.ContentLength = dllBytes.LongLength;
            return Task.FromResult(resp);
        };

    private async Task<PluginGrant?> LoadGrantAsync(Guid repoId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginGrants.AsNoTracking()
            .FirstOrDefaultAsync(g => g.RepositoryId == repoId && g.PluginTypeId == fixturePluginTypeId);
    }

    [Fact]
    public async Task Install_Persists_OnlyTheGrantedSubset()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dll) = await SeedRepoWithPermissionManifestAsync(
            permissions: new[] { PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound });
        ConfigureAssetDownload(dll);

        var resp = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Subset Grant", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" },
                GrantedPermissions: new[] { PluginPermissions.DevicesRead }));

        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var grant = await LoadGrantAsync(repoId);
        grant.Should().NotBeNull();
        grant!.GrantedCodes().Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead });
        grant.GrantedCodes().Should().NotContain(PluginPermissions.HttpOutbound);
    }

    [Fact]
    public async Task Install_WithheldRequiredPermission_Returns422_AndNamesTheCode()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dll) = await SeedRepoWithPermissionManifestAsync(
            permissions: new[] { PluginPermissions.DevicesRead, PluginPermissions.DevicesControl },
            requiredCodes: new[] { PluginPermissions.DevicesControl });
        ConfigureAssetDownload(dll);

        var resp = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Missing Required", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" },
                GrantedPermissions: new[] { PluginPermissions.DevicesRead }));

        resp.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var problem = await resp.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("reason").GetString().Should().Be("required_permissions_missing");
        problem.GetProperty("missingRequiredCodes").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo(new[] { PluginPermissions.DevicesControl });

        (await LoadGrantAsync(repoId)).Should().BeNull();
    }

    [Fact]
    public async Task Install_GrantsFullRequestedSet_WhenUserGrantIsNull()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dll) = await SeedRepoWithPermissionManifestAsync(
            permissions: new[] { PluginPermissions.DevicesRead, PluginPermissions.ScenesControl, PluginPermissions.Cache });
        ConfigureAssetDownload(dll);

        var resp = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Full Grant", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));

        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var grant = await LoadGrantAsync(repoId);
        grant!.GrantedCodes().Should().BeEquivalentTo(
            new[] { PluginPermissions.DevicesRead, PluginPermissions.ScenesControl, PluginPermissions.Cache });
    }

    [Fact]
    public async Task Install_RbacOnlyCode_IsNotInstallable_BecauseSyncSkipsTheRelease()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dll) = await SeedRepoWithPermissionManifestAsync(
            permissions: new[] { "devices.manage" });
        ConfigureAssetDownload(dll);

        var resp = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Rbac Code", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));

        resp.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await LoadGrantAsync(repoId)).Should().BeNull();
    }

    [Fact]
    public async Task Update_ClampsGrantToCurrentRequestedSet_AndCarriesForward()
    {
        factory.PoolsAcceptEveryBuild = true;
        await SeedAdministratorAsync();
        var (repoId, _, dll) = await SeedRepoWithPermissionManifestAsync(
            permissions: new[] { PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound });
        ConfigureAssetDownload(dll);

        var v1 = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.0.0", "v1", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));
        v1.StatusCode.Should().Be(HttpStatusCode.Created);

        var sha = Convert.ToHexString(SHA256.HashData(dll)).ToLowerInvariant();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
            var manifestV2 = JsonSerializer.Serialize(new
            {
                pluginTypeId = fixturePluginTypeId, version = "2.0.0", displayName = "Hello World Plugin",
                dllAssetName = HelloWorldManifest.DllAssetName, sha256 = sha, minSdkVersion = DeclaredManifests.MinSdkVersion,
                permissions = new[] { PluginPermissions.DevicesRead },
                declared = HelloWorldManifest.Section(),
            });
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, "2.0.0", clock.UtcNow, manifestV2,
                $"https://github.com/octocat/perm-plugin/releases/download/v2.0.0/{HelloWorldManifest.DllAssetName}",
                sha, isYanked: false, clock.UtcNow));
            await db.SaveChangesAsync();
        }

        var v2 = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("2.0.0", "v2", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));
        v2.StatusCode.Should().Be(HttpStatusCode.Created);

        var grant = await LoadGrantAsync(repoId);
        grant!.GrantedCodes().Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead });
        grant.GrantedCodes().Should().NotContain(PluginPermissions.HttpOutbound);

        using var verify = factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await vdb.PluginGrants.CountAsync(g => g.RepositoryId == repoId && g.PluginTypeId == fixturePluginTypeId))
            .Should().Be(1);
    }

    [Fact]
    public async Task Update_WithNewlyRequestedCode_DoesNotAutoGrantIt()
    {
        factory.PoolsAcceptEveryBuild = true;
        await SeedAdministratorAsync();
        var (repoId, _, dll) = await SeedRepoWithPermissionManifestAsync(
            permissions: new[] { PluginPermissions.DevicesRead });
        ConfigureAssetDownload(dll);
        (await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.0.0", "v1", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }))).StatusCode.Should().Be(HttpStatusCode.Created);

        var sha = Convert.ToHexString(SHA256.HashData(dll)).ToLowerInvariant();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, "2.0.0", clock.UtcNow,
                JsonSerializer.Serialize(new
                {
                    pluginTypeId = fixturePluginTypeId, version = "2.0.0", displayName = "Hello World Plugin",
                    dllAssetName = HelloWorldManifest.DllAssetName, sha256 = sha, minSdkVersion = DeclaredManifests.MinSdkVersion,
                    permissions = new[] { PluginPermissions.DevicesRead, PluginPermissions.ScenesControl },
                    declared = HelloWorldManifest.Section(),
                }),
                $"https://github.com/octocat/perm-plugin/releases/download/v2.0.0/{HelloWorldManifest.DllAssetName}",
                sha, isYanked: false, clock.UtcNow));
            await db.SaveChangesAsync();
        }

        (await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("2.0.0", "v2", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" },
                GrantedPermissions: new[] { PluginPermissions.DevicesRead }))).StatusCode.Should().Be(HttpStatusCode.Created);

        var grant = await LoadGrantAsync(repoId);
        grant!.GrantedCodes().Should().BeEquivalentTo(new[] { PluginPermissions.DevicesRead });
        grant.GrantedCodes().Should().NotContain(PluginPermissions.ScenesControl);
    }

    private async Task<Guid> InstallAndAddInstanceAsync(Guid repoId, string version, string displayName)
    {
        var resp = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, displayName, IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        return await factory.AddPluginInstanceAfterInstallAsync(fixturePluginTypeId, displayName);
    }

    [Fact]
    public async Task Management_Get_And_Put_RoundTrip_WithinRequestedSet()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dll) = await SeedRepoWithPermissionManifestAsync(
            permissions: new[] { PluginPermissions.DevicesRead, PluginPermissions.ScenesControl });
        ConfigureAssetDownload(dll);

        await InstallAndAddInstanceAsync(repoId, version, "Mgmt");

        var getResp = await client.GetAsync($"/api/plugins/types/{fixturePluginTypeId}/permissions");
        getResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var before = await getResp.Content.ReadFromJsonAsync<PluginPermissionsResponse>();
        before!.RepositoryId.Should().Be(repoId);
        before.Permissions.Should().NotBeEmpty().And.OnlyContain(p => p.Granted);

        var putResp = await client.PutAsJsonAsync(
            $"/api/plugins/types/{fixturePluginTypeId}/permissions",
            new UpdatePluginPermissionsRequest(
                GrantedCodes: new[] { PluginPermissions.DevicesRead },
                GrantedDeviceTypes: Array.Empty<string>(), GrantedHosts: Array.Empty<string>()));
        putResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var after = await (await client.GetAsync($"/api/plugins/types/{fixturePluginTypeId}/permissions"))
            .Content.ReadFromJsonAsync<PluginPermissionsResponse>();
        after!.Permissions.Single(p => p.Code == PluginPermissions.ScenesControl).Granted.Should().BeFalse();
        after.Permissions.Single(p => p.Code == PluginPermissions.DevicesRead).Granted.Should().BeTrue();
    }

    [Fact]
    public async Task Management_Put_OverGrant_Returns400()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dll) = await SeedRepoWithPermissionManifestAsync(
            permissions: new[] { PluginPermissions.DevicesRead });
        ConfigureAssetDownload(dll);
        await InstallAndAddInstanceAsync(repoId, version, "OverGrant");

        var putResp = await client.PutAsJsonAsync(
            $"/api/plugins/types/{fixturePluginTypeId}/permissions",
            new UpdatePluginPermissionsRequest(
                GrantedCodes: new[] { PluginPermissions.DevicesRead, PluginPermissions.ScenesControl },
                GrantedDeviceTypes: Array.Empty<string>(), GrantedHosts: Array.Empty<string>()));

        putResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Management_Get_UnknownType_Returns404()
    {
        await SeedAdministratorAsync();
        (await client.GetAsync($"/api/plugins/types/nothing-declares-this-{Guid.NewGuid():N}/permissions"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Management_Endpoints_ForbiddenForUnauthorizedUser()
    {
        await SeedAdministratorAsync();
        var unauthorized = Guid.NewGuid();
        await factory.CreateUserWithoutRolesAsync(unauthorized, "no-role-perm");
        TestAuthHandler.UserId = unauthorized;

        (await client.GetAsync($"/api/plugins/types/whatever-{Guid.NewGuid():N}/permissions"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PutAsJsonAsync($"/api/plugins/types/whatever-{Guid.NewGuid():N}/permissions",
            new UpdatePluginPermissionsRequest(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>())))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
