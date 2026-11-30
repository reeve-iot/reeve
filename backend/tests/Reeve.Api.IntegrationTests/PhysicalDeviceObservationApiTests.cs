using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PhysicalDeviceObservationApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly List<IDisposable> hosts = [];

    public PhysicalDeviceObservationApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public void Dispose()
    {
        foreach (var host in hosts) host.Dispose();
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    [Fact]
    public async Task Detail_reports_a_replicated_instance_as_its_view_describes_it()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var (pluginInstanceId, sourceId) = await SeedSourceAsync();
        var workloadInstanceId = await SeedWorkloadInstanceAsync(pluginInstanceId, "adapter");

        var views = new FixedViews(new ObservationFreshness(
            ObservationAvailability.Replicated, Complete: false, BehindOwner: TimeSpan.FromMilliseconds(1500),
            OwnerPaused: true));
        var client = ClientWith(views);

        var detail = await client.GetFromJsonAsync<PhysicalDeviceDetailResponse>($"api/devices/sources/{sourceId}");

        detail!.WorkloadObservation.Should().ContainSingle().Which.Should().Be(new WorkloadObservationDiagnosticsResponse(
            workloadInstanceId, "adapter", "Replicated", Complete: false, BehindOwnerMs: 1500, OwnerPaused: true));
        views.AskedFor.Should().Equal(pluginInstanceId);
    }

    [Fact]
    public async Task Detail_asks_the_view_about_its_instances_at_once_and_keeps_them_in_order()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var (pluginInstanceId, sourceId) = await SeedSourceAsync();
        var second = await SeedWorkloadInstanceAsync(pluginInstanceId, "b-adapter");
        var first = await SeedWorkloadInstanceAsync(pluginInstanceId, "a-adapter");

        var views = new RendezvousViews(expected: 2);
        var detail = await ClientWith(views)
            .GetFromJsonAsync<PhysicalDeviceDetailResponse>($"api/devices/sources/{sourceId}");

        detail!.WorkloadObservation!.Select(row => (row.WorkloadInstanceId, row.Availability)).Should().Equal(
            (first, "Replicated"), (second, "Replicated"));
    }

    [Fact]
    public async Task Detail_reports_not_replicated_when_nothing_replicates_the_instance()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var (pluginInstanceId, sourceId) = await SeedSourceAsync();
        var workloadInstanceId = await SeedWorkloadInstanceAsync(pluginInstanceId, "adapter");

        var response = await factory.CreateClient().GetAsync($"api/devices/sources/{sourceId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await response.Content.ReadFromJsonAsync<PhysicalDeviceDetailResponse>();
        detail!.WorkloadObservation.Should().ContainSingle().Which.Should().Be(new WorkloadObservationDiagnosticsResponse(
            workloadInstanceId, "adapter", "Unavailable", Complete: false, BehindOwnerMs: null, OwnerPaused: false));
    }

    [Fact]
    public async Task Detail_reports_an_empty_list_for_a_source_whose_plugin_runs_no_workloads()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var (_, sourceId) = await SeedSourceAsync();

        var detail = await factory.CreateClient()
            .GetFromJsonAsync<PhysicalDeviceDetailResponse>($"api/devices/sources/{sourceId}");

        detail!.WorkloadObservation.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task Detail_leaves_the_diagnostics_out_for_a_caller_without_integrations_manage()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var (pluginInstanceId, sourceId) = await SeedSourceAsync();
        await SeedWorkloadInstanceAsync(pluginInstanceId, "adapter");
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.IntegrationsManage);

        var views = new FixedViews(new ObservationFreshness(ObservationAvailability.Replicated, true, null, false));
        var detail = await ClientWith(views)
            .GetFromJsonAsync<PhysicalDeviceDetailResponse>($"api/devices/sources/{sourceId}");

        detail!.WorkloadObservation.Should().BeNull();
        views.AskedFor.Should().BeEmpty("a caller who may not see the diagnostics must not cost a read of them");
    }

    [Fact]
    public async Task Rename_answers_with_the_same_diagnostics_the_read_does()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var (pluginInstanceId, sourceId) = await SeedSourceAsync();
        await SeedWorkloadInstanceAsync(pluginInstanceId, "adapter");

        var views = new FixedViews(new ObservationFreshness(ObservationAvailability.Local, true, null, false));
        var response = await ClientWith(views)
            .PutAsJsonAsync($"api/devices/sources/{sourceId}/name", new RenamePhysicalDeviceRequest("Porch light"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await response.Content.ReadFromJsonAsync<PhysicalDeviceDetailResponse>();
        detail!.WorkloadObservation.Should().ContainSingle().Which.Availability.Should().Be("Local");
    }

    private HttpClient ClientWith(IWorkloadObservationViews views)
    {
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IWorkloadObservationViews>();
            services.AddSingleton<IWorkloadObservationViews>(views);
        }));
        hosts.Add(host);
        return host.CreateClient();
    }

    private async Task<(Guid PluginInstanceId, Guid SourceId)> SeedSourceAsync()
    {
        var pluginInstanceId = await factory.CreatePluginInstanceAsync("fake-observed", "fake-observed");
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = factory.Clock.UtcNow;
        var source = new DeviceSource(pluginInstanceId, "ext-observed", "Light", "v1", now);
        dbContext.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Porch light", null, source, now));
        await dbContext.SaveChangesAsync();
        return (pluginInstanceId, source.Id);
    }

    private async Task<Guid> SeedWorkloadInstanceAsync(Guid pluginInstanceId, string workloadId)
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>();
        var instance = WorkloadInstance.Create(Guid.NewGuid(), pluginInstanceId, "fake-observed", workloadId, factory.Clock.UtcNow);
        await repository.AddAsync(instance);
        return instance.Id;
    }

    private sealed class RendezvousViews(int expected) : IWorkloadObservationViews, IWorkloadObservationView
    {
        private readonly TaskCompletionSource _together = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inFlight;

        public IWorkloadObservationView For(Guid pluginInstanceId) => this;

        public async ValueTask<ObservationFreshness> GetFreshnessAsync(Guid instanceId, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _inFlight) >= expected) _together.TrySetResult();
            try
            {
                await _together.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return new ObservationFreshness(ObservationAvailability.Replicated, true, null, false);
            }
            catch (TimeoutException)
            {
                return new ObservationFreshness(ObservationAvailability.Unavailable, false, null, false);
            }
        }

        public ValueTask<ObservationFreshness> CatchUpAsync(Guid instanceId, TimeSpan timeout, CancellationToken ct = default) =>
            GetFreshnessAsync(instanceId, ct);

        public ValueTask RequestCheckpointAsync(Guid instanceId, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private sealed class FixedViews(ObservationFreshness freshness) : IWorkloadObservationViews, IWorkloadObservationView
    {
        public List<Guid> AskedFor { get; } = [];

        public IWorkloadObservationView For(Guid pluginInstanceId)
        {
            lock (AskedFor) AskedFor.Add(pluginInstanceId);
            return this;
        }

        public ValueTask<ObservationFreshness> GetFreshnessAsync(Guid instanceId, CancellationToken ct = default) =>
            new(freshness);

        public ValueTask<ObservationFreshness> CatchUpAsync(Guid instanceId, TimeSpan timeout, CancellationToken ct = default) =>
            new(freshness);

        public ValueTask RequestCheckpointAsync(Guid instanceId, CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}
