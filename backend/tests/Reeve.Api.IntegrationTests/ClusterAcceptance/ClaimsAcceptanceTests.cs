using System.Diagnostics.Metrics;
using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost.Automations;
using Reeve.Api.IntegrationTests.ClusterHost.Helpers;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class ClaimsAcceptanceTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromMinutes(30);
    private readonly HttpClient client = factory.CreateClient();

    public void Dispose() => client.Dispose();

    [Fact]
    [Trait("History", "FireOnce")]
    public async Task An_event_runs_once_on_whichever_replica_handles_it_and_a_distinct_event_right_after_runs_too()
    {
        await RunAsync(async () =>
        {
            var hosts = factory.Hosts;
            var device = await DeviceAsync("fire-once");
            var triggers = await AutomationAsync("fire-once", DeviceAutomationProbe.OnClick(device));

            for (var i = 0; i < hosts.Count; i++)
            {
                await DeviceAutomationProbe.ClickAsync(hosts[i], device, $"press-{i}");
            }

            (await DeviceAutomationProbe.SettledRunsAsync(hosts, triggers[0], hosts.Count, "each replica runs the event it handles"))
                .Should().Be(hosts.Count, "no replica runs an event a peer handled");

            await DeviceAutomationProbe.ClickAsync(hosts[0], device, "press-again");
            (await DeviceAutomationProbe.SettledRunsAsync(hosts, triggers[0], hosts.Count + 1, "the next event runs too"))
                .Should().Be(hosts.Count + 1);

            factory.AssertStillServing();
        });
    }

    [Fact]
    [Trait("History", "CameraCooldown")]
    public async Task A_camera_minimum_interval_holds_across_replicas_and_the_next_detection_after_it_fires()
    {
        await RunAsync(async () =>
        {
            var (a, b, c) = await ThreeHostsAsync();
            var camera = await DeviceAsync("interval");
            var triggers = await AutomationAsync(
                "interval", DeviceAutomationProbe.OnMotion(camera, MinimumInterval), DeviceAutomationProbe.OnClick(camera));

            await AssertOnlyTheFirstDetectionRunsAsync([a, b, c], camera, triggers);

            await LetTheIntervalPassAsync(triggers[0]);
            await DeviceAutomationProbe.StartMotionAsync(b, camera, "after-the-interval");
            (await DeviceAutomationProbe.SettledRunsAsync(factory.Hosts, triggers[0], 2, "the interval has passed, so the next detection fires"))
                .Should().Be(2);

            factory.AssertStillServing();
        });
    }

    [Fact]
    [Trait("History", "FencedClaim")]
    public async Task A_fenced_replica_claims_nothing_and_runs_nothing_and_a_serving_peer_runs_the_event_it_sees()
    {
        await RunAsync(async () =>
        {
            var (a, b, _) = await ThreeHostsAsync();
            var d = await factory.StartReplicaAsync("claims-fenced", settings: new Dictionary<string, string> { ["Cluster:RejoinBackoff"] = "00:30:00" });
            try
            {
                var device = await DeviceAsync("fenced");
                var triggers = await AutomationAsync("fenced", DeviceAutomationProbe.OnClick(device));
                await DeviceAutomationProbe.ClickAsync(d.Services, device, "before-the-fence");
                (await DeviceAutomationProbe.SettledRunsAsync(factory.Hosts, triggers[0], 1, "D runs the event it sees while it serves"))
                    .Should().Be(1);
                await d.FenceAsync();

                var key = $"acceptance-fenced:{Guid.NewGuid():N}";
                (await ClaimAsync(d.Services, key)).Should().BeFalse("a fenced replica is not serving");
                (await ClaimAsync(a, key)).Should().BeTrue("D's refusal took nothing");
                (await ClaimAsync(b, key)).Should().BeFalse("the claim A took holds for the fleet");

                await DeviceAutomationProbe.ClickAsync(d.Services, device, "seen-by-d-alone");
                await DeviceAutomationProbe.StopFiringAsync(d.Services);
                await DeviceAutomationProbe.ClickAsync(a, device, "seen-by-a");
                (await DeviceAutomationProbe.SettledRunsAsync(factory.Hosts, triggers[0], 2, "a serving peer runs the event it sees"))
                    .Should().Be(2, "a fenced replica runs nothing");
            }
            finally
            {
                await factory.StopReplicaAsync(d);
            }

            factory.AssertStillServing();
        });
    }

    [Fact]
    [Trait("History", "RedisOutage")]
    public async Task With_Redis_cut_events_still_run_once_and_minimum_intervals_and_slots_hold_while_claims_are_granted_and_rate_limits_refuse()
    {
        await RunAsync(async () =>
        {
            var (a, b, c) = await ThreeHostsAsync();
            var hosts = new[] { a, b, c };
            var button = await DeviceAsync("outage-button");
            var pressed = await AutomationAsync("outage-button", DeviceAutomationProbe.OnClick(button));
            var camera = await DeviceAsync("outage-camera");
            var watched = await AutomationAsync(
                "outage-camera", DeviceAutomationProbe.OnMotion(camera, MinimumInterval), DeviceAutomationProbe.OnClick(camera));
            var webhook = $"api/automations/triggers/webhook/{Guid.NewGuid():N}";
            using (var before = await client.PostAsync(webhook, null))
            {
                before.StatusCode.Should().Be(HttpStatusCode.NotFound, "with Redis up the limiter admits and the unknown id is not found");
            }

            using var grants = new GrantCounter();
            await factory.CutRedisAsync();

            await Task.WhenAll(hosts.Select((host, i) => DeviceAutomationProbe.ClickAsync(host, button, $"during-outage-{i}")));
            (await DeviceAutomationProbe.SettledRunsAsync(hosts, pressed[0], hosts.Length, "every replica runs the event it sees without Redis"))
                .Should().Be(hosts.Length);

            await AssertOnlyTheFirstDetectionRunsAsync(hosts, camera, watched);

            var key = $"acceptance-outage:{Guid.NewGuid():N}";
            foreach (var host in hosts)
            {
                (await ClaimAsync(host, key)).Should().BeTrue("a claim nobody can answer is granted");
            }

            grants.Count.Should().BeGreaterThanOrEqualTo(hosts.Length, "each claim was granted by the policy and counted");

            var workflow = Guid.NewGuid();
            var gates = hosts.Select(host => host.GetRequiredService<IWorkflowRunSlotGate>()).ToArray();
            var (onA, onB) = (Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
            try
            {
                (await gates[0].TryAcquireAsync(workflow, onA, 2, default)).Should().BeTrue();
                (await gates[1].TryAcquireAsync(workflow, onB, 2, default)).Should().BeTrue();
                (await gates[2].TryAcquireAsync(workflow, Guid.NewGuid().ToString("N"), 2, default)).Should().BeFalse("slots live on PostgreSQL, which the cut leaves");
            }
            finally
            {
                await gates[0].ReleaseAsync(workflow, onA);
                await gates[1].ReleaseAsync(workflow, onB);
            }

            using (var during = await client.PostAsync(webhook, null))
            {
                during.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, "a named rate limit fails closed without Redis and the outage answers 503");
            }

            factory.AssertStillServing();
        });
    }

    private async Task<(IServiceProvider A, IServiceProvider B, IServiceProvider C)> ThreeHostsAsync()
    {
        var (b, c) = await factory.PeersAsync();
        return (factory.Services, b.Services, c.Services);
    }

    private Task<Guid> DeviceAsync(string name) => HelperReconcilerReplicaTests.CreateDeviceAsync(factory, $"{name}-{Guid.NewGuid():N}");

    private async Task<Guid[]> AutomationAsync(string name, params CreateAutomationTriggerRequest[] requested)
    {
        var workflow = await DeviceAutomationProbe.CreateWorkflowAsync(client, name);
        var automation = await DeviceAutomationProbe.CreateAutomationAsync(client, name, workflow, requested);
        await factory.AwaitAppliedAsync();
        return [.. requested.Select(request => automation.Triggers.Single(trigger => trigger.TriggerTypeId == request.TriggerTypeId).Id)];
    }

    private async Task AssertOnlyTheFirstDetectionRunsAsync(IReadOnlyList<IServiceProvider> hosts, Guid camera, Guid[] motionThenClick)
    {
        await DeviceAutomationProbe.StartMotionAsync(hosts[0], camera, "stretch-0");
        (await DeviceAutomationProbe.SettledRunsAsync(hosts, motionThenClick[0], 1, "the first detection takes the interval and fires"))
            .Should().Be(1);

        for (var i = 1; i < hosts.Count; i++)
        {
            await DeviceAutomationProbe.StartMotionAsync(hosts[i], camera, $"stretch-{i}");
            await DeviceAutomationProbe.ClickAsync(hosts[i], camera, $"after-stretch-{i}");
        }

        (await DeviceAutomationProbe.SettledRunsAsync(hosts, motionThenClick[1], hosts.Count - 1, "each peer has handled the click that followed its detection"))
            .Should().Be(hosts.Count - 1);
        (await DeviceAutomationProbe.SettledRunsAsync(hosts, motionThenClick[0], 1, "the first detection's run stays logged"))
            .Should().Be(1, "the peers see new stretches, and the interval the first one took refuses them");
    }

    private async Task LetTheIntervalPassAsync(Guid trigger)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.Database.ExecuteSqlAsync(
                $"UPDATE automations.trigger_marks SET at_utc = at_utc - {MinimumInterval} WHERE trigger_id = {trigger}"))
            .Should().Be(1);
    }

    private static Task<bool> ClaimAsync(IServiceProvider host, string key) =>
        host.GetRequiredService<WindowClaim>().TryClaimAsync("acceptance", key, TimeSpan.FromMinutes(1), "acceptance", CancellationToken.None);

    private async Task RunAsync(Func<Task> history)
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(TimeSpan.FromSeconds(60));
        await factory.SeedHouseholdMemberAsync();
        Exception? failure = null;
        try
        {
            await history();
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }

    private sealed class GrantCounter : IDisposable
    {
        private readonly MeterListener listener = new();
        private long count;

        public GrantCounter()
        {
            listener.InstrumentPublished = (instrument, subscriber) =>
            {
                if (instrument.Meter.Name == ClusterDiagnostics.Name && instrument.Name == "reeve_cluster.redis.policy_uses")
                {
                    subscriber.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                string? primitive = null, policy = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "primitive") primitive = tag.Value as string;
                    if (tag.Key == "policy") policy = tag.Value as string;
                }

                if (primitive == "claim" && policy == "grant")
                {
                    Interlocked.Add(ref count, value);
                }
            });
            listener.Start();
        }

        public long Count => Interlocked.Read(ref count);

        public void Dispose() => listener.Dispose();
    }
}
