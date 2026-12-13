using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Bootstrap;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Xunit;
using static Reeve.Api.IntegrationTests.PoolDial;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ManagedPoolsApiTests : IDisposable
{
    private const string DeclaredType = "declared-pool-type";
    private static readonly Guid DefaultUserId = TestAuthHandler.UserId;

    private readonly ReeveApiFactory factory;
    private readonly string poolId = NewPoolId();
    private readonly string token = PoolTokens.Generate().Raw;

    public ManagedPoolsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = DefaultUserId;
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    private void DeclaredHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Managed:Pools:Pools:0:Id", poolId);
        builder.UseSetting("Managed:Pools:Pools:0:Name", "Declared pool");
        builder.UseSetting("Managed:Pools:Pools:0:Token", token);
        builder.UseSetting("Managed:Pools:Pools:0:Types:0", DeclaredType);
        builder.UseSetting("Managed:Pools:Pools:0:RequiredProcesses", "0");
    }

    private async Task<HttpClient> AdministratorAsync(WebApplicationFactory<Program> host)
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync($"pools-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        return host.CreateClient();
    }

    private static async Task AssertFeatureManagedAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("errorCode").GetString().Should().Be("feature_managed");
        body.GetProperty("feature").GetString().Should().Be("plugin-pools");
    }

    [Fact]
    public async Task A_host_started_with_the_section_answers_409_feature_managed_to_a_create_and_lists_the_declared_pool()
    {
        using var managed = factory.WithWebHostBuilder(DeclaredHost);
        var admin = await AdministratorAsync(managed);

        await AssertFeatureManagedAsync(await admin.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(NewPoolId(), "Other")));
        await AssertFeatureManagedAsync(await admin.PostAsync($"/api/plugins/pools/{poolId}/token", null));
        await AssertFeatureManagedAsync(await admin.PutAsync($"/api/plugins/pools/{poolId}/types/{DeclaredType}", null));
        await AssertFeatureManagedAsync(await admin.DeleteAsync($"/api/plugins/pools/{poolId}"));
        await AssertFeatureManagedAsync(await admin.PatchAsJsonAsync($"/api/plugins/pools/{poolId}", new PluginPoolUpdateRequest(1)));

        var text = await admin.GetStringAsync("/api/plugins/pools");
        text.Contains(token, StringComparison.Ordinal).Should().BeFalse("the list holds no token");
        text.Contains(PoolTokens.Hash(token), StringComparison.Ordinal).Should().BeFalse("the list holds no hash");
        var list = await admin.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        var declared = list!.Should().ContainSingle(pool => pool.Id == poolId).Subject;
        declared.Name.Should().Be("Declared pool");
        declared.ConnectsFromOutside.Should().BeTrue();
        declared.RequiredProcesses.Should().Be(0);
        declared.Types!.Select(type => type.PluginTypeId).Should().Equal(DeclaredType);
    }

    [Fact]
    public async Task Setting_or_clearing_the_default_is_refused_while_the_pools_are_managed()
    {
        using var managed = factory.WithWebHostBuilder(DeclaredHost);
        var admin = await AdministratorAsync(managed);

        await AssertFeatureManagedAsync(await admin.PostAsync($"/api/plugins/pools/{poolId}/default", null));
        await AssertFeatureManagedAsync(await admin.DeleteAsync($"/api/plugins/pools/{poolId}/default"));

        var list = await admin.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        list!.Should().ContainSingle(pool => pool.Id == poolId).Which.IsDefault.Should().BeFalse("the refused request changed no flag");
    }

    [Fact]
    public async Task A_declared_pool_admits_a_dial_with_its_token()
    {
        await using var managed = factory.WithWebHostBuilder(DeclaredHost);

        await using var dial = await DialAsync(managed, poolId, token);

        dial.Ack.Accepted.Should().BeTrue();
    }

    [Fact]
    public async Task A_host_in_safe_mode_starts_and_writes_no_row()
    {
        using var safe = factory.WithWebHostBuilder(builder =>
        {
            DeclaredHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISafeModeState>();
                services.AddSingleton<ISafeModeState>(new SafeModeState(true, "Test-induced safe mode."));
            });
        });
        using var client = safe.CreateClient();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginPools.AsNoTracking().CountAsync(pool => pool.Id == poolId)).Should().Be(0);
        (await db.PluginPoolAssignments.AsNoTracking().CountAsync(assignment => assignment.PoolId == poolId)).Should().Be(0);
        (await db.AuditEntries.AsNoTracking().CountAsync(entry => entry.EventType == PluginPoolService.CreatedAuditEvent)).Should().Be(0);
    }
}
