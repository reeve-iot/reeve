using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolFilesAndOAuthAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly OAuthRefreshContext Context = new("https://provider.example/token", "fixture-client", "fixture-secret");

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task A_silo_fetches_and_verifies_its_build_through_host_calls_with_no_session_and_refuses_a_digest_the_backend_does_not_hold()
    {
        var rig = await PoolHostArrangement.StartAsync(factory, "pool-files-no-session");
        Exception? failure = null;
        try
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var connected = rig.B.Services.GetRequiredService<IPoolClientRoster>().Connected().Single(candidate => candidate.PoolId == pool.Id);
            using var guard = new CancellationTokenSource(PoolHostBounds.Settled);
            await rig.B.Services.GetRequiredService<PoolObserverRegistrar>().WhenRegisteredAsync(pool.Id, guard.Token);
            await rig.C.Services.GetRequiredService<PoolObserverRegistrar>().WhenRegisteredAsync(pool.Id, guard.Token);
            var build = await rig.B.Services.GetRequiredService<IPooledTypeBuilds>().BuildAsync(PoolHostArrangement.PluginTypeId, guard.Token);
            var directory = PoolFileDirectory.Resolve(pool.Id, Path.Combine(Path.GetTempPath(), "reeve-pool-files-it-" + Guid.NewGuid().ToString("N")));
            directory.Prepare();
            var clock = TimeProvider.System;
            var homes = new BindingHomes();
            using var replicas = new HostReplicas(new RegistryHostObservers(connected.Client, pool.Id), homes, clock, NullLogger.Instance);
            var caller = new GatedPoolCaller(new ObserverHostCaller(replicas, homes, clock, "silo-test"), clock);
            await using var files = new PoolPluginFiles(directory, caller, clock, NullLogger.Instance);

            var fetched = await files.EnsureAsync(PoolHostArrangement.PluginTypeId, build.FilesDigest, guard.Token);
            var unknown = async () => await files.EnsureAsync(PoolHostArrangement.PluginTypeId, new string('a', 64), guard.Token);

            fetched.Check();
            File.Exists(fetched.PathOf(build.EntryPath)).Should().BeTrue();
            (await unknown.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await rig.FinishAsync(failure);
        }
    }

    [Fact]
    public async Task The_oauth_refresh_of_a_pooled_instance_reads_its_context_from_the_pool_at_either_replica_and_has_no_pooled_instance_to_read_once_it_stopped()
    {
        var rig = await PoolHostArrangement.StartAsync(factory, "pool-oauth-read");
        Exception? failure = null;
        try
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: false);
            var config = new Dictionary<string, string>
            {
                ["probe"] = rig.Probe.Path,
                ["facade"] = "oauth.register",
                ["facade-arg"] = JsonSerializer.Serialize(new { instanceId, context = Context }, JsonSerializerOptions.Web),
            };
            using var update = await rig.B.Client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}", new UpdatePluginInstanceRequest("Pool fixture instance", true, config));
            update.StatusCode.Should().Be(HttpStatusCode.OK, await update.Content.ReadAsStringAsync());
            foreach (var replica in new[] { rig.B, rig.C })
            {
                await PoolHostArrangement.WaitRunningAsync(replica.Services, instanceId);
            }

            var atB = await rig.B.Services.GetRequiredService<IRemoteOAuthRefreshContexts>().ReadAsync(instanceId, CancellationToken.None);
            var atC = await rig.C.Services.GetRequiredService<IRemoteOAuthRefreshContexts>().ReadAsync(instanceId, CancellationToken.None);
            using var disabled = await rig.B.Client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}/enabled", new SetPluginInstanceEnabledRequest(false));
            disabled.StatusCode.Should().Be(HttpStatusCode.OK, await disabled.Content.ReadAsStringAsync());
            await Waits.UntilAsync(
                async () => await rig.C.Services.GetRequiredService<IRemoteOAuthRefreshContexts>().ReadAsync(instanceId, CancellationToken.None) is null,
                "the other replica holds no pooled instance to read once the instance stopped",
                PoolHostBounds.Registered);

            atB.Should().Be(Context);
            atC.Should().Be(Context);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await rig.FinishAsync(failure);
        }
    }
}
