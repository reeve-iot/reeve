using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WidgetApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WidgetApiTests(ReeveApiFactory factory)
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
    public async Task GetRepositories_returns_no_repository_by_default()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/widgets/repositories");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<WidgetRepositoryDto>>();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task AddRepository_creates_repository_successfully()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new AddWidgetRepositoryRequest(
            "Test Repo",
            "https://github.com/test/widgets",
            "main",
            "Community",
            Provider: "Release");

        var response = await client.PostAsJsonAsync("/api/widgets/repositories", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<WidgetRepositoryDto>();
        created.Should().NotBeNull();
        created!.Name.Should().Be("Test Repo");
        created.Url.Should().Be("https://github.com/test/widgets");
        created.Branch.Should().Be("main");
        created.TrustLevel.Should().Be("Community");
        created.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task AddRepository_rejects_an_unknown_provider()
    {
        await factory.SeedHouseholdMemberAsync();
        var response = await client.PostAsJsonAsync("/api/widgets/repositories",
            new AddWidgetRepositoryRequest("Unknown Repo", "https://github.com/test/widgets", "main", "Community", Provider: "Subversion"));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AddRepository_accepts_release_source()
    {
        await factory.SeedHouseholdMemberAsync();
        var response = await client.PostAsJsonAsync("/api/widgets/repositories",
            new AddWidgetRepositoryRequest("Release Widget", "https://github.com/acme/clock", "main", "Community", Provider: "Release"));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<WidgetRepositoryDto>();
        created!.Provider.Should().Be("Release");
    }

    [Fact]
    public async Task InstallWidget_copies_files_to_installations()
    {
        await factory.SeedHouseholdMemberAsync();
        var jsContent = "console.log('installed');";
        var (repoId, cacheEntryId) = await SeedRepositoryAndCacheEntryAsync("test-widget", "1.1.0", jsContent);

        var installResponse = await client.PostAsync($"/api/widgets/{repoId}/test-widget/install", null);
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var installation = await installResponse.Content.ReadFromJsonAsync<WidgetInstallationDto>();

        installation.Should().NotBeNull();
        installation!.WidgetId.Should().Be("test-widget");
        installation.InstalledVersion.Should().Be("1.1.0");

        var jsFileResponse = await client.GetAsync($"/api/widgets/installed/{installation.Id}/files/widget.js");
        jsFileResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var servedJs = await jsFileResponse.Content.ReadAsStringAsync();
        servedJs.Should().Be(jsContent);

        jsFileResponse.Content.Headers.ContentDisposition.Should().BeNull();
        jsFileResponse.Content.Headers.ContentType!.MediaType.Should().Be("application/javascript");
    }

    [Fact]
    public async Task DeleteRepository_with_an_installed_widget_is_refused_and_keeps_it_served()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync("kept-widget", "1.0.0", "console.log('kept');");
        var installResponse = await client.PostAsync($"/api/widgets/{repoId}/kept-widget/install", null);
        var installation = await installResponse.Content.ReadFromJsonAsync<WidgetInstallationDto>();

        var response = await client.DeleteAsync($"/api/widgets/repositories/{repoId}");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("kept-widget");
        var file = await client.GetAsync($"/api/widgets/installed/{installation!.Id}/files/widget.js");
        file.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Installed_runtime_inlines_the_bundle_instead_of_fetching_it_as_a_subresource()
    {
        await factory.SeedHouseholdMemberAsync();
        var jsContent = "console.log('inlined');";
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync("inline-widget", "1.0.0", jsContent);

        var installResponse = await client.PostAsync($"/api/widgets/{repoId}/inline-widget/install", null);
        var installation = await installResponse.Content.ReadFromJsonAsync<WidgetInstallationDto>();

        var runtimeResponse = await client.GetAsync($"/api/widgets/installed/{installation!.Id}/runtime.html");
        runtimeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await runtimeResponse.Content.ReadAsStringAsync();

        html.Should().Contain(jsContent);
        html.Should().NotContain($"/api/widgets/installed/{installation.Id}/files/");

        var csp = runtimeResponse.Headers.GetValues("Content-Security-Policy").Single();
        var expectedHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(jsContent)));
        csp.Should().Contain($"'sha256-{expectedHash}'");
        var scriptSrc = csp.Split(';').Single(d => d.TrimStart().StartsWith("script-src", StringComparison.Ordinal));
        scriptSrc.Should().NotContain("unsafe-inline");
    }

    [Fact]
    public async Task Widget_install_permission_is_enforced()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WidgetsInstall);

        var catalogResponse = await client.GetAsync("/api/widgets/catalog");
        var installResponse = await client.PostAsync($"/api/widgets/{Guid.NewGuid()}/test-widget/install", null);
        var uninstallResponse = await client.DeleteAsync($"/api/widgets/installed/{Guid.NewGuid()}");
        var updatesResponse = await client.GetAsync("/api/widgets/updates");

        catalogResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        installResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        uninstallResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        updatesResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task An_installed_widget_is_served_to_a_viewer_who_neither_installed_it_nor_may_install_widgets()
    {
        await factory.SeedHouseholdMemberAsync();
        var jsContent = "console.log('shared');";
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync("shared-widget", "1.0.0", jsContent);

        var installResponse = await client.PostAsync($"/api/widgets/{repoId}/shared-widget/install", null);
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var installation = await installResponse.Content.ReadFromJsonAsync<WidgetInstallationDto>();

        TestAuthHandler.UserId = Guid.NewGuid();
        TestAuthHandler.UserName = "dashboard-viewer";
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WidgetsInstall);

        var manifestResponse = await client.GetAsync($"/api/widgets/installed/{installation!.Id}/manifest");
        var runtimeResponse = await client.GetAsync($"/api/widgets/installed/{installation.Id}/runtime.html");
        var fileResponse = await client.GetAsync($"/api/widgets/installed/{installation.Id}/files/widget.js");
        var uninstallResponse = await client.DeleteAsync($"/api/widgets/installed/{installation.Id}");
        var unknownManifestResponse = await client.GetAsync($"/api/widgets/installed/{Guid.NewGuid()}/manifest");

        manifestResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonElement.Parse(await manifestResponse.Content.ReadAsStringAsync()).GetProperty("id").GetString()
            .Should().Be("shared-widget");
        runtimeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await runtimeResponse.Content.ReadAsStringAsync()).Should().Contain(jsContent);
        fileResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        uninstallResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        unknownManifestResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_installed_widget_is_not_served_anonymously()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync("private-widget", "1.0.0");
        var installResponse = await client.PostAsync($"/api/widgets/{repoId}/private-widget/install", null);
        var installation = await installResponse.Content.ReadFromJsonAsync<WidgetInstallationDto>();

        TestAuthHandler.UserId = Guid.Empty;

        var manifestResponse = await client.GetAsync($"/api/widgets/installed/{installation!.Id}/manifest");
        var runtimeResponse = await client.GetAsync($"/api/widgets/installed/{installation.Id}/runtime.html");

        manifestResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        runtimeResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private async Task<(Guid RepositoryId, Guid CacheEntryId)> SeedRepositoryAndCacheEntryAsync(
        string widgetId,
        string version,
        string jsContent = "console.log('test');")
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var storageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
        var widgetStore = storageProvider.ForCore("widgets");

        var repo = new WidgetRepository(
            Guid.NewGuid(),
            "Manual Repo",
            "https://github.com/manual/widgets",
            "main",
            "/",
            null,
            true,
            WidgetTrustLevel.Community,
            defaultUserId,
            DateTimeOffset.UtcNow);
        dbContext.WidgetRepositories.Add(repo);

        var manifestEntry = new WidgetManifestEntry(
            widgetId,
            widgetId,
            version,
            "widget.json",
            new[] { "widget.js" },
            Sha256(jsContent));

        var cacheEntry = new WidgetCacheEntry(
            Guid.NewGuid(),
            repo.Id,
            widgetId,
            version,
            manifestEntry.Checksum,
            false,
            DateTimeOffset.UtcNow);
        dbContext.WidgetCacheEntries.Add(cacheEntry);

        await dbContext.SaveChangesAsync();

        await widgetStore.PutBytesAsync(cacheEntry.ManifestKey, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestEntry)));
        await widgetStore.PutBytesAsync(cacheEntry.ContentKey, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id = widgetId, version, displayName = widgetId, entry = "widget.js" })));
        await widgetStore.PutBytesAsync(cacheEntry.CacheFileKeyPrefix + "widget.js", Encoding.UTF8.GetBytes(jsContent));

        return (repo.Id, cacheEntry.Id);
    }

    private static string BuildManifestJson(params (string id, string name, string version, string manifestPath, string checksum, string[] bundles)[] widgets)
    {
        var manifest = new
        {
            schemaVersion = 1,
            widgets = widgets.Select(w => new
            {
                id = w.id,
                name = w.name,
                version = w.version,
                manifestFile = w.manifestPath,
                bundleFiles = w.bundles,
                checksum = w.checksum
            }).ToArray()
        };
        return JsonSerializer.Serialize(manifest);
    }

    private static string Sha256(string content)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return "sha256:" + Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    private static string Sha256Combined(params string[] contents)
    {
        using var sha256 = SHA256.Create();
        foreach (var content in contents)
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            sha256.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }

        sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return "sha256:" + Convert.ToHexString(sha256.Hash!).ToLowerInvariant();
    }

    private static HttpResponseMessage JsonResponse(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };
}
