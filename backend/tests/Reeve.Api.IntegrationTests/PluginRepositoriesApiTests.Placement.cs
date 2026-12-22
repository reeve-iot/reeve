using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Xunit;

namespace Reeve.Api.IntegrationTests;

public sealed partial class PluginRepositoriesApiTests
{
    private static readonly string[] Unsigned = ["unsigned_install"];

    [Fact]
    public async Task With_no_pool_every_install_is_refused_with_no_plugin_pool()
    {
        await SeedAdministratorAsync();
        await DeleteAllPoolsAsync();
        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(useCorrectSha256: true);
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var response = await InstallAsync(repoId, version, poolId: null);

        await AssertRefusedAsync(response, HttpStatusCode.Conflict, "no_plugin_pool");
        (await PlacementOfAsync(fixturePluginTypeId)).Should().BeNull();
    }

    [Fact]
    public async Task An_install_into_the_default_writes_the_placement_in_the_install_save()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(useCorrectSha256: true);
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var response = await InstallAsync(repoId, version, poolId: null);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await PlacementOfAsync(fixturePluginTypeId)).Should().Be(PoolSeeding.DefaultPoolId);
    }

    [Fact]
    public async Task An_install_naming_a_pool_is_placed_there_and_the_default_is_not_used()
    {
        await SeedAdministratorAsync();
        var named = await AddPoolAsync(isDefault: false);
        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(useCorrectSha256: true);
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var response = await InstallAsync(repoId, version, named);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await PlacementOfAsync(fixturePluginTypeId)).Should().Be(named);
    }

    [Fact]
    public async Task An_unknown_pool_is_refused_with_install_pool_unknown()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(useCorrectSha256: true);
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var response = await InstallAsync(repoId, version, "no-such-pool");

        await AssertRefusedAsync(response, HttpStatusCode.UnprocessableEntity, "install_pool_unknown");
        (await PlacementOfAsync(fixturePluginTypeId)).Should().BeNull();
    }

    [Fact]
    public async Task Without_a_default_a_native_install_must_name_its_pool()
    {
        await SeedAdministratorAsync();
        await ClearDefaultAsync();
        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(useCorrectSha256: true);
        ConfigureGitHubResponderForAssetDownload(dllBytes);

        var withoutPool = await InstallAsync(repoId, version, poolId: null);
        var withPool = await InstallAsync(repoId, version, PoolSeeding.DefaultPoolId);

        await AssertRefusedAsync(withoutPool, HttpStatusCode.Conflict, "install_pool_required");
        withPool.StatusCode.Should().Be(HttpStatusCode.Created);
        (await PlacementOfAsync(fixturePluginTypeId)).Should().Be(PoolSeeding.DefaultPoolId);
    }

    [Fact]
    public async Task An_update_keeps_the_pool_after_the_default_moved_and_naming_another_pool_is_refused()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(useCorrectSha256: true);
        ConfigureGitHubResponderForAssetDownload(dllBytes);
        (await InstallAsync(repoId, version, poolId: null)).StatusCode.Should().Be(HttpStatusCode.Created);
        var other = await AddPoolAsync(isDefault: true);

        var again = await InstallAsync(repoId, version, poolId: null);
        var differs = await InstallAsync(repoId, version, other);

        again.StatusCode.Should().Be(HttpStatusCode.Created);
        (await PlacementOfAsync(fixturePluginTypeId)).Should().Be(PoolSeeding.DefaultPoolId);
        await AssertRefusedAsync(differs, HttpStatusCode.Conflict, "install_pool_differs");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [UnsupportedOSPlatform("windows")]
    public async Task An_install_or_an_update_into_a_plugin_folder_that_cannot_be_written_is_refused_naming_the_folder_and_the_setting(bool update)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "a read-only directory is how this test makes the folder unwritable, and it is POSIX modes");
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "a privileged process writes into a read-only directory");

        await SeedAdministratorAsync();
        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(useCorrectSha256: true);
        ConfigureGitHubResponderForAssetDownload(dllBytes);
        if (update)
        {
            (await InstallAsync(repoId, version, poolId: null)).StatusCode.Should().Be(HttpStatusCode.Created);
        }

        var folder = Directory.CreateTempSubdirectory("reeve-unwritable-plugins-").FullName;
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            using var host = factory.WithWebHostBuilder(builder => builder.UseSetting("Plugins:CustomPluginsDirectory", folder));
            using var hostClient = host.CreateClient();
            await factory.AwaitAppliedAsync(host.Services);

            var response = await InstallAsync(repoId, version, poolId: null, over: hostClient);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            problem.GetProperty("errorCode").GetString().Should().Be("plugin_directory_not_writable");
            problem.GetProperty("detail").GetString().Should()
                .Contain($"'{folder}'")
                .And.Contain("persistence.plugins")
                .And.Contain("Plugins__CustomPluginsDirectory");
            (await InstallationExistsAsync(fixturePluginTypeId)).Should().Be(update);
            (await InstallFailedAuditNamesAsync("plugin_directory_not_writable")).Should().BeTrue();
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(folder, recursive: true);
        }
    }

    private async Task<bool> InstallationExistsAsync(string pluginTypeId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginInstallations.AsNoTracking().AnyAsync(installation => installation.PluginTypeId == pluginTypeId);
    }

    private async Task<bool> InstallFailedAuditNamesAsync(string reason)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var failures = await db.AuditEntries.AsNoTracking()
            .Where(entry => entry.EventType == "plugin.install.failed")
            .Select(entry => entry.MetadataJson)
            .ToListAsync();
        return failures.Any(metadata => metadata is not null && metadata.Contains(reason, StringComparison.Ordinal));
    }

    private Task<HttpResponseMessage> InstallAsync(Guid repoId, string version, string? poolId, HttpClient? over = null) =>
        (over ?? client).PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(version, "Placed Instance", IsEnabled: false, AcknowledgedAnomalies: Unsigned, PoolId: poolId));

    private static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string reason)
    {
        response.StatusCode.Should().Be(status);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("reason").GetString().Should().Be(reason);
    }

    private async Task<string?> PlacementOfAsync(string pluginTypeId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginPoolAssignments.AsNoTracking()
            .Where(assignment => assignment.PluginTypeId == pluginTypeId)
            .Select(assignment => assignment.PoolId)
            .SingleOrDefaultAsync();
    }

    private async Task DeleteAllPoolsAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPoolAssignments.RemoveRange(await db.PluginPoolAssignments.ToListAsync());
        db.PluginPools.RemoveRange(await db.PluginPools.ToListAsync());
        await db.SaveChangesAsync();
    }

    private async Task ClearDefaultAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await db.PluginPools.Where(pool => pool.IsDefault).ExecuteUpdateAsync(set => set.SetProperty(pool => pool.IsDefault, false));
    }

    private async Task<string> AddPoolAsync(bool isDefault)
    {
        var poolId = $"placed-{Guid.NewGuid():N}"[..20];
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        if (isDefault)
        {
            await db.PluginPools.Where(pool => pool.IsDefault).ExecuteUpdateAsync(set => set.SetProperty(pool => pool.IsDefault, false));
        }

        var (pool, _) = DeployedPoolRows.New(scope.ServiceProvider, poolId, "Placed");
        if (isDefault)
        {
            pool.MakeDefault();
        }

        db.PluginPools.Add(pool);
        await db.SaveChangesAsync();
        return poolId;
    }
}

