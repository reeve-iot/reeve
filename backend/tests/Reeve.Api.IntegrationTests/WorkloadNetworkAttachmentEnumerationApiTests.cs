using System.Net;
using System.Net.Http.Json;
using Docker.DotNet;
using AwesomeAssertions;
using k8s;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Network;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkloadNetworkAttachmentEnumerationApiTests : IAsyncLifetime
{
    private const string Endpoint = "/api/workloads/network-attachments";
    private const string WorkloadsNamespace = "reeve-workloads";

    private readonly ReeveApiFactory factory;
    private readonly List<WebApplicationFactory<Program>> derivedFactories = [];
    private readonly List<HttpClient> clients = [];

    public WorkloadNetworkAttachmentEnumerationApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public ValueTask InitializeAsync() => new ValueTask(factory.ResetDatabaseAsync());

    public ValueTask DisposeAsync()
    {
        TestAuthHandler.ExcludedPermissions.Remove(PermissionCodes.IntegrationsManage);

        foreach (var client in clients)
        {
            client.Dispose();
        }

        foreach (var derived in derivedFactories)
        {
            derived.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("kubernetes")]
    [InlineData("docker")]
    [InlineData("manual")]
    public async Task One_integration_test_per_provider_through_the_real_authorization_pipeline(string providerId)
    {
        var provider = WorkloadProviderId.Parse(providerId);
        var client = await CreateClientForAsync(provider);

        var response = await client.GetAsync(Endpoint);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await response.Content.ReadFromJsonAsync<WorkloadNetworkAttachmentListResponse>())!;
        body.Provider.Should().Be(provider);

        switch (providerId)
        {
            case "kubernetes":
                body.UnavailableReason.Should().BeNull();
                body.Items.Should().ContainSingle();
                body.Items[0].Name.Should().Be("iot-macvlan");
                break;

            case "docker":
                body.UnavailableReason.Should().BeNull();
                body.Items.Select(i => i.Name).Should().BeEquivalentTo("reeve-workloads", "operator-bridge");
                break;

            default:
                body.Items.Should().BeEmpty();
                body.UnavailableReason.Should()
                    .Be(WorkloadNetworkAttachmentUnavailableReasons.NotSupported);
                break;
        }
    }

    [Fact]
    public async Task A_caller_without_integrations_manage_is_403_and_a_caller_with_it_is_200()
    {
        var client = await CreateClientForAsync(ManualProvider.Id);

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.IntegrationsManage);
        try
        {
            var refused = await client.GetAsync(Endpoint);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            TestAuthHandler.ExcludedPermissions.Remove(PermissionCodes.IntegrationsManage);
        }

        var allowed = await client.GetAsync(Endpoint);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_degraded_enumeration_does_not_block_an_unrelated_flow()
    {
        var client = await CreateClientForAsync(
            KubernetesProvider.Id,
            kubernetesAnswer: new WorkloadNetworkAttachmentListResponse
            {
                Provider = KubernetesProvider.Id,
                Items = [],
                UnavailableReason = WorkloadNetworkAttachmentUnavailableReasons.ProviderUnavailable,
            });

        var degraded = await client.GetAsync(Endpoint);
        degraded.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await degraded.Content.ReadFromJsonAsync<WorkloadNetworkAttachmentListResponse>())!;
        body.Items.Should().BeEmpty();
        body.UnavailableReason.Should()
            .Be(WorkloadNetworkAttachmentUnavailableReasons.ProviderUnavailable);

        var inventory = await client.GetAsync("/api/workloads/node-inventory");
        inventory.StatusCode.Should().Be(HttpStatusCode.OK);

        var orchestratorSettings = await client.GetAsync("/api/integrations/workload-orchestrator");
        orchestratorSettings.StatusCode.Should().Be(HttpStatusCode.OK);

        var again = await client.GetAsync(Endpoint);
        again.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<HttpClient> CreateClientForAsync(
        WorkloadProviderId provider,
        WorkloadNetworkAttachmentListResponse? kubernetesAnswer = null)
    {
        var kubernetesSource = new StubSource(KubernetesProvider.Id)
        {
            Answer = kubernetesAnswer ?? new WorkloadNetworkAttachmentListResponse
            {
                Provider = KubernetesProvider.Id,
                Items = [new WorkloadNetworkAttachmentDto { Name = "iot-macvlan" }],
            },
        };

        var dockerSource = new StubSource(DockerProvider.Id)
        {
            Answer = new WorkloadNetworkAttachmentListResponse
            {
                Provider = DockerProvider.Id,
                Items =
                [
                    new WorkloadNetworkAttachmentDto { Name = "reeve-workloads" },
                    new WorkloadNetworkAttachmentDto { Name = "operator-bridge" },
                ],
            },
        };

        var derived = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<INetworkAttachmentSource>();
                services.AddSingleton<INetworkAttachmentSource>(kubernetesSource);
                services.AddSingleton<INetworkAttachmentSource>(dockerSource);
            });
        });
        derivedFactories.Add(derived);

        using (var scope = derived.Services.CreateScope())
        {
            var settingsService = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Workloads.HostBootstrap.IWorkloadOrchestratorSettingsWriter>();
            await settingsService.UpdateAsync(new WorkloadOrchestratorSettings { Provider = provider }
                .WithProvider(KubernetesProvider.Id, new KubernetesProviderSettings { Namespace = WorkloadsNamespace })
                .WithProvider(DockerProvider.Id, new DockerProviderSettings { SocketUri = "unix:///var/run/docker.sock" }));
        }

        var client = derived.CreateClient();
        clients.Add(client);
        return client;
    }

    private sealed class StubSource(WorkloadProviderId provider) : INetworkAttachmentSource
    {
        public WorkloadProviderId Provider { get; } = provider;

        public required WorkloadNetworkAttachmentListResponse Answer { get; init; }

        public Task<WorkloadNetworkAttachmentListResponse> ListAsync(
            WorkloadOrchestratorSettings settings, CancellationToken cancellationToken)
            => Task.FromResult(Answer);

        public string DescribeMissing(string name) =>
            throw new NotSupportedException("this endpoint never observes");
    }
}
