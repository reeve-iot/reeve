using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class WorkloadClusterChannelWireTests
{
    private const string PresenceEvents = "workload_presence_events";
    private const string CommandNudge = "workload_command_nudge";
    private const string CommandCompleted = "workload_command_completed";
    private const string SessionTerminate = "workload_session_terminate";
    private const string FrameNudge = "workload_frame_nudge";

    private static readonly DateTimeOffset Now = new(2026, 9, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Instance = new("c0ffee00-0000-4000-8000-000000000001");

    private readonly FakeClusterBus bus = new();
    private readonly WorkloadPresenceStoreFake presence = new();
    private readonly WorkloadCommandStoreFake commands = new();
    private readonly WorkloadPresenceNotifier notifier;

    public WorkloadClusterChannelWireTests()
    {
        notifier = new WorkloadPresenceNotifier(bus, NullLogger<WorkloadPresenceNotifier>.Instance);
    }

    [Fact]
    public async Task A_presence_transition_is_published_on_the_wire_string()
    {
        await notifier.EmitAsync(new WorkloadPresenceEvent(
            WorkloadPresenceEventKind.SessionEstablished, Instance, Guid.NewGuid(), "replica-local", "h", "1.0.0", Now));

        bus.Published.Select(p => p.Channel).Should().Equal(PresenceEvents);
    }

    [Fact]
    public async Task A_command_to_a_peer_nudges_and_its_completion_announces_on_the_wire_strings()
    {
        var registry = NewRegistry();
        await SeedRemotePresenceAsync();
        var command = new AdapterCommand("turnOn", Guid.NewGuid());

        var send = registry.SendCommandAsync(Instance, command).AsTask();
        await WaitUntilAsync(() => commands.Rows.Count > 0);
        await registry.CompleteCommandFromResponseAsync(
            Instance, new AdapterCommandResponse(command.CorrelationId, Success: true, PayloadJson: "{}"), CancellationToken.None);
        await send;

        bus.Published.Select(p => p.Channel).Distinct().Should().BeEquivalentTo([CommandNudge, CommandCompleted]);
    }

    [Fact]
    public async Task A_frame_for_a_peer_session_is_published_on_the_wire_string()
    {
        var registry = NewRegistry();
        await SeedRemotePresenceAsync();

        (await registry.SendFrameAsync(Instance, SessionProtocol.CreateReauth(new ReauthFrame("near expiry")))).Should().BeTrue();

        bus.Published.Select(p => p.Channel).Should().Equal(FrameNudge);
    }

    [Fact]
    public async Task Terminating_a_peer_session_is_published_on_the_wire_string()
    {
        var registry = NewRegistry();
        await SeedRemotePresenceAsync();

        (await registry.TerminateAsync(Instance, "token rotated")).Should().BeTrue();

        bus.Published.Select(p => p.Channel).Should().Contain(SessionTerminate)
            .And.OnlyContain(c => c == SessionTerminate || c == PresenceEvents);
    }

    [Fact]
    public async Task The_listener_and_the_notifier_subscribe_on_the_wire_strings()
    {
        var listener = new WorkloadSessionClusterListener(
            NewRegistry(), bus, NullLogger<WorkloadSessionClusterListener>.Instance);

        await listener.StartAsync(CancellationToken.None);
        using var observer = notifier.Subscribe((_, _) => Task.CompletedTask);

        foreach (var wire in new[] { PresenceEvents, CommandNudge, CommandCompleted, SessionTerminate, FrameNudge })
            bus.HandlerCount(wire).Should().Be(1, $"'{wire}' is where a peer pod publishes that hint");
    }

    private RedisWorkloadSessionRegistry NewRegistry()
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("replica-local");
        var services = new ServiceCollection();
        services.AddScoped<IWorkloadCommandStore>(_ => commands);
        var clock = Substitute.For<IWorkloadClock>();
        clock.UtcNow.Returns(Now);

        return new RedisWorkloadSessionRegistry(
            presence,
            replica,
            bus,
            notifier,
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            clock,
            new InProcessWorkloadCommandAwaiter(),
            Options.Create(new WorkloadGatewayOptions()),
            NullLogger<RedisWorkloadSessionRegistry>.Instance);
    }

    private async Task SeedRemotePresenceAsync()
        => await presence.UpsertAsync(new WorkloadPresenceEntry(
            Instance, "replica-remote", Guid.NewGuid(), "spec-hash", "1.0.0", null, "1", "1", Now, Now,
            HeartbeatPolicy.DefaultHeartbeatSeconds));

    private static Task WaitUntilAsync(Func<bool> condition) => Spin.UntilAsync(condition, TimeSpan.FromSeconds(5));
}
