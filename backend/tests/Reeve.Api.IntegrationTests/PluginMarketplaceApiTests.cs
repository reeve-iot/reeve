using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginMarketplaceApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    private readonly string fixturePluginTypeId = $"marketplace-hello-world-{Guid.NewGuid():N}";

    public PluginMarketplaceApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.GitHubHttpResponder = null;
        factory.PoolsAcceptEveryBuild = false;
    }

    [Fact]
    public async Task Search_ReturnsResultsFromMultipleRepositories()
    {
        await SeedAdministratorAsync();
        await SeedReleaseAsync("octocat/repo-a", "alpha-light", "Alpha Light", capabilities: new[] { "lighting" });
        await SeedReleaseAsync("octocat/repo-b", "beta-sensor", "Beta Sensor", capabilities: new[] { "sensors" });

        var response = await client.GetAsync("/api/plugins/marketplace/search");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<PluginMarketplaceSearchResponse>();
        payload.Should().NotBeNull();
        payload!.Items.Should().HaveCount(2);
        payload.Items.Select(i => i.Slug).Should().BeEquivalentTo("octocat/repo-a", "octocat/repo-b");

        var filtered = await client.GetAsync("/api/plugins/marketplace/search?capability=lighting");
        filtered.StatusCode.Should().Be(HttpStatusCode.OK);
        var filteredPayload = await filtered.Content.ReadFromJsonAsync<PluginMarketplaceSearchResponse>();
        filteredPayload!.Items.Should().ContainSingle(i => i.Slug == "octocat/repo-a");
    }

    [Fact]
    public async Task Detail_lists_the_update_target_instance_first()
    {
        await SeedAdministratorAsync();
        var repoId = await SeedReleaseAsync("octocat/oldest-instance", fixturePluginTypeId, "Oldest instance");
        var createdAt = DateTimeOffset.UtcNow;
        var oldest = new PluginInstance(Guid.NewGuid(), fixturePluginTypeId, "Oldest", true, createdAt.AddMinutes(-1));
        var newer = new PluginInstance(Guid.NewGuid(), fixturePluginTypeId, "Newer", true, createdAt);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstances.AddRange(newer, oldest);
            await db.SaveChangesAsync();
        }

        var response = await client.GetAsync($"/api/plugins/marketplace/{repoId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await response.Content.ReadFromJsonAsync<PluginMarketplaceDetailDto>();

        detail.Should().NotBeNull();
        detail!.InstalledInstances[0].PluginInstanceId.Should().Be(oldest.Id,
            "the update dialog uses the first listed instance and the backend updates the oldest one");
    }

    [Fact]
    public async Task Search_FullTextByDisplayName()
    {
        await SeedAdministratorAsync();
        await SeedReleaseAsync("octocat/repo-a", "skylight-alpha", "Skylight Alpha Controller", author: "octocat");
        await SeedReleaseAsync("octocat/repo-b", "doorbell-zeta", "Doorbell Zeta", author: "monalisa");

        var response = await client.GetAsync("/api/plugins/marketplace/search?q=skylight");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var payload = await response.Content.ReadFromJsonAsync<PluginMarketplaceSearchResponse>();
        payload.Should().NotBeNull();
        payload!.Items.Should().ContainSingle(i => i.Slug == "octocat/repo-a");
    }

    [Fact]
    public async Task Search_MatchesAPrefixSoAPartiallyTypedNameFindsThePlugin()
    {
        await SeedAdministratorAsync();
        await SeedReleaseAsync("blakeblackshear/frigate", "frigate-nvr", "Frigate NVR", author: "blakeblackshear");
        await SeedReleaseAsync("octocat/repo-b", "doorbell-zeta", "Doorbell Zeta", author: "monalisa");

        foreach (var typed in new[] { "Fri", "fri", "friga", "frigate" })
        {
            var response = await client.GetAsync($"/api/plugins/marketplace/search?q={typed}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);

            var payload = await response.Content.ReadFromJsonAsync<PluginMarketplaceSearchResponse>();
            payload.Should().NotBeNull();
            payload!.Items.Should().ContainSingle(i => i.Slug == "blakeblackshear/frigate",
                $"typing \"{typed}\" must already surface the Frigate plugin");
        }
    }

    [Fact]
    public async Task Search_ByPrefixFindsTheLiveReleaseOfAPluginAndNotAYankedOne()
    {
        await SeedAdministratorAsync();
        await SeedReleaseAsync("blakeblackshear/frigate", "frigate-nvr", "Frigate NVR", author: "blakeblackshear");
        await SeedReleaseAsync("octocat/frigate-old", "frigate-old", "Frigate Retired", author: "octocat", isYanked: true);

        var response = await client.GetAsync("/api/plugins/marketplace/search?q=frig");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var payload = await response.Content.ReadFromJsonAsync<PluginMarketplaceSearchResponse>();
        payload!.Items.Select(i => i.Slug).Should().Equal("blakeblackshear/frigate");
    }

    [Fact]
    public async Task Search_WithSeveralTermsRequiresThemAll()
    {
        await SeedAdministratorAsync();
        await SeedReleaseAsync("octocat/repo-a", "frigate-nvr", "Frigate NVR", author: "octocat");
        await SeedReleaseAsync("octocat/repo-b", "frigate-lite", "Frigate Lite", author: "monalisa");

        var response = await client.GetAsync("/api/plugins/marketplace/search?q=frig%20nv");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var payload = await response.Content.ReadFromJsonAsync<PluginMarketplaceSearchResponse>();
        payload!.Items.Should().ContainSingle(i => i.Slug == "octocat/repo-a");
    }

    [Fact]
    public async Task Search_WithTsQueryOperatorsInTheBoxStillReturnsResults()
    {
        await SeedAdministratorAsync();
        await SeedReleaseAsync("octocat/repo-a", "frigate-nvr", "Frigate NVR", author: "octocat");

        var response = await client.GetAsync("/api/plugins/marketplace/search?q=frigate%20%26%20%21%7C%3A%2A%28");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var payload = await response.Content.ReadFromJsonAsync<PluginMarketplaceSearchResponse>();
        payload!.Items.Should().ContainSingle(i => i.Slug == "octocat/repo-a");
    }

    [Fact]
    public async Task Search_FullTextByAuthor()
    {
        await SeedAdministratorAsync();
        await SeedReleaseAsync("octocat/repo-a", "alpha", "Alpha Plugin", author: "octocat");
        await SeedReleaseAsync("octocat/repo-b", "beta", "Beta Plugin", author: "monalisa");

        var response = await client.GetAsync("/api/plugins/marketplace/search?q=monalisa");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var payload = await response.Content.ReadFromJsonAsync<PluginMarketplaceSearchResponse>();
        payload.Should().NotBeNull();
        payload!.Items.Should().ContainSingle(i => i.Slug == "octocat/repo-b");
    }

    [Fact]
    public async Task Search_PermissionsReadAllowsBrowse_ButInstallReturns403()
    {
        await SeedAdministratorAsync();
        await SeedReleaseAsync("octocat/repo-readonly", "marker", "Read-Only Test Plugin");

        var readOnlyRoleId = await SeedReadOnlyRoleAsync();
        var readUserId = await factory.CreateUserAsync("marketplace-readonly-user", readOnlyRoleId);
        TestAuthHandler.UserId = readUserId;

        var searchResponse = await client.GetAsync("/api/plugins/marketplace/search");
        searchResponse.StatusCode.Should().Be(HttpStatusCode.OK, "integrations.read alone permits browsing");

        Guid repoId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            repoId = await db.PluginRepositories.Where(r => r.Slug == "octocat/repo-readonly").Select(r => r.Id).FirstAsync();
        }

        var installResponse = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.0.0", "Read-only attempt", IsEnabled: false));
        installResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "install requires integrations.manage even if the user can browse");
    }

    [Fact]
    public async Task Search_NoPermissionsReturns403()
    {
        await SeedAdministratorAsync();

        var unauthorizedId = Guid.NewGuid();
        await factory.CreateUserWithoutRolesAsync(unauthorizedId, "marketplace-noperm");
        TestAuthHandler.UserId = unauthorizedId;

        var response = await client.GetAsync("/api/plugins/marketplace/search");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Concurrent_installs_of_one_plugin_succeed_or_are_refused_as_in_progress_and_only_the_successful_ones_count()
    {
        factory.PoolsAcceptEveryBuild = true;
        await SeedAdministratorAsync();
        var (repoId, version, _) = await SeedRepoWithRealReleaseAsync();

        var dllBytes = await File.ReadAllBytesAsync(GetFixtureDllPath());
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        const int parallelism = 5;
        var tasks = Enumerable.Range(0, parallelism).Select(idx => client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, $"concurrent-{idx}", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }))).ToArray();

        var responses = await Task.WhenAll(tasks);
        responses.Select(r => r.StatusCode).Should().Contain(HttpStatusCode.Created)
            .And.OnlyContain(status => status == HttpStatusCode.Created || status == HttpStatusCode.Conflict);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var count = await db.PluginInstallCounts
            .Where(c => c.RepositoryId == repoId && c.Version == version)
            .Select(c => c.Count)
            .FirstOrDefaultAsync();
        count.Should().Be(responses.Count(r => r.StatusCode == HttpStatusCode.Created));
    }

    [Fact]
    public async Task AutoUpdate_FollowLatestPatch_TriggersReinstallOnNewPatchRelease()
    {
        factory.PoolsAcceptEveryBuild = true;
        await SeedAdministratorAsync();
        var (repoId, _, dllBytes) = await SeedRepoWithRealReleaseAsync(version: "1.0.0");
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var installResponse = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.0.0", "auto-update target", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));
        installResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var install = await installResponse.Content.ReadFromJsonAsync<InstallPluginFromRepositoryResponse>();
        install!.Version.Should().Be("1.0.0");

        await factory.AddPluginInstanceAfterInstallAsync(fixturePluginTypeId, "auto-update target");

        var subscribeResponse = await client.PostAsJsonAsync(
            $"/api/plugins/types/{fixturePluginTypeId}/auto-update",
            new SetAutoUpdateModeRequest(PluginAutoUpdateMode.FollowLatestPatch.ToString()));
        subscribeResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        await SeedAdditionalReleaseAsync(repoId, "1.0.1", dllBytes);

        using (var scope = factory.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<PluginRepositoryService>();
            await svc.ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);
        }

        using var assertScope = factory.Services.CreateScope();
        var db = assertScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var newCount = await db.PluginInstallCounts
            .FirstOrDefaultAsync(c => c.RepositoryId == repoId && c.Version == "1.0.1");
        newCount.Should().NotBeNull("auto-update should have triggered an install of 1.0.1");
        newCount!.Count.Should().BeGreaterThanOrEqualTo(1);

        var appliedAudit = await db.AuditEntries
            .Where(a => a.EventType == "plugin.autoupdate.applied")
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync();
        appliedAudit.Should().NotBeNull();
        appliedAudit!.MetadataJson.Should().MatchRegex("\"success\"\\s*:\\s*true");
        appliedAudit.MetadataJson.Should().Contain("1.0.1");
    }

    [Fact]
    public async Task AutoUpdate_FollowLatestPatch_DoesNotTriggerOnNewMinorRelease()
    {
        factory.PoolsAcceptEveryBuild = true;
        await SeedAdministratorAsync();
        var (repoId, _, dllBytes) = await SeedRepoWithRealReleaseAsync(version: "1.0.0");
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var installResponse = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.0.0", "patch-only", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));
        installResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        await factory.AddPluginInstanceAfterInstallAsync(fixturePluginTypeId, "patch-only");

        var subscribeResponse = await client.PostAsJsonAsync(
            $"/api/plugins/types/{fixturePluginTypeId}/auto-update",
            new SetAutoUpdateModeRequest(PluginAutoUpdateMode.FollowLatestPatch.ToString()));
        subscribeResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        await SeedAdditionalReleaseAsync(repoId, "1.1.0", dllBytes);

        using (var scope = factory.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<PluginRepositoryService>();
            await svc.ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);
        }

        using var assertScope = factory.Services.CreateScope();
        var db = assertScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var newCount = await db.PluginInstallCounts
            .FirstOrDefaultAsync(c => c.RepositoryId == repoId && c.Version == "1.1.0");
        newCount.Should().BeNull("FollowLatestPatch must not auto-install a new minor version");

        var swapResponse = await client.PostAsJsonAsync(
            $"/api/plugins/types/{fixturePluginTypeId}/auto-update",
            new SetAutoUpdateModeRequest(PluginAutoUpdateMode.FollowLatestMinor.ToString()));
        swapResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using (var scope = factory.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<PluginRepositoryService>();
            await svc.ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);
        }

        using var afterScope = factory.Services.CreateScope();
        var afterDb = afterScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var minorCount = await afterDb.PluginInstallCounts
            .FirstOrDefaultAsync(c => c.RepositoryId == repoId && c.Version == "1.1.0");
        minorCount.Should().NotBeNull("FollowLatestMinor must auto-install the 1.1.0 release");
    }

    [PerformanceFact]
    public async Task Search_PerfP50UnderFiftyMillisOver500Plugins()
    {
        await SeedAdministratorAsync();
        await SeedLargeCatalogueAsync(500);

        for (var i = 0; i < 10; i++)
        {
            var warm = await client.GetAsync("/api/plugins/marketplace/search?q=lighting&capability=lighting");
            warm.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        const int iterations = 30;
        var samples = new List<double>(iterations);
        for (var i = 0; i < iterations; i++)
        {
            var sw = Stopwatch.StartNew();
            var response = await client.GetAsync("/api/plugins/marketplace/search?q=lighting&capability=lighting");
            sw.Stop();
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        var p50 = samples[iterations / 2];
        var p95 = samples[(int)(iterations * 0.95)];

        p50.Should().BeLessThan(50.0,
            $"p50 marketplace search must remain under 50ms. samples (ms, sorted): [{string.Join(", ", samples.Select(s => s.ToString("F2")))}]; p50={p50:F2}; p95={p95:F2}");
    }

    [Fact]
    public async Task Search_QueryPlanUsesGinIndex()
    {
        await SeedAdministratorAsync();
        await SeedLargeCatalogueAsync(100);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();

        await using (var cmd = new NpgsqlCommand("SET enable_seqscan = OFF;", connection))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        try
        {
            await using var explain = new NpgsqlCommand(
                "EXPLAIN (ANALYZE, FORMAT TEXT) SELECT * FROM integration.plugin_repository_releases " +
                "WHERE manifest_search_vector @@ to_tsquery('english', 'light:*');",
                connection);
            var plan = new System.Text.StringBuilder();
            await using (var reader = await explain.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    plan.AppendLine(reader.GetString(0));
                }
            }

            var planText = plan.ToString();
            planText.ToLowerInvariant().Should().Contain("ix_plugin_repository_releases_manifest_search_vector",
                $"the GIN index must appear in the query plan. Plan:\n{planText}");
            planText.ToLowerInvariant().Should().MatchRegex(
                "bitmap (index )?scan|index scan",
                $"the GIN index must be reachable through an index scan. Plan:\n{planText}");
        }
        finally
        {
            await using var reset = new NpgsqlCommand("SET enable_seqscan = ON;", connection);
            await reset.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task AutoUpdate_IdempotentResyncDoesNotDoubleApply()
    {
        factory.PoolsAcceptEveryBuild = true;
        await SeedAdministratorAsync();
        var (repoId, _, dllBytes) = await SeedRepoWithRealReleaseAsync(version: "1.0.0");
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var installResponse = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.0.0", "idempotent", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));
        installResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        await factory.AddPluginInstanceAfterInstallAsync(fixturePluginTypeId, "idempotent");

        (await client.PostAsJsonAsync(
            $"/api/plugins/types/{fixturePluginTypeId}/auto-update",
            new SetAutoUpdateModeRequest(PluginAutoUpdateMode.FollowLatestPatch.ToString())))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        await SeedAdditionalReleaseAsync(repoId, "1.0.1", dllBytes);

        using (var scope = factory.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<PluginRepositoryService>();
            await svc.ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<PluginRepositoryService>();
            await svc.ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);
        }

        using var assertScope = factory.Services.CreateScope();
        var db = assertScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var appliedRows = await db.AuditEntries
            .Where(a => a.EventType == "plugin.autoupdate.applied")
            .ToListAsync();
        appliedRows.Should().ContainSingle("idempotent re-sync without an upstream change must emit exactly one applied row");
    }

    [Fact]
    public async Task Install_NonEmptyConfig_IsAccepted_AndPersistedNowhere_BecauseThereIsNoInstance()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes) = await SeedRepoWithRealReleaseAsync();
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var config = new Dictionary<string, string>
        {
            ["webhookUrl"] = "https://hooks.example.com/abc123",
            ["channel"] = "#alerts",
        };

        var installResponse = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "config-at-install", IsEnabled: false,
                Config: config,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));
        installResponse.StatusCode.Should().Be(HttpStatusCode.Created,
            "a Config it has nowhere to put is not a reason to refuse the install");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginInstances.AsNoTracking().AnyAsync(p => p.PluginTypeId == fixturePluginTypeId))
            .Should().BeFalse("installing a type is not creating an instance of it");

        var settings = await db.IntegrationSettings.AsNoTracking().ToListAsync();
        settings.Should().NotContain(
            s => s.ValueJson.Contains("hooks.example.com", StringComparison.Ordinal),
            "install drops the operator's Config entirely — it is the create-instance call that persists one");
    }

    [Fact]
    public async Task Install_records_the_installation_against_the_repository_and_version()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes) = await SeedRepoWithRealReleaseAsync(
            version: "1.0.0", slug: "octocat/repo-installed");
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var installResponse = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Installed Marker", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));
        installResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var record = await db.PluginInstallations.AsNoTracking()
            .SingleOrDefaultAsync(i => i.PluginTypeId == fixturePluginTypeId);
        record.Should().NotBeNull("an install must leave a record that outlives its instances");
        record!.RepositoryId.Should().Be(repoId);
        record.InstalledVersion.Should().Be(version);
    }

    [Fact]
    public async Task AutoUpdate_InstanceWithNoInstallRecord_IsRefusedInsteadOfCapturedByAPublishingRepository()
    {
        await SeedAdministratorAsync();
        const string pluginTypeId = "marketplace-unrecorded";
        var foreignRepoId = await SeedReleaseAsync("octocat/publishes-the-same-type", pluginTypeId, "Unrecorded");

        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = seedScope.ServiceProvider.GetRequiredService<ISystemClock>();
            seedDb.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), pluginTypeId, "Imported", true, clock.UtcNow));
            await seedDb.SaveChangesAsync();
        }

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/types/{pluginTypeId}/auto-update",
            new SetAutoUpdateModeRequest(PluginAutoUpdateMode.FollowLatestPatch.ToString()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "the operator must be told auto-update cannot be armed, not handed a subscription that never fires");
        (await response.Content.ReadAsStringAsync()).Should().Contain("no record of the repository and version",
            "the plugin detail page renders this message verbatim in its error Alert");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var subscriptions = await db.PluginAutoUpdateSubscriptions
            .Where(s => s.PluginTypeId == pluginTypeId).ToListAsync();
        subscriptions.Should().BeEmpty(
            $"a refused subscribe must leave no row, least of all one pointing at {foreignRepoId} — a repository " +
            "that merely publishes the same plugin type id and would hand the sync a stranger's artifact");
    }

    private async Task<Guid> SeedAdministratorAsync(string userName = "marketplace-admin")
    {
        var adminId = await factory.CreateUserAsync(userName, SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminId;
        return adminId;
    }

    private async Task<Guid> SeedReadOnlyRoleAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var roleId = Guid.NewGuid();
        db.Roles.Add(new Role(roleId, "marketplace-readonly", "Marketplace Read Only", isSystem: false));
        db.RolePermissions.Add(new RolePermission(roleId, SeedIds.PermissionIntegrationsReadId));
        await db.SaveChangesAsync();
        return roleId;
    }

    private async Task<Guid> SeedReleaseAsync(
        string slug,
        string pluginTypeId,
        string displayName,
        string? author = "octocat",
        IEnumerable<string>? capabilities = null,
        string? description = null,
        bool isYanked = false)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

        var repoId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(
            repoId, slug, displayName, description, true, PluginRepositoryProvider.GitHub,
            TestAuthHandler.UserId, clock.UtcNow));

        var manifest = JsonSerializer.Serialize(new
        {
            pluginTypeId,
            version = "1.0.0",
            displayName,
            description = description ?? $"{displayName} description.",
            author,
            capabilities = (capabilities ?? Array.Empty<string>()).ToArray(),
            dllAssetName = HelloWorldManifest.DllAssetName,
            minSdkVersion = DeclaredManifests.MinSdkVersion,
            sha256 = new string('a', 64),
            declared = HelloWorldManifest.Section(),
        });

        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(),
            repoId,
            "1.0.0",
            clock.UtcNow,
            manifest,
            $"https://github.com/{slug}/releases/download/v1.0.0/{HelloWorldManifest.DllAssetName}",
            new string('a', 64),
            isYanked: isYanked,
            clock.UtcNow));

        await db.SaveChangesAsync();
        return repoId;
    }

    private async Task<(Guid RepoId, string Version, byte[] DllBytes)> SeedRepoWithRealReleaseAsync(
        string version = "1.0.0",
        string slug = "octocat/real-release")
    {
        var dllPath = GetFixtureDllPath();
        var dllBytes = await File.ReadAllBytesAsync(dllPath);
        var actualSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(dllBytes)).ToLowerInvariant();

        var repoId = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

        db.PluginRepositories.Add(new PluginRepository(
            repoId, slug, "Real Release Plugin", null, true, PluginRepositoryProvider.GitHub,
            TestAuthHandler.UserId, clock.UtcNow));

        var manifestFields = new Dictionary<string, object?>
        {
            ["pluginTypeId"] = fixturePluginTypeId,
            ["version"] = version,
            ["displayName"] = "Real Release Plugin",
            ["description"] = "Real release with valid SHA",
            ["author"] = "octocat",
            ["capabilities"] = new[] { "lighting" },
            ["dllAssetName"] = HelloWorldManifest.DllAssetName,
            ["minSdkVersion"] = DeclaredManifests.MinSdkVersion,
            ["sha256"] = actualSha,
            ["declared"] = HelloWorldManifest.Section(),
        };
        var manifest = JsonSerializer.Serialize(manifestFields);

        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(),
            repoId,
            version,
            clock.UtcNow,
            manifest,
            $"https://github.com/{slug}/releases/download/v{version}/{HelloWorldManifest.DllAssetName}",
            actualSha,
            isYanked: false,
            clock.UtcNow));

        await db.SaveChangesAsync();
        return (repoId, version, dllBytes);
    }

    private async Task SeedAdditionalReleaseAsync(Guid repoId, string version, byte[] dllBytes)
    {
        var actualSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(dllBytes)).ToLowerInvariant();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var repo = await db.PluginRepositories.FirstAsync(r => r.Id == repoId);

        var manifest = JsonSerializer.Serialize(new
        {
            pluginTypeId = fixturePluginTypeId,
            version,
            displayName = "Real Release Plugin",
            description = "Real release with valid SHA",
            author = "octocat",
            capabilities = new[] { "lighting" },
            dllAssetName = HelloWorldManifest.DllAssetName,
            minSdkVersion = DeclaredManifests.MinSdkVersion,
            sha256 = actualSha,
            declared = HelloWorldManifest.Section(),
        });

        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(),
            repoId,
            version,
            clock.UtcNow.AddSeconds(1),
            manifest,
            $"https://github.com/{repo.Slug}/releases/download/v{version}/{HelloWorldManifest.DllAssetName}",
            actualSha,
            isYanked: false,
            clock.UtcNow));

        await db.SaveChangesAsync();
    }

    private async Task SeedLargeCatalogueAsync(int count)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

        var keywords = new[] { "lighting", "climate", "sensor", "media", "presence", "energy", "security", "garden", "automation", "doorbell" };
        for (var i = 0; i < count; i++)
        {
            var slug = $"author{i % 5}/plugin-{i}";
            var keyword = keywords[i % keywords.Length];
            var repoId = Guid.NewGuid();

            db.PluginRepositories.Add(new PluginRepository(
                repoId, slug, $"Plugin {i}", null, true, PluginRepositoryProvider.GitHub,
                TestAuthHandler.UserId, clock.UtcNow));

            var manifest = JsonSerializer.Serialize(new
            {
                pluginTypeId = $"plugin-type-{i}",
                version = "1.0.0",
                displayName = $"{keyword} integration {i}",
                description = $"{keyword} controller for room {i}",
                author = $"author{i % 5}",
                capabilities = new[] { keyword },
                dllAssetName = HelloWorldManifest.DllAssetName,
                minSdkVersion = DeclaredManifests.MinSdkVersion,
                sha256 = new string('a', 64),
                declared = HelloWorldManifest.Section(),
            });

            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(),
                repoId,
                "1.0.0",
                clock.UtcNow,
                manifest,
                $"https://github.com/{slug}/releases/download/v1.0.0/{HelloWorldManifest.DllAssetName}",
                new string('a', 64),
                isYanked: false,
                clock.UtcNow));
        }

        await db.SaveChangesAsync();

        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
        await using var analyze = new NpgsqlCommand("ANALYZE integration.plugin_repository_releases;", connection);
        await analyze.ExecuteNonQueryAsync();
    }

    private void ConfigureGitHubResponderForAssetDownload(byte[] dllBytes)
    {
        factory.GitHubHttpResponder = (request, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(dllBytes),
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            response.Content.Headers.ContentLength = dllBytes.LongLength;
            return Task.FromResult(response);
        };
    }

    private static string GetFixtureDllPath()
    {
        var dllPath = HelloWorldManifest.DllPath;
        if (!File.Exists(dllPath))
            throw new FileNotFoundException($"Test fixture DLL not found at {dllPath}. Build backend/tests/Fixtures/HelloWorldPlugin.");
        return dllPath;
    }
}
