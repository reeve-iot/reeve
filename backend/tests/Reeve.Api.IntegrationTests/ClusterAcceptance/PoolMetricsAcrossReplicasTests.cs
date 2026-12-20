using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolMetricsAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan Reported = HostRegistryGrain.Warmup + PoolHostBounds.Settled + MetricsWireLimits.FlushInterval;

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    public async Task Every_measurement_of_a_pooled_plugin_reaches_the_one_replica_that_mirrors_its_meters_although_the_registrations_of_the_replicas_change()
    {
        var instanceTag = Guid.NewGuid().ToString("N");
        using var mirrored = new MirroredCommands(instanceTag);
        var settings = new Dictionary<string, string> { ["meter"] = "on", ["meter-instance"] = instanceTag };
        var rig = await PoolHostArrangement.StartAsync(factory, "pooled-metrics-home");
        Exception? failure = null;
        try
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            var instanceId = await rig.CreateInstanceAsync(enabled: true, PoolHostArrangement.PluginTypeId, settings);
            var deviceId = await rig.SeedDeviceAsync(instanceId);
            await PoolHostArrangement.WaitRunningAsync(rig.B.Services, instanceId);
            await PoolHostArrangement.WaitRunningAsync(rig.C.Services, instanceId);
            var registrationOfB = rig.B.Services.GetRequiredService<IPoolObserverRegistrations>();
            var registrationOfC = rig.C.Services.GetRequiredService<IPoolObserverRegistrations>();

            var newest = new[] { registrationOfB, registrationOfC, registrationOfB };
            for (var command = 1; command <= newest.Length; command++)
            {
                await newest[command - 1].RegisterNowAsync(CancellationToken.None);
                using var echo = await rig.SendEchoAsync(rig.B, deviceId);
                echo.StatusCode.Should().Be(HttpStatusCode.OK, await echo.Content.ReadAsStringAsync());
                var expected = command;
                await Waits.UntilAsync(
                    () => mirrored.Total == expected,
                    $"the replica that mirrors the meters of the pool has counted {expected} commands of the plugin after the registration of another replica became the newest",
                    Reported);
            }

            mirrored.Sources.Should().Be(1);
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

    private sealed class MirroredCommands : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly ConcurrentDictionary<object, long> bySource = new(ReferenceEqualityComparer.Instance);

        public MirroredCommands(string instanceTag)
        {
            listener.InstrumentPublished = (instrument, source) =>
            {
                if (instrument.Meter.Name == "Reeve.Plugins.PoolFixture"
                    && instrument.Name == "reeve_pool_fixture_commands_total"
                    && instrument.Meter.Tags?.Any(tag => tag.Key == "instance_id" && Equals(tag.Value, instanceTag)) == true
                    && instrument.Meter.Scope is { } scope)
                {
                    source.EnableMeasurementEvents(instrument, scope);
                }
            };
            listener.SetMeasurementEventCallback<long>((_, value, _, state) => bySource.AddOrUpdate(state!, value, (_, held) => held + value));
            listener.Start();
        }

        public long Total => bySource.Values.Sum();

        public int Sources => bySource.Count;

        public void Dispose() => listener.Dispose();
    }
}