public sealed partial class PluginRepositoriesApiTests
{
    [Fact]
    public async Task An_instance_of_an_unplaced_type_is_faulted_with_the_unplaced_text_and_assigning_the_type_starts_it_without_a_restart()
    {
        await SeedAdministratorAsync();
        var (repoId, version, dllBytes, _) = await SeedRepoWithReleaseAsync(useCorrectSha256: true, pluginTypeId: FactoryDeclaredPluginTypeId);
        ConfigureGitHubResponderForAssetDownload(dllBytes);
        (await InstallAsync(repoId, version, poolId: null)).StatusCode.Should().Be(HttpStatusCode.Created);
        await RemovePlacementAsync(FactoryDeclaredPluginTypeId);
        await factory.AwaitAppliedAsync();

        using var onlyTheAssignmentStarts = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                foreach (var sweep in services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService)
                    && descriptor.ImplementationType == typeof(PluginInstanceRecoveryHostedService)).ToList())
                {
                    services.Remove(sweep);
                }
            }));
        using var slowClient = onlyTheAssignmentStarts.CreateClient();
        await factory.AwaitAppliedAsync(onlyTheAssignmentStarts.Services);
        await using var defaultPool = await HostedDefaultSilo.StartAsync(factory, onlyTheAssignmentStarts);

        var create = await slowClient.PostAsJsonAsync(
            "/api/plugins/instances",
            new CreatePluginInstanceRequest(FactoryDeclaredPluginTypeId, "Unplaced", IsEnabled: true, new Dictionary<string, string>()));
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = (await create.Content.ReadFromJsonAsync<PluginInstanceResponse>())!;

        (await WaitUntilAsync(async () => (await InstanceAsync(slowClient, created.Id)).HealthStatus == "Faulted")).Should().BeTrue();
        var faulted = await InstanceAsync(slowClient, created.Id);
        faulted.HealthMessage.Should().Be(
            $"The plugin type '{FactoryDeclaredPluginTypeId}' is not assigned to a pool, so it does not run. Assign it to a pool in Settings > Plugins > Pools (plugin_type_unplaced).");
        var pluginManager = onlyTheAssignmentStarts.Services.GetRequiredService<IPluginInstanceManager>();
        pluginManager.GetPlugin(created.Id).Should().BeNull("the type is unplaced and this host runs no sweep that could start it");

        var assign = await slowClient.PutAsync($"/api/plugins/pools/{PoolSeeding.DefaultPoolId}/types/{FactoryDeclaredPluginTypeId}", null);
        assign.StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await WaitUntilAsync(() => Task.FromResult(pluginManager.GetPlugin(created.Id) is not null))).Should().BeTrue(
            "this host runs no sweep, so only the start after the assignment can have started the instance");
    }

    [Fact]
    public async Task Deleting_the_last_instance_of_a_bundled_type_keeps_its_placement()
    {
        await SeedAdministratorAsync();
        const string bundledTypeId = "stub-flat-plugin";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(bundledTypeId, PoolSeeding.DefaultPoolId, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        var instanceId = await factory.CreatePluginInstanceAsync(bundledTypeId, "Bundled", isEnabled: false);

        (await client.DeleteAsync($"/api/plugins/instances/{instanceId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await PlacementOfAsync(bundledTypeId)).Should().Be(PoolSeeding.DefaultPoolId);
    }

    private static async Task<PluginInstanceResponse> InstanceAsync(HttpClient over, Guid instanceId) =>
        (await over.GetFromJsonAsync<PluginInstanceResponse>($"/api/plugins/instances/{instanceId}"))!;

    private async Task RemovePlacementAsync(string pluginTypeId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPoolAssignments.RemoveRange(await db.PluginPoolAssignments.Where(assignment => assignment.PluginTypeId == pluginTypeId).ToListAsync());
        await db.SaveChangesAsync();
    }
}
