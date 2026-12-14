using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.TestHost;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed partial class PluginRepositoriesApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    private const string FactoryDeclaredPluginTypeId = "hello-world";

    private readonly string fixturePluginTypeId = $"repositories-hello-world-{Guid.NewGuid():N}";

    private static readonly TimeSpan InstanceStart = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan PoolStart = TimeSpan.FromSeconds(60);

    public PluginRepositoriesApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    private ConnectedDefaultPool? defaultPool;

    public void Dispose()
    {
        defaultPool?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
        factory.GitHubHttpResponder = null;
    }

    private async Task<AuditEntry?> IdentityMismatchAuditAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.AuditEntries
            .Where(a => a.EventType == "plugin.load.identity_mismatch")
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync();
    }

    private async Task<bool> RejectedAuditExistsAsync(string pluginTypeId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rejected = await db.AuditEntries
            .Where(a => a.EventType == "plugin.load.rejected")
            .Select(a => a.MetadataJson)
            .ToListAsync();
        return rejected.Any(metadata => metadata is not null && metadata.Contains(pluginTypeId, StringComparison.Ordinal));
    }

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + InstanceStart;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
                return true;
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        return await condition();
    }

    private async Task<Guid> SeedAdministratorAsync(string userName = "plugin-repo-admin")
    {
        var adminId = await factory.CreateUserAsync(userName, SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminId;
        return adminId;
    }

    [Fact]
    public async Task GetRepositories_ReturnsEmptyList()
    {
        await SeedAdministratorAsync();

        var response = await client.GetAsync("/api/plugins/repositories");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<PluginRepositoryDto>>();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task AddRepository_CreatesRepositorySuccessfully()
    {
        await SeedAdministratorAsync();
        var request = new AddPluginRepositoryRequest(
            "octocat/Hello-World",
            "Hello World Plugins",
            "A test plugin repository");

        var response = await client.PostAsJsonAsync("/api/plugins/repositories", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<PluginRepositoryDto>();
        created.Should().NotBeNull();
        created!.Slug.Should().Be("octocat/Hello-World");
        created.DisplayName.Should().Be("Hello World Plugins");
        created.Description.Should().Be("A test plugin repository");
        created.IsEnabled.Should().BeTrue();
    }

    [Theory]
    [InlineData("not-a-valid-slug")]
    [InlineData("too/many/slashes")]
    [InlineData("/leading-slash")]
    [InlineData("trailing-slash/")]
    public async Task AddRepository_RejectsInvalidSlug(string slug)
    {
        await SeedAdministratorAsync();
        var request = new AddPluginRepositoryRequest(slug, "Display", null);

        var response = await client.PostAsJsonAsync("/api/plugins/repositories", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AddRepository_AcceptsGitLabSource()
    {
        await SeedAdministratorAsync();
        var request = new AddPluginRepositoryRequest("gitlab.com/acme/reeve-foo", "GL Plugin", null, Provider: "GitLab");

        var response = await client.PostAsJsonAsync("/api/plugins/repositories", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<PluginRepositoryDto>();
        created!.Provider.Should().Be("GitLab");
    }

    [Fact]
    public async Task AddRepository_RejectsGitLabHostNotOnAllowlist()
    {
        await SeedAdministratorAsync();
        var request = new AddPluginRepositoryRequest("evil.example.org/acme/foo", "Bad", null, Provider: "GitLab");

        var response = await client.PostAsJsonAsync("/api/plugins/repositories", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AddRepository_RejectsDuplicateSlug()
    {
        await SeedAdministratorAsync();
        var request = new AddPluginRepositoryRequest("octocat/Hello-World", "Hello World", null);

        var response1 = await client.PostAsJsonAsync("/api/plugins/repositories", request);
        response1.StatusCode.Should().Be(HttpStatusCode.Created);

        var response2 = await client.PostAsJsonAsync("/api/plugins/repositories", request);
        response2.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task DeleteRepository_RemovesRepositoryAndCascadesToReleases()
    {
        await SeedAdministratorAsync();

        var addResp = await client.PostAsJsonAsync("/api/plugins/repositories",
            new AddPluginRepositoryRequest("octocat/Hello-World", "Test", null));
        var repo = await addResp.Content.ReadFromJsonAsync<PluginRepositoryDto>();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
            var manifest = CreateValidManifest("00000000000000000000000000000000000000000000000000000000000000aa");
            var release = new PluginRepositoryRelease(
                Guid.NewGuid(),
                repo!.Id,
                "1.0.0",
                clock.UtcNow,
                manifest,
                $"https://github.com/octocat/Hello-World/releases/download/v1.0.0/{HelloWorldManifest.DllAssetName}",
                "00000000000000000000000000000000000000000000000000000000000000aa",
                isYanked: false,
                clock.UtcNow);
            db.PluginRepositoryReleases.Add(release);
            await db.SaveChangesAsync();
        }

        var deleteResp = await client.DeleteAsync($"/api/plugins/repositories/{repo!.Id}");
        deleteResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var listResp = await client.GetAsync("/api/plugins/repositories");
        var list = await listResp.Content.ReadFromJsonAsync<IReadOnlyCollection<PluginRepositoryDto>>();
        list.Should().BeEmpty();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var releases = await db.PluginRepositoryReleases
                .Where(r => r.RepositoryId == repo!.Id)
                .ToListAsync();
            releases.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task SyncRepository_ReturnsForbiddenWithoutPermission()
    {
        await SeedAdministratorAsync();
        var repoId = Guid.NewGuid();

        var unauthorized = Guid.NewGuid();
        await factory.CreateUserWithoutRolesAsync(unauthorized, "no-role-user");
        TestAuthHandler.UserId = unauthorized;

        var response = await client.PostAsync($"/api/plugins/repositories/{repoId}/sync", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task SyncRepository_ReturnNotFoundForNonexistentRepo()
    {
        await SeedAdministratorAsync();
        var repoId = Guid.NewGuid();

        var response = await client.PostAsync($"/api/plugins/repositories/{repoId}/sync", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RateLimiter_FirstSyncIsNotBlocked()
    {
        await SeedAdministratorAsync();
        var addResp = await client.PostAsJsonAsync("/api/plugins/repositories",
            new AddPluginRepositoryRequest("octocat/Hello-World", "Test", null));
        var repo = await addResp.Content.ReadFromJsonAsync<PluginRepositoryDto>();

        factory.GitHubHttpResponder = (req, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
                RequestMessage = req,
            };
            return Task.FromResult(resp);
        };

        var response = await client.PostAsync($"/api/plugins/repositories/{repo!.Id}/sync", null);
        response.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task AllEndpoints_ReturnForbiddenForUnauthorizedUser()
    {
        await SeedAdministratorAsync();

        var unauthorizedUserId = Guid.NewGuid();
        await factory.CreateUserWithoutRolesAsync(unauthorizedUserId, "unauthorized");
        TestAuthHandler.UserId = unauthorizedUserId;

        var listResp = await client.GetAsync("/api/plugins/repositories");
        listResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var addResp = await client.PostAsJsonAsync("/api/plugins/repositories",
            new AddPluginRepositoryRequest("octocat/Hello-World", "Test", null));
        addResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var syncResp = await client.PostAsync($"/api/plugins/repositories/{Guid.NewGuid()}/sync", null);
        syncResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var releasesResp = await client.GetAsync($"/api/plugins/repositories/{Guid.NewGuid()}/releases");
        releasesResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var installResp = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{Guid.NewGuid()}/install",
            new InstallPluginFromRepositoryRequest("1.0.0", "Whatever", true));
        installResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task InstallRepository_DownloadsAsset_CreatesNoInstance_AndAuditsAgainstTheRelease()
    {
        await SeedAdministratorAsync();

        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(useCorrectSha256: true);
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Hello World Instance", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var result = await response.Content.ReadFromJsonAsync<InstallPluginFromRepositoryResponse>();
        result.Should().NotBeNull();
        result!.PluginTypeId.Should().Be(fixturePluginTypeId);
        result.Version.Should().Be(version);
        result.AssemblyPath.Should().EndWith(HelloWorldManifest.DllAssetName);

        File.Exists(result.AssemblyPath).Should().BeTrue();
        var written = await File.ReadAllBytesAsync(result.AssemblyPath);
        written.Should().BeEquivalentTo(dllBytes);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        (await db.PluginInstances.AsNoTracking().AnyAsync(p => p.PluginTypeId == fixturePluginTypeId))
            .Should().BeFalse("install leaves the installation record, not a running instance");

        var releaseId = await db.PluginRepositoryReleases.AsNoTracking()
            .Where(r => r.RepositoryId == repoId && r.Version == version)
            .Select(r => r.Id)
            .SingleAsync();
        var audit = await db.AuditEntries
            .Where(a => a.EventType == "plugin.install.succeeded")
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync();
        audit.Should().NotBeNull();
        audit!.Scope.Should().Be("PluginRepositoryRelease");
        audit.Description.Should().Contain(releaseId.ToString());
    }

    [Fact]
    public async Task InstallRepository_FailsWithTamperedSha()
    {
        await SeedAdministratorAsync();

        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(useCorrectSha256: false);
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Hello World Tampered", IsEnabled: false));

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("reason").GetString().Should().Be("sha256_mismatch");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var audit = await db.AuditEntries
            .Where(a => a.EventType == "plugin.install.failed")
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync();
        audit.Should().NotBeNull();
        audit!.MetadataJson.Should().Contain("sha256_mismatch");
    }

    [Fact]
    public async Task InstallRepository_RejectsAssetThatIsNotAManagedAssembly()
    {
        await SeedAdministratorAsync();

        var garbage = Encoding.UTF8.GetBytes("#!/bin/sh\necho definitely not a dll\n");
        var (repoId, version, bytes, _) = await SeedRepoWithCustomReleaseAsync(garbage, CreateValidManifest);
        ConfigureGitHubResponderForAssetDownload(bytes);

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Garbage Install", IsEnabled: false));

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("reason").GetString().Should().Be("invalid_assembly");

        var expectedPath = Path.Combine(
            AppContext.BaseDirectory, "plugins", repoId.ToString("D"), version, HelloWorldManifest.DllAssetName);
        File.Exists(expectedPath).Should().BeFalse();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var audit = await db.AuditEntries
            .Where(a => a.EventType == "plugin.install.failed")
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync();
        audit.Should().NotBeNull();
        audit!.MetadataJson.Should().Contain("invalid_assembly");
    }

    [Fact]
    public async Task An_enabled_instance_of_a_type_the_assembly_does_not_export_faults_with_type_not_found()
    {
        const string impostorTypeId = "impostor-type";
        await SeedAdministratorAsync();
        defaultPool = await ConnectedDefaultPool.StartAsync(factory, backendOutlivesTheFact: true);

        var dllBytes = await File.ReadAllBytesAsync(HelloWorldManifest.DllPath);
        var (repoId, version, _, _) = await SeedRepoWithCustomReleaseAsync(
            dllBytes, sha => HelloWorldManifest.Json(impostorTypeId, "1.0.0", sha));
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Impostor Instance", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            "the content checks pass; nothing has been asked to start yet");

        var instanceId = await factory.CreatePluginInstanceAsync(impostorTypeId, "Impostor Instance", isEnabled: false);
        var records = factory.Services.GetRequiredService<PluginRuntimeRecords>();
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(string pluginTypeId)
        {
            var occurrences = records.Occurrences.ForType(impostorTypeId);
            if (occurrences.Any(occurrence => occurrence.Key.Subject is FaultSubject.Registration && occurrence.LatestReason.StartsWith("type_not_found: ", StringComparison.Ordinal))
                && occurrences.Any(occurrence => occurrence.Key.Subject is FaultSubject.Instance instance && instance.InstanceId == instanceId && occurrence.LatestReason.Contains("type_not_found", StringComparison.Ordinal)))
            {
                faulted.TrySetResult();
            }
        }

        records.Changed += Observe;
        try
        {
            var enable = await client.PutAsJsonAsync(
                $"/api/plugins/instances/{instanceId}/enabled", new SetPluginInstanceEnabledRequest(IsEnabled: true));
            enable.StatusCode.Should().Be(HttpStatusCode.OK);
            Observe(impostorTypeId);

            await faulted.Task.WaitAsync(PoolStart);
        }
        finally
        {
            records.Changed -= Observe;
        }

        (await WaitUntilAsync(() => RejectedAuditExistsAsync(impostorTypeId))).Should().BeTrue("the refusal of the type is audited as plugin.load.rejected");
        (await IdentityMismatchAuditAsync()).Should().BeNull("a pooled factory is described by the pool, so no loaded factory can declare another type id");
    }

    [Fact]
    public async Task EnabledInstance_OfAPluginWithANonConventionDllName_StartsSuccessfully()
    {
        await SeedAdministratorAsync();
        defaultPool = await ConnectedDefaultPool.StartAsync(factory, backendOutlivesTheFact: true);

        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(
            useCorrectSha256: true, pluginTypeId: FactoryDeclaredPluginTypeId);
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Non-Convention Start Test", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));

        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var createResponse = await client.PostAsJsonAsync(
            "/api/plugins/instances",
            new CreatePluginInstanceRequest(
                FactoryDeclaredPluginTypeId, "Non-Convention Start Test", IsEnabled: true,
                new Dictionary<string, string>()));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created,
            $"the installed type must be addable: {await createResponse.Content.ReadAsStringAsync()}");
        var created = await createResponse.Content.ReadFromJsonAsync<PluginInstanceResponse>();

        var pluginManager = factory.Services.GetRequiredService<IPluginInstanceManager>();
        (await WaitUntilAsync(() => Task.FromResult(pluginManager.GetPlugin(created!.Id) is not null))).Should().BeTrue(
            "HelloWorldPlugin.dll declares 'hello-world' matching the manifest pluginTypeId; " +
            "manifest-driven resolution and the identity guard must both pass, and StartAsync must succeed");

        var health = pluginManager.GetHealth(created!.Id);
        health.Status.Should().NotBe(PluginHealthStatus.Faulted,
            "a successfully started instance must not be in the faulted state");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var mismatchAudit = await db.AuditEntries
            .Where(a => a.EventType == "plugin.load.identity_mismatch")
            .FirstOrDefaultAsync();
        mismatchAudit.Should().BeNull(
            "the identity guard must not fire when factory.PluginTypeId == manifest pluginTypeId");

        var releaseId = await db.PluginRepositoryReleases.AsNoTracking()
            .Where(r => r.RepositoryId == repoId && r.Version == version)
            .Select(r => r.Id)
            .SingleAsync();
        var installAudit = await db.AuditEntries
            .Where(a => a.EventType == "plugin.install.succeeded")
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync();
        installAudit.Should().NotBeNull();
        installAudit!.Description.Should().Contain(releaseId.ToString());
    }

    [Fact]
    public async Task Native_type_update_starts_enabled_sibling_when_disabled_target_is_selected()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes, sha) = await SeedRepoWithReleaseAsync(
            useCorrectSha256: true, pluginTypeId: FactoryDeclaredPluginTypeId);
        ConfigureGitHubResponderForAssetDownload(dllBytes);
        var installed = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Native update", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));
        installed.StatusCode.Should().Be(HttpStatusCode.Created, await installed.Content.ReadAsStringAsync());

        var enabledSiblingId = Guid.NewGuid();
        var disabledTargetId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
            db.PluginInstances.AddRange(
                new PluginInstance(enabledSiblingId, FactoryDeclaredPluginTypeId, "Enabled sibling", true, now),
                new PluginInstance(disabledTargetId, FactoryDeclaredPluginTypeId, "Disabled target", false, now.AddSeconds(1)));
            var secondVersion = "1.1.0";
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, secondVersion,
                now, CreateManifestFor(FactoryDeclaredPluginTypeId, sha, secondVersion),
                $"https://github.com/octocat/test/releases/download/v{secondVersion}/{HelloWorldManifest.DllAssetName}",
                sha, isYanked: false, now));
            await db.SaveChangesAsync();
        }

        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetRunningInstanceIds(FactoryDeclaredPluginTypeId).Returns(Array.Empty<Guid>());
        manager.StartInstanceWithResultAsync(enabledSiblingId, Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok("1.1.0"));
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPluginInstanceManager>();
            services.AddSingleton(manager);

            services.RemoveAll<IPluginTypeCatchUp>();
            services.AddSingleton(Substitute.For<IPluginTypeCatchUp>());
        }));
        using var updateClient = host.CreateClient();
        var updated = await updateClient.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.1.0", "Native update", InstanceId: disabledTargetId,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));

        updated.StatusCode.Should().Be(HttpStatusCode.Created, await updated.Content.ReadAsStringAsync());
        await manager.Received(1).StartInstanceWithResultAsync(enabledSiblingId, Arg.Any<CancellationToken>());
        await manager.DidNotReceive().StartInstanceWithResultAsync(disabledTargetId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InstallRepository_WritesManifestFileIntoInstallDirectory()
    {
        await SeedAdministratorAsync();

        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(useCorrectSha256: true);
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Manifest Persist Check", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var result = await response.Content.ReadFromJsonAsync<InstallPluginFromRepositoryResponse>();

        var manifestPath = Path.Combine(
            Path.GetDirectoryName(result!.AssemblyPath)!, "reeve-plugin.json");
        File.Exists(manifestPath).Should().BeTrue();

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
        doc.RootElement.GetProperty("pluginTypeId").GetString().Should().Be(fixturePluginTypeId);
        doc.RootElement.GetProperty("dllAssetName").GetString().Should().Be(HelloWorldManifest.DllAssetName);
    }

    [Fact]
    public async Task InstallRepository_FailsBeforeNetworkOnUntrustedHost_AndEmitsAudit()
    {
        await SeedAdministratorAsync();

        var outboundRequests = new List<HttpRequestMessage>();
        factory.GitHubHttpResponder = (request, _) =>
        {
            outboundRequests.Add(request);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)599)
            {
                RequestMessage = request,
                Content = new StringContent("Untrusted-host pre-flight check did not fire."),
            });
        };

        const string poisonedUrl = "https://internal.svc.cluster.local/secret";
        var repoId = Guid.NewGuid();
        const string version = "1.0.0";
        const string declaredSha = "00000000000000000000000000000000000000000000000000000000000000aa";

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

            db.PluginRepositories.Add(new PluginRepository(
                repoId, "octocat/poisoned", "Poisoned repo", null, true, PluginRepositoryProvider.GitHub,
                TestAuthHandler.UserId, clock.UtcNow));

            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(),
                repoId,
                version,
                clock.UtcNow,
                CreateValidManifest(declaredSha),
                poisonedUrl,
                declaredSha,
                isYanked: false,
                clock.UtcNow));

            await db.SaveChangesAsync();
        }

        var pluginsRoot = Path.Combine(AppContext.BaseDirectory, "plugins");
        var repoPluginsDir = Path.Combine(pluginsRoot, repoId.ToString("D"));

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Should Never Install", IsEnabled: false));

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("reason").GetString().Should().Be("untrusted_host");

        outboundRequests.Should().BeEmpty(
            "untrusted_host must be detected before any outbound HTTP call is issued");

        if (Directory.Exists(repoPluginsDir))
        {
            Directory.EnumerateFiles(repoPluginsDir, "*", SearchOption.AllDirectories)
                .Should().BeEmpty("install path must abort before writing any plugin asset to disk");
        }

        using var auditScope = factory.Services.CreateScope();
        var auditDb = auditScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var audit = await auditDb.AuditEntries
            .Where(a => a.EventType == "plugin.install.failed")
            .OrderByDescending(a => a.CreatedAtUtc)
            .FirstOrDefaultAsync();
        audit.Should().NotBeNull();
        audit!.MetadataJson.Should().Contain("untrusted_host");
        audit.Scope.Should().Be("PluginRepositoryRelease");
    }

    [Fact]
    public async Task InstallRepository_ReturnsNotFoundForNonexistentRelease()
    {
        await SeedAdministratorAsync();
        var repoId = Guid.NewGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
            var repo = new PluginRepository(
                repoId, "octocat/test", "Test", null, true, PluginRepositoryProvider.GitHub,
                TestAuthHandler.UserId, clock.UtcNow);
            db.PluginRepositories.Add(repo);
            await db.SaveChangesAsync();
        }

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("999.0.0", "Whatever", true));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListReleases_ReturnsEmptyForRepoWithoutReleases()
    {
        await SeedAdministratorAsync();
        var repoId = Guid.NewGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
            var repo = new PluginRepository(
                repoId, "octocat/test", "Test", null, true, PluginRepositoryProvider.GitHub,
                TestAuthHandler.UserId, clock.UtcNow);
            db.PluginRepositories.Add(repo);
            await db.SaveChangesAsync();
        }

        var response = await client.GetAsync($"/api/plugins/repositories/{repoId}/releases");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var releases = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<PluginRepositoryReleaseDto>>();
        releases.Should().BeEmpty();
    }

    [Fact]
    public async Task ListReleases_ReturnsCachedReleases()
    {
        await SeedAdministratorAsync();
        var repoId = Guid.NewGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
            var repo = new PluginRepository(
                repoId, "octocat/test", "Test", null, true, PluginRepositoryProvider.GitHub,
                TestAuthHandler.UserId, clock.UtcNow);
            db.PluginRepositories.Add(repo);

            for (int i = 1; i <= 3; i++)
            {
                var manifest = CreateValidManifest("00000000000000000000000000000000000000000000000000000000000000aa");
                var release = new PluginRepositoryRelease(
                    Guid.NewGuid(),
                    repoId,
                    $"{i}.0.0",
                    clock.UtcNow.AddDays(-i),
                    manifest,
                    "https://github.com/release/asset",
                    "00000000000000000000000000000000000000000000000000000000000000aa",
                    isYanked: false,
                    clock.UtcNow);
                db.PluginRepositoryReleases.Add(release);
            }

            await db.SaveChangesAsync();
        }

        var response = await client.GetAsync($"/api/plugins/repositories/{repoId}/releases");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var releases = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<PluginRepositoryReleaseDto>>();
        releases.Should().HaveCount(3);
        releases.Should().Satisfy(
            r => r.Version == "1.0.0",
            r => r.Version == "2.0.0",
            r => r.Version == "3.0.0");
    }

    [Fact]
    public async Task AddRepository_EmitsAuditEvent()
    {
        await SeedAdministratorAsync();
        var request = new AddPluginRepositoryRequest("octocat/Hello-World", "Test Repo", null);

        var response = await client.PostAsJsonAsync("/api/plugins/repositories", request);
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        using (var serviceScope = factory.Services.CreateScope())
        {
            var db = serviceScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var audit = await db.AuditEntries
                .Where(a => a.EventType == "plugin.repository.added")
                .FirstOrDefaultAsync();
            audit.Should().NotBeNull();
            audit!.Scope.Should().Be("PluginRepository");
        }
    }

    [Fact]
    public async Task DeleteRepository_EmitsAuditEvent()
    {
        await SeedAdministratorAsync();

        var addResp = await client.PostAsJsonAsync("/api/plugins/repositories",
            new AddPluginRepositoryRequest("octocat/Hello-World", "Test", null));
        var repo = await addResp.Content.ReadFromJsonAsync<PluginRepositoryDto>();

        var deleteResp = await client.DeleteAsync($"/api/plugins/repositories/{repo!.Id}");
        deleteResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var audit = await db.AuditEntries
                .Where(a => a.EventType == "plugin.repository.removed")
                .FirstOrDefaultAsync();
            audit.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task GitHubToken_IsNotLoggedInPlaintext()
    {
        await SeedAdministratorAsync();

        var response = await client.PostAsJsonAsync("/api/plugins/repositories",
            new AddPluginRepositoryRequest("octocat/Hello-World", "Hello World", null));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task SyncRepository_PopulatesReleasesAndIsIdempotent()
    {
        await SeedAdministratorAsync();

        var addResp = await client.PostAsJsonAsync("/api/plugins/repositories",
            new AddPluginRepositoryRequest("octocat/Plugins", "Plugins", null));
        addResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var repo = (await addResp.Content.ReadFromJsonAsync<PluginRepositoryDto>())!;

        const string slug = "octocat/Plugins";
        const string releasesPath = "/repos/octocat/Plugins/releases";
        const string manifest1Url = "https://release-assets.githubusercontent.com/fixture/1.0.0/reeve-plugin.json";
        const string manifest2Url = "https://release-assets.githubusercontent.com/fixture/2.0.0/reeve-plugin.json";
        const string dll1Url = $"https://release-assets.githubusercontent.com/fixture/1.0.0/{HelloWorldManifest.DllAssetName}";
        const string dll2Url = $"https://release-assets.githubusercontent.com/fixture/2.0.0/{HelloWorldManifest.DllAssetName}";
        const string sha1 = "1111111111111111111111111111111111111111111111111111111111111111";
        const string sha2 = "2222222222222222222222222222222222222222222222222222222222222222";

        var releasesHits = 0;
        var manifest1Hits = 0;
        var manifest2Hits = 0;

        string manifest1Body = BuildSyncManifest(sha1, "Hello World Plugin v1");
        string manifest2Body = BuildSyncManifest(sha2, "Hello World Plugin v2");

        string BuildReleasesJson() => JsonSerializer.Serialize(new[]
        {
            new
            {
                tag_name = "v1.0.0",
                published_at = "2026-04-01T00:00:00Z",
                created_at = "2026-04-01T00:00:00Z",
                draft = false,
                prerelease = false,
                assets = new object[]
                {
                    new { name = "reeve-plugin.json", url = manifest1Url, size = 256L },
                    new { name = HelloWorldManifest.DllAssetName, url = dll1Url, size = 1024L },
                },
            },
            new
            {
                tag_name = "v2.0.0",
                published_at = "2026-04-15T00:00:00Z",
                created_at = "2026-04-15T00:00:00Z",
                draft = false,
                prerelease = false,
                assets = new object[]
                {
                    new { name = "reeve-plugin.json", url = manifest2Url, size = 256L },
                    new { name = HelloWorldManifest.DllAssetName, url = dll2Url, size = 1024L },
                },
            },
        });

        factory.GitHubHttpResponder = (req, _) =>
        {
            var uri = req.RequestUri!;
            var path = uri.AbsolutePath;
            var absUrl = uri.GetLeftPart(UriPartial.Path);

            if (path == releasesPath)
            {
                Interlocked.Increment(ref releasesHits);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new StringContent(BuildReleasesJson(), Encoding.UTF8, "application/json"),
                });
            }

            if (absUrl == manifest1Url)
            {
                Interlocked.Increment(ref manifest1Hits);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new StringContent(manifest1Body, Encoding.UTF8, "application/json"),
                });
            }

            if (absUrl == manifest2Url)
            {
                Interlocked.Increment(ref manifest2Hits);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new StringContent(manifest2Body, Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                RequestMessage = req,
                Content = new StringContent($"unexpected URL '{absUrl}' (path '{path}')."),
            });
        };

        var syncResp1 = await client.PostAsync($"/api/plugins/repositories/{repo.Id}/sync", null);
        syncResp1.StatusCode.Should().Be(HttpStatusCode.NoContent);

        releasesHits.Should().Be(1, "the sync path must hit the fake /releases endpoint once");
        manifest1Hits.Should().Be(1, "the sync path must download the first manifest");
        manifest2Hits.Should().Be(1, "the sync path must download the second manifest");

        string release1ManifestAfterFirstSync;
        string release2ManifestAfterFirstSync;
        Guid release1Id;
        Guid release2Id;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var rows = await db.PluginRepositoryReleases
                .AsNoTracking()
                .Where(r => r.RepositoryId == repo.Id)
                .OrderBy(r => r.Version)
                .ToListAsync();
            rows.Should().HaveCount(2, "two valid releases must produce two rows");
            rows[0].Version.Should().Be("1.0.0");
            rows[1].Version.Should().Be("2.0.0");
            rows[0].ManifestJson.Should().NotBeNullOrWhiteSpace();
            rows[1].ManifestJson.Should().NotBeNullOrWhiteSpace();
            rows[0].ManifestJson.Should().Contain("Hello World Plugin v1");
            rows[1].ManifestJson.Should().Contain("Hello World Plugin v2");
            rows[0].Sha256.Should().Be(sha1);
            rows[1].Sha256.Should().Be(sha2);
            rows[0].AssetDownloadUrl.Should().Be(dll1Url);
            rows[1].AssetDownloadUrl.Should().Be(dll2Url);

            release1Id = rows[0].Id;
            release2Id = rows[1].Id;
            release1ManifestAfterFirstSync = rows[0].ManifestJson;
            release2ManifestAfterFirstSync = rows[1].ManifestJson;

            var repoRow = await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == repo.Id);
            repoRow.LastSyncedAtUtc.Should().NotBeNull();
            repoRow.LastSyncError.Should().BeNull();

            var firstSyncAudit = await db.AuditEntries
                .AsNoTracking()
                .Where(a => a.EventType == "plugin.repository.synced" && a.Scope == "PluginRepository")
                .OrderBy(a => a.CreatedAtUtc)
                .ToListAsync();
            firstSyncAudit.Should().HaveCount(1);
            firstSyncAudit[0].MetadataJson.Should().NotBeNull();
            firstSyncAudit[0].MetadataJson.Should().Contain($"{slug}@1.0.0");
            firstSyncAudit[0].MetadataJson.Should().Contain($"{slug}@2.0.0");
        }

        manifest1Body = BuildSyncManifest(sha1, "Hello World Plugin v1 — updated");

        factory.Clock.UtcNow = factory.Clock.UtcNow.AddMinutes(1);

        var syncResp2 = await client.PostAsync($"/api/plugins/repositories/{repo.Id}/sync", null);
        syncResp2.StatusCode.Should().Be(HttpStatusCode.NoContent);

        releasesHits.Should().Be(2, "the second sync must re-hit the /releases endpoint");
        manifest1Hits.Should().Be(2, "manifest 1 must be re-downloaded on each sync");
        manifest2Hits.Should().Be(2, "manifest 2 must be re-downloaded on each sync");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var rows = await db.PluginRepositoryReleases
                .AsNoTracking()
                .Where(r => r.RepositoryId == repo.Id)
                .OrderBy(r => r.Version)
                .ToListAsync();
            rows.Should().HaveCount(2, "re-sync must not create duplicate rows (idempotency)");

            rows[0].Id.Should().Be(release1Id);
            rows[1].Id.Should().Be(release2Id);

            rows[0].ManifestJson.Should().NotBe(release1ManifestAfterFirstSync,
                "release 1's upstream manifest changed; the stored row must reflect the new bytes");
            rows[0].ManifestJson.Should().Contain("Hello World Plugin v1 — updated");

            rows[1].ManifestJson.Should().Be(release2ManifestAfterFirstSync,
                "release 2's upstream manifest did not change; stored ManifestJson must be byte-identical");

            var repoRow = await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == repo.Id);
            repoRow.LastSyncedAtUtc.Should().NotBeNull();
            repoRow.LastSyncError.Should().BeNull();

            var allSyncAudits = await db.AuditEntries
                .AsNoTracking()
                .Where(a => a.EventType == "plugin.repository.synced" && a.Scope == "PluginRepository")
                .ToListAsync();
            allSyncAudits.Should().HaveCount(1);
        }
    }

    private string BuildSyncManifest(string sha256, string displayName) =>
        JsonSerializer.Serialize(new
        {
            pluginTypeId = fixturePluginTypeId,
            version = "1.0.0",
            displayName,
            dllAssetName = HelloWorldManifest.DllAssetName,
            minSdkVersion = DeclaredManifests.MinSdkVersion,
            sha256,
            declared = HelloWorldManifest.Section(),
        });

    private async Task<(Guid RepoId, string Version, byte[] DllBytes, string ActualSha256)>
        SeedRepoWithReleaseAsync(bool useCorrectSha256, string? pluginTypeId = null)
    {
        var dllPath = HelloWorldManifest.DllPath;
        if (!File.Exists(dllPath))
            throw new FileNotFoundException($"Test fixture DLL not found at {dllPath}. Confirm the csproj copies it to output.");

        var dllBytes = await File.ReadAllBytesAsync(dllPath);
        var actualSha = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();
        var declaredSha = useCorrectSha256
            ? actualSha
            : new string('a', 64);

        var repoId = Guid.NewGuid();
        const string version = "1.0.0";
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

        db.PluginRepositories.Add(new PluginRepository(
            repoId, "octocat/test", "Test repo", null, true, PluginRepositoryProvider.GitHub,
            TestAuthHandler.UserId, clock.UtcNow));

        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(),
            repoId,
            version,
            clock.UtcNow,
            CreateManifestFor(pluginTypeId ?? fixturePluginTypeId, declaredSha),
            $"https://github.com/octocat/test/releases/download/v{version}/{HelloWorldManifest.DllAssetName}",
            declaredSha,
            isYanked: false,
            clock.UtcNow));

        await db.SaveChangesAsync();
        return (repoId, version, dllBytes, actualSha);
    }

    private async Task<(Guid RepoId, string Version, byte[] AssetBytes, string Sha256)>
        SeedRepoWithCustomReleaseAsync(byte[] assetBytes, Func<string, string> manifestForSha)
    {
        var sha = Convert.ToHexString(SHA256.HashData(assetBytes)).ToLowerInvariant();
        var repoId = Guid.NewGuid();
        const string version = "1.0.0";
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

        db.PluginRepositories.Add(new PluginRepository(
            repoId, "octocat/test", "Test repo", null, true, PluginRepositoryProvider.GitHub,
            TestAuthHandler.UserId, clock.UtcNow));

        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(),
            repoId,
            version,
            clock.UtcNow,
            manifestForSha(sha),
            $"https://github.com/octocat/test/releases/download/v{version}/{HelloWorldManifest.DllAssetName}",
            sha,
            isYanked: false,
            clock.UtcNow));

        await db.SaveChangesAsync();
        return (repoId, version, assetBytes, sha);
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
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            response.Content.Headers.ContentLength = dllBytes.LongLength;
            return Task.FromResult(response);
        };
    }

    private string CreateValidManifest(string sha256) => CreateManifestFor(fixturePluginTypeId, sha256);

    private static string CreateManifestFor(string pluginTypeId, string sha256, string version = "1.0.0") =>
        HelloWorldManifest.Json(pluginTypeId, version, sha256);

    [Fact]
    public async Task Install_FirstTimeUnsignedPlugin_Returns409RequiresConfirmation()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(useCorrectSha256: true);
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Unsigned First Install", IsEnabled: false));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("reason").GetString().Should().Be("requires_confirmation");
        var codes = doc.RootElement.GetProperty("anomalies").EnumerateArray()
            .Select(a => a.GetProperty("code").GetString()).ToList();
        codes.Should().Contain("unsigned_install");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginInstallations.AnyAsync(i => i.PluginTypeId == fixturePluginTypeId)).Should().BeFalse();
    }

    [Fact]
    public async Task Install_FirstTimeUnsigned_WithAcknowledgement_Succeeds()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(useCorrectSha256: true);
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var response = await client.PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Unsigned Acked", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginInstallations.AnyAsync(i => i.PluginTypeId == fixturePluginTypeId)).Should().BeTrue();
        (await db.AuditEntries.AnyAsync(a => a.EventType == "plugin.install.confirmed")).Should().BeTrue();
    }

    [Fact]
    public async Task Install_SecondVersion_WithChangedDllName_Requires_And_Accepts_Confirmation()
    {
        await SeedAdministratorAsync();
        var (repoId, dllBytes) = await SeedRepoWithTwoVersionsChangingDllNameAsync();
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var v1 = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.0.0", "v1", IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" }));
        v1.StatusCode.Should().Be(HttpStatusCode.Created);

        var v2 = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("2.0.0", "v2", IsEnabled: false));
        v2.StatusCode.Should().Be(HttpStatusCode.Conflict);
        IReadOnlyList<string?> anomalyCodes;
        using (var doc = JsonDocument.Parse(await v2.Content.ReadAsStringAsync()))
        {
            anomalyCodes = doc.RootElement.GetProperty("anomalies").EnumerateArray()
                .Select(a => a.GetProperty("code").GetString())
                .ToList();
            anomalyCodes.Should().Contain("dll_name_changed");
        }

        var v2ok = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("2.0.0", "v2ok", IsEnabled: false,
                AcknowledgedAnomalies: anomalyCodes.Where(c => c != null).Select(c => c!).ToArray()));
        v2ok.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private async Task<(Guid RepoId, byte[] DllBytes)> SeedRepoWithTwoVersionsChangingDllNameAsync()
    {
        var dllPath = HelloWorldManifest.DllPath;
        if (!File.Exists(dllPath))
            throw new FileNotFoundException($"Test fixture DLL not found at {dllPath}.");

        var dllBytes = await File.ReadAllBytesAsync(dllPath);
        var sha = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();

        var repoId = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

        db.PluginRepositories.Add(new PluginRepository(
            repoId, "octocat/two-versions", "Two-version repo", null, true, PluginRepositoryProvider.GitHub,
            TestAuthHandler.UserId, clock.UtcNow));

        var manifestV1 = JsonSerializer.Serialize(new
        {
            pluginTypeId = fixturePluginTypeId,
            version = "1.0.0",
            displayName = "Hello World Plugin v1",
            dllAssetName = HelloWorldManifest.DllAssetName,
            minSdkVersion = DeclaredManifests.MinSdkVersion,
            sha256 = sha,
            declared = HelloWorldManifest.Section(),
        });
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(),
            repoId,
            "1.0.0",
            clock.UtcNow,
            manifestV1,
            $"https://github.com/octocat/two-versions/releases/download/v1.0.0/{HelloWorldManifest.DllAssetName}",
            sha,
            isYanked: false,
            clock.UtcNow));

        const string renamedDll = "Renamed.dll";
        var manifestV2 = JsonSerializer.Serialize(new
        {
            pluginTypeId = fixturePluginTypeId,
            version = "2.0.0",
            displayName = "Hello World Plugin v2",
            dllAssetName = renamedDll,
            minSdkVersion = DeclaredManifests.MinSdkVersion,
            sha256 = sha,
            declared = HelloWorldManifest.Section(),
        });
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(),
            repoId,
            "2.0.0",
            clock.UtcNow,
            manifestV2,
            $"https://github.com/octocat/two-versions/releases/download/v2.0.0/{renamedDll}",
            sha,
            isYanked: false,
            clock.UtcNow));

        await db.SaveChangesAsync();
        return (repoId, dllBytes);
    }
}
