using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Requests;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests.ClusterHost.Helpers;

[Collection("IntegrationTests")]
public sealed class HelpersAcrossReplicasTests(ReeveApiFactory factory)
{
    private readonly HttpClient client = factory.CreateClient();

    [Fact]
    public async Task A_helper_edit_on_the_host_rewires_the_replicas_dispatch()
    {
        await PrepareAsync();
        var kitchen = await CreateDeviceAsync("kitchen");
        var pantry = await CreateDeviceAsync("pantry");
        var recorder = new RecordingHelperQueue();
        await using var replica = await StartReplicaAsync(recorder);

        var helper = await CreateHelperAsync("warm", "kitchen");
        (await ReportAsync(factory, replica, recorder, kitchen)).Should().Equal(helper);
        (await ReportAsync(factory, replica, recorder, pantry)).Should().BeEmpty();

        var update = await client.PutAsJsonAsync($"api/helpers/{helper}", new UpdateHelperRequest("warm", null, ExpressionBody: Body("pantry")));
        update.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReportAsync(factory, replica, recorder, kitchen)).Should().BeEmpty("the edit moved the helper's dependency off kitchen");
        (await ReportAsync(factory, replica, recorder, pantry)).Should().Equal(helper);

        (await client.DeleteAsync($"api/helpers/{helper}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ReportAsync(factory, replica, recorder, pantry)).Should().BeEmpty("the helper is gone");
    }

    [Fact]
    public async Task A_device_rename_on_the_host_rewires_the_replicas_dispatch()
    {
        await PrepareAsync();
        var galley = await CreateDeviceAsync("galley");
        var kitchen = await CreateDeviceAsync("kitchen");
        var recorder = new RecordingHelperQueue();
        await using var replica = await StartReplicaAsync(recorder);
        var helper = await CreateHelperAsync("warm", "galley");
        (await ReportAsync(factory, replica, recorder, galley)).Should().Equal(helper);
        (await ReportAsync(factory, replica, recorder, kitchen)).Should().BeEmpty();

        await RenameAsync(galley, "scullery");
        (await ReportAsync(factory, replica, recorder, galley)).Should().BeEmpty("the device no longer carries the name the helper reads");

        await RenameAsync(kitchen, "galley");
        (await ReportAsync(factory, replica, recorder, kitchen)).Should().Equal(helper);
    }

    [Fact]
    public async Task A_device_report_on_the_replica_reevaluates_a_helper_created_on_the_host()
    {
        await PrepareAsync();
        var kitchen = await CreateDeviceAsync("kitchen");
        await using var replica = await StartReplicaAsync(null);
        var helper = await CreateHelperAsync("warm", "kitchen");
        await EventuallyAsync(async () => await ValueOfAsync(helper) == "1");

        await SetStateAsync(kitchen, 2);
        await factory.AwaitAppliedAsync(replica.Services);
        await PublishAsync(replica, kitchen);

        await EventuallyAsync(async () => await ValueOfAsync(helper) == "2");
    }

    [Fact]
    public async Task A_device_report_on_a_fenced_replica_reevaluates_the_helper()
    {
        await PrepareAsync();
        var kitchen = await CreateDeviceAsync("kitchen");
        await using var replica = await StartReplicaAsync(null);
        var helper = await CreateHelperAsync("warm", "kitchen");
        await EventuallyAsync(async () => await ValueOfAsync(helper) == "1");
        await factory.AwaitAppliedAsync(replica.Services);

        await replica.FenceAsync();
        await SetStateAsync(kitchen, 2);
        await PublishAsync(replica, kitchen);

        await EventuallyAsync(async () => await ValueOfAsync(helper) == "2");
    }

    private async Task PrepareAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        factory.Clock.Reset();
    }

    private Task<FencedReplica> StartReplicaAsync(RecordingHelperQueue? recorder) =>
        FencedReplica.StartServingAsync(factory, recorder is null ? null : services => services.AddSingleton<IHelperEvaluationQueue>(recorder));

