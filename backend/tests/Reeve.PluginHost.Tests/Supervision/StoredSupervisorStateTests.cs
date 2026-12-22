using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Orleans.Hosting;
using Orleans.Storage;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Supervision;
using Reeve.PluginHost.Tests.Egress;
using Xunit;

namespace Reeve.PluginHost.Tests.Supervision;

public sealed class StoredSupervisorStateTests : IDisposable
{
    private const string OfAnOlderBuild = """
        {
          "$id": "1",
          "$type": "Reeve.PluginHost.Supervision.SupervisorState, Reeve.PluginHost",
          "Generation": 7,
          "Instances": {
            "$type": "System.Collections.Generic.List`1[[Reeve.PluginHost.Supervision.PersistedInstance, Reeve.PluginHost]], System.Private.CoreLib",
            "$values": [
              {
                "$id": "2",
                "$type": "Reeve.PluginHost.Supervision.PersistedInstance, Reeve.PluginHost",
                "InstanceId": "00000001-0000-0000-0000-000000000000",
                "Build": {
                  "$id": "3",
                  "$type": "Reeve.PluginHost.Grains.InstanceBuild, Reeve.PluginHost.Grains",
                  "PluginTypeId": "fixture.plugin",
                  "AssemblySha256": "sha",
                  "ConfigurationVersion": 1
                },
                "Generation": 7
              },
              {
                "$id": "4",
                "$type": "Reeve.PluginHost.Supervision.PersistedInstance, Reeve.PluginHost",
                "InstanceId": "00000002-0000-0000-0000-000000000000",
                "Build": {
                  "$id": "5",
                  "$type": "Reeve.PluginHost.Grains.InstanceBuild, Reeve.PluginHost.Grains",
                  "PluginTypeId": "fixture.plugin",
                  "AssemblySha256": "sha",
                  "ConfigurationVersion": 1
                },
                "Phase": 1,
                "Attempts": 2,
                "RetryAt": "2026-12-17T12:00:30+00:00",
                "FailedOnVersion": 1,
                "FaultCode": "instance_start_failed",
                "Generation": 7
              },
              {
                "$id": "6",
                "$type": "Reeve.PluginHost.Supervision.PersistedInstance, Reeve.PluginHost",
                "InstanceId": "00000003-0000-0000-0000-000000000000",
                "Want": 1,
                "Build": {
                  "$id": "7",
                  "$type": "Reeve.PluginHost.Grains.InstanceBuild, Reeve.PluginHost.Grains",
                  "PluginTypeId": "fixture.plugin",
                  "AssemblySha256": "sha",
                  "ConfigurationVersion": 1
                },
                "Generation": 7,
                "HeldAt": 6
              },
              {
                "$id": "8",
                "$type": "Reeve.PluginHost.Supervision.PersistedInstance, Reeve.PluginHost",
                "InstanceId": "00000004-0000-0000-0000-000000000000",
                "Build": {
                  "$id": "9",
                  "$type": "Reeve.PluginHost.Grains.InstanceBuild, Reeve.PluginHost.Grains",
                  "PluginTypeId": "fixture.plugin",
                  "AssemblySha256": "sha",
                  "ConfigurationVersion": 1
                },
                "Phase": 2,
                "FaultCode": "instance_not_startable",
                "Generation": 7,
                "RefusedAt": 7
              }
            ]
          },
          "Lineage": "00000009-0000-0000-0000-000000000000",
          "Epoch": 4
        }
        """;

    private static readonly Guid Wanted = Guid.Parse("00000001-0000-0000-0000-000000000000");
    private static readonly Guid BackingOff = Guid.Parse("00000002-0000-0000-0000-000000000000");
    private static readonly Guid Held = Guid.Parse("00000003-0000-0000-0000-000000000000");
    private static readonly Guid Refused = Guid.Parse("00000004-0000-0000-0000-000000000000");
    private static readonly InstanceBuild Build = new("fixture.plugin", "sha", null, 1);
    private static readonly Fault Refusal = new(InstanceFaults.NotStartable, "It is not startable.", new Dictionary<string, string>());

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingLoggerFactory logs = new();
    private readonly RunningControl control = new();
    private readonly LastWriteStore store = new();
    private readonly IHost silo = Silo();

    private IGrainStorageSerializer Serializer => silo.Services.GetRequiredService<IGrainStorageSerializer>();

    public void Dispose() => silo.Dispose();

