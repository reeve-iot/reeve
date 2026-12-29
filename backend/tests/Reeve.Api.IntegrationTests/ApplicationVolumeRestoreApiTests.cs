using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Contracts.Applications;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Testing;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ApplicationVolumeRestoreApiTests : IAsyncLifetime
{
    private const string TypeId = "matter-bridge";
    private const string RestoreFabric = "existingClaim.fabric";
    private const string KeptVolume = "reeve-wl-matter-bridge-matter-bridge-0a1b2c3d-fabric";

    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public ApplicationVolumeRestoreApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"application-restore-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
    }

    public ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        client.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_deploy_that_restores_a_kept_volume_binds_the_workload_to_it_and_offers_it_no_longer()
    {
        await KeepTheFabricOfARemovedBridgeAsync();
        (await OfferedVolumesAsync()).Should().Equal(KeptVolume);

        var deploy = await DeployAsync(Restore(KeptVolume));

        deploy.StatusCode.Should().Be(HttpStatusCode.Created, await deploy.Content.ReadAsStringAsync());
        var deployed = (await deploy.Content.ReadFromJsonAsync<ApplicationDto>())!;
        var row = (await RowsAsync()).Should().ContainSingle().Subject;
        row.GroupInstanceId.Should().Be(deployed.Id);
        row.RestoreBindingUnresolved.Should().BeFalse();
        row.GetResolvedParameters().Should().Contain(RestoreFabric, KeptVolume);
        (await OfferedVolumesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_deploy_whose_restore_fails_deploys_nothing_and_the_kept_volume_can_still_be_restored()
    {
        await KeepTheFabricOfARemovedBridgeAsync();

        var refused = await DeployAsync(Restore("a-volume-nobody-kept"));

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
        (await client.GetFromJsonAsync<List<ApplicationDto>>("/api/applications"))
            .Should().NotContain(application => application.TypeId == TypeId);
        var row = (await RowsAsync()).Should().ContainSingle().Subject;
        row.State.Should().Be(WorkloadInstanceState.Terminating);
        row.RestoreBindingUnresolved.Should().BeTrue();

        await CompleteTeardownAsync(row.Id);
        (await OfferedVolumesAsync()).Should().Equal(KeptVolume);
        (await DeployAsync(Restore(KeptVolume))).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_restore_into_a_volume_the_application_does_not_have_is_refused_and_creates_no_workload()
    {
        await KeepTheFabricOfARemovedBridgeAsync();
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal) { ["existingClaim.pairings"] = KeptVolume };

        var preview = await PreviewAsync(parameters);
        var deploy = await client.PostAsJsonAsync(
            $"/api/applications/types/{TypeId}/deploy",
            new ApplicationDeployRequest { RequirementsFingerprint = "any", Parameters = parameters });

        preview.StatusCode.Should().Be(HttpStatusCode.Conflict);
        deploy.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await deploy.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be(ApplicationRefusedException.Invalid);
        problem.GetProperty("detail").GetString().Should().Contain("existingClaim.pairings");
        (await RowsAsync()).Should().BeEmpty();
    }

    private static Dictionary<string, string?> Restore(string volume)
        => new(StringComparer.Ordinal) { [RestoreFabric] = volume };

    private Task<HttpResponseMessage> PreviewAsync(IReadOnlyDictionary<string, string?> parameters)
        => client.PostAsJsonAsync(
            $"/api/applications/types/{TypeId}/preview", new ApplicationPreviewRequest { Parameters = parameters });

    private async Task<HttpResponseMessage> DeployAsync(IReadOnlyDictionary<string, string?> parameters)
    {
        var response = await PreviewAsync(parameters);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var preview = (await response.Content.ReadFromJsonAsync<ApplicationPreviewResponse>())!;
        preview.Consent.Ok.Should().BeTrue(preview.Consent.Error);
        return await client.PostAsJsonAsync(
            $"/api/applications/types/{TypeId}/deploy",
            new ApplicationDeployRequest
            {
                RequirementsFingerprint = preview.RequirementsFingerprint!,
                Parameters = parameters,
            });
    }

    private async Task<IReadOnlyList<string>> OfferedVolumesAsync()
        => [.. (await client.GetFromJsonAsync<RetainedVolumeListResponse>(
            $"/api/workloads/retained-volumes?pluginTypeId={TypeId}"))!.Items.Select(volume => volume.ResourceName)];

    private async Task<List<WorkloadInstance>> RowsAsync()
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Workloads().WorkloadInstances.AsNoTracking()
            .Where(row => row.GroupId == TypeId)
            .ToListAsync();
    }

    private async Task CompleteTeardownAsync(Guid workloadInstanceId)
    {
        using var scope = factory.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>()
            .GetByIdAsync(workloadInstanceId, CancellationToken.None);
        (await scope.ServiceProvider.GetRequiredService<IWorkloadLifecycleService>()
            .CompleteTeardownAsync(row!, CancellationToken.None)).Should().BeTrue();
    }

    private async Task KeepTheFabricOfARemovedBridgeAsync()
    {
        using var scope = factory.Services.CreateScope();
        var settings = await scope.ServiceProvider.GetRequiredService<IWorkloadOrchestratorSettingsService>()
            .GetAsync(CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<IRetainedVolumeRepository>().AddAsync(
            RetainedVolume.Record(
                Guid.NewGuid(), TypeId, "matter-bridge", "fabric", KeptVolume, "256Mi", VolumeCriticality.Critical, null,
                settings.EffectiveProvider, RetainedVolumeSchemeId.Kubernetes, Guid.NewGuid(), Guid.NewGuid(),
                scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow),
            CancellationToken.None);
    }
}
