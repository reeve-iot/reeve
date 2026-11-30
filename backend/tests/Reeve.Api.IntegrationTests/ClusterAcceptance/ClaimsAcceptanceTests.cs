using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Api.IntegrationTests.ClusterHost.Helpers;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class ClaimsAcceptanceTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(6);
    private readonly HttpClient client = factory.CreateClient();

    public void Dispose() => client.Dispose();

    [Fact]
    [Trait("History", "FireOnce")]
    public async Task One_event_seen_by_three_replicas_runs_once_and_a_distinct_event_inside_the_window_runs_too()
    {
        await RunAsync(async () =>
        {
            var hosts = factory.Hosts;
            var (device, workflow, trigger) = await ArmedAutomationAsync("DeviceEvent", "fire-once", cooldownSeconds: null);
            var window = TimeSpan.FromSeconds(factory.Services.GetRequiredService<IOptions<WorkflowOptions>>().Value.Engine.FireDedupWindowSeconds);

            var first = Stopwatch.StartNew();
            await AssertOneRunAsync(workflow, trigger, hosts, hosts.Count, ButtonPress(device, "press-1"),
                "the three copies of one event claim one fire key, and one replica runs it");

            first.Elapsed.Should().BeLessThan(window, "the second event must arrive while the first one's claim still stands");
            await AssertOneRunAsync(workflow, trigger, hosts, hosts.Count, ButtonPress(device, "press-2"),
                "a distinct event is a distinct key, so the open window does not swallow it");

            for (var i = 0; i < hosts.Count; i++)
            {
                (await RunsOfAsync(workflow, 1, () => PublishAsync(hosts[i], ButtonPress(device, $"alone-{i}")))).Should()
                    .Be(1, $"host {i} runs an event no peer saw");
            }

            factory.AssertStillServing();
        });
    }

    [Fact]
    [Trait("History", "CameraCooldown")]
    public async Task A_camera_cooldown_holds_across_replicas_and_the_next_detection_after_the_window_fires()
    {
        await RunAsync(async () =>
        {
            var (a, b, c) = await ThreeHostsAsync();
            var (camera, workflow, _) = await ArmedAutomationAsync("CameraMotion", "cooldown", (int)Cooldown.TotalSeconds);

            var claimed = Stopwatch.StartNew();
            Stopwatch? sinceClaim = null;
            (await RunsOfAsync(workflow, 1, async () =>
            {
                await PublishAsync(a, MotionStarted(camera, "stretch-1"));
                sinceClaim = Stopwatch.StartNew();
            })).Should().Be(1, "the first detection takes the cooldown and fires");

            var refused = await RunsOfAsync(workflow, 0, async () =>
            {
                await PublishAsync(b, MotionStarted(camera, "stretch-2"));
                await PublishAsync(c, MotionStarted(camera, "stretch-3"));
            });
            claimed.Elapsed.Should().BeLessThan(Cooldown, "both later detections must have landed inside the cooldown A took");
            refused.Should().Be(0, "B and C see new stretches, and the cooldown A holds refuses both");

            var rest = Cooldown + TimeSpan.FromMilliseconds(500) - sinceClaim!.Elapsed;
            if (rest > TimeSpan.Zero)
            {
                await Task.Delay(rest);
            }

            (await RunsOfAsync(workflow, 1, () => PublishAsync(b, MotionStarted(camera, "stretch-4")))).Should()
                .Be(1, "the cooldown has ended, so the next detection fires on whichever replica saw it");

            factory.AssertStillServing();
        });
    }

    [Fact]
    [Trait("History", "FencedClaim")]
    public async Task A_fenced_replica_claims_nothing_and_its_peers_run_the_fire()
    {
        await RunAsync(async () =>
        {
            var (a, b, c) = await ThreeHostsAsync();
            var d = await factory.StartReplicaAsync("claims-fenced", settings: new Dictionary<string, string> { ["Cluster:RejoinBackoff"] = "00:30:00" });
            try
            {
                var (device, workflow, trigger) = await ArmedAutomationAsync("DeviceEvent", "fenced", cooldownSeconds: null);
                await d.FenceAsync();

                var key = $"acceptance-fenced:{Guid.NewGuid():N}";
                (await CooldownOf(d.Services).TryClaimAsync(key, TimeSpan.FromMinutes(1), default)).Should().BeFalse("a fenced replica is not serving");
                (await CooldownOf(a).TryClaimAsync(key, TimeSpan.FromMinutes(1), default)).Should().BeTrue("D's refusal took nothing");
                (await CooldownOf(b).TryClaimAsync(key, TimeSpan.FromMinutes(1), default)).Should().BeFalse("the claim A took holds for the fleet");

                (await RunsOfAsync(workflow, 0, () => PublishAsync(d.Services, ButtonPress(device, "seen-by-d-alone")))).Should()
                    .Be(0, "a fenced replica runs nothing");

                await AssertOneRunAsync(workflow, trigger, [d.Services, a, b, c], claimants: 3, ButtonPress(device, "seen-by-all"),
                    "D claimed nothing, so a serving peer runs the event once");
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
    public async Task With_Redis_cut_every_replica_admits_its_fire_and_cooldowns_admit_under_Grant_while_slots_and_rate_limits_keep_their_answers()
    {
        await RunAsync(async () =>
        {
            var (a, b, c) = await ThreeHostsAsync();
            var hosts = new[] { a, b, c };
            var (button, fired, trigger) = await ArmedAutomationAsync("DeviceEvent", "outage-fire", cooldownSeconds: null);
            var (camera, cooled, _) = await ArmedAutomationAsync("CameraMotion", "outage-cooldown", (int)Cooldown.TotalSeconds);
            var webhook = $"api/automations/triggers/webhook/{Guid.NewGuid():N}";
            using (var before = await client.PostAsync(webhook, null))
            {
                before.StatusCode.Should().Be(HttpStatusCode.NotFound, "with Redis up the limiter admits and the unknown id is not found");
            }

            using var grants = new GrantCounter();
            await factory.CutRedisAsync();

            (await RunsOfAsync(fired, hosts.Length, () => Task.WhenAll(hosts.Select(host => PublishAsync(host, ButtonPress(button, "during-outage", observed: true))))))
                .Should().Be(hosts.Length, "no replica can claim, and each admits the fire it saw");
            foreach (var host in hosts)
            {
                ClusterAcceptanceFactory.WarningsOf(host).Containing($"Claiming trigger {trigger}", "timed out").Should()
                    .NotBeEmpty("the host's 250 ms bound decided before the Redis client gave up");
            }

            await Waits.UntilAsync(() => grants.Count >= hosts.Length, "each fire claim the bound let through ends in the outage and is granted by the policy");
            var beforeCooldowns = grants.Count;
            (await RunsOfAsync(cooled, hosts.Length, () => Task.WhenAll(hosts.Select((host, i) => PublishAsync(host, MotionStarted(camera, $"outage-stretch-{i}", observed: true))))))
                .Should().Be(hosts.Length, "every detection is admitted, the cooldown included, once its claim ends in the outage");
            (grants.Count - beforeCooldowns).Should().BeGreaterThanOrEqualTo(
                2 * hosts.Length, "each detection's stretch and cooldown claims were granted by the policy and counted");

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

    private async Task<(Guid Device, Guid Workflow, Guid Trigger)> ArmedAutomationAsync(string triggerType, string name, int? cooldownSeconds)
    {
        var device = await HelperReconcilerReplicaTests.CreateDeviceAsync(factory, $"{name}-{Guid.NewGuid():N}");
        var workflow = await ParallelWorkflowAsync(name);
        await factory.AwaitAppliedAsync();

        var config = cooldownSeconds is { } seconds
            ? JsonSerializer.Serialize(new { deviceId = device, cooldownSeconds = seconds })
            : JsonSerializer.Serialize(new { deviceId = device });
        var response = await client.PostAsJsonAsync("api/automations", new CreateAutomationRequest(
            name, null, workflow, null, [new CreateAutomationTriggerRequest(triggerType, config)]));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var trigger = (await response.Content.ReadFromJsonAsync<AutomationResponse>())!.Triggers.Single().Id;

        await Waits.UntilAsync(
            () => factory.Hosts.All(host => ClusterAcceptanceFactory.ArmedOf(host).IsArmed(device)),
            $"the {triggerType} trigger starts on every live host");
        return (device, workflow, trigger);
    }

    private async Task<Guid> ParallelWorkflowAsync(string name)
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[] { new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } } },
            edges = Array.Empty<object>(),
        });
        var response = await client.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(
            name, null, SeededWorkflow.WellFormed(definition), null, null,
            Mode: "Parallel", MaxConcurrentRuns: 5, MaxQueuedRuns: 0, OverflowBehavior: "Drop"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadCreatedWorkflowAsync()).Id;
    }

    private static DeviceEventSnapshot ButtonPress(Guid device, string eventId, bool observed = false) =>
        new(device, "button.singleClick", new DeviceEventPayload(ButtonIndex: 1, ClickCount: 1) { EventId = eventId }, DateTimeOffset.UtcNow,
            ObservedAtUtc: observed ? DateTimeOffset.UtcNow : null);

    private static DeviceEventSnapshot MotionStarted(Guid camera, string stretchId, bool observed = false) =>
        new(camera, DeviceEventTypeTokens.CameraMotionStarted, new DeviceEventPayload { EventId = stretchId }, DateTimeOffset.UtcNow,
            ObservedAtUtc: observed ? DateTimeOffset.UtcNow : null);

    private static Task PublishAsync(IServiceProvider host, DeviceEventSnapshot snapshot) =>
        host.GetRequiredService<InfrastructureDeviceEventFeed>().PublishAsync(snapshot, CancellationToken.None);

    private static ICooldownGate CooldownOf(IServiceProvider host) => host.GetRequiredService<ICooldownGate>();

    private async Task<int> RunsOfAsync(Guid workflow, int atLeast, Func<Task> step)
    {
        var before = await RunsAsync(workflow);
        await step();
        await Task.WhenAll(factory.Hosts.Select(host => host.GetRequiredService<TriggerRunDispatcher>().WhenIdleAsync(CancellationToken.None).WaitAsync(Waits.Deferred)));
        await Waits.UntilAsync(async () => await RunsAsync(workflow) - before >= atLeast, $"{atLeast} run(s) of the step are logged");
        return await RunsAsync(workflow) - before;
    }

    private async Task AssertOneRunAsync(
        Guid workflow, Guid trigger, IReadOnlyList<IServiceProvider> hosts, int claimants, DeviceEventSnapshot snapshot, string because)
    {
        int Bounded() => hosts.Sum(host => ClusterAcceptanceFactory.WarningsOf(host).Containing($"Claiming trigger {trigger}", "timed out").Count);
        var boundedBefore = Bounded();
        var runs = await RunsOfAsync(workflow, 1, async () =>
        {
            await PublishAsync(hosts[0], snapshot);
            await Task.WhenAll(hosts.Skip(1).Select(host => PublishAsync(host, snapshot)));
        });
        var bounded = Bounded() - boundedBefore;

        (1 + bounded).Should().BeLessThan(claimants, "with one answered claim left, a missing dedup would read as the bound's copies");
        runs.Should().BeInRange(Math.Max(1, bounded), 1 + bounded, $"{because}; copies the 250 ms bound let through: {bounded}");
    }

    private async Task<int> RunsAsync(Guid workflow)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().CountAsync(log => log.WorkflowId == workflow);
    }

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