    [Fact]
    public async Task A_state_an_older_build_stored_with_generations_loads_and_its_instances_go_on()
    {
        var core = Core();

        await core.ResumeAsync(Serializer.Deserialize<SupervisorState>(BinaryData.FromString(OfAnOlderBuild))!);
        await control.WhenStartedAsync(Wanted, Refused);
        await SettledAsync(core, Wanted, Refused);
        await Guarded.For(store.WhenWrittenWithoutAsync(Held), "the end of the held instance");
        var observed = core.Observed();

        observed.Stamp.Lineage.Should().Be(Guid.Parse("00000009-0000-0000-0000-000000000000"));
        observed.Stamp.Epoch.Should().Be(5);
        observed.Instances.Select(instance => instance.InstanceId).Should().Equal(Wanted, BackingOff, Refused);
        observed.Instances.Single(instance => instance.InstanceId == BackingOff).State.Should().BeOfType<InstanceState.Failed>();
        observed.Instances.Where(instance => instance.InstanceId != BackingOff).Should().OnlyContain(instance => instance.State is InstanceState.Running);
        control.Started.Should().BeEquivalentTo([Wanted, Refused]);
        logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_stored_refusal_stands_until_its_five_minutes_are_over()
    {
        var refused = new InstanceEntry(Want.Wanted, Build, new InstancePhase.Refused(Refusal, Build, clock.GetUtcNow() + TimeSpan.FromMinutes(5)));
        var core = Core();
        await core.ResumeAsync(Stored(refused));

        await core.SweepAsync();
        var early = control.Started.Count;
        clock.Advance(TimeSpan.FromMinutes(5));
        await core.SweepAsync();
        await control.WhenStartedAsync(Wanted);

        early.Should().Be(0);
        control.Started.Should().Equal(Wanted);
    }

    [Fact]
    public async Task An_instance_stored_while_it_stopped_after_a_failed_start_of_an_earlier_build_starts_its_new_build_without_the_back_off()
    {
        var backOff = new InstancePhase.BackingOff(4, clock.GetUtcNow() + TimeSpan.FromMinutes(10), Build, Refusal);
        var changed = new InstanceEntry(Want.Wanted, Build with { ConfigurationVersion = 2 }, new InstancePhase.Stopping(backOff));
        var core = Core();

        await core.ResumeAsync(Stored(changed));
        await control.WhenStartedAsync(Wanted);
        await SettledAsync(core, Wanted);

        control.Started.Should().Equal(Wanted);
        core.Observed().Instances.Single().State.Should().BeOfType<InstanceState.Running>().Which.LoadedBuild.ConfigurationVersion.Should().Be(2);
    }

    private SupervisorState Stored(InstanceEntry entry) =>
        Serializer.Deserialize<SupervisorState>(Serializer.Serialize(SupervisorSnapshots.Of(Guid.NewGuid(), 1, new Dictionary<Guid, InstanceEntry> { [Wanted] = entry })))!;

    private SupervisorCore Core() => new(control, store, clock, "build-1", logs.CreateLogger("supervisor"));

    private static async Task SettledAsync(SupervisorCore core, params Guid[] ids)
    {
        foreach (var id in ids)
        {
            (await Guarded.For(core.OperateAsync(id, new InstanceOperation.Start()), "the start")).Should().BeOfType<OperatorAnswer.Accepted>();
        }
    }

    private static IHost Silo()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.UseOrleans(orleans => orleans.UseLocalhostClustering());
        return builder.Build();
    }

    private sealed class LastWriteStore : ISupervisorStore
    {
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource> gone = new();
        private volatile SupervisorState? last;

        public Task WhenWrittenWithoutAsync(Guid instanceId)
        {
            var signal = gone.GetOrAdd(instanceId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            Announce();
            return signal.Task;
        }

        public Task WriteAsync(SupervisorState state)
        {
            last = state;
            Announce();
            return Task.CompletedTask;
        }

        private void Announce()
        {
            if (last is not { } state)
            {
                return;
            }

            foreach (var (_, signal) in gone.Where(pair => state.Instances.All(instance => instance.InstanceId != pair.Key)))
            {
                signal.TrySetResult();
            }
        }
    }

    private sealed class RunningControl : IInstanceControl
    {
        private readonly ConcurrentQueue<Guid> started = new();
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource> signals = new();

        public IReadOnlyCollection<Guid> Started => started;

        public Task WhenStartedAsync(params Guid[] ids) => Guarded.For(Task.WhenAll(ids.Select(id => SignalOf(id).Task)), "the start by the supervisor itself");

        public Task<InstanceState> StartAsync(Guid instanceId, InstanceBuild build)
        {
            started.Enqueue(instanceId);
            SignalOf(instanceId).TrySetResult();
            return Task.FromResult<InstanceState>(new InstanceState.Running(
                ["input"], build, ReadOnlyMemory<byte>.Empty, new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), 1));
        }

        public Task<InstanceState> ReloadAsync(Guid instanceId, InstanceBuild build) => StartAsync(instanceId, build);

        public Task<InstanceState> StopAsync(Guid instanceId) => Task.FromResult<InstanceState>(new InstanceState.Stopped());

        private TaskCompletionSource SignalOf(Guid instanceId) =>
            signals.GetOrAdd(instanceId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}
