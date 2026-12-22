using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Repositories.Sync;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ResourceIndexesManagedApiTests : IDisposable
{
    private static readonly Guid DeclaredId = ManagedIndexIdentity.RowId("acme");

    private readonly ReeveApiFactory factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public ResourceIndexesManagedApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Remove(PermissionCodes.IntegrationsManage);
    }

    private static void ManagedHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting("Managed:Indexes:Indexes:0:Key", "acme");
        builder.UseSetting("Managed:Indexes:Indexes:0:Name", "Acme");
        builder.UseSetting("Managed:Indexes:Indexes:0:Url", "https://github.com/acme/index/raw/main/index.json");
    }

    private async Task<HttpClient> AdminClientAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> managed)
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("index-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        return managed.CreateClient();
    }

    private static async Task AssertFeatureManagedAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        body.GetProperty("errorCode").GetString().Should().Be("feature_managed");
        body.GetProperty("feature").GetString().Should().Be("indexes");
    }

    [Fact]
    public async Task A_write_to_a_managed_index_answers_409_while_a_caller_without_the_permission_gets_403_and_a_manual_sync_is_not_refused()
    {
        using var managed = factory.WithWebHostBuilder(ManagedHost);
        var admin = await AdminClientAsync(managed);

        await AssertFeatureManagedAsync(await admin.PostAsJsonAsync("/api/resource-indexes",
            new AddResourceIndexRequest("Other", "https://github.com/other/index.json", null, null, null)));
        await AssertFeatureManagedAsync(await admin.PatchAsJsonAsync($"/api/resource-indexes/{DeclaredId}",
            new UpdateResourceIndexRequest(null, null, null, null, null, null, false)));
        await AssertFeatureManagedAsync(await admin.DeleteAsync($"/api/resource-indexes/{DeclaredId}"));
        (await admin.PostAsync($"/api/resource-indexes/{Guid.NewGuid()}/sync", null)).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "an index nobody declared is not synced, and the sync is not refused as a write");

        TestAuthHandler.UserId = await factory.CreateUserAsync("index-guest", SeedIds.GuestRoleId);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.IntegrationsManage);
        (await admin.PostAsJsonAsync("/api/resource-indexes",
            new AddResourceIndexRequest("Other", "https://github.com/other/index.json", null, null, null)))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "the permission is checked before the managed refusal");
    }

    [Fact]
    public async Task The_catalogue_step_of_the_host_creates_the_row_of_a_declared_index_and_syncs_it()
    {
        var syncs = Substitute.For<IRepositorySyncs>();
        syncs.SyncAsync(default, default, default, default, default).ReturnsForAnyArgs(new RepositorySyncResult.Synced());
        using var managed = factory.WithWebHostBuilder(builder =>
        {
            ManagedHost(builder);
            builder.ConfigureTestServices(services => services.AddSingleton(syncs));
        });
        await AdminClientAsync(managed);
        await using var scope = managed.Services.CreateAsyncScope();
        var definition = scope.ServiceProvider.GetServices<MaintenanceStepDefinition>().Single(step => step.Name == "catalogue");

        await ((IMaintenanceStep)scope.ServiceProvider.GetRequiredService(definition.Step)).RunAsync(CancellationToken.None);

        await syncs.Received(1).SyncAsync(
            RepositorySyncKind.Index, DeclaredId, null, RepositorySyncTrigger.Scheduled, Arg.Any<CancellationToken>());
        (await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().ResourceIndexes.FindAsync(DeclaredId))!.Name.Should().Be("Acme");
    }

    [Fact]
    public async Task The_list_shows_the_declared_index_before_its_row_exists_and_leaves_a_stored_row_out()
    {
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.ResourceIndexes.Add(new ResourceIndex(Guid.NewGuid(), "Stored", "https://github.com/stored/index.json", "main", 0, null,
                await factory.CreateUserAsync("index-owner", SeedIds.AdministratorRoleId), DateTimeOffset.UnixEpoch));
            await db.SaveChangesAsync();
        }

        using var managed = factory.WithWebHostBuilder(ManagedHost);
        var admin = await AdminClientAsync(managed);

        var indexes = await admin.GetFromJsonAsync<List<ResourceIndexDto>>("/api/resource-indexes");

        indexes.Should().Contain(i => i.Id == DeclaredId && i.Name == "Acme" && i.Enabled);
        indexes.Should().NotContain(i => i.Name == "Stored", "a row the deployment does not declare is ignored");
    }

    [Fact]
    public async Task A_repository_a_declared_index_owns_cannot_be_edited_or_deleted_and_one_it_does_not_own_can()
    {
        var owner = await factory.CreateUserAsync("index-repo-owner", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        Guid owned, standalone;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var ownedRepo = new WidgetRepository(Guid.NewGuid(), "Owned", "registry.example.org/acme/owned", "main", "/", null, true,
                WidgetTrustLevel.Community, owner, DateTimeOffset.UnixEpoch, ownerIndexId: DeclaredId);
            var standaloneRepo = new WidgetRepository(Guid.NewGuid(), "Standalone", "registry.example.org/acme/standalone", "main", "/", null, true,
                WidgetTrustLevel.Community, owner, DateTimeOffset.UnixEpoch);
            db.WidgetRepositories.AddRange(ownedRepo, standaloneRepo);
            await db.SaveChangesAsync();
            (owned, standalone) = (ownedRepo.Id, standaloneRepo.Id);
        }

        using var managed = factory.WithWebHostBuilder(ManagedHost);
        var admin = await AdminClientAsync(managed);

        await AssertFeatureManagedAsync(await admin.PatchAsJsonAsync($"/api/widgets/repositories/{owned}",
            new UpdateWidgetRepositoryRequest(null, null, null, null, false)));
        await AssertFeatureManagedAsync(await admin.DeleteAsync($"/api/widgets/repositories/{owned}"));
        (await admin.DeleteAsync($"/api/widgets/repositories/{standalone}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var listed = await admin.GetFromJsonAsync<List<WidgetRepositoryDto>>("/api/widgets/repositories");
        listed.Should().ContainSingle(r => r.Id == owned && r.OwnerIndexId == DeclaredId);
    }
}
