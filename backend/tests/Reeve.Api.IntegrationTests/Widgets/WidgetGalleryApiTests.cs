using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Application.Widgets;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.IntegrationTests.Widgets;

[Collection("IntegrationTests")]
public sealed class WidgetGalleryApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WidgetGalleryApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
    }

    [Fact]
    public async Task ListGallery_returns_empty_page_when_no_repos_are_synced()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/widgets/gallery");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await response.Content.ReadFromJsonAsync<WidgetGalleryPageDto>();
        page.Should().NotBeNull();
        page!.Items.Should().BeEmpty();
        page.TotalCount.Should().Be(0);
    }

    [Fact]
    public async Task ListGallery_returns_widgets_from_synced_repo()
    {
        await factory.SeedHouseholdMemberAsync();
        await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("widget-a", "Widget A", "1.0.0"),
            ("widget-b", "Widget B", "2.0.0"),
        });

        var response = await client.GetAsync("/api/widgets/gallery");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await response.Content.ReadFromJsonAsync<WidgetGalleryPageDto>();
        page!.TotalCount.Should().Be(2);
        page.Items.Should().HaveCount(2);
    }

    [Fact]
    public async Task ListGallery_filters_by_category()
    {
        await factory.SeedHouseholdMemberAsync();
        await SeedRepositoryAndCacheEntriesAsync(new (string id, string name, string version, string? category)[]
        {
            ("energy-flow", "Energy Flow", "1.0.0", "Energy"),
            ("device-ctrl", "Device Control", "1.0.0", "Device Controls"),
        });

        var response = await client.GetAsync("/api/widgets/gallery?category=Energy");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await response.Content.ReadFromJsonAsync<WidgetGalleryPageDto>();
        page!.Items.Should().ContainSingle(i => i.WidgetId == "energy-flow");
    }

    [Fact]
    public async Task ListGallery_filters_by_search_term_case_insensitive()
    {
        await factory.SeedHouseholdMemberAsync();
        await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("energy-flow", "Energy Flow Sankey", "1.0.0"),
            ("presence", "Presence Heatmap", "1.0.0"),
        });

        var response = await client.GetAsync("/api/widgets/gallery?search=SANKEY");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await response.Content.ReadFromJsonAsync<WidgetGalleryPageDto>();
        page!.Items.Should().ContainSingle(i => i.WidgetId == "energy-flow");
    }

    [Fact]
    public async Task ListGallery_server_side_pagination_returns_correct_page()
    {
        await factory.SeedHouseholdMemberAsync();

        await SeedRepositoryAndCacheEntriesAsync(
            Enumerable.Range(1, 5)
                .Select(i => ($"widget-{i}", $"Widget {i}", "1.0.0"))
                .ToArray());

        var response = await client.GetAsync("/api/widgets/gallery?page=2&pageSize=2");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await response.Content.ReadFromJsonAsync<WidgetGalleryPageDto>();
        page!.TotalCount.Should().Be(5);
        page.Items.Should().HaveCount(2);
        page.Page.Should().Be(2);
        page.PageSize.Should().Be(2);
    }

    [Fact]
    public async Task GetDetail_returns_full_widget_detail()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("energy-flow", "Energy Flow", "1.2.0"),
        });

        var response = await client.GetAsync($"/api/widgets/gallery/{repoId}/energy-flow");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await response.Content.ReadFromJsonAsync<WidgetGalleryDetailDto>();
        detail.Should().NotBeNull();
        detail!.WidgetId.Should().Be("energy-flow");
        detail.Version.Should().Be("1.2.0");
        detail.ManifestJson.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task GetDetail_returns_404_for_unknown_widget()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync($"/api/widgets/gallery/{Guid.NewGuid()}/nonexistent");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CreatePreviewSession_returns_session_with_expiry()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("preview-widget", "Preview Widget", "1.0.0"),
        });

        var response = await client.PostAsync($"/api/widgets/gallery/{repoId}/preview-widget/preview", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var session = await response.Content.ReadFromJsonAsync<WidgetPreviewSessionDto>();
        session.Should().NotBeNull();
        session!.SessionId.Should().NotBe(Guid.Empty);
        session.RepositoryId.Should().Be(repoId);
        session.WidgetId.Should().Be("preview-widget");
        session.ExpiresUtc.Should().BeAfter(session.CreatedUtc);
    }

    [Fact]
    public async Task EndPreviewSession_removes_session()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("preview-widget", "Preview Widget", "1.0.0"),
        });

        var createResponse = await client.PostAsync($"/api/widgets/gallery/{repoId}/preview-widget/preview", null);
        var session = await createResponse.Content.ReadFromJsonAsync<WidgetPreviewSessionDto>();
        session.Should().NotBeNull();

        var deleteResponse = await client.DeleteAsync($"/api/widgets/gallery/preview/{session!.SessionId}");

        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_preview_session_created_on_one_host_is_served_by_another()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("preview-widget", "Preview Widget", "1.0.0"),
        });
        var fileRoute = "files/widgets/preview-widget/widget.js";

        var createResponse = await client.PostAsync($"/api/widgets/gallery/{repoId}/preview-widget/preview", null);
        var session = await createResponse.Content.ReadFromJsonAsync<WidgetPreviewSessionDto>();

        await using var hostB = factory.WithWebHostBuilder(_ => { });
        using var clientB = hostB.CreateClient();
        var served = await clientB.GetAsync($"/api/widgets/preview/{session!.SessionId}/{fileRoute}");

        served.StatusCode.Should().Be(HttpStatusCode.OK, "host B must find the session host A created");
        (await served.Content.ReadAsStringAsync()).Should().Be("// widget: preview-widget");
    }

    [Fact]
    public async Task PreviewSession_does_not_create_WidgetInstallation_row()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("preview-widget", "Preview Widget", "1.0.0"),
        });

        var beforeCount = await GetInstallationCountAsync();

        var createResponse = await client.PostAsync($"/api/widgets/gallery/{repoId}/preview-widget/preview", null);
        var session = await createResponse.Content.ReadFromJsonAsync<WidgetPreviewSessionDto>();

        var bundleResponse = await client.GetAsync(
            $"/api/widgets/{repoId}/preview-widget/runtime?previewMode=true&sessionId={session!.SessionId}");

        var afterCount = await GetInstallationCountAsync();

        afterCount.Should().Be(beforeCount,
            because: "preview mode must never create a WidgetInstallation row");
    }

    [Fact]
    public async Task InstallWidget_creates_WidgetInstallation_row()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("install-me", "Installable Widget", "1.0.0"),
        });

        var before = await GetInstallationCountAsync();

        var response = await client.PostAsync($"/api/widgets/gallery/{repoId}/install-me/install", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetInstallationCountAsync()).Should().Be(before + 1);
    }

    [Fact]
    public async Task GetInstalled_returns_installed_widgets()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("my-widget", "My Widget", "2.0.0"),
        });

        await client.PostAsync($"/api/widgets/gallery/{repoId}/my-widget/install", null);

        var response = await client.GetAsync("/api/widgets/installed");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var installed = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<WidgetGalleryInstalledDto>>();
        installed.Should().NotBeNull();
        installed!.Should().ContainSingle(i => i.WidgetId == "my-widget");
    }

    [Fact]
    public async Task Another_widget_installer_lists_checks_and_uninstalls_an_installation_they_did_not_make()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("first-admins-widget", "First Admin's Widget", "1.0.0"),
        });
        await client.PostAsync($"/api/widgets/gallery/{repoId}/first-admins-widget/install", null);

        TestAuthHandler.UserId = Guid.NewGuid();
        TestAuthHandler.UserName = "second-admin";

        var installed = await client.GetFromJsonAsync<IReadOnlyCollection<WidgetGalleryInstalledDto>>("/api/widgets/installed");
        var installationId = installed!.Single(i => i.WidgetId == "first-admins-widget").InstallationId;
        var checkResponse = await client.PostAsync($"/api/widgets/installed/{installationId}/check-updates", null);
        var uninstallResponse = await client.DeleteAsync($"/api/widgets/installed/{installationId}");

        checkResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        uninstallResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<IReadOnlyCollection<WidgetGalleryInstalledDto>>("/api/widgets/installed"))
            .Should().NotContain(i => i.InstallationId == installationId);
    }

    [Fact]
    public async Task A_dashboard_editor_who_may_not_install_widgets_reads_the_installed_widget_choices()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("light-group", "Room Light Group", "1.0.0"),
        });
        await client.PostAsync($"/api/widgets/gallery/{repoId}/light-group/install", null);

        TestAuthHandler.UserId = Guid.NewGuid();
        TestAuthHandler.UserName = "family-member";
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WidgetsInstall);
        var choicesResponse = await client.GetAsync("/api/widgets/installed/choices");
        var installedResponse = await client.GetAsync("/api/widgets/installed");

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.DashboardsEdit);
        var nonEditorResponse = await client.GetAsync("/api/widgets/installed/choices");

        choicesResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await choicesResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<InstalledWidgetChoiceDto>>())
            .Should().ContainSingle(c => c.WidgetId == "light-group" && c.DisplayName == "Room Light Group");
        installedResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        nonEditorResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task CheckForUpdates_returns_has_update_false_when_on_latest_version()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("up-to-date-widget", "Up-to-date Widget", "3.0.0"),
        });

        await client.PostAsync($"/api/widgets/gallery/{repoId}/up-to-date-widget/install", null);

        var installedResponse = await client.GetAsync("/api/widgets/installed");
        var installed = await installedResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<WidgetGalleryInstalledDto>>();
        var installationId = installed!.First(i => i.WidgetId == "up-to-date-widget").InstallationId;

        var response = await client.PostAsync($"/api/widgets/installed/{installationId}/check-updates", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<WidgetGalleryUpdateCheckDto>();
        result.Should().NotBeNull();
        result!.HasUpdate.Should().BeFalse();
        result.LatestVersion.Should().Be("3.0.0");
    }

    [Fact]
    public async Task CreatePreviewSession_returns_403_without_widgets_install_permission()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WidgetsInstall);
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("gated-widget", "Gated Widget", "1.0.0"),
        });

        var response = await client.PostAsync($"/api/widgets/gallery/{repoId}/gated-widget/preview", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task InstallWidget_returns_403_without_widgets_install_permission()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WidgetsInstall);
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("gated-widget", "Gated Widget", "1.0.0"),
        });

        var response = await client.PostAsync($"/api/widgets/gallery/{repoId}/gated-widget/install", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Updating_an_installation_is_refused_without_widgets_install_permission()
    {
        await factory.SeedHouseholdMemberAsync();
        var installationId = await InstallAsync("update-gated");
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WidgetsInstall);

        var response = await client.PostAsync($"/api/widgets/installed/{installationId}/update", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Updating_an_installation_a_widget_installer_holds_reaches_the_update()
    {
        await factory.SeedHouseholdMemberAsync();
        var installationId = await InstallAsync("update-allowed");

        var response = await client.PostAsync($"/api/widgets/installed/{installationId}/update", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, "the installation already runs the listed release");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("errorCode").GetString().Should().Be(WidgetUpdateRefusedException.UpToDateCode);
    }

    [Fact]
    public async Task Browsing_the_gallery_writes_no_audit_row()
    {
        var browsingUserId = Guid.NewGuid();
        TestAuthHandler.UserId = browsingUserId;
        await factory.SeedHouseholdMemberAsync();

        for (var i = 0; i < 3; i++)
        {
            await client.GetAsync("/api/widgets/gallery");
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.AuditEntries.AsNoTracking().CountAsync(e => e.UserId == browsingUserId)).Should().Be(0);
    }

    [PerformanceFact]
    [Trait("Category", "perf")]
    public async Task ListGallery_completes_in_under_200ms_for_large_catalog()
    {
        await factory.SeedHouseholdMemberAsync();

        await SeedRepositoryAndCacheEntriesAsync(
            Enumerable.Range(1, 30).Select(i => ($"widget-a{i}", $"Widget A{i}", "1.0.0")).ToArray());
        await SeedRepositoryAndCacheEntriesAsync(
            Enumerable.Range(1, 30).Select(i => ($"widget-b{i}", $"Widget B{i}", "1.0.0")).ToArray());

        (await client.GetAsync("/api/widgets/gallery")).StatusCode.Should().Be(HttpStatusCode.OK);

        var sw = Stopwatch.StartNew();
        var response = await client.GetAsync("/api/widgets/gallery");
        sw.Stop();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        sw.ElapsedMilliseconds.Should().BeLessThan(200,
            because: "GET /gallery for a large catalog must complete in under 200ms");
    }

    [Fact]
    public async Task BundleEndpoint_without_previewMode_serves_installed_widget_normally()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[]
        {
            ("compat-widget", "Compat Widget", "1.0.0"),
        });

        await client.PostAsync($"/api/widgets/gallery/{repoId}/compat-widget/install", null);

        var installedResponse = await client.GetAsync("/api/widgets/installed");
        var installed = await installedResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<WidgetGalleryInstalledDto>>();
        var installationId = installed!.First(i => i.WidgetId == "compat-widget").InstallationId;

        var runtimeResponse = await client.GetAsync($"/api/widgets/{installationId}/runtime");

        runtimeResponse.StatusCode.Should().NotBe(HttpStatusCode.InternalServerError,
            because: "omitting previewMode must not break the existing behaviour");
    }

    private async Task<Guid> InstallAsync(string widgetId)
    {
        var (repoId, _) = await SeedRepositoryAndCacheEntriesAsync(new[] { (widgetId, widgetId, "1.0.0") });
        using var install = await client.PostAsync($"/api/widgets/gallery/{repoId}/{widgetId}/install", null);
        install.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await install.Content.ReadFromJsonAsync<WidgetInstallationDto>())!.Id;
    }

    private async Task<int> GetInstallationCountAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WidgetInstallations.AsNoTracking().CountAsync();
    }

    private async Task<(Guid RepositoryId, Guid[] CacheEntryIds)> SeedRepositoryAndCacheEntriesAsync(
        (string id, string name, string version)[] widgets,
        string? category = null)
    {
        return await SeedRepositoryAndCacheEntriesAsync(
            widgets.Select(w => (w.id, w.name, w.version, category)).ToArray());
    }

    private async Task<(Guid RepositoryId, Guid[] CacheEntryIds)> SeedRepositoryAndCacheEntriesAsync(
        (string id, string name, string version, string? category)[] widgets)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var storageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
        var widgetStore = storageProvider.ForCore("widgets");

        var repo = new WidgetRepository(
            Guid.NewGuid(),
            $"Test Repo {Guid.NewGuid():N}",
            "https://github.com/test/widgets",
            "main",
            string.Empty,
            null,
            enabled: true,
            WidgetTrustLevel.Community,
            TestAuthHandler.UserId,
            DateTimeOffset.UtcNow);
        db.WidgetRepositories.Add(repo);

        var entryIds = new List<Guid>();

        foreach (var (id, name, version, cat) in widgets)
        {
            var jsContent = $"// widget: {id}";
            var manifestEntry = new WidgetManifestEntry(
                id,
                name,
                version,
                $"widgets/{id}/widget.json",
                new[] { $"widgets/{id}/widget.js" },
                Sha256(jsContent));

            var contentJson = cat != null
                ? JsonSerializer.Serialize(new { category = cat, id, displayName = name })
                : JsonSerializer.Serialize(new { id, displayName = name });

            var cacheEntry = new WidgetCacheEntry(
                Guid.NewGuid(),
                repo.Id,
                id,
                version,
                manifestEntry.Checksum,
                false,
                DateTimeOffset.UtcNow);
            db.WidgetCacheEntries.Add(cacheEntry);

            entryIds.Add(cacheEntry.Id);

            await db.SaveChangesAsync();

            await widgetStore.PutBytesAsync(cacheEntry.ManifestKey, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestEntry)));
            await widgetStore.PutBytesAsync(cacheEntry.ContentKey, Encoding.UTF8.GetBytes(contentJson));
            await widgetStore.PutBytesAsync(cacheEntry.CacheFileKeyPrefix + $"widgets/{id}/widget.js", Encoding.UTF8.GetBytes(jsContent));
        }

        await db.SaveChangesAsync();
        return (repo.Id, entryIds.ToArray());
    }

    private static string Sha256(string content)
    {
        using var sha256 = SHA256.Create();
        var hashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(content));
        return "sha256:" + Convert.ToHexString(hashBytes).ToLowerInvariant();
    }
}
