using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Xunit;
using Reeve.Workloads.Providers.Docker;
using Reeve.PluginDeployment;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkloadSelfRestEndToEndTests : IDisposable
{
    private const string ConsentedWorkloadId = "rest-consented";

    private const string DeniedWorkloadId = "rest-denied";

    private readonly ReeveApiFactory baseFactory;
    private readonly WebApplicationFactory<Program> factory;

    public WorkloadSelfRestEndToEndTests(ReeveApiFactory factory)
    {
        baseFactory = factory;
        baseFactory.ResetDatabaseAsync().GetAwaiter().GetResult();

        this.factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddAuthentication()
                    .AddScheme<WorkloadRestAuthenticationOptions, WorkloadRestAuthenticationHandler>(
                        WorkloadRestAuthenticationDefaults.SchemeName, _ => { })
                    .AddPolicyScheme(
                        WorkloadRestAuthenticationDefaults.CookieOrPatOrWorkloadRestSchemeName,
                        WorkloadRestAuthenticationDefaults.CookieOrPatOrWorkloadRestSchemeName,
                        options => options.ForwardDefaultSelector = context =>
                            WorkloadRestAuthenticationDefaults.SelectScheme(
                                context.Request.Headers.Authorization.ToString()));

                services.RemoveAll<IWorkloadReconcileInputsProvider>();
                services.AddSingleton<IWorkloadReconcileInputsProvider>(new FakeReconcileInputsProvider());
            });
        });
    }

    public void Dispose() => factory.Dispose();

    [Fact]
    public async Task Consented_instance_with_a_valid_token_gets_200_with_its_OWN_config()
    {
        var (instanceId, rawToken) = await ProvisionInstanceAsync(
            ConsentedWorkloadId,
            pluginTypeId: "acme.zwave",
            parameters: new Dictionary<string, string?> { ["logLevel"] = "debug", ["apiKey"] = "s3cr3t" });

        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/workloads/self");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawToken);

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<WorkloadSelfResponse>();
        body.Should().NotBeNull();
        body!.InstanceId.Should().Be(instanceId);
        body.ModuleId.Should().Be("acme.zwave");
        body.WorkloadId.Should().Be(ConsentedWorkloadId);
        body.Parameters["logLevel"].Should().Be("debug");
        body.Parameters["apiKey"].Should().Be("***");
        body.BackendBaseUrl.Should().Be("https://reeve.example.com");
    }

    [Fact]
    public async Task A_token_only_ever_reads_its_OWN_instance_never_a_sibling()
    {
        var (instanceA, tokenA) = await ProvisionInstanceAsync(ConsentedWorkloadId, "acme.aaa", new());
        var (instanceB, _) = await ProvisionInstanceAsync(ConsentedWorkloadId, "acme.bbb", new());

        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/workloads/self");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<WorkloadSelfResponse>();
        body!.InstanceId.Should().Be(instanceA);
        body.InstanceId.Should().NotBe(instanceB);
        body.ModuleId.Should().Be("acme.aaa");
    }

    [Fact]
    public async Task Instance_without_the_consented_flag_gets_403_even_with_a_valid_token()
    {
        var (_, rawToken) = await ProvisionInstanceAsync(DeniedWorkloadId, "acme.zwave", new());

        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/workloads/self");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawToken);

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task No_bearer_is_denied()
    {
        await ProvisionInstanceAsync(ConsentedWorkloadId, "acme.zwave", new());

        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/workloads/self");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_pat_prefixed_bearer_never_authenticates_the_workload_rest_surface()
    {
        await ProvisionInstanceAsync(ConsentedWorkloadId, "acme.zwave", new());

        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/workloads/self");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "pat_not_a_real_token");

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_garbage_rwt_token_is_401()
    {
        await ProvisionInstanceAsync(ConsentedWorkloadId, "acme.zwave", new());

        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/workloads/self");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "rwt_not_a_real_token");

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_revoked_token_is_401()
    {
        var (instanceId, rawToken) = await ProvisionInstanceAsync(ConsentedWorkloadId, "acme.zwave", new());

        using (var scope = factory.Services.CreateScope())
        {
            var tokens = scope.ServiceProvider.GetRequiredService<IWorkloadTokenService>();
            await tokens.RevokeAllForInstanceAsync(instanceId);
        }

        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/workloads/self");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawToken);

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private async Task<(Guid InstanceId, string RawToken)> ProvisionInstanceAsync(
        string workloadId, string pluginTypeId, Dictionary<string, string?> parameters)
    {
        var pluginInstanceId = await baseFactory.CreatePluginInstanceAsync(pluginTypeId, $"{pluginTypeId} instance");
        await SeedConsentAsync(pluginTypeId, workloadId);

        var instanceId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>();
            var now = baseFactory.Clock.UtcNow;
            var instance = WorkloadInstance.Create(instanceId, pluginInstanceId, pluginTypeId, workloadId, now);
            instance.SetResolvedParameters(parameters, now);
            instance.SetDesiredSpecHash("sha256:deadbeef", now);
            await repository.AddAsync(instance);

            var tokens = scope.ServiceProvider.GetRequiredService<IWorkloadTokenService>();
            var minted = await tokens.MintAsync(instanceId);
            return (instanceId, minted.RawToken);
        }
    }

    private async Task SeedConsentAsync(string pluginTypeId, string workloadId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDbContext>();
        var now = baseFactory.Clock.UtcNow;
        var grant = new PluginGrant(
            Guid.NewGuid(), pluginTypeId, [DeploymentGrantPrecedence.DeployCode], [], [], now);
        grant.SetConsentedProfile(
            new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
            {
                [workloadId] = new()
                {
                    Kind = WorkloadKind.Service,
                    CallsBackendRest = string.Equals(workloadId, ConsentedWorkloadId, StringComparison.Ordinal),
                },
            }),
            now);
        db.PluginGrants.Add(grant);
        await db.SaveChangesAsync();
    }

    private sealed class FakeReconcileInputsProvider : IWorkloadReconcileInputsProvider
    {
        public Task<WorkloadReconcileInputsResult> GetInputsAsync(
            WorkloadInstance instance, CancellationToken cancellationToken = default)
        {
            var manifest = new WorkloadManifest
            {
                Id = instance.WorkloadId,
                DisplayName = instance.WorkloadId,
                Image = new WorkloadImage { Ref = "reg/img", Digest = "sha256:" + new string('a', 64) },
                Kind = WorkloadKind.Service,
                Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
                Parameters =
                [
                    new WorkloadParameter { Name = "logLevel", Type = WorkloadParameterType.Text, Required = false },
                    new WorkloadParameter { Name = "apiKey", Type = WorkloadParameterType.Password, Required = false },
                ],
            };

            var inputs = new WorkloadReconcileInputs
            {
                WorkloadManifest = manifest,
                ResolvedParameters = instance.GetResolvedParameters(),
                Settings = new WorkloadOrchestratorSettings(),
                Bootstrap = new WorkloadBootstrapContext
            {
                InstanceId = instance.Id,
                SecretName = "reeve-wl-secret",
                Values = ReeveBootstrapValueProvider.WithLibraryKeys(
                    ReeveBootstrapValueProvider.Resolve(new ReeveBootstrapInputs { InstanceId = instance.Id, GatewayBaseUrl = "wss://gw.example", BackendBaseUrl = "https://reeve.example.com" }),
                    instance.Id),
            },
                EffectiveProvider = DockerProvider.Descriptor,
                Namer = DockerResourceNamer.Instance,
                InstalledGroupVersion = "2.13.0",
            };

            return Task.FromResult(WorkloadReconcileInputsResult.Declared(inputs));
        }
    }
}
