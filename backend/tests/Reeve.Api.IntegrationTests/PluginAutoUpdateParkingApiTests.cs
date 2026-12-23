using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginAutoUpdateParkingApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    private const string RenamedDllAssetName = "Renamed.dll";

    private readonly string fixturePluginTypeId = $"parking-hello-world-{Guid.NewGuid():N}";

    public PluginAutoUpdateParkingApiTests(ReeveApiFactory factory)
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

    private async Task<Guid> SeedAdministratorAsync(string userName = "parking-admin")
    {
        var adminId = await factory.CreateUserAsync(userName, SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminId;
        return adminId;
    }

    [Fact]
    public async Task AutoUpdate_AnomalousCandidate_ParksInsteadOfInstalling()
    {
        await SeedAdministratorAsync();

        var repoId = await SeedRepoInstallV1AndSubscribeAsync();

        await SeedV2ReleaseWithRenamedDllAsync(repoId);

        ConfigureGitHubResponderForBothVersions();
        var syncResp = await client.PostAsync($"/api/plugins/repositories/{repoId}/sync", null);
        syncResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var installation = await db.PluginInstallations.AsNoTracking()
                .SingleAsync(i => i.PluginTypeId == fixturePluginTypeId);
            installation.InstalledVersion.Should().Be("1.0.0",
                "v1.1.0 must not be installed — it has an anomaly");

            var sub = await db.PluginAutoUpdateSubscriptions
                .FirstOrDefaultAsync(s => s.PluginTypeId == fixturePluginTypeId);
            sub.Should().NotBeNull();
            sub!.PendingApprovalVersion.Should().Be("1.1.0");
            sub.PendingApprovalAnomaliesJson.Should().Contain("dll_name_changed");
            sub.PendingApprovalDetectedUtc.Should().NotBeNull();

            var audit = await db.AuditEntries
                .Where(a => a.EventType == "plugin.autoupdate.blocked")
                .FirstOrDefaultAsync();
            audit.Should().NotBeNull("a blocking audit must be recorded when parking");
            audit!.MetadataJson.Should().Contain("1.1.0");
            audit.MetadataJson.Should().Contain("dll_name_changed");
        }

        var getResp = await client.GetAsync($"/api/plugins/types/{fixturePluginTypeId}/auto-update");
        getResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var getDoc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync());
        getDoc.RootElement.GetProperty("pendingApprovalVersion").GetString().Should().Be("1.1.0");
        getDoc.RootElement.GetProperty("pendingApprovalAnomalies").ValueKind.Should().NotBe(JsonValueKind.Null);
        getDoc.RootElement.GetProperty("pendingApprovalAnomalies").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task AutoUpdate_ApprovePending_InstallsAndClears()
    {
        factory.PoolsAcceptEveryBuild = true;
        await SeedAdministratorAsync();

        var repoId = await SeedRepoInstallV1AndSubscribeAsync();
        await SeedV2ReleaseWithRenamedDllAsync(repoId);
        ConfigureGitHubResponderForBothVersions();
        var syncResp = await client.PostAsync($"/api/plugins/repositories/{repoId}/sync", null);
        syncResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var sub = await db.PluginAutoUpdateSubscriptions
                .FirstOrDefaultAsync(s => s.PluginTypeId == fixturePluginTypeId);
            sub!.PendingApprovalVersion.Should().Be("1.1.0", "must be parked before approve");
        }

        factory.Clock.UtcNow = factory.Clock.UtcNow.AddMinutes(1);

        var approveResp = await client.PostAsJsonAsync($"/api/plugins/types/{fixturePluginTypeId}/auto-update/approve", new ResolveParkedAutoUpdateRequest("1.1.0"));
        approveResp.StatusCode.Should().Be(HttpStatusCode.OK,
            $"expected 200 OK but got {approveResp.StatusCode}: {await approveResp.Content.ReadAsStringAsync()}");

        var dto = await approveResp.Content.ReadFromJsonAsync<AutoUpdateSubscriptionDto>();
        dto.Should().NotBeNull();
        dto!.PendingApprovalVersion.Should().BeNull("pending must be cleared after approve");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var installation = await db.PluginInstallations.AsNoTracking()
                .SingleAsync(i => i.PluginTypeId == fixturePluginTypeId);
            installation.InstalledVersion.Should().Be("1.1.0", "approve installs the parked version");
            (await db.PluginInstances.CountAsync(i => i.PluginTypeId == fixturePluginTypeId))
                .Should().Be(1, "an approved update installs INTO the operator's instance, never beside it");

            var sub = await db.PluginAutoUpdateSubscriptions
                .FirstOrDefaultAsync(s => s.PluginTypeId == fixturePluginTypeId);
            sub.Should().NotBeNull();
            sub!.PendingApprovalVersion.Should().BeNull();
            sub.LastAppliedVersion.Should().Be("1.1.0");

            var audit = await db.AuditEntries
                .Where(a => a.EventType == "plugin.autoupdate.approved")
                .FirstOrDefaultAsync();
            audit.Should().NotBeNull("an approved audit must be recorded");
            audit!.MetadataJson.Should().Contain("1.1.0");
        }
    }

    [Fact]
    public async Task AutoUpdate_RejectPending_ClearsAndAdvancesBaseline()
    {
        await SeedAdministratorAsync();

        var repoId = await SeedRepoInstallV1AndSubscribeAsync();
        await SeedV2ReleaseWithRenamedDllAsync(repoId);
        ConfigureGitHubResponderForBothVersions();
        var syncResp = await client.PostAsync($"/api/plugins/repositories/{repoId}/sync", null);
        syncResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var sub = await db.PluginAutoUpdateSubscriptions
                .FirstOrDefaultAsync(s => s.PluginTypeId == fixturePluginTypeId);
            sub!.PendingApprovalVersion.Should().Be("1.1.0", "must be parked before reject");
        }

        factory.Clock.UtcNow = factory.Clock.UtcNow.AddMinutes(1);

        var rejectResp = await client.PostAsJsonAsync($"/api/plugins/types/{fixturePluginTypeId}/auto-update/reject", new ResolveParkedAutoUpdateRequest("1.1.0"));
        rejectResp.StatusCode.Should().Be(HttpStatusCode.OK,
            $"expected 200 OK but got {rejectResp.StatusCode}: {await rejectResp.Content.ReadAsStringAsync()}");

        var dto = await rejectResp.Content.ReadFromJsonAsync<AutoUpdateSubscriptionDto>();
        dto.Should().NotBeNull();
        dto!.PendingApprovalVersion.Should().BeNull("pending must be cleared after reject");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var installation = await db.PluginInstallations.AsNoTracking()
                .SingleAsync(i => i.PluginTypeId == fixturePluginTypeId);
            installation.InstalledVersion.Should().Be("1.0.0", "reject must NOT install v1.1.0");

            var sub = await db.PluginAutoUpdateSubscriptions
                .FirstOrDefaultAsync(s => s.PluginTypeId == fixturePluginTypeId);
            sub.Should().NotBeNull();
            sub!.PendingApprovalVersion.Should().BeNull();
            sub.BaselineVersion.Should().Be("1.1.0",
                "AdvanceBaselineWithoutInstall must set BaselineVersion to the rejected version");

            var audit = await db.AuditEntries
                .Where(a => a.EventType == "plugin.autoupdate.rejected")
                .FirstOrDefaultAsync();
            audit.Should().NotBeNull("a rejected audit must be recorded");
            audit!.MetadataJson.Should().Contain("1.1.0");
        }
    }

    [Fact]
    public async Task AutoUpdate_ForATypeWithNoInstance_ArmsAndParks()
    {
        await SeedAdministratorAsync();

        var repoId = await SeedRepoInstallV1AndSubscribeAsync(withInstance: false);
        await SeedV2ReleaseWithRenamedDllAsync(repoId);
        ConfigureGitHubResponderForBothVersions();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            (await db.PluginInstances.CountAsync(i => i.PluginTypeId == fixturePluginTypeId))
                .Should().Be(0, "the premise: nothing addressable by instance id exists for this type");
        }

        var syncResp = await client.PostAsync($"/api/plugins/repositories/{repoId}/sync", null);
        syncResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var sub = await db.PluginAutoUpdateSubscriptions.AsNoTracking()
                .FirstOrDefaultAsync(s => s.PluginTypeId == fixturePluginTypeId);
            sub.Should().NotBeNull("the subscription must exist without an instance to hang off");
            sub!.PendingApprovalVersion.Should().Be("1.1.0",
                "the sync pass records the pending approval on the subscription even when no instance exists");

            var installation = await db.PluginInstallations.AsNoTracking()
                .SingleAsync(i => i.PluginTypeId == fixturePluginTypeId);
            installation.InstalledVersion.Should().Be("1.0.0", "the anomalous candidate is parked, not installed");
        }

        var getResp = await client.GetAsync($"/api/plugins/types/{fixturePluginTypeId}/auto-update");
        getResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var getDoc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync());
        getDoc.RootElement.GetProperty("pluginTypeId").GetString().Should().Be(fixturePluginTypeId);
        getDoc.RootElement.GetProperty("pendingApprovalVersion").GetString().Should().Be("1.1.0");
    }

    [Fact]
    public async Task AutoUpdate_ParkOvertakenByTheBaseline_IsClearedOnTheNextSync()
    {
        await SeedAdministratorAsync();

        var repoId = await SeedRepoInstallV1AndSubscribeAsync();
        await SeedV2ReleaseWithRenamedDllAsync(repoId);
        ConfigureGitHubResponderForBothVersions();

        var syncResp = await client.PostAsync($"/api/plugins/repositories/{repoId}/sync", null);
        syncResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var parked = await db.PluginAutoUpdateSubscriptions
                .FirstOrDefaultAsync(s => s.PluginTypeId == fixturePluginTypeId);
            parked!.PendingApprovalVersion.Should().Be("1.1.0", "must be parked before the baseline moves");

            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
            parked.RecordAppliedVersion("1.2.0", clock.UtcNow);
            await db.SaveChangesAsync();
        }

        factory.Clock.UtcNow = factory.Clock.UtcNow.AddMinutes(1);

        var secondSync = await client.PostAsync($"/api/plugins/repositories/{repoId}/sync", null);
        secondSync.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var sub = await db.PluginAutoUpdateSubscriptions
                .FirstOrDefaultAsync(s => s.PluginTypeId == fixturePluginTypeId);
            sub!.PendingApprovalVersion.Should().BeNull(
                "a park the baseline has overtaken must not survive the pass that sees it");
            sub.PendingApprovalAnomaliesJson.Should().BeNull();
            sub.PendingApprovalDetectedUtc.Should().BeNull();

            var audit = await db.AuditEntries
                .Where(a => a.EventType == "plugin.autoupdate.park_superseded")
                .FirstOrDefaultAsync();
            audit.Should().NotBeNull("clearing a spent park must leave a trace");
            audit!.MetadataJson.Should().Contain("1.1.0");
        }

        var getResp = await client.GetAsync($"/api/plugins/types/{fixturePluginTypeId}/auto-update");
        getResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var getDoc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync());
        getDoc.RootElement.GetProperty("pendingApprovalVersion").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private async Task<Guid> SeedRepoInstallV1AndSubscribeAsync(bool withInstance = true)
    {
        var dllBytes = await LoadFixtureDllAsync();
        var sha = ComputeSha256(dllBytes);

        var repoId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

            db.PluginRepositories.Add(new PluginRepository(
                repoId, "octocat/parking-test", "Parking Test Repo", null, true,
                PluginRepositoryProvider.GitHub, TestAuthHandler.UserId, clock.UtcNow));

            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, "1.0.0", clock.UtcNow,
                BuildManifest("1.0.0", HelloWorldManifest.DllAssetName, sha),
                $"https://github.com/octocat/parking-test/releases/download/v1.0.0/{HelloWorldManifest.DllAssetName}",
                sha, isYanked: false, clock.UtcNow));

            await db.SaveChangesAsync();
        }

        ConfigureGitHubResponderForBytes(dllBytes);

        var installResp = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.0.0", "Parking Test Instance", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));
        installResp.StatusCode.Should().Be(HttpStatusCode.Created,
            $"v1 install must succeed: {await installResp.Content.ReadAsStringAsync()}");

        if (withInstance)
        {
            await factory.AddPluginInstanceAfterInstallAsync(fixturePluginTypeId, "Parking Test Instance");
        }

        var subResp = await client.PostAsJsonAsync(
            $"/api/plugins/types/{fixturePluginTypeId}/auto-update",
            new SetAutoUpdateModeRequest("FollowLatestMinor"));
        subResp.StatusCode.Should().Be(HttpStatusCode.OK,
            $"subscription creation must succeed: {await subResp.Content.ReadAsStringAsync()}");

        return repoId;
    }

    private async Task SeedV2ReleaseWithRenamedDllAsync(Guid repoId)
    {
        var dllBytes = await LoadFixtureDllAsync();
        var sha = ComputeSha256(dllBytes);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, "1.1.0", clock.UtcNow,
            BuildManifest("1.1.0", RenamedDllAssetName, sha),
            $"https://github.com/octocat/parking-test/releases/download/v1.1.0/{RenamedDllAssetName}",
            sha, isYanked: false, clock.UtcNow));

        await db.SaveChangesAsync();
    }

    private void ConfigureGitHubResponderForBothVersions()
    {
        var dllBytes = LoadFixtureDllAsync().GetAwaiter().GetResult();
        var sha = ComputeSha256(dllBytes);

        const string releasesPath = "/repos/octocat/parking-test/releases";

        factory.GitHubHttpResponder = (req, _) =>
        {
            var uri = req.RequestUri!;
            var path = uri.AbsolutePath;
            var absUrl = uri.GetLeftPart(UriPartial.Path);

            if (path == releasesPath)
            {
                var json = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        tagName = "v1.0.0",
                        publishedAt = "2026-01-01T00:00:00Z",
                        createdAt  = "2026-01-01T00:00:00Z",
                        draft = false,
                        prerelease = false,
                        assets = new object[]
                        {
                            new { name = "reeve-plugin.json",
                                  browserDownloadUrl = $"https://release-assets.githubusercontent.com/parking/1.0.0/reeve-plugin.json",
                                  size = 256L },
                            new { name = HelloWorldManifest.DllAssetName,
                                  browserDownloadUrl = $"https://release-assets.githubusercontent.com/parking/1.0.0/{HelloWorldManifest.DllAssetName}",
                                  size = (long)dllBytes.Length },
                        },
                    },
                    new
                    {
                        tagName = "v1.1.0",
                        publishedAt = "2026-02-01T00:00:00Z",
                        createdAt  = "2026-02-01T00:00:00Z",
                        draft = false,
                        prerelease = false,
                        assets = new object[]
                        {
                            new { name = "reeve-plugin.json",
                                  browserDownloadUrl = $"https://release-assets.githubusercontent.com/parking/1.1.0/reeve-plugin.json",
                                  size = 256L },
                            new { name = RenamedDllAssetName,
                                  browserDownloadUrl = $"https://release-assets.githubusercontent.com/parking/1.1.0/{RenamedDllAssetName}",
                                  size = (long)dllBytes.Length },
                        },
                    },
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                });
            }

            if (absUrl.Contains("parking/1.0.0/reeve-plugin.json"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new StringContent(BuildManifest("1.0.0", HelloWorldManifest.DllAssetName, sha), Encoding.UTF8, "application/json"),
                });
            }

            if (absUrl.Contains("parking/1.1.0/reeve-plugin.json"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new StringContent(BuildManifest("1.1.0", RenamedDllAssetName, sha), Encoding.UTF8, "application/json"),
                });
            }

            var dllResponse = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new ByteArrayContent(dllBytes),
            };
            dllResponse.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            dllResponse.Content.Headers.ContentLength = dllBytes.LongLength;
            return Task.FromResult(dllResponse);
        };
    }

    private void ConfigureGitHubResponderForBytes(byte[] dllBytes)
    {
        factory.GitHubHttpResponder = (req, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new ByteArrayContent(dllBytes),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            response.Content.Headers.ContentLength = dllBytes.LongLength;
            return Task.FromResult(response);
        };
    }

    private static async Task<byte[]> LoadFixtureDllAsync()
    {
        var dllPath = HelloWorldManifest.DllPath;
        if (!File.Exists(dllPath))
            throw new FileNotFoundException($"Test fixture DLL not found at {dllPath}.");
        return await File.ReadAllBytesAsync(dllPath);
    }

    private static string ComputeSha256(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private string BuildManifest(string version, string dllAssetName, string sha256)
        => JsonSerializer.Serialize(new
        {
            pluginTypeId = fixturePluginTypeId,
            version,
            displayName = $"Hello World Plugin {version}",
            dllAssetName,
            minSdkVersion = DeclaredManifests.MinSdkVersion,
            sha256,
            declared = HelloWorldManifest.Section(),
        });
}
