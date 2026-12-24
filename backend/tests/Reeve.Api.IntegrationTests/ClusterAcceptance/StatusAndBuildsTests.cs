using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Api.IntegrationTests.Bootstrap;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Abstractions;
using Reeve.Application.ReplicaStatus;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class StatusAndBuildsTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan PagePoll = TimeSpan.FromMilliseconds(500);

    private readonly HttpClient onA = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
        onA.Dispose();
    }

    [Fact]
    public async Task the_status_page_lists_the_replica_and_its_plugin_faults()
    {
        await PrepareAsync("status-faults");
        await factory.PeersAsync();
        Guid? instance = null;
        Exception? failure = null;
        try
        {
            var absent = await factory.CreatePluginInstanceAsync($"acc-absent-{Guid.NewGuid():N}", "Absent plugin");
            instance = absent;
            await factory.PublishPluginInstancesAsync();
            var self = factory.Services.GetRequiredService<IReplicaIdentity>().ReplicaId;
            var shown = await PageWhenAsync(page => FaultsOf(page, absent).Contains(self), "A reports the instance's fault");

            ReplicasOf(shown)[self].GetProperty("answered").GetBoolean().Should().BeTrue();
            IncompleteOf(shown).Should().NotContain(self);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
            if (instance is { } retired)
            {
                await RetireAsync(retired, failure);
            }
        }
    }

    [Fact]
    public async Task a_replica_shows_the_status_page_returns_its_logs_and_restarts_when_asked()
    {
        await PrepareAsync("status-restart");
        await factory.PeersAsync();
        ReplicaHost? asked = null;
        Exception? failure = null;
        try
        {
            asked = await factory.StartReplicaAsync("st-restart");
            var stopping = asked.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

            var page = await ReadPageAsync(asked.Client);
            ReplicasOf(page)[asked.ReplicaId].GetProperty("answered").GetBoolean().Should().BeTrue();

            var logs = await asked.Client.GetFromJsonAsync<SystemReplicaLogsResponse>($"/api/system/replicas/{asked.ReplicaId}/logs");
            logs!.ReplicaId.Should().Be(asked.ReplicaId);
            logs.Lines.Should().NotBeEmpty();

            using var restart = await asked.Client.PostAsJsonAsync(
                $"/api/system/replicas/{asked.ReplicaId}/restart", new SystemReplicaRestartRequest(true));
            restart.StatusCode.Should().Be(HttpStatusCode.Accepted, await restart.Content.ReadAsStringAsync());
            await Waits.UntilAsync(() => stopping.IsCancellationRequested, "the replica stops its host");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await StopAllAsync(failure, asked);
        }
    }

    private async Task<Guid> PrepareAsync(string name)
    {
        await factory.ResetDatabaseAsync();
        return await AcceptanceSupport.AdministratorAsync(factory, name);
    }

    private async Task StopAllAsync(Exception? failure, params ReplicaHost?[] replicas)
    {
        try
        {
            foreach (var replica in replicas)
            {
                if (replica is not null)
                {
                    await factory.StopReplicaAsync(replica);
                }
            }
        }
        catch (Exception stopFailure) when (failure is not null)
        {
            throw new AggregateException("A replica did not stop after the history failed.", failure, stopFailure);
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }

    private async Task RetireAsync(Guid instanceId, Exception? failure)
    {
        try
        {
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                var row = await db.PluginInstances.SingleAsync(item => item.Id == instanceId);
                row.SetEnabled(false, DateTimeOffset.UtcNow);
                await db.SaveChangesAsync();
            }

            await factory.PublishPluginInstancesAsync();
            await Waits.UntilAsync(
                () => factory.Hosts.All(host =>
                    host.GetRequiredService<IPluginFaultSnapshot>().Faulted().All(fault => fault.InstanceId != instanceId)),
                "every host clears the retired instance's fault");
        }
        catch (Exception retireFailure) when (failure is not null)
        {
            throw new AggregateException("The plugin instance was not retired after the history failed.", failure, retireFailure);
        }
    }

    private async Task<JsonElement> PageWhenAsync(Func<JsonElement, bool> accepted, string because)
    {
        using var deadline = new CancellationTokenSource(Waits.Deferred);
        var last = "none seen";
        while (true)
        {
            var page = await ReadPageAsync(onA);
            if (DegradedBoxes(page) is { Length: > 0 } degraded)
            {
                last = degraded;
            }
            else if (accepted(page))
            {
                return page;
            }

            try
            {
                await Task.Delay(PagePoll, deadline.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Not within {Waits.Deferred.TotalSeconds:0} s: {because}. Last degraded box: {last}.");
            }
        }
    }

    private static async Task<JsonElement> ReadPageAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/system/status");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string DegradedBoxes(JsonElement page) =>
        string.Join("; ", new[] { "cluster", "plugins" }.Where(id => !HasDetail(page, id))
            .Select(id => $"{id} \"{BoxOf(page, id).GetProperty("fact").GetString()}\""));

    private static bool HasDetail(JsonElement page, string box) =>
        BoxOf(page, box).TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object;

    private static JsonElement BoxOf(JsonElement page, string id) =>
        page.GetProperty("boxes").EnumerateArray().Single(box => box.GetProperty("id").GetString() == id);

    private static Dictionary<string, JsonElement> ReplicasOf(JsonElement page) =>
        BoxOf(page, "cluster").GetProperty("detail").GetProperty("replicas").EnumerateArray()
            .ToDictionary(replica => replica.GetProperty("replicaId").GetString()!, StringComparer.Ordinal);

    private static HashSet<string> FaultsOf(JsonElement page, Guid instance) =>
        BoxOf(page, "plugins").GetProperty("detail").GetProperty("faults").EnumerateArray()
            .Where(fault => fault.GetProperty("instanceId").GetGuid() == instance)
            .Select(fault => fault.GetProperty("replicaId").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

    private static string[] IncompleteOf(JsonElement page) =>
        [.. page.GetProperty("incomplete").EnumerateArray().Select(id => id.GetString()!)];
}
