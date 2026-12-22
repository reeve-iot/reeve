using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class InstanceHandOverThroughBackendTests
{
    private static readonly InstanceBuild Build = new(InstanceMoveSilos.PluginType, "sha", null, 0);

    private static readonly TimeSpan ShareForTheMoves = PoolSilo.StopBudget - PoolDeadlines.ShutdownTeardown;

    [Fact]
    public async Task An_instance_whose_release_the_backend_answers_late_arrives_running_on_the_remaining_silo_with_its_build_generation_and_drain()
    {
        await using var pool = await BackendPool.StartAsync(ShareForTheMoves);
        var id = Guid.NewGuid();
        var grain = pool.Leaving.Grains.GetGrain<IPluginInstanceGrain>(id);
        var started = await Guarded.For(InstanceMoveSilos.PlacedAsync(pool.Leaving, () => grain.Start(Build, 7)), "the start on the leaving silo");
        started.Should().BeOfType<InstanceState.Running>();
        pool.Stop.Watch(id);
        pool.Backend.AnswerTheNextReleaseAfter(async () =>
        {
            await pool.Stop.ActiveStopReturned;
            await Task.WhenAny(pool.Clock.ShareStarted, pool.Staying.WhenNoLongerActiveAsync(pool.Leaving.Address));
        });

        using var budget = new CancellationTokenSource(PoolSilo.StopBudget);
        await Guarded.For(pool.Leaving.StopUntilAsync(budget.Token), "the graceful stop of the leaving silo");

        pool.Stop.ArrivedBeforeTheAnnouncement.Should().BeTrue("the silo stays active until the instance is on the remaining silo");
        var activation = await Guarded.For(
            pool.Staying.Grains.GetGrain<IManagementGrain>(0).GetActivationAddress(pool.Staying.Grains.GetGrain<IPluginInstanceGrain>(id)).AsTask(),
            "the lookup of the instance activation");
        activation.Should().Be(pool.Staying.Address, "the instance is handed over while its silo stops");
        await Guarded.For(pool.Probe.WaitForLineAsync(InstanceMoveSilos.RestoredDrain), "the restore of the drain on the remaining silo");
        var health = await Guarded.For(pool.Staying.Grains.GetGrain<IPluginInstanceGrain>(id).Health(), "the health on the remaining silo");
        health.Status.Should().Be(InstanceHealthStatus.Healthy);
        pool.Staying.Rig.Host.InstanceIds.Should().Contain(id);
        pool.Backend.Pulls.Where(pull => pull.Silo == InstanceMoveSilos.Target).Should().ContainSingle()
            .Which.Should().Be(new SpecPull(InstanceMoveSilos.Target, id, 7, InstanceMoveSilos.PluginType, "sha"));
        await Guarded.For(pool.Staying.Grains.GetGrain<IPluginInstanceGrain>(id).Stop(), "the stop on the remaining silo");
    }

    [Fact]
    public async Task The_supervisor_stays_on_the_leaving_silo_until_the_instance_has_arrived_on_the_remaining_silo()
    {
        await using var pool = await BackendPool.StartAsync(ShareForTheMoves);
        await pool.StartSupervisorOnTheLeavingSiloAsync();
        var id = Guid.NewGuid();
        var grain = pool.Leaving.Grains.GetGrain<IPluginInstanceGrain>(id);
        await Guarded.For(InstanceMoveSilos.PlacedAsync(pool.Leaving, () => grain.Start(Build, 7)), "the start on the leaving silo");
        pool.Stop.Watch(id);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.Backend.AnswerTheNextReleaseAfter(() => answer.Task);

        using var budget = new CancellationTokenSource(PoolSilo.StopBudget);
        var stopping = pool.Leaving.StopUntilAsync(budget.Token);
        await Guarded.For(pool.Backend.ReleaseReceived, "the release of the moving instance");
        var whileTheInstanceLeaves = await pool.WhereTheSupervisorAnswersAsync();
        answer.SetResult();
        await Guarded.For(stopping, "the graceful stop of the leaving silo");

        whileTheInstanceLeaves.Should().Be(pool.Leaving.Address, "the supervisor is asked to move only after the instance has arrived");
        pool.Stop.ArrivedBeforeTheAnnouncement.Should().BeTrue();
        (await pool.WhereTheSupervisorAnswersAsync()).Should().Be(pool.Staying.Address);
    }

    [Fact]
    public async Task A_silo_announces_its_stop_although_a_move_has_not_finished_within_its_share_of_the_stop_budget_and_still_moves_its_supervisor()
    {
        await using var pool = await BackendPool.StartAsync(ShareForTheMoves);
        await pool.StartSupervisorOnTheLeavingSiloAsync();
        var grain = pool.Leaving.Grains.GetGrain<IPluginInstanceGrain>(Guid.NewGuid());
        await Guarded.For(InstanceMoveSilos.PlacedAsync(pool.Leaving, () => grain.Start(Build, 7)), "the start on the leaving silo");
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.Backend.AnswerTheNextReleaseAfter(() => answer.Task);
        pool.Stop.LocateTheSupervisor(pool.WhereTheSupervisorAnswersAsync);

        using var budget = new CancellationTokenSource();
        var stopping = pool.Leaving.StopUntilAsync(budget.Token);
        await Guarded.For(pool.Backend.ReleaseReceived, "the release of the moving instance");
        await Guarded.For(pool.Clock.ShareStarted, "the start of the share for the moves");
        pool.Clock.EndShare();
        var status = await Guarded.For(pool.Staying.WhenNoLongerActiveAsync(pool.Leaving.Address), "the announcement of the stop");
        var supervisor = await Guarded.For(pool.Stop.SupervisorAtTheAnnouncement, "the answer of the supervisor before the other grains deactivate");
        await budget.CancelAsync();
        answer.SetResult();
        await Guarded.For(stopping, "the graceful stop of the leaving silo");

        status.Should().Be(SiloStatus.ShuttingDown);
        supervisor.Should().Be(pool.Staying.Address);
    }

    private sealed class SignallingClock(TimeSpan share) : TimeProvider
    {
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Action? end;

        public Task ShareStarted => started.Task;

        public void EndShare() => end!();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == share)
            {
                end = () => callback(state);
                started.TrySetResult();
            }

            return System.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class LeavingSiloStop(Func<Task> releaseReceived, Func<FlowStepSilo> staying) : ILifecycleParticipant<ISiloLifecycle>
    {
        private readonly TaskCompletionSource returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<SiloAddress?> located = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Guid watched;
        private Func<Task<SiloAddress?>>? locateSupervisor;

        public Task<SiloAddress?> SupervisorAtTheAnnouncement => located.Task;

        public void LocateTheSupervisor(Func<Task<SiloAddress?>> locate) => locateSupervisor = locate;

        public Task ActiveStopReturned => returned.Task;

        public bool ArrivedBeforeTheAnnouncement { get; private set; }

        public void Watch(Guid instanceId) => watched = instanceId;

        public void Participate(ISiloLifecycle lifecycle)
        {
            lifecycle.Subscribe(nameof(LeavingSiloStop), ServiceLifecycleStage.Active, _ => Task.CompletedTask, async cancellationToken =>
            {
                await releaseReceived().WaitAsync(cancellationToken);
                returned.TrySetResult();
            });
            lifecycle.Subscribe(nameof(LeavingSiloStop), ServiceLifecycleStage.BecomeActive, _ => Task.CompletedTask, async cancellationToken =>
            {
                var silo = staying();
                var instance = silo.Grains.GetGrain<IPluginInstanceGrain>(watched).GetGrainId();
                var activations = await silo.Grains.GetGrain<IManagementGrain>(0).GetDetailedGrainStatistics(hostsIds: [silo.Address]).WaitAsync(cancellationToken);
                ArrivedBeforeTheAnnouncement = activations.Any(activation => activation.GrainId == instance);
                if (locateSupervisor is { } locate)
                {
                    located.TrySetResult(await locate().WaitAsync(cancellationToken));
                }
            });
        }
    }

    private sealed class Backend(Func<string, PoolRig> rigOf, ProbeFile probe) : IPoolHostObserver
    {
        private readonly object gate = new();
        private readonly List<SpecPull> pulls = [];
        private readonly TaskCompletionSource releaseReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Func<Task>? beforeRelease;

        public Task ReleaseReceived => releaseReceived.Task;

        public IReadOnlyList<SpecPull> Pulls
        {
            get
            {
                lock (gate)
                {
                    return [.. pulls];
                }
            }
        }

        public void AnswerTheNextReleaseAfter(Func<Task> condition)
        {
            lock (gate)
            {
                beforeRelease = condition;
            }
        }

        public async Task<CallResult> HostCall(HostCall call, CancellationToken cancellationToken = default)
        {
            if (call.Target == HostInstanceTargets.Spec)
            {
                var request = JsonSerializer.Deserialize(call.Payload.Span, PoolPluginJson.Default.InstanceSpecRequest)!;
                var silo = call.Caller!;
                lock (gate)
                {
                    pulls.Add(new SpecPull(silo, request.InstanceId, request.Generation, request.PluginTypeId, request.AssemblySha256));
                }

                var rig = rigOf(silo);
                var create = rig.CreateRequest(request.InstanceId, probe, ("drain", "state"));
                var spec = new InstanceSpecResponse(create with { Grant = rig.Files.Prepared(create.Grant) }, PoolRig.ReplicaId);
                return new CallResult.Ok(JsonSerializer.SerializeToUtf8Bytes(spec, PoolPluginJson.Default.InstanceSpecResponse));
            }

            if (call.Target != HostInstanceTargets.Release)
            {
                throw new InvalidOperationException($"The test backend does not answer {call.Target}.");
            }

            Func<Task>? condition;
            lock (gate)
            {
                (condition, beforeRelease) = (beforeRelease, null);
            }

            releaseReceived.TrySetResult();
            if (condition is not null)
            {
                await condition();
            }

            return new CallResult.Ok(JsonSerializer.SerializeToUtf8Bytes(new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty));
        }
    }

    private sealed class BackendPool : IAsyncDisposable
    {
        private const string PoolId = "hand-over";

        private IHost client = null!;
        private IPoolHostObserver reference = null!;

        public FlowStepSilo Leaving { get; private set; } = null!;

        public FlowStepSilo Staying { get; private set; } = null!;

        public Backend Backend { get; private set; } = null!;

        public ProbeFile Probe { get; } = new();

        public SignallingClock Clock { get; private set; } = null!;

        public LeavingSiloStop Stop { get; private set; } = null!;

        public static async Task<BackendPool> StartAsync(TimeSpan share)
        {
            var pool = new BackendPool { Clock = new SignallingClock(share) };
            pool.Backend = new Backend(silo => silo == InstanceMoveSilos.Source ? pool.Leaving.Rig : pool.Staying.Rig, pool.Probe);
            pool.Stop = new LeavingSiloStop(() => pool.Backend.ReleaseReceived, () => pool.Staying);
            (pool.Staying, pool.Leaving) = await FlowStepSilo.StartPairAsync(
                storage: new SharedGrainStorage(),
                hostCallers: (silo, grains, homes) => new ObserverHostCaller(new RegistryHostObservers(grains, PoolId), homes, TimeProvider.System, silo),
                instanceSiloClock: pool.Clock,
                instanceSiloParticipant: pool.Stop);
            await pool.ConnectBackendAsync();
            return pool;
        }

        public async Task StartSupervisorOnTheLeavingSiloAsync() =>
            await Guarded.For(InstanceMoveSilos.PlacedAsync(Leaving, () => Leaving.Grains.GetGrain<IPoolSupervisorGrain>(PoolId).Observe()), "the start of the supervisor on the leaving silo");

        public async Task<SiloAddress?> WhereTheSupervisorAnswersAsync()
        {
            var supervisor = Staying.Grains.GetGrain<IPoolSupervisorGrain>(PoolId);
            await Guarded.For(supervisor.Observe(), "the answer of the supervisor");
            return await Guarded.For(Staying.Grains.GetGrain<IManagementGrain>(0).GetActivationAddress(supervisor).AsTask(), "the lookup of the supervisor activation");
        }

        public async ValueTask DisposeAsync()
        {
            await Staying.DisposeAsync();
            await Leaving.DisposeAsync();
            await client.StopAsync();
            client.Dispose();
            GC.KeepAlive(reference);
            Probe.Dispose();
        }

        private async Task ConnectBackendAsync()
        {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            builder.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
            builder.UseOrleansClient(orleans =>
            {
                orleans.UseStaticClustering(new IPEndPoint(IPAddress.Loopback, Leaving.GatewayPort), new IPEndPoint(IPAddress.Loopback, Staying.GatewayPort));
                orleans.Configure<ClusterOptions>(options =>
                {
                    options.ClusterId = FlowStepSilo.ClusterId;
                    options.ServiceId = FlowStepSilo.ClusterId;
                });
            });
            client = builder.Build();
            await client.StartAsync();
            var grains = client.Services.GetRequiredService<IClusterClient>();
            reference = grains.CreateObjectReference<IPoolHostObserver>(Backend);
            await Guarded.For(grains.GetGrain<IHostRegistryGrain>(PoolId).Register(new BackendRegistration(PoolRig.ReplicaId, null, reference, "incarnation")), "the registration of the backend");
        }
    }
}
