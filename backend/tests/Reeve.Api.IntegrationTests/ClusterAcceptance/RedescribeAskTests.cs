using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Abstractions;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "Ask")]
public sealed class RedescribeAskTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const string ExternalId = "redescribe-acceptance-source";
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InstanceBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan JobBound = TimeSpan.FromSeconds(90);

    private readonly HttpClient onA = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        AcceptanceIdentity.Set(defaultUserId);
        onA.Dispose();
    }

    [Fact]
    public async Task a_redescribe_claimed_by_a_non_owner_is_forwarded_to_the_owner_and_ends_with_the_owners_answer()
    {
        var (b, c) = await PrepareAsync("redescribe-forward");
        FencedReplica? owner = null;
        RedescribePlugin? plugin = null;
        Guid? instanceId = null;
        Exception? failure = null;
        try
        {
            owner = await factory.StartReplicaAsync("redescribe-owner", WithoutModelJobWorker, replicaId: $"acc-bz-owner-{Guid.NewGuid():N}");
            owner.Services.GetServices<IHostedService>().OfType<DeviceModelJobWorker>().Should().BeEmpty("the owner must not claim");
            plugin = RedescribePlugin.RegisterOnEvery(factory.Hosts, owner.ReplicaId);
            instanceId = await factory.CreatePluginInstanceAsync(plugin.PluginTypeId, "Redescribe acceptance");
            await factory.PublishPluginInstanceAsync(instanceId.Value);
            var instance = instanceId.Value;
            await Waits.UntilAsync(
                () => factory.Hosts.All(host => Instances(host).GetInputPlugin(instance) is not null), "every host runs the instance", InstanceBound);
            var sourceId = await SeedSourceAsync(instance);

            using var started = await onA.PostAsJsonAsync($"/api/devices/sources/{sourceId}/rediscover", new RediscoverRequest());
            started.StatusCode.Should().Be(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync());
            var jobId = (await started.Content.ReadFromJsonAsync<RediscoveryJobResponse>())!.Id;

            RediscoveryJobResponse? job = null;
            await Waits.UntilAsync(
                async () => (job = await ReadJobAsync(sourceId, jobId)).State is not (DeviceModelJobStates.Queued or DeviceModelJobStates.Running),
                "the redescribe job ended", JobBound);

            job!.State.Should().Be(DeviceModelJobStates.Failed, $"the owner answers NotSupported; the job reads {job.State}/{job.Reason}");
            job.Reason.Should().Be("not-supported", "only the owner's copy answers NotSupported, and its answer came back over the ask");

            var calls = plugin.Calls;
            calls.Should().NotBeEmpty().And.OnlyContain(call => call.SourceId == ExternalId, "every copy was asked about the job's source");
            var asked = calls.Select(call => call.ReplicaId).ToList();
            asked.Should().OnlyHaveUniqueItems("the claimer asks itself once and each peer at most once");
            asked[0].Should().BeOneOf([ReplicaIdOf(factory.Services), b.ReplicaId, c.ReplicaId], "a host with a job worker claimed the job")
                .And.NotBe(owner.ReplicaId, "the claimer's copy answered NotOwner before anything was forwarded");
            var claimer = factory.Hosts.Single(host => ReplicaIdOf(host) == asked[0]);
            var peers = await claimer.GetRequiredService<IReplicaRequestRelay>().ListLivePeersAsync();
            asked.Should().Equal(
                [asked[0], .. peers.TakeWhile(peer => peer != owner.ReplicaId), owner.ReplicaId],
                "each peer before the owner answered NotOwner, and no copy ran after the owner's answer");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await EndAsync(failure, instanceId, plugin, owner);
        }
    }

    private async Task<(FencedReplica B, FencedReplica C)> PrepareAsync(string history)
    {
        await factory.ResetDatabaseAsync();
        var peers = await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, history);
        return peers;
    }

    private static void WithoutModelJobWorker(IServiceCollection services)
    {
        var workers = services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(DeviceModelJobWorker)).ToList();
        foreach (var worker in workers)
        {
            services.Remove(worker);
        }
    }

    private static IPluginInstanceManager Instances(IServiceProvider host) => host.GetRequiredService<IPluginInstanceManager>();

    private static string ReplicaIdOf(IServiceProvider host) => host.GetRequiredService<IReplicaRequestRelay>().Local.ReplicaId;

    private async Task<Guid> SeedSourceAsync(Guid instanceId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = DateTimeOffset.UtcNow;
        var source = new DeviceSource(instanceId, ExternalId, "Light", "1.0.0", now);
        db.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Redescribed light", null, source, now));
        await db.SaveChangesAsync();
        return source.Id;
    }

    private async Task<RediscoveryJobResponse> ReadJobAsync(Guid sourceId, Guid jobId)
    {
        using var response = await onA.GetAsync($"/api/devices/sources/{sourceId}/rediscover/{jobId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<RediscoveryJobResponse>())!;
    }

    private async Task RetireAsync(Guid instanceId)
    {
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var row = await db.PluginInstances.SingleAsync(instance => instance.Id == instanceId);
            row.SetEnabled(false, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        }

        await factory.PublishPluginInstanceAsync(instanceId);
        await Waits.UntilAsync(
            () => factory.Hosts.All(host => !Instances(host).IsInstanceRunning(instanceId)), "every host stopped the retired instance", InstanceBound);
    }

    private async Task EndAsync(Exception? failure, Guid? instanceId, RedescribePlugin? plugin, FencedReplica? owner)
    {
        var problems = new List<Exception>();
        if (instanceId is { } instance)
        {
            try
            {
                await RetireAsync(instance);
            }
            catch (Exception retireFailure)
            {
                problems.Add(retireFailure);
            }
        }

        plugin?.Dispose();
        if (owner is not null)
        {
            try
            {
                factory.Reconnect(owner.Services);
                await factory.StopReplicaAsync(owner);
            }
            catch (Exception stopFailure)
            {
                problems.Add(stopFailure);
            }
        }

        try
        {
            if (problems.Count > 0)
            {
                throw new AggregateException("The history's instance or owner was not put away.", failure is null ? problems : [failure, .. problems]);
            }
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }

    private sealed class RedescribePlugin : IDisposable
    {
        private readonly ConcurrentQueue<(string ReplicaId, string SourceId)> calls = new();
        private readonly List<PluginRegistry> registries = [];
        private readonly string ownerReplicaId;

        private RedescribePlugin(string pluginTypeId, string ownerReplicaId)
        {
            PluginTypeId = pluginTypeId;
            this.ownerReplicaId = ownerReplicaId;
        }

        public string PluginTypeId { get; }

        public IReadOnlyList<(string ReplicaId, string SourceId)> Calls => [.. calls];

        public static RedescribePlugin RegisterOnEvery(IEnumerable<IServiceProvider> hosts, string ownerReplicaId)
        {
            var plugin = new RedescribePlugin($"acceptance-redescribe-{Guid.NewGuid():N}", ownerReplicaId);
            foreach (var host in hosts)
            {
                var registry = host.GetRequiredService<PluginRegistry>();
                registry.TryRegister(new Factory(plugin, ReplicaIdOf(host)), PluginFactoryOrigin.HotNativeInstall, null)
                    .Should().BeTrue("the history's plugin type is new on every host");
                plugin.registries.Add(registry);
            }

            return plugin;
        }

        public void Dispose()
        {
            foreach (var registry in registries)
            {
                registry.Unregister(PluginTypeId);
            }
        }

        private sealed class Factory(RedescribePlugin owner, string replicaId) : IPluginFactory
        {
            public string PluginTypeId => owner.PluginTypeId;

            public string DisplayName => "Acceptance redescribe";

            public string Description => "An input plugin whose redescribe only one host's copy can answer.";

            public PluginCategory Category => PluginCategory.Input;

            public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

            public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
                new Copy(owner, replicaId);
        }

        private sealed class Copy(RedescribePlugin owner, string replicaId) : IInputPlugin
        {
            public bool SupportsRedescribe => true;

            public ValueTask<RedescribeResult> RedescribeDeviceAsync(string sourceId, RedescribeOptions options, CancellationToken ct)
            {
                owner.calls.Enqueue((replicaId, sourceId));
                return ValueTask.FromResult<RedescribeResult>(
                    replicaId == owner.ownerReplicaId ? new RedescribeResult.NotSupported("owner") : new RedescribeResult.NotOwner());
            }

            public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
                Task.CompletedTask;

            public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, "Acceptance redescribe plugin.", DateTimeOffset.UtcNow);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