    internal static string Body(string device) => $$"""jsonPath(${deviceRaw.{{device}}}, "$.v", "Int")""";

    private Task<Guid> CreateDeviceAsync(string name) => CreateDeviceAsync(factory, name);

    internal static async Task<Guid> CreateDeviceAsync(ReeveApiFactory factory, string name)
    {
        var plugin = await factory.CreatePluginInstanceAsync("virtual-devices", "VD " + name);
        var id = await factory.CreateLogicalDeviceAsync("Sensor", name, null, plugin, "ext-" + name);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var device = await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == id);
        var now = factory.Clock.UtcNow;
        db.DeviceCurrentStates.Add(new DeviceCurrentState(device.ActiveSourceId!.Value, JsonDocument.Parse("""{"v":1}"""), now, now));
        await db.SaveChangesAsync();
        return id;
    }

    private async Task SetStateAsync(Guid deviceId, int value)
    {
        factory.Clock.UtcNow = factory.Clock.UtcNow.AddSeconds(1);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var device = await db.LogicalDevices.Include(d => d.Sources).ThenInclude(s => s.CurrentState).SingleAsync(d => d.Id == deviceId);
        var now = factory.Clock.UtcNow;
        device.Sources.First(s => s.Id == device.ActiveSourceId).CurrentState!.Update(JsonDocument.Parse($$"""{"v":{{value}}}"""), now, now);
        await db.SaveChangesAsync();
    }

    private Task<Guid> CreateHelperAsync(string name, string device) => CreateHelperAsync(client, name, device);

    internal static async Task<Guid> CreateHelperAsync(HttpClient client, string name, string device)
    {
        var request = new CreateHelperRequest("ExpressionDerived", name, name + " display", "0", "{}", null,
            ExpressionBody: Body(device), EvaluationDebounceMs: 0, ResultType: "Int");
        var response = await client.PostAsJsonAsync("api/helpers", request);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<HelperDto>())!.Id;
    }

    private async Task RenameAsync(Guid device, string name) =>
        (await client.PutAsJsonAsync($"api/logical-devices/{device}/name", new RenameLogicalDeviceRequest(name)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

    private async Task<string?> ValueOfAsync(Guid helper) =>
        (await client.GetFromJsonAsync<HelperDto>($"api/helpers/{helper}"))?.ValueJson.Trim();

    internal static async Task PublishAsync(FencedReplica replica, Guid deviceId)
    {
        var snapshot = new DeviceStateSnapshot(deviceId, "device-" + deviceId.ToString("N"), """{"v":2}""",
            replica.Services.GetRequiredService<ISystemClock>().UtcNow);
        await replica.Services.GetRequiredService<InfrastructureDeviceStateFeed>().PublishAsync(snapshot, CancellationToken.None);
    }

    internal static async Task<Guid[]> ReportAsync(ReeveApiFactory factory, FencedReplica replica, RecordingHelperQueue recorder, Guid deviceId)
    {
        await factory.AwaitAppliedAsync(replica.Services);
        recorder.TakeAll();
        await PublishAsync(replica, deviceId);
        return recorder.TakeAll();
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        using var bound = new CancellationTokenSource(FencedReplica.Wait);
        while (!await condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), bound.Token);
        }
    }

    internal sealed class RecordingHelperQueue : IHelperEvaluationQueue
    {
        private readonly ConcurrentQueue<Guid> requests = new();

        public int Count => requests.Count;

        public void Enqueue(HelperEvaluationRequest request) => requests.Enqueue(request.HelperId);

        public async ValueTask<HelperEvaluationRequest> DequeueAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }

        public Guid[] TakeAll()
        {
            var taken = new List<Guid>();
            while (requests.TryDequeue(out var id)) taken.Add(id);
            return [.. taken];
        }
    }
}
