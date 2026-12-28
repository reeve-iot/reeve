using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Contracts.Applications;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Applications;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Grains.PoolCluster;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginPoolsApiTests : IDisposable
{
    private static string NewPoolId() => $"pool-{Guid.NewGuid():N}"[..20];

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
    public async Task Deploy_list_rotate_delete_as_an_administrator()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();

        var deploy = await DeployPoolAsync(poolId, "Garage");
        deploy.StatusCode.Should().Be(HttpStatusCode.Created, await deploy.Content.ReadAsStringAsync());
        var deployed = await deploy.Content.ReadFromJsonAsync<PluginPoolResponse>();
        deployed!.Id.Should().Be(poolId);
        deployed.Connected.Should().BeFalse();
        deployed.ApplicationId.Should().NotBeNull();
        (await client.GetAsync($"/api/applications/{deployed.ApplicationId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var hashAtDeploy = await TokenHashAsync(poolId);

        var list = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        list!.Select(p => p.Id).Should().Contain(["default", poolId]);
        list!.Single(p => p.Id == poolId).ApplicationId.Should().Be(deployed.ApplicationId);

        var rotate = await client.PostAsync($"/api/plugins/pools/{poolId}/token", null);
        rotate.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await TokenHashAsync(poolId)).Should().NotBe(hashAtDeploy, "a rotation replaces the token");

        var duplicate = await DeployPoolAsync(poolId, "Garage");
        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var delete = await client.DeleteAsync($"/api/plugins/pools/{poolId}");
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var afterDelete = await client.DeleteAsync($"/api/plugins/pools/{poolId}");
        afterDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var remaining = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        remaining!.Select(p => p.Id).Should().NotContain(poolId);
    }

    [Fact]
    public async Task A_deploy_with_a_stale_fingerprint_is_refused_and_leaves_no_pool()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();

        using var response = await client.PostAsJsonAsync(
            "/api/plugins/pools",
            new PluginPoolDeployRequest { Id = poolId, Name = "Garage", RequirementsFingerprint = "stale" });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var pools = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        pools!.Select(pool => pool.Id).Should().NotContain(poolId);
    }

    [Fact]
    public async Task A_plugin_pool_application_is_refused_by_the_generic_application_deploy()
    {
        await ArrangeAdministratorAsync();

        using var response = await client.PostAsJsonAsync(
            $"/api/applications/types/{PluginPoolApplication.TypeId}/deploy",
            new ApplicationDeployRequest { DisplayName = "Garage", RequirementsFingerprint = await FingerprintAsync() });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be(ApplicationRefusedException.Invalid);
        problem.GetProperty("detail").GetString().Should().Be(WorkloadApplicationService.PoolDeployedByPoolsText);
    }

    [Fact]
    public async Task The_list_holds_the_pool_rows_only_with_the_default_flag_and_a_created_pool_has_no_types()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();
        (await DeployPoolAsync(poolId, "Garage")).StatusCode.Should().Be(HttpStatusCode.Created);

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
        (await DeployPoolAsync(poolId, "Garage")).StatusCode.Should().Be(HttpStatusCode.Created);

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
        var poolId = NewPoolId();
        (await DeployPoolAsync(poolId, "Garage")).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.PostAsync($"/api/plugins/pools/{poolId}/default", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await client.DeleteAsync($"/api/plugins/pools/{poolId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var list = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        list!.Should().NotContain(pool => pool.IsDefault);
    }

    [Fact]
    public async Task The_unplaced_list_answers_and_needs_the_permission()
    {
        await ArrangeAdministratorAsync();

        (await client.GetAsync("/api/plugins/pools/unplaced")).StatusCode.Should().Be(HttpStatusCode.OK);
        TestAuthHandler.ExcludedPermissions.Add("integrations.manage");
        TestAuthHandler.ExcludedPermissions.Add("integrations.view");
        (await client.GetAsync("/api/plugins/pools/unplaced")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_pool_requires_one_process_until_a_patch_sets_it_to_none_and_a_count_beyond_one_is_refused()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();
        (await DeployPoolAsync(poolId, "Garage")).StatusCode.Should().Be(HttpStatusCode.Created);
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

        using var response = await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolDeployRequest { Id = new string('a', 64), Name = "Garage" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be("pool_id_invalid");
    }

    [Fact]
    public async Task A_name_over_the_transport_bound_is_refused_by_the_framework_without_an_error_code()
    {
        await ArrangeAdministratorAsync();

        using var response = await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolDeployRequest { Id = NewPoolId(), Name = new string('n', 201) });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.TryGetProperty("errorCode", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_user_with_neither_integrations_code_is_refused()
    {
        await ArrangeAdministratorAsync();
        TestAuthHandler.ExcludedPermissions.Add("integrations.manage");
        TestAuthHandler.ExcludedPermissions.Add("integrations.view");

        var responses = new[]
        {
            await client.GetAsync("/api/plugins/pools"),
            await client.PostAsJsonAsync("/api/plugins/pools", new PluginPoolDeployRequest { Id = NewPoolId(), Name = "Garage" }),
            await client.PostAsync($"/api/plugins/pools/{NewPoolId()}/token", null),
            await client.DeleteAsync($"/api/plugins/pools/{NewPoolId()}"),
            await client.PostAsync($"/api/plugins/pools/{NewPoolId()}/spread", null),
        };

        responses.Select(r => r.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_holder_of_only_integrations_view_reads_without_values_or_plugin_text_and_writes_nothing()
    {
        const string host = "broker.viewer-test.lan";
        const string reference = "ref:vault:app/broker#PASSWORD";
        const string health = $"Connected to {host}:1883. {reference} is not available.";
        const string typeId = "acme-viewer-fixture";
        await ArrangeAdministratorAsync();
        var managerId = TestAuthHandler.UserId;
        var poolId = NewPoolId();
        (await DeployPoolAsync(poolId, "Garage")).StatusCode.Should().Be(HttpStatusCode.Created);

        var local = await factory.CreatePluginInstanceAsync("acme-local-fixture", "Broker");
        await factory.AddPluginConfigAsync(local, new Dictionary<string, string> { ["Host"] = host });

        var pooled = Guid.NewGuid();
        var roster = Substitute.For<IPoolClientRoster>();
        roster.Connected().Returns([new ConnectedPool(poolId, Substitute.For<Orleans.IClusterClient>())]);
        var supervisors = Substitute.For<IPoolSupervisors>();
        supervisors.ObserveAsync(default!, default).ReturnsForAnyArgs(new PoolObserved(
            "1.0.0",
            [
                new ObservedInstance(pooled, 1, new InstanceState.Running(
                    [], new InstanceBuild(typeId, "sha", null, 1), ReadOnlyMemory<byte>.Empty,
                    new InstanceHealth(InstanceHealthStatus.Degraded, health, DateTimeOffset.UtcNow), 1)),
            ],
            new ObservationStamp(Guid.NewGuid(), 1, 1)));
        var activations = Substitute.For<IPoolActivations>();
        activations.ReadAsync(default!, default!, default)
            .ReturnsForAnyArgs(new Dictionary<Guid, IReadOnlyList<Orleans.Runtime.SiloAddress>>());

        using var observed = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IPluginHealthView>(new UnhealthyInstances(health));
            services.AddSingleton(new PoolRuntimeReader(
                () => roster, () => supervisors, activations, TimeProvider.System, NullLogger<PoolRuntimeReader>.Instance));
        }));
        using var reader = observed.CreateClient();
        observed.Services.GetRequiredService<PluginRegistry>().Register(
            observed.Services.GetRequiredService<PooledPluginFactories>().Create(
                typeId, "1.0.0", new PluginBuildRef.InDirectory("viewer-fixture.dll"),
                new PluginDeclaration(
                    PluginDeclarationSchema.Current,
                    new PluginFactoryDescriptor("Viewer fixture", "A fixture", PluginCategory.InputOutput, [], [], [], [], [], false),
                    new PluginPartsDescriptor([], []))),
            "1.0.0");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(typeId, poolId, DateTimeOffset.UtcNow));
            await db.SaveAllAsync();
        }

        await factory.CreatePluginInstanceAsync(typeId, "Pooled", isEnabled: true, pooled);

        async Task<string[]> ReadAllAsync() =>
        [
            await reader.GetStringAsync("/api/plugins/instances"),
            await reader.GetStringAsync($"/api/plugins/instances/{local}"),
            await reader.GetStringAsync($"/api/plugins/pools/{poolId}/details"),
            await reader.GetStringAsync("/api/system/status"),
        ];

        TestAuthHandler.UserId = managerId;
        var managed = await ReadAllAsync();

        TestAuthHandler.UserId = await ViewerAsync();
        foreach (var permission in PermissionCodes.All.Where(code => code != PermissionCodes.IntegrationsView))
            TestAuthHandler.ExcludedPermissions.Add(permission);
        var viewed = await ReadAllAsync();
        var refused = new[]
        {
            await reader.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
                "acme-local-fixture", "Second", false, new Dictionary<string, string>())),
            await reader.DeleteAsync($"/api/plugins/instances/{local}"),
            await reader.PostAsJsonAsync("/api/plugins/pools", new PluginPoolDeployRequest { Id = NewPoolId(), Name = "Shed" }),
            await reader.PatchAsJsonAsync($"/api/plugins/pools/{poolId}", new PluginPoolUpdateRequest(0)),
            await reader.DeleteAsync($"/api/plugins/pools/{poolId}"),
            await reader.PostAsync($"/api/plugins/pools/{poolId}/token", null),
        };

        managed.Should().AllSatisfy(body => body.Should().Contain(reference));
        managed[0].Should().Contain($"\"Host\":\"{host}\"");
        viewed.Should().AllSatisfy(body => body.Should().NotContain(host).And.NotContain(reference));
        viewed[0].Should().Contain("\"Unhealthy\"");
        viewed[2].Should().Contain("\"Degraded\"");
        viewed[3].Should().Contain(pooled.ToString()).And.Contain("\"Unhealthy\"");
        refused.Select(response => response.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.Forbidden);
    }

    private async Task<Guid> ViewerAsync()
    {
        var roleId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.Roles.Add(new Role(roleId, $"integrations-view-only-{roleId:N}", "test role", isSystem: false));
            db.RolePermissions.Add(new RolePermission(roleId, SeedIds.PermissionIntegrationsViewId));
            await db.SaveAllAsync();
        }

        return await factory.CreateUserAsync($"view-only-{roleId:N}", roleId);
    }

    private sealed class UnhealthyInstances(string message) : IPluginHealthView
    {
        public Task<IReadOnlyDictionary<Guid, ComposedPluginHealth>> ReadAsync(
            IReadOnlyCollection<PluginInstance> instances, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, ComposedPluginHealth>>(instances.ToDictionary(
                instance => instance.Id, _ => new ComposedPluginHealth(PluginHealthStatus.Unhealthy, message, "replica")));
    }

    [Fact]
    public async Task A_deployed_pool_is_admitted_to_its_cluster_with_its_token_and_refused_after_a_rotation()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();
        (await DeployPoolAsync(poolId, "Garage")).StatusCode.Should().Be(HttpStatusCode.Created);
        var first = await TokenAsync(poolId);
        (await MembershipStatusAsync(first)).Should().Be(HttpStatusCode.OK);

        var rotate = await client.PostAsync($"/api/plugins/pools/{poolId}/token", null);
        rotate.StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await MembershipStatusAsync(first)).Should().Be(HttpStatusCode.Unauthorized);
        var second = await TokenAsync(poolId);
        (second == first).Should().BeFalse("a rotation keeps a new token");
        (PoolTokens.Hash(second) == await TokenHashAsync(poolId)).Should().BeTrue("the pool's workload is given the token the cluster endpoints admit");
        (await MembershipStatusAsync(second)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_request_to_the_cluster_endpoints_without_a_token_or_with_a_made_up_one_is_refused()
    {
        using var http = factory.CreateClient();
        using var anonymous = await http.PostAsync(PoolClusterRoutes.MembershipReadAll, null);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await MembershipStatusAsync(PoolTokens.Generate().Raw)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_env_artifact_revealed_for_a_pool_on_the_manual_provider_holds_its_pool_token()
    {
        await ArrangeAdministratorAsync();
        await UseTheManualProviderAsync();
        var poolId = NewPoolId();
        (await DeployPoolAsync(poolId, "Garage")).StatusCode.Should().Be(HttpStatusCode.Created);

        var artifact = await RevealAsync(await PoolWorkloadAsync(poolId), "env");

        artifact.TokenRevealed.Should().BeTrue();
        artifact.Workloads.Should().ContainSingle().Which.PrimaryContent.Split('\n')
            .Should().Contain($"{PluginPoolApplication.PoolTokenEnv}={await TokenAsync(poolId)}")
            .And.Contain($"{PluginPoolApplication.PoolIdEnv}={poolId}");
    }

    [Theory]
    [InlineData("compose")]
    [InlineData("helm-values")]
    public async Task The_inlining_artifacts_revealed_for_a_pool_on_the_manual_provider_hold_its_pool_token(string format)
    {
        await ArrangeAdministratorAsync();
        await UseTheManualProviderAsync();
        var poolId = NewPoolId();
        (await DeployPoolAsync(poolId, "Garage")).StatusCode.Should().Be(HttpStatusCode.Created);

        var artifact = await RevealAsync(await PoolWorkloadAsync(poolId), format);

        artifact.Workloads.Should().ContainSingle().Which.PrimaryContent
            .Should().Contain(PluginPoolApplication.PoolTokenEnv).And.Contain(await TokenAsync(poolId));
    }

    [Fact]
    public async Task The_kubernetes_artifact_of_a_pool_reads_its_pool_token_from_the_secret_its_one_liner_creates()
    {
        await ArrangeAdministratorAsync();
        await UseTheManualProviderAsync();
        var poolId = NewPoolId();
        (await DeployPoolAsync(poolId, "Garage")).StatusCode.Should().Be(HttpStatusCode.Created);

        var artifact = await RevealAsync(await PoolWorkloadAsync(poolId), "kubernetes");

        var rendered = artifact.Workloads.Should().ContainSingle().Subject;
        var token = await TokenAsync(poolId);
        rendered.PrimaryContent.Should().Contain($"key: {PluginPoolApplication.PoolTokenEnv}").And.NotContain(token);
        rendered.SecretOneLiner.Should().Contain($"{PluginPoolApplication.PoolTokenEnv}={token}");
    }

    [Fact]
    public async Task A_pool_row_that_Reeve_did_not_deploy_is_refused_at_the_cluster_endpoints()
    {
        await ArrangeAdministratorAsync();
        var poolId = NewPoolId();
        var token = PoolTokens.Generate();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginPools.Add(new PluginPool(poolId, "Hand made", token.Hash, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        (await MembershipStatusAsync(token.Raw)).Should().Be(HttpStatusCode.Unauthorized);
    }

    private async Task<HttpStatusCode> MembershipStatusAsync(string token)
    {
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var response = await http.PostAsync(PoolClusterRoutes.MembershipReadAll, null);
        return response.StatusCode;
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
        (await DeployPoolAsync(poolId, "Garage")).StatusCode.Should().Be(HttpStatusCode.Created);
        const string typeId = "acme-pooled-egress";
        var declaration = new PluginDeclaration(
            PluginDeclarationSchema.Current,
            new PluginFactoryDescriptor("Egress fixture", "A fixture", PluginCategory.InputOutput, [], [], [PluginPermissions.HttpOutbound], [], [], false),
            new PluginPartsDescriptor([], []));
        factory.Services.GetRequiredService<PluginRegistry>().Register(
            factory.Services.GetRequiredService<PooledPluginFactories>().Create(typeId, "1.0.0", new PluginBuildRef.InDirectory("egress-fixture.dll"), declaration), "1.0.0");

        using var response = await client.PutAsync($"/api/plugins/pools/{poolId}/types/{typeId}", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be("egress_proxy_not_configured");
        problem.GetProperty("detail").GetString().Should().Contain(typeId).And.Contain(poolId).And.Contain("Plugins:Pools:EgressProxy");
        var pools = await client.GetFromJsonAsync<List<PluginPoolResponse>>("/api/plugins/pools");
        pools!.Single(pool => pool.Id == poolId).Types.Should().BeEmpty("nothing was assigned");
    }

    [Fact]
    public async Task Pools_running_the_manifest_of_this_build_have_no_update_to_preview()
    {
        await ArrangeAdministratorAsync();
        (await DeployPoolAsync(NewPoolId(), "Garage")).StatusCode.Should().Be(HttpStatusCode.Created);

        using var response = await client.GetAsync("/api/plugins/pools/update");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Pools_behind_the_manifest_of_this_build_preview_their_update_and_the_reviewed_update_starts_one_cohort()
    {
        await ArrangeAdministratorAsync();
        var garage = await DeployedPoolAsync("Garage");
        var attic = await DeployedPoolAsync("Attic");
        await RunAnOlderManifestAsync();

        var preview = await client.GetFromJsonAsync<PluginPoolsUpdatePreviewResponse>("/api/plugins/pools/update");
        preview!.FromVersion.Should().Be(OlderVersion);
        preview.Pools.Select(pool => pool.ApplicationId).Should().BeEquivalentTo([garage.ApplicationId!.Value, attic.ApplicationId!.Value]);
        preview.Pools.Should().OnlyContain(pool => pool.RequirementsFingerprint != null);

        using var update = await client.PostAsJsonAsync("/api/plugins/pools/update", Reviewed(preview));

        update.StatusCode.Should().Be(HttpStatusCode.Accepted, await update.Content.ReadAsStringAsync());
        (await update.Content.ReadFromJsonAsync<PluginPoolsUpdateStartedResponse>())!.CohortId.Should().NotBeNull();
        var applications = await client.GetFromJsonAsync<List<ApplicationDto>>("/api/applications");
        applications!.Where(application => application.TypeId == PluginPoolApplication.TypeId)
            .Should().OnlyContain(application => application.UpdateIntentId != null);
    }

    [Fact]
    public async Task A_pools_update_reviewed_under_other_requirements_answers_409_with_its_code()
    {
        await ArrangeAdministratorAsync();
        await DeployedPoolAsync("Garage");
        await RunAnOlderManifestAsync();
        var preview = await client.GetFromJsonAsync<PluginPoolsUpdatePreviewResponse>("/api/plugins/pools/update");

        using var response = await client.PostAsJsonAsync("/api/plugins/pools/update", new PluginPoolsUpdateRequest
        {
            Pools = preview!.Pools.Select(pool => new PluginPoolUpdateConsent
            {
                ApplicationId = pool.ApplicationId,
                RequirementsFingerprint = "stale",
            }).ToList(),
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString()
            .Should().Be(ApplicationRefusedException.RequirementsChanged);
    }

    [Fact]
    public async Task A_pools_update_naming_a_pool_twice_answers_400()
    {
        await ArrangeAdministratorAsync();
        var applicationId = Guid.NewGuid();

        using var response = await client.PostAsJsonAsync("/api/plugins/pools/update", new PluginPoolsUpdateRequest
        {
            Pools =
            [
                new PluginPoolUpdateConsent { ApplicationId = applicationId, RequirementsFingerprint = "a" },
                new PluginPoolUpdateConsent { ApplicationId = applicationId, RequirementsFingerprint = "b" },
            ],
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_pool_is_not_updated_through_the_generic_application_update()
    {
        await ArrangeAdministratorAsync();
        var garage = await DeployedPoolAsync("Garage");

        using var response = await client.PostAsJsonAsync(
            $"/api/applications/{garage.ApplicationId}/update", new ApplicationUpdateRequest { RequirementsFingerprint = "any" });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString()
            .Should().Be(WorkloadApplicationService.PoolsUpdatedTogetherText);
    }

    [Fact]
    public async Task Previewing_the_pools_update_needs_integrations_manage_and_starting_it_needs_workloads_approve()
    {
        await ArrangeAdministratorAsync();
        TestAuthHandler.ExcludedPermissions.Add("workloads.approve");
        using var update = await client.PostAsJsonAsync("/api/plugins/pools/update", new PluginPoolsUpdateRequest { Pools = [] });
        TestAuthHandler.ExcludedPermissions.Clear();
        TestAuthHandler.ExcludedPermissions.Add("integrations.manage");
        using var preview = await client.GetAsync("/api/plugins/pools/update");

        update.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        preview.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private const string OlderVersion = "0.0.1";

    private async Task<PluginPoolResponse> DeployedPoolAsync(string name)
    {
        using var response = await DeployPoolAsync(NewPoolId(), name);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<PluginPoolResponse>())!;
    }

    private async Task RunAnOlderManifestAsync()
    {
        using var scope = factory.Services.CreateScope();
        var groups = scope.ServiceProvider.GetRequiredService<IWorkloadGroupRepository>();
        var group = await groups.GetAsync(PluginPoolApplication.TypeId);
        group!.MoveTo(OlderVersion, DateTimeOffset.UtcNow).Should().BeTrue();
        await groups.UpdateAsync(group);
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.WorkloadApplicationReleases.Add(new WorkloadApplicationRelease(PluginPoolApplication.TypeId, OlderVersion, "{}", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        (await factory.Services.GetRequiredService<PluginPoolFollower>().FollowAsync(TestContext.Current.CancellationToken))
            .Should().Be(PluginPoolFollowOutcome.BuildsDiffer, "only the test itself starts an update of the pools");
    }

    private static PluginPoolsUpdateRequest Reviewed(PluginPoolsUpdatePreviewResponse preview) => new()
    {
        Pools = preview.Pools.Select(pool => new PluginPoolUpdateConsent
        {
            ApplicationId = pool.ApplicationId,
            RequirementsFingerprint = pool.RequirementsFingerprint!,
        }).ToList(),
    };

    private async Task<string> FingerprintAsync()
    {
        using var preview = await client.PostAsJsonAsync(
            $"/api/applications/types/{PluginPoolApplication.TypeId}/preview", new ApplicationPreviewRequest());
        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
        var body = await preview.Content.ReadAsStringAsync();
        var fingerprint = JsonDocument.Parse(body).RootElement.TryGetProperty("requirementsFingerprint", out var value) ? value.GetString() : null;
        fingerprint.Should().NotBeNullOrEmpty(body);
        return fingerprint!;
    }

    private async Task<HttpResponseMessage> DeployPoolAsync(string poolId, string name) =>
        await client.PostAsJsonAsync(
            "/api/plugins/pools",
            new PluginPoolDeployRequest { Id = poolId, Name = name, RequirementsFingerprint = await FingerprintAsync() });

    private async Task UseTheManualProviderAsync()
    {
        using var manual = await client.PutAsync(
            "/api/integrations/workload-orchestrator/providers/manual",
            new StringContent("""{"externalGatewayUrl":"wss://reeve.example"}""", Encoding.UTF8, "application/json"));
        manual.StatusCode.Should().Be(HttpStatusCode.OK, await manual.Content.ReadAsStringAsync());
        using var selection = await client.PutAsync(
            "/api/integrations/workload-orchestrator/selection",
            new StringContent("""{"provider":"manual","mirrors":[]}""", Encoding.UTF8, "application/json"));
        selection.StatusCode.Should().Be(HttpStatusCode.OK, await selection.Content.ReadAsStringAsync());
    }

    private async Task<Guid> PoolWorkloadAsync(string poolId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var applicationId = await db.PluginPools.AsNoTracking()
            .Where(pool => pool.Id == poolId).Select(pool => pool.ApplicationId).SingleAsync();
        return await db.Workloads().WorkloadInstances.AsNoTracking()
            .Where(instance => instance.GroupInstanceId == applicationId!.Value)
            .Select(instance => instance.Id).SingleAsync();
    }

    private async Task<WorkloadArtifactResponse> RevealAsync(Guid workloadId, string format)
    {
        using var response = await client.PostAsync($"/api/workloads/{workloadId}/artifacts/reveal?format={format}", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<WorkloadArtifactResponse>())!;
    }

    private async Task<string> TokenHashAsync(string poolId)
    {
        using var scope = factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginPools.AsNoTracking()
            .SingleAsync(pool => pool.Id == poolId)).TokenHash;
    }

    private async Task<string> TokenAsync(string poolId)
    {
        using var scope = factory.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginPools.AsNoTracking()
            .SingleAsync(pool => pool.Id == poolId);
        return scope.ServiceProvider.GetRequiredService<PoolTokenProtector>().Unprotect(poolId, row.ProtectedToken!);
    }

    private async Task ArrangeAdministratorAsync()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync($"admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
    }
}
