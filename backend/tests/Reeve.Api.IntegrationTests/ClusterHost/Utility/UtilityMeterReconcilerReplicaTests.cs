using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Utility;

namespace Reeve.Api.IntegrationTests.ClusterHost.Utility;

[Collection("IntegrationTests")]
public sealed class UtilityMeterReconcilerReplicaTests(ReeveApiFactory factory) : IDisposable
{
    private const string Property = "power";
    private readonly HttpClient client = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    [Fact]
    public async Task A_delta_usage_meter_created_on_the_host_reaches_the_replicas_index()
    {
        var device = await PrepareAsync();
        await using var replica = await FencedReplica.StartServingAsync(factory);

        await CreateMeterAsync(device, "CumulativeCounter", "total");
        await CreateMeterAsync(device, "DeltaUsage");

        await EventuallyAsync(replica, series => series.Contains((device, Property)));
        replica.Services.GetRequiredService<DeltaUsageMeterIndex>().Series.Should().NotContain((device, "total"));
    }

    [Fact]
    public async Task A_measurement_kind_update_reaches_the_replicas_index()
    {
        var device = await PrepareAsync();
        var meter = await CreateMeterAsync(device, "DeltaUsage");
        await using var replica = await FencedReplica.StartServingAsync(factory);
        await EventuallyAsync(replica, series => series.Contains((device, Property)));

        var response = await client.PutAsJsonAsync($"api/utility/meters/{meter}", new UpdateUtilityMeterRequest(
            "Mains", "Electricity", device, Property, "kWh", "CumulativeCounter", null, null, true, null));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        await EventuallyAsync(replica, series => !series.Contains((device, Property)));
    }

    [Fact]
    public async Task A_meter_deleted_on_the_host_leaves_the_replicas_index()
    {
        var device = await PrepareAsync();
        var meter = await CreateMeterAsync(device, "DeltaUsage");
        await using var replica = await FencedReplica.StartServingAsync(factory);
        await EventuallyAsync(replica, series => series.Contains((device, Property)));

        (await client.DeleteAsync($"api/utility/meters/{meter}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        await EventuallyAsync(replica, series => !series.Contains((device, Property)));
    }

    private async Task<Guid> PrepareAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("admin-meters", SeedIds.AdministratorRoleId, true);
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        return await factory.CreateLogicalDeviceAsync("Sensor", "Meter source", null, plugin, "ext-1");
    }

    private async Task<Guid> CreateMeterAsync(Guid device, string kind, string property = Property)
    {
        var request = new CreateUtilityMeterRequest("Mains " + kind, "Electricity", device, property, "kWh", kind, null, null, true, null);
        var response = await client.PostAsJsonAsync("api/utility/meters", request);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<UtilityMeterResponse>())!.Id;
    }

    private static async Task EventuallyAsync(FencedReplica replica, Func<IReadOnlySet<(Guid, string)>, bool> condition)
    {
        var index = replica.Services.GetRequiredService<DeltaUsageMeterIndex>();
        using var bound = new CancellationTokenSource(FencedReplica.Wait);
        while (!condition(index.Series))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), bound.Token);
        }
    }
}
