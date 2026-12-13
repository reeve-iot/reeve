using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;
using static Reeve.Api.IntegrationTests.PoolDial;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginPoolsApiTests : IDisposable
{
    private static readonly Guid DefaultUserId = TestAuthHandler.UserId;
    private static readonly string DefaultUserName = TestAuthHandler.UserName;

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public PluginPoolsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = DefaultUserId;
        TestAuthHandler.UserName = DefaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    [Fact]
    public async Task Create_list_rotate_delete_as_an_administrator()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();

        var create = await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(poolId, "Garage"));
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await create.Content.ReadFromJsonAsync<PluginPoolCreatedResponse>();
        created!.Pool.Id.Should().Be(poolId);
        created.Pool.ConnectsFromOutside.Should().BeTrue();
        created.Pool.Connected.Should().BeFalse();
        created.Token.Should().NotBeNullOrEmpty();

        var list = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        list!.Select(p => p.Id).Should().Contain(["default", poolId]);
        var listText = await client.GetStringAsync("/api/plugins/pools");
        listText.Contains(created.Token, StringComparison.Ordinal).Should().BeFalse("the list holds no token");

        var rotate = await client.PostAsync($"/api/plugins/pools/{poolId}/token", null);
        rotate.StatusCode.Should().Be(HttpStatusCode.OK);
        var rotated = await rotate.Content.ReadFromJsonAsync<PluginPoolTokenResponse>();
        (rotated!.Token == created.Token).Should().BeFalse("a rotation answers a new token");

        var duplicate = await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(poolId, "Garage"));
        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var delete = await client.DeleteAsync($"/api/plugins/pools/{poolId}");
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var afterDelete = await client.DeleteAsync($"/api/plugins/pools/{poolId}");
        afterDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var remaining = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        remaining!.Select(p => p.Id).Should().NotContain(poolId);
    }

    [Fact]
    public async Task The_list_holds_the_pool_rows_only_with_the_default_flag_and_a_created_pool_has_no_types()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();
        (await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(poolId, "Garage")))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var list = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");

        list!.Select(pool => pool.Id).Should().BeEquivalentTo(["default", poolId]);
        list!.Single(pool => pool.Id == "default").IsDefault.Should().BeTrue();
        var created = list!.Single(pool => pool.Id == poolId);
        created.IsDefault.Should().BeFalse();
        created.Types.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task Make_default_moves_the_flag_and_clear_default_leaves_no_default()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();
        (await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(poolId, "Garage")))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        (await client.PostAsync($"/api/plugins/pools/{poolId}/default", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var moved = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        (await client.DeleteAsync($"/api/plugins/pools/{poolId}/default")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var cleared = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");

        moved!.Where(pool => pool.IsDefault).Select(pool => pool.Id).Should().Equal(poolId);
        cleared!.Should().OnlyContain(pool => !pool.IsDefault);
    }

    [Fact]
    public async Task Setting_or_clearing_the_default_of_an_unknown_pool_answers_404()
    {
        await ArrangeAdministratorAsync();

        (await client.PostAsync("/api/plugins/pools/no-such-pool/default", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync("/api/plugins/pools/no-such-pool/default")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Deleting_the_default_pool_leaves_no_default()
    {
        await ArrangeAdministratorAsync();

        (await client.DeleteAsync("/api/plugins/pools/default")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var list = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        list!.Should().NotContain(pool => pool.IsDefault);
    }

    [Fact]
    public async Task The_unplaced_list_answers_and_needs_the_permission()
    {
        await ArrangeAdministratorAsync();

        (await client.GetAsync("/api/plugins/pools/unplaced")).StatusCode.Should().Be(HttpStatusCode.OK);
        TestAuthHandler.ExcludedPermissions.Add("integrations.manage");
        (await client.GetAsync("/api/plugins/pools/unplaced")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_pool_requires_one_process_until_a_patch_sets_it_to_none_and_a_count_beyond_one_is_refused()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();
        (await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(poolId, "Garage")))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await ListedAsync(poolId)).RequiredProcesses.Should().Be(1);

        var none = await client.PatchAsJsonAsync($"/api/plugins/pools/{poolId}", new PluginPoolUpdateRequest(0));
        var beyond = await client.PatchAsJsonAsync($"/api/plugins/pools/{poolId}", new PluginPoolUpdateRequest(2));
        var unknown = await client.PatchAsJsonAsync("/api/plugins/pools/no-such-pool", new PluginPoolUpdateRequest(0));

        none.StatusCode.Should().Be(HttpStatusCode.NoContent);
        beyond.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await beyond.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString()
            .Should().Be("pool_required_processes_invalid");
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ListedAsync(poolId)).RequiredProcesses.Should().Be(0);
    }

    private async Task<PluginPoolResponse> ListedAsync(string poolId) =>
        (await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools"))!.Single(pool => pool.Id == poolId);

    [Theory]
    [InlineData("""{ "id": "garage", "name": "" }""", "pool_name_invalid")]
    [InlineData("""{ "id": "garage", "name": "   " }""", "pool_name_invalid")]
    [InlineData("""{ "id": "garage" }""", "pool_name_invalid")]
    [InlineData("""{ "id": "", "name": "Garage" }""", "pool_id_invalid")]
    [InlineData("""{ "id": "   ", "name": "Garage" }""", "pool_id_invalid")]
    [InlineData("""{ "name": "Garage" }""", "pool_id_invalid")]
    public async Task A_blank_or_missing_id_or_name_is_refused_by_the_service_with_its_code(string body, string code)
    {
        await ArrangeAdministratorAsync();

        using var response = await client.PostAsync("/api/plugins/pools", new StringContent(body, Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be(code);
    }

    [Fact]
    public async Task An_id_inside_the_transport_bound_and_outside_the_domain_shape_is_refused_by_the_service_with_its_code()
    {
        await ArrangeAdministratorAsync();

        using var response = await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(new string('a', 64), "Garage"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be("pool_id_invalid");
    }

    [Fact]
    public async Task A_name_over_the_transport_bound_is_refused_by_the_framework_without_an_error_code()
    {
        await ArrangeAdministratorAsync();

        using var response = await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(NewPoolId(), new string('n', 201)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.TryGetProperty("errorCode", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_user_without_integrations_manage_is_refused()
    {
        await ArrangeAdministratorAsync();
        TestAuthHandler.ExcludedPermissions.Add("integrations.manage");

        var responses = new[]
        {
            await client.GetAsync("/api/plugins/pools"),
            await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(NewPoolId(), "Garage")),
            await client.PostAsync($"/api/plugins/pools/{NewPoolId()}/token", null),
            await client.DeleteAsync($"/api/plugins/pools/{NewPoolId()}"),
        };

        responses.Select(r => r.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_pool_created_through_the_api_admits_a_dial_with_its_token_and_refuses_it_after_a_rotation()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();
        var create = await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(poolId, "Garage"));
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var first = (await create.Content.ReadFromJsonAsync<PluginPoolCreatedResponse>())!.Token;
        await using var dial = await DialAsync(factory, poolId, first);
        var stream = dial.Stream;
        dial.Ack.Accepted.Should().BeTrue();
        await factory.Services.GetRequiredService<IPoolReplicas>().WaitForLocalAsync(poolId, CancellationToken.None).WaitAsync(HangGuard);
        await using var session = new PoolSession(stream, stream, new PoolSessionOptions(), TimeProvider.System, NullLogger.Instance);
        var run = session.RunAsync(CancellationToken.None);

        var rotate = await client.PostAsync($"/api/plugins/pools/{poolId}/token", null);
        rotate.StatusCode.Should().Be(HttpStatusCode.OK);
        var second = (await rotate.Content.ReadFromJsonAsync<PluginPoolTokenResponse>())!.Token;

        var end = await run.WaitAsync(HangGuard);
        end.Should().Be(PoolSessionEnd.PeerClosed);
        var oldDial = await FailureOfAsync(factory, poolId, first);
        oldDial.Should().Contain("401");
        (second == first).Should().BeFalse("a rotation answers a new token");
    }

    [Fact]
    public async Task An_assignment_needs_the_permission()
    {
        await ArrangeAdministratorAsync();
        TestAuthHandler.ExcludedPermissions.Add("integrations.manage");

        using var response = await client.PutAsync($"/api/plugins/pools/{NewPoolId()}/types/acme.lamp", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task An_assignment_of_an_unknown_type_answers_404()
    {
        await ArrangeAdministratorAsync();

        using var response = await client.PutAsync("/api/plugins/pools/default/types/no.such.type", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("detail").GetString().Should().Be("Plugin type not found");
        problem.TryGetProperty("errorCode", out _).Should().BeFalse();
    }

    [Fact]
    public async Task An_assignment_of_an_installed_type_this_host_does_not_offer_answers_409_with_its_code()
    {
        await ArrangeAdministratorAsync();
        const string typeId = "acme-installed-not-offered";
        await PluginUninstallTypeApiTests.SeedInstallationAsync(factory, typeId, TestAuthHandler.UserId);
        await factory.AwaitAppliedAsync();

        using var response = await client.PutAsync($"/api/plugins/pools/{NewPoolId()}/types/{typeId}", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be("type_not_offered");
        problem.GetProperty("detail").GetString().Should().Contain(typeId).And.Contain("1.0.0");
    }

    [Fact]
    public async Task An_assignment_of_a_type_that_is_not_pooled_answers_409_with_its_code()
    {
        await ArrangeAdministratorAsync();

        using var response = await client.PutAsync($"/api/plugins/pools/{NewPoolId()}/types/stub-flat-plugin", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be("type_not_pooled");
    }

    [Fact]
    public async Task An_assignment_of_a_type_with_egress_to_an_outside_pool_without_the_section_answers_409_with_its_code()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();
        (await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolCreateRequest(poolId, "Garage")))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        const string typeId = "acme-pooled-egress";
        var declaration = new PluginDeclaration(
            PluginDeclarationSchema.Current,
            new PluginFactoryDescriptor("Egress fixture", "A fixture", PluginCategory.InputOutput, [], [], [PluginPermissions.HttpOutbound], [], [], false),
            new PluginPartsDescriptor([], [], []));
        factory.Services.GetRequiredService<PluginRegistry>().TryRegister(
            factory.Services.GetRequiredService<PooledPluginFactories>().Create(typeId, "1.0.0", "egress-fixture.dll", declaration),
            PluginFactoryOrigin.HotNativeInstall, "1.0.0").Should().BeTrue();

        using var response = await client.PutAsync($"/api/plugins/pools/{poolId}/types/{typeId}", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be("egress_proxy_not_configured");
        problem.GetProperty("detail").GetString().Should().Contain(typeId).And.Contain(poolId).And.Contain("Plugins:Pools:EgressProxy");
        var pools = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        pools!.Single(pool => pool.Id == poolId).Types.Should().BeEmpty("nothing was assigned");
    }

    private async Task ArrangeAdministratorAsync()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync($"admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
    }
}
