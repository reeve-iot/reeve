using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class RedisWorkloadSessionRegistryTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid InstanceA = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private const string LocalReplica = "replica-local";
    private const string RemoteReplica = "replica-remote";

    private readonly WorkloadPresenceStoreFake presence = new();
    private readonly WorkloadCommandStoreFake commands = new();
    private readonly FakeClusterBus bus = new();
    private readonly WorkloadPresenceNotifier notifier;
    private readonly MutableClock clock = new(Now);
    private readonly List<WorkloadPresenceEvent> observedEvents = new();
    private readonly InProcessWorkloadCommandAwaiter awaiter = new();

    public RedisWorkloadSessionRegistryTests()
    {
        commands.DatabaseNow = () => clock.UtcNow;
        notifier = new WorkloadPresenceNotifier(bus, Substitute.For<ILogger<WorkloadPresenceNotifier>>());
        notifier.Subscribe((e, _) => { observedEvents.Add(e); return Task.CompletedTask; });
    }

    private RedisWorkloadSessionRegistry NewRegistry(string replicaId = LocalReplica, WorkloadGatewayOptions? options = null)
        => NewRegistryWith(commands, replicaId, options);

    private RedisWorkloadSessionRegistry NewRegistryWith(IWorkloadCommandStore commandStore, string replicaId = LocalReplica, WorkloadGatewayOptions? options = null)
        => BuildRegistry(_ => commandStore, replicaId, options);

    private RedisWorkloadSessionRegistry NewRegistryWith(EfLikeDb dbTruth, string replicaId = LocalReplica, WorkloadGatewayOptions? options = null)
        => BuildRegistry(_ => dbTruth.NewScope(), replicaId, options);

    private RedisWorkloadSessionRegistry BuildRegistry(Func<IServiceProvider, IWorkloadCommandStore> storeFactory, string replicaId, WorkloadGatewayOptions? options)
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns(replicaId);

        var services = new ServiceCollection();
        services.AddScoped(storeFactory);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        return new RedisWorkloadSessionRegistry(
            presence,
            replica,
            bus,
            notifier,
            scopeFactory,
            clock,
            awaiter,
            Options.Create(options ?? new WorkloadGatewayOptions()),
            Substitute.For<ILogger<RedisWorkloadSessionRegistry>>());
    }

    private static FakeHandle NewHandle(Guid instanceId, Guid? sessionId = null)
        => new(instanceId, sessionId ?? Guid.NewGuid(), Now);


    [Fact]
    public async Task Locality_is_Local_for_a_session_this_replica_registered()
    {
        var registry = NewRegistry();
        await registry.RegisterAsync(NewHandle(InstanceA));

        (await registry.GetLocalityAsync(InstanceA)).Should().Be(WorkloadSessionLocality.Local);
    }

    [Fact]
    public async Task Locality_is_Remote_when_presence_names_a_peer_replica()
    {
        var peer = NewRegistryWith(commands, RemoteReplica);
        await peer.RegisterAsync(NewHandle(InstanceA));

        var local = NewRegistry(LocalReplica);

        (await local.GetLocalityAsync(InstanceA)).Should().Be(WorkloadSessionLocality.Remote);
    }

    [Fact]
    public async Task Locality_is_NoSession_when_the_instance_is_offline_everywhere()
    {
        var registry = NewRegistry();

        (await registry.GetLocalityAsync(InstanceA)).Should().Be(WorkloadSessionLocality.NoSession);
    }

    [Fact]
    public async Task Locality_is_Unknown_not_Remote_when_the_presence_read_faults()
    {
        var registry = NewRegistry();
        await registry.RegisterAsync(NewHandle(InstanceA));
        presence.FaultReads = true;

        (await registry.GetLocalityAsync(InstanceA)).Should().Be(WorkloadSessionLocality.Unknown);
    }

    [Fact]
    public async Task Locality_follows_presence_not_a_lingering_local_handle_after_a_migration()
    {
        var registry = NewRegistry(LocalReplica);
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        var peer = NewRegistryWith(commands, RemoteReplica);
        await peer.RegisterAsync(NewHandle(InstanceA));

        (await registry.GetLocalityAsync(InstanceA)).Should().Be(WorkloadSessionLocality.Remote);
    }


    [Fact]
    public async Task A_session_is_located_here_at_a_peer_nowhere_or_not_known_while_presence_cannot_be_read()
    {
        var registry = NewRegistry();
        var peer = NewRegistryWith(commands, RemoteReplica);
        (await registry.LocateAsync(InstanceA)).Should().Be(new AdapterSessionLocation.Nowhere());

        await registry.RegisterAsync(NewHandle(InstanceA));
        (await registry.LocateAsync(InstanceA)).Should().Be(new AdapterSessionLocation.Here());
        (await peer.LocateAsync(InstanceA)).Should().Be(new AdapterSessionLocation.At(LocalReplica));

        presence.FaultReads = true;
        (await registry.LocateAsync(InstanceA)).Should().Be(new AdapterSessionLocation.NotKnownYet());
    }

    [Fact]
    public async Task Listeners_hear_of_each_local_session_once_when_it_opens_is_replaced_and_closes()
    {
        var registry = NewRegistry();
        var heard = new List<(string Change, Guid SessionId)>();
        registry.LocalSessionOpened += _ => throw new InvalidOperationException("listener");
        registry.LocalSessionOpened += session => heard.Add(("opened", session.SessionId));
        registry.LocalSessionClosed += session => heard.Add(("closed", session.SessionId));
        var first = NewHandle(InstanceA);
        var second = NewHandle(InstanceA);

        await registry.RegisterAsync(first);
        await registry.RegisterAsync(second);
        await registry.RemoveAsync(InstanceA, first.SessionId);
        await registry.TerminateAsync(InstanceA, "revoked");
        await registry.RemoveAsync(InstanceA, second.SessionId);

        heard.Should().Equal(
            ("opened", first.SessionId), ("opened", second.SessionId), ("closed", first.SessionId), ("closed", second.SessionId));
        (await registry.GetSessionAsync(InstanceA)).Should().BeNull();
    }

    [Fact]
    public async Task Register_writes_presence_with_this_replica_and_makes_the_instance_online()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);

        var info = await registry.RegisterAsync(handle);

        info.SessionId.Should().Be(handle.SessionId);
        (await registry.IsOnlineAsync(InstanceA)).Should().BeTrue();
        (await registry.GetSessionAsync(InstanceA))!.SessionId.Should().Be(handle.SessionId);
        (await registry.GetAllAsync()).Should().ContainSingle(s => s.SessionId == handle.SessionId);

        var entry = await presence.TryGetAsync(InstanceA);
        entry!.ReplicaId.Should().Be(LocalReplica);
        entry.HeartbeatSeconds.Should().Be(HeartbeatPolicy.DefaultHeartbeatSeconds);
    }

    [Fact]
    public async Task Register_emits_a_session_established_event()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);

        await registry.RegisterAsync(handle);

        observedEvents.Should().ContainSingle(e =>
            e.Kind == WorkloadPresenceEventKind.SessionEstablished
            && e.InstanceId == InstanceA
            && e.SessionId == handle.SessionId
            && e.ReplicaId == LocalReplica
            && e.SpecHash == "spec-hash");
    }

    [Fact]
    public async Task A_new_local_session_supersedes_and_closes_the_prior_one()
    {
        var registry = NewRegistry();
        var first = NewHandle(InstanceA);
        var second = NewHandle(InstanceA);

        await registry.RegisterAsync(first);
        await registry.RegisterAsync(second);

        first.Closed.Should().BeTrue();
        first.CloseReason.Should().Contain("superseded");
        first.CloseCause.Should().Be(WorkloadSessionDisconnectCause.Superseded);
        first.LastFrame.Should().BeNull("a superseded session gets no CLOSE frame, so it does not reset its backoff");
        second.Closed.Should().BeFalse();
        (await presence.TryGetAsync(InstanceA))!.SessionId.Should().Be(second.SessionId);
    }

    [Fact]
    public async Task Touch_advances_heartbeat_only_for_the_current_session()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        await registry.TouchAsync(InstanceA, handle.SessionId, Now.AddSeconds(30));
        (await registry.GetSessionAsync(InstanceA))!.LastActivityUtc.Should().Be(Now.AddSeconds(30));

        await registry.TouchAsync(InstanceA, Guid.NewGuid(), Now.AddSeconds(90));
        (await registry.GetSessionAsync(InstanceA))!.LastActivityUtc.Should().Be(Now.AddSeconds(30));
    }

    [Fact]
    public async Task Remove_only_removes_when_the_session_id_matches_and_emits_closed()
    {
        var registry = NewRegistry();
        var first = NewHandle(InstanceA);
        var second = NewHandle(InstanceA);
        await registry.RegisterAsync(first);
        await registry.RegisterAsync(second);
        observedEvents.Clear();

        (await registry.RemoveAsync(InstanceA, first.SessionId)).Should().BeFalse();
        (await registry.IsOnlineAsync(InstanceA)).Should().BeTrue();

        (await registry.RemoveAsync(InstanceA, second.SessionId)).Should().BeTrue();
        (await registry.IsOnlineAsync(InstanceA)).Should().BeFalse();
        observedEvents.Should().ContainSingle(e => e.Kind == WorkloadPresenceEventKind.SessionClosed && e.SessionId == second.SessionId);
    }


    [Fact]
    public async Task SendCommand_delivers_directly_to_a_local_session_without_a_db_row()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        var result = await registry.SendCommandAsync(InstanceA, new AdapterCommand("turnOn", Guid.NewGuid()));

        result.Should().Be(WorkloadCommandDispatch.Delivered);
        handle.LastCommand!.CommandKind.Should().Be("turnOn");
        commands.Rows.Should().BeEmpty("a locally-owned session is delivered directly, no durable row needed");
    }

    [Fact]
    public async Task SendCommand_reports_no_session_when_offline_everywhere()
    {
        var registry = NewRegistry();

        (await registry.SendCommandAsync(InstanceA, new AdapterCommand("x", Guid.NewGuid())))
            .Should().Be(WorkloadCommandDispatch.NoSession);
        commands.Rows.Should().BeEmpty();
    }


    [Fact]
    public async Task SendCommand_to_a_remote_session_writes_a_row_and_nudges_the_owner_and_completes_on_response()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);

        var command = new AdapterCommand("turnOn", Guid.NewGuid());

        var sendTask = registry.SendCommandAsync(InstanceA, command).AsTask();

        WorkloadCommand row = null!;
        await WaitUntil(() => (row = commands.Rows.FirstOrDefault()!) is not null);
        row.State.Should().Be(WorkloadCommandState.Pending);
        row.InstanceId.Should().Be(InstanceA);
        bus.Published.Should().Contain(p => p.Channel == ClusterChannels.GatewayCommandNudge);

        await registry.CompleteCommandFromResponseAsync(
            InstanceA,
            new AdapterCommandResponse(command.CorrelationId, Success: true, PayloadJson: "{\"ok\":true}"),
            CancellationToken.None);

        (await sendTask).Should().Be(WorkloadCommandDispatch.Delivered);
        commands.Rows.Single().State.Should().Be(WorkloadCommandState.Succeeded);
    }

    [Fact]
    public async Task A_remote_command_row_keeps_no_payload_or_response_once_its_caller_has_the_outcome()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);
        var command = new AdapterCommand("matter.thread.set-network", Guid.NewGuid(), "{\"dataset\":\"0e08\"}");

        var awaitTask = registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(5)).AsTask();
        WorkloadCommand row = null!;
        await WaitUntil(() => (row = commands.Rows.FirstOrDefault()!) is not null);
        row.PayloadJson.Should().NotBeNull("the owner has yet to deliver it");

        await registry.CompleteCommandFromResponseAsync(
            InstanceA,
            new AdapterCommandResponse(command.CorrelationId, Success: true, PayloadJson: "{\"dataset\":\"0e08\"}"),
            CancellationToken.None);
        var outcome = await awaitTask;

        outcome.Response!.PayloadJson.Should().Be("{\"dataset\":\"0e08\"}", "the caller still gets the response");
        var kept = commands.Rows.Single();
        kept.PayloadJson.Should().BeNull();
        kept.ResponseJson.Should().BeNull();
    }

    [Fact]
    public async Task A_fire_and_forget_remote_command_row_keeps_no_response_after_the_await()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);
        var command = new AdapterCommand("turnOn", Guid.NewGuid(), "{\"secret\":1}");

        var sendTask = registry.SendCommandAsync(InstanceA, command).AsTask();
        await WaitUntil(() => commands.Rows.FirstOrDefault() is not null);
        await registry.CompleteCommandFromResponseAsync(
            InstanceA,
            new AdapterCommandResponse(command.CorrelationId, Success: true, PayloadJson: "{\"secret\":2}"),
            CancellationToken.None);
        await sendTask;

        var kept = commands.Rows.Single();
        kept.PayloadJson.Should().BeNull();
        kept.ResponseJson.Should().BeNull();
    }

    [Fact]
    public async Task SendCommand_to_a_remote_session_times_out_when_no_response_arrives()
    {
        var options = new WorkloadGatewayOptions { CommandTimeoutSeconds = 1, CommandPollIntervalMilliseconds = 50 };
        var registry = NewRegistry(options: options);
        await SeedRemotePresence(InstanceA);

        clock.AutoAdvanceEachRead(TimeSpan.FromSeconds(1));

        var result = await registry.SendCommandAsync(InstanceA, new AdapterCommand("turnOn", Guid.NewGuid()));

        result.Should().Be(WorkloadCommandDispatch.SendFailed);
        commands.Rows.Single().State.Should().Be(WorkloadCommandState.TimedOut);
    }


    [Fact]
    public async Task SendCommandAndAwait_completes_via_the_in_process_waiter_for_a_LOCAL_session()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);
        var correlation = Guid.NewGuid();
        var command = new AdapterCommand("matterCluster.read", correlation);
        var response = new AdapterCommandResponse(correlation, Success: true, PayloadJson: "{\"v\":1}");

        var awaitTask = registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(5)).AsTask();
        await WaitUntil(() => handle.LastCommand is not null);
        awaiter.TryComplete(InstanceA, response).Should().BeTrue();

        var outcome = await awaitTask;
        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.Completed);
        outcome.Response.Should().BeSameAs(response);
        commands.Rows.Should().BeEmpty("a locally-owned synchronous await needs no durable row");
    }

    [Fact]
    public async Task SendCommandAndAwait_routes_a_REMOTE_session_through_the_durable_row_and_returns_the_correlated_response()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);
        var command = new AdapterCommand("matterCluster.read", Guid.NewGuid());

        var awaitTask = registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(5)).AsTask();
        WorkloadCommand row = null!;
        await WaitUntil(() => (row = commands.Rows.FirstOrDefault()!) is not null);
        row.State.Should().Be(WorkloadCommandState.Pending);
        row.CorrelationId.Should().Be(command.CorrelationId);
        bus.Published.Should().Contain(p => p.Channel == ClusterChannels.GatewayCommandNudge);
        awaiter.PendingCount.Should().Be(0, "no in-process waiter is registered for a non-local session");

        await registry.CompleteCommandFromResponseAsync(
            InstanceA,
            new AdapterCommandResponse(command.CorrelationId, Success: true, PayloadJson: "{\"clusters\":[47]}"),
            CancellationToken.None);

        var outcome = await awaitTask;
        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.Completed);
        outcome.Response!.CorrelationId.Should().Be(command.CorrelationId);
        outcome.Response.Success.Should().BeTrue();
        outcome.Response.PayloadJson.Should().Be("{\"clusters\":[47]}");
        commands.Rows.Single().State.Should().Be(WorkloadCommandState.Succeeded);
    }

    [Fact]
    public async Task SendCommandAndAwait_to_a_REMOTE_session_preserves_the_response_payload_on_FAILURE()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);
        var command = new AdapterCommand("matter.commissioning.open-window", Guid.NewGuid());

        var awaitTask = registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(5)).AsTask();
        await WaitUntil(() => commands.Rows.FirstOrDefault() is not null);

        const string failurePayload = "{\"success\":false,\"imStatus\":1538,\"clusterStatus\":2}";
        await registry.CompleteCommandFromResponseAsync(
            InstanceA,
            new AdapterCommandResponse(
                command.CorrelationId,
                Success: false,
                ErrorMessage: "IM Error 0x00000602: Cluster-specific error: 0x02",
                PayloadJson: failurePayload),
            CancellationToken.None);

        var outcome = await awaitTask;
        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.Completed);
        outcome.Response!.Success.Should().BeFalse();
        outcome.Response.ErrorMessage.Should().Contain("0x02");
        outcome.Response.PayloadJson.Should().Be(
            failurePayload,
            because: "the caller deserialises the typed failure response out of PayloadJson; dropping it turns every device-level error into an unreadable-response mystery");
    }

    [Fact]
    public async Task SendCommandAndAwait_to_a_REMOTE_session_keeps_the_adapters_error_code_apart_from_its_message()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);
        var command = new AdapterCommand("zwave.inclusion.start", Guid.NewGuid());

        var awaitTask = registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(5)).AsTask();
        await WaitUntil(() => commands.Rows.FirstOrDefault() is not null);
        await registry.CompleteCommandFromResponseAsync(
            InstanceA,
            new AdapterCommandResponse(
                command.CorrelationId,
                Success: false,
                ErrorCode: "S2InclusionDisabled",
                ErrorMessage: "S2 inclusion is disabled on this controller."),
            CancellationToken.None);

        var outcome = await awaitTask;
        outcome.Response!.ErrorCode.Should().Be("S2InclusionDisabled");
        outcome.Response.ErrorMessage.Should().Be("S2 inclusion is disabled on this controller.");
    }

    [Fact]
    public async Task SendCommandAndAwait_to_a_REMOTE_session_reports_a_code_only_failure_as_a_local_caller_sees_it()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);
        var command = new AdapterCommand("zwave.inclusion.start", Guid.NewGuid());

        var awaitTask = registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(5)).AsTask();
        await WaitUntil(() => commands.Rows.FirstOrDefault() is not null);
        await registry.CompleteCommandFromResponseAsync(
            InstanceA,
            new AdapterCommandResponse(command.CorrelationId, Success: false, ErrorCode: "S2InclusionDisabled", ErrorMessage: null),
            CancellationToken.None);

        var outcome = await awaitTask;
        outcome.Response!.ErrorCode.Should().Be("S2InclusionDisabled");
        outcome.Response.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task A_local_correlated_await_ends_as_NoSession_when_its_session_drops()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);
        var command = new AdapterCommand("zwave.redescribe", Guid.NewGuid());

        var awaitTask = registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromMinutes(2)).AsTask();
        await WaitUntil(() => handle.LastCommand is not null);
        handle.Drop();

        var outcome = await awaitTask.WaitAsync(TimeSpan.FromSeconds(30));
        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.NoSession,
            "a dropped session can never deliver the response, so the caller must not wait out its timeout");
        awaiter.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task A_local_correlated_await_still_completes_from_the_response_of_a_live_session()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);
        var command = new AdapterCommand("zwave.redescribe", Guid.NewGuid());

        var awaitTask = registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromMinutes(2)).AsTask();
        await WaitUntil(() => handle.LastCommand is not null);
        awaiter.TryComplete(InstanceA, new AdapterCommandResponse(command.CorrelationId, Success: true)).Should().BeTrue();

        var outcome = await awaitTask.WaitAsync(TimeSpan.FromSeconds(30));
        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.Completed);
    }

    [Fact]
    public async Task SendCommandAndAwait_to_a_REMOTE_session_times_out_honouring_the_callers_deadline_when_no_response_arrives()
    {
        var options = new WorkloadGatewayOptions { CommandTimeoutSeconds = 60, CommandPollIntervalMilliseconds = 50 };
        var registry = NewRegistry(options: options);
        await SeedRemotePresence(InstanceA);
        clock.AutoAdvanceEachRead(TimeSpan.FromSeconds(1));

        var outcome = await registry.SendCommandAndAwaitAsync(
            InstanceA, new AdapterCommand("matterCluster.read", Guid.NewGuid()), TimeSpan.FromSeconds(2));

        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.Timeout);
        outcome.Response.Should().BeNull();
        commands.Rows.Single().State.Should().Be(WorkloadCommandState.TimedOut);
    }

    [Fact]
    public async Task Completing_a_command_row_publishes_a_completion_nudge_so_the_awaiting_replica_wakes()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);
        var command = new AdapterCommand("matterCluster.read", Guid.NewGuid());

        var awaitTask = registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(30)).AsTask();
        WorkloadCommand row = null!;
        await WaitUntil(() => (row = commands.Rows.FirstOrDefault()!) is not null);

        await registry.CompleteCommandFromResponseAsync(
            InstanceA,
            new AdapterCommandResponse(command.CorrelationId, Success: true, PayloadJson: "{}"),
            CancellationToken.None);

        await awaitTask;
        bus.Published.Should().Contain(
            p => p.Channel == ClusterChannels.GatewayCommandCompleted
                 && ((WorkloadCommandCompletedNudge)p.Payload!).CommandId == row.Id
                 && ((WorkloadCommandCompletedNudge)p.Payload!).InstanceId == InstanceA);
    }

    [Fact]
    public async Task A_REMOTE_await_completes_on_the_completion_nudge_without_waiting_a_poll_tick()
    {
        var options = new WorkloadGatewayOptions { CommandTimeoutSeconds = 30, CommandPollIntervalMilliseconds = 10_000 };
        var caller = NewRegistry(options: options);
        await SeedRemotePresence(InstanceA);
        using var _ = bus.Subscribe<WorkloadCommandCompletedNudge>(
            ClusterChannels.GatewayCommandCompleted, (n, ct) => caller.OnCommandCompletedAsync(n, ct));

        var command = new AdapterCommand("matterCluster.read", Guid.NewGuid());
        var awaitTask = caller.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(30)).AsTask();
        WorkloadCommand row = null!;
        await WaitUntil(() => (row = commands.Rows.FirstOrDefault()!) is not null);

        row.CompleteWithResponse(true, "{\"v\":1}", null, clock.UtcNow);
        await commands.UpdateAsync(row);
        await bus.DeliverAsync(
            ClusterChannels.GatewayCommandCompleted,
            new WorkloadCommandCompletedNudge(InstanceA, row.Id, command.CorrelationId));

        var outcome = await awaitTask.WaitAsync(TimeSpan.FromSeconds(5));
        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.Completed);
        outcome.Response!.PayloadJson.Should().Be("{\"v\":1}");
    }

    [Fact]
    public async Task A_REMOTE_await_woken_before_the_answer_waits_for_the_next_signal_instead_of_re_reading_in_a_loop()
    {
        var options = new WorkloadGatewayOptions { CommandTimeoutSeconds = 30, CommandPollIntervalMilliseconds = 10_000 };
        var caller = NewRegistry(options: options);
        await SeedRemotePresence(InstanceA);
        var command = new AdapterCommand("matterCluster.read", Guid.NewGuid());
        var awaitTask = caller.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(30)).AsTask();
        WorkloadCommand row = null!;
        await WaitUntil(() => (row = commands.Rows.FirstOrDefault()!) is not null && commands.Reads >= 1);
        (await commands.TryClaimForDeliveryAsync(row.Id)).Should().BeTrue();
        var readsBeforeWake = commands.Reads;

        await caller.OnCommandCompletedAsync(new WorkloadCommandCompletedNudge(InstanceA, row.Id, command.CorrelationId), CancellationToken.None);
        await WaitUntil(() => commands.Reads > readsBeforeWake);
        var landed = commands.Rows.Single();
        landed.CompleteWithResponse(true, "{\"v\":1}", null, clock.UtcNow);
        await commands.UpdateAsync(landed);
        await caller.OnCommandCompletedAsync(new WorkloadCommandCompletedNudge(InstanceA, row.Id, command.CorrelationId), CancellationToken.None);

        var outcome = await awaitTask.WaitAsync(TimeSpan.FromSeconds(5));
        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.Completed);
        commands.Reads.Should().BeLessThan(readsBeforeWake + 5, "one wake costs one read, not a read per loop turn until the answer lands");
    }

    [Fact]
    public async Task A_DELIVERED_row_is_not_re_nudged_while_it_awaits_its_response()
    {
        var options = new WorkloadGatewayOptions { CommandTimeoutSeconds = 30, CommandPollIntervalMilliseconds = 5 };
        var registry = NewRegistry(options: options);
        await SeedRemotePresence(InstanceA);
        using var cts = new CancellationTokenSource();

        var awaitTask = registry.SendCommandAndAwaitAsync(
            InstanceA, new AdapterCommand("matterCluster.read", Guid.NewGuid()), TimeSpan.FromSeconds(30), cts.Token).AsTask();
        WorkloadCommand row = null!;
        await WaitUntil(() => (row = commands.Rows.FirstOrDefault()!) is not null);

        (await commands.TryClaimForDeliveryAsync(row.Id)).Should().BeTrue();
        var nudgesAtClaim = bus.Published.Count(p => p.Channel == ClusterChannels.GatewayCommandNudge);

        var readsAtClaim = commands.Reads;
        await Spin.UntilAsync(() => commands.Reads >= readsAtClaim + 5);
        cts.Cancel();
        await awaitTask;

        bus.Published.Count(p => p.Channel == ClusterChannels.GatewayCommandNudge)
            .Should().Be(nudgesAtClaim, "a Delivered row cannot be re-delivered by a nudge, so re-nudging it is pure load on the owner");
    }

    [Fact]
    public async Task SendCommandAndAwait_to_a_REMOTE_session_maps_caller_cancellation_to_NoSession_without_throwing()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);
        using var cts = new CancellationTokenSource();

        var awaitTask = registry.SendCommandAndAwaitAsync(
            InstanceA, new AdapterCommand("matterCluster.read", Guid.NewGuid()), TimeSpan.FromSeconds(30), cts.Token).AsTask();
        await WaitUntil(() => commands.Rows.FirstOrDefault() is not null);
        cts.Cancel();

        var outcome = await awaitTask;
        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.NoSession);
        outcome.Response.Should().BeNull();
        var kept = commands.Rows.Single();
        kept.State.Should().Be(WorkloadCommandState.Failed, "a cancelled caller's row must not stay deliverable");
        kept.PayloadJson.Should().BeNull();
    }

    [Fact]
    public async Task A_caller_cancelled_just_after_the_response_landed_leaves_no_response_in_the_row()
    {
        var registry = NewRegistry(options: new WorkloadGatewayOptions { CommandTimeoutSeconds = 30, CommandPollIntervalMilliseconds = 20 });
        await SeedRemotePresence(InstanceA);
        using var cts = new CancellationTokenSource();
        var command = new AdapterCommand("matter.commission", Guid.NewGuid());

        var awaitTask = registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(30), cts.Token).AsTask();
        await WaitUntil(() => commands.Rows.FirstOrDefault() is not null);
        var landed = (await commands.GetByCorrelationAsync(InstanceA, command.CorrelationId))!;
        commands.AfterNextCompletedRead = cts.Cancel;
        landed.CompleteWithResponse(true, "{\"nodeId\":7}", null, Now);
        await commands.UpdateAsync(landed);

        var outcome = await awaitTask;

        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.NoSession);
        commands.Rows.Single().ResponseJson.Should().BeNull("nobody holds the response, so the row must not keep it");
    }

    [Fact]
    public async Task A_cancelled_callers_command_is_never_delivered_to_an_owner_that_attaches_later()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);
        using var cts = new CancellationTokenSource();
        var awaitTask = registry.SendCommandAndAwaitAsync(
            InstanceA, new AdapterCommand("matter.thread.set-network", Guid.NewGuid(), "{\"dataset\":\"0e08\"}"), TimeSpan.FromSeconds(30), cts.Token).AsTask();
        await WaitUntil(() => commands.Rows.FirstOrDefault() is not null);
        cts.Cancel();
        await awaitTask;

        var owner = new CountingHandle(InstanceA);
        await registry.RegisterAsync(owner);
        await registry.FlushPendingCommandsAsync(InstanceA);

        owner.SendCount.Should().Be(0);
    }

    [Fact]
    public async Task A_timeout_that_races_a_landed_response_reports_the_response_and_scrubs_it()
    {
        var options = new WorkloadGatewayOptions { CommandTimeoutSeconds = 1, CommandPollIntervalMilliseconds = 50 };
        var registry = NewRegistry(options: options);
        await SeedRemotePresence(InstanceA);
        var command = new AdapterCommand("matter.commission", Guid.NewGuid());
        commands.BeforeNextUpdate = timedOut =>
        {
            var landed = commands.GetByCorrelationAsync(InstanceA, command.CorrelationId).GetAwaiter().GetResult()!;
            landed.CompleteWithResponse(true, "{\"nodeId\":7}", null, Now);
            commands.UpdateAsync(landed).GetAwaiter().GetResult();
        };
        clock.AutoAdvanceEachRead(TimeSpan.FromSeconds(1));

        var outcome = await registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(1));

        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.Completed);
        outcome.Response!.Success.Should().BeTrue();
        outcome.Response.PayloadJson.Should().Be("{\"nodeId\":7}");
        commands.Rows.Single().ResponseJson.Should().BeNull("the caller holds the response now");
    }

    [Fact]
    public async Task An_unreadable_pending_row_is_failed_and_the_rest_of_the_instance_is_still_delivered()
    {
        var registry = NewRegistry();
        var handle = new CountingHandle(InstanceA);
        await registry.RegisterAsync(handle);
        var unreadable = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "old", Guid.NewGuid(), "{\"x\":1}", Now);
        var readable = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOn", Guid.NewGuid(), "{}", Now.AddSeconds(1));
        await commands.CreateAsync(unreadable);
        await commands.CreateAsync(readable);
        commands.MarkUnreadable(unreadable.Id);

        await registry.FlushPendingCommandsAsync(InstanceA);

        handle.SendCount.Should().Be(1);
        var rows = commands.Rows.ToDictionary(r => r.Id);
        rows[unreadable.Id].State.Should().Be(WorkloadCommandState.Failed);
        rows[unreadable.Id].PayloadJson.Should().BeNull();
        rows[readable.Id].State.Should().Be(WorkloadCommandState.Delivered);
        bus.Published.Should().Contain(p => p.Channel == ClusterChannels.GatewayCommandCompleted);
    }

    [Fact]
    public async Task A_response_that_cannot_be_read_reaches_the_caller_as_a_failure_instead_of_an_exception()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);
        var command = new AdapterCommand("matter.commission", Guid.NewGuid());
        var awaitTask = registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(5)).AsTask();
        await WaitUntil(() => commands.Rows.FirstOrDefault() is not null);
        commands.MarkUnreadable(commands.Rows.Single().Id);
        await registry.CompleteCommandFromResponseAsync(
            InstanceA, new AdapterCommandResponse(command.CorrelationId, Success: true, PayloadJson: "{}"), CancellationToken.None);

        var outcome = await awaitTask;

        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.Completed);
        outcome.Response!.Success.Should().BeFalse();
    }

    [Fact]
    public async Task SendCommandAndAwait_returns_NoSession_when_offline_everywhere()
    {
        var registry = NewRegistry();

        var outcome = await registry.SendCommandAndAwaitAsync(
            InstanceA, new AdapterCommand("matterCluster.read", Guid.NewGuid()), TimeSpan.FromSeconds(1));

        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.NoSession);
        awaiter.PendingCount.Should().Be(0);
        commands.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task OnCommandNudge_on_the_owning_replica_delivers_outstanding_rows_to_the_local_socket()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        var correlation = Guid.NewGuid();
        var row = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOff", correlation, "{}", Now);
        await commands.CreateAsync(row);

        await registry.OnCommandNudgeAsync(new WorkloadCommandNudge(InstanceA, row.Id, correlation), CancellationToken.None);

        handle.LastFrame.Should().NotBeNull();
        handle.LastFrame!.Type.Should().Be(SessionFrameType.Command);
        handle.LastFrame.MessageId.Should().Be(row.Id.ToString());
        var delivered = SessionProtocol.TryReadPayload<AdapterCommand>(handle.LastFrame);
        delivered.IsSuccess.Should().BeTrue();
        delivered.Payload!.CommandKind.Should().Be("turnOff");
        delivered.Payload.CorrelationId.Should().Be(correlation);
        commands.Rows.Single().State.Should().Be(WorkloadCommandState.Delivered);
    }

    [Fact]
    public async Task OnCommandNudge_is_idempotent_a_duplicate_nudge_does_not_re_send_a_delivered_command()
    {
        var registry = NewRegistry();
        var handle = new CountingHandle(InstanceA);
        await registry.RegisterAsync(handle);

        var correlation = Guid.NewGuid();
        var row = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOff", correlation, null, Now);
        await commands.CreateAsync(row);

        await registry.OnCommandNudgeAsync(new WorkloadCommandNudge(InstanceA, row.Id, correlation), CancellationToken.None);
        await registry.OnCommandNudgeAsync(new WorkloadCommandNudge(InstanceA, row.Id, correlation), CancellationToken.None);

        handle.SendCount.Should().Be(1, "a Delivered row is excluded from the pending set, so the second nudge is a no-op");
        commands.Rows.Single().State.Should().Be(WorkloadCommandState.Delivered);
    }

    [Fact]
    public async Task OnCommandNudge_is_a_noop_when_this_replica_does_not_own_the_session()
    {
        var registry = NewRegistry();
        var correlation = Guid.NewGuid();
        var row = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOff", correlation, null, Now);
        await commands.CreateAsync(row);

        await registry.OnCommandNudgeAsync(new WorkloadCommandNudge(InstanceA, row.Id, correlation), CancellationToken.None);

        commands.Rows.Single().State.Should().Be(WorkloadCommandState.Pending, "a replica that does not own the socket ignores the nudge");
    }

    [Fact]
    public async Task CompleteCommandFromResponse_completes_the_durable_row_for_a_polling_awaiter()
    {
        var registry = NewRegistry();
        var correlation = Guid.NewGuid();
        var row = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOn", correlation, "{}", Now);
        row.MarkDelivered();
        await commands.CreateAsync(row);

        await registry.CompleteCommandFromResponseAsync(
            InstanceA,
            new AdapterCommandResponse(correlation, Success: true, PayloadJson: "{\"ok\":true}"),
            CancellationToken.None);

        commands.Rows.Single().State.Should().Be(WorkloadCommandState.Succeeded);
    }


    [Fact]
    public async Task SendFrame_delivers_locally_and_nudges_the_owner_for_a_remote_session()
    {
        var registry = NewRegistry();
        var reauth = SessionProtocol.CreateReauth(new ReauthFrame("near expiry"));

        (await registry.SendFrameAsync(InstanceA, reauth)).Should().BeFalse();

        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);
        (await registry.SendFrameAsync(InstanceA, reauth)).Should().BeTrue();
        handle.LastFrame!.Type.Should().Be(SessionFrameType.Reauth);

        await registry.RemoveAsync(InstanceA, handle.SessionId);
        await SeedRemotePresence(InstanceA);
        (await registry.SendFrameAsync(InstanceA, reauth)).Should().BeTrue();
        bus.Published.Should().Contain(p => p.Channel == ClusterChannels.GatewayFrameNudge);
    }


    [Fact]
    public async Task Terminate_force_closes_a_local_session_and_removes_presence()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);
        observedEvents.Clear();

        var closed = await registry.TerminateAsync(InstanceA, "token revoked");

        closed.Should().BeTrue();
        handle.Closed.Should().BeTrue();
        handle.CloseReason.Should().Be("token revoked");
        (await registry.IsOnlineAsync(InstanceA)).Should().BeFalse();
        bus.Published.Should().NotContain(p => p.Channel == ClusterChannels.GatewaySessionTerminate);
        observedEvents.Should().Contain(e => e.Kind == WorkloadPresenceEventKind.SessionClosed);
    }

    [Fact]
    public async Task Terminate_fans_out_a_bus_nudge_when_the_session_is_owned_by_a_peer()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);

        var closed = await registry.TerminateAsync(InstanceA, "token rotated");

        closed.Should().BeTrue("the instance was live (on a peer)");
        (await registry.IsOnlineAsync(InstanceA)).Should().BeFalse("presence is removed authoritatively");
        var nudges = bus.Published
            .Where(p => p.Channel == ClusterChannels.GatewaySessionTerminate)
            .Select(p => p.Payload)
            .OfType<WorkloadSessionTerminateNudge>()
            .ToList();
        nudges.Should().ContainSingle();
        nudges[0].InstanceId.Should().Be(InstanceA);
        nudges[0].Reason.Should().Be("token rotated");
        nudges[0].Superseded.Should().BeFalse();
    }

    [Fact]
    public async Task Terminate_is_a_noop_when_no_session_anywhere()
    {
        var registry = NewRegistry();
        (await registry.TerminateAsync(InstanceA, "token revoked")).Should().BeFalse();
        bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task Evacuating_closes_the_socket_this_replica_holds()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        var closed = await registry.EvacuateLocalAsync(InstanceA, "reloading matter 3.9.0");

        closed.Should().BeTrue();
        handle.Closed.Should().BeTrue();
        handle.CloseReason.Should().Be("reloading matter 3.9.0");
    }

    [Fact]
    public async Task Evacuating_sends_a_close_frame_before_it_closes_the_socket()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        await registry.EvacuateLocalAsync(InstanceA, "reloading matter 3.9.0");

        handle.LastFrame.Should().NotBeNull();
        handle.LastFrame!.Type.Should().Be(SessionFrameType.Close,
            "the CLOSE frame tells the sidecar the reload is deliberate, so it reconnects without climbing its backoff");
        handle.ClosedWhenLastFrameSent.Should().BeFalse("the frame has to reach the sidecar before the socket closes");
        handle.Closed.Should().BeTrue();
    }

    [Fact]
    public async Task Evacuating_still_closes_the_socket_when_the_close_frame_send_is_cancelled()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        handle.OnSend = _ => throw new OperationCanceledException();
        await registry.RegisterAsync(handle);

        var closed = await registry.EvacuateLocalAsync(InstanceA, "reloading");

        closed.Should().BeTrue();
        handle.Closed.Should().BeTrue("a failed CLOSE frame must not leave the session open with no local handle");
    }

    [Fact]
    public async Task Evacuating_cuts_a_wedged_close_frame_send_short_and_closes_the_socket()
    {
        var registry = NewRegistry();
        registry.ReconnectFrameTimeout = TimeSpan.FromMilliseconds(50);
        var handle = NewHandle(InstanceA);
        handle.OnSend = async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return true;
        };
        await registry.RegisterAsync(handle);

        var closed = await registry.EvacuateLocalAsync(InstanceA, "reloading").AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        closed.Should().BeTrue();
        handle.Closed.Should().BeTrue("a wedged socket must not hold up the reload");
    }

    [Fact]
    public async Task Terminating_a_local_session_sends_no_close_frame()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        await registry.TerminateAsync(InstanceA, "token revoked");

        handle.Closed.Should().BeTrue();
        handle.LastFrame.Should().BeNull("a revoked session must keep backing off, not reconnect at once");
    }

    [Fact]
    public async Task Evacuating_leaves_the_presence_entry_exactly_as_it_was()
    {
        var registry = NewRegistry();
        await registry.RegisterAsync(NewHandle(InstanceA));
        var before = await presence.TryGetAsync(InstanceA);
        observedEvents.Clear();

        await registry.EvacuateLocalAsync(InstanceA, "reloading");

        (await presence.TryGetAsync(InstanceA)).Should().BeEquivalentTo(before);
        observedEvents.Should().BeEmpty("evacuating announces nothing");
    }

    [Fact]
    public async Task Evacuating_a_session_a_peer_owns_touches_nothing()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);
        observedEvents.Clear();

        var closed = await registry.EvacuateLocalAsync(InstanceA, "reloading");

        closed.Should().BeFalse();
        bus.Published.Should().BeEmpty("the peer evacuates its own sessions when its turn comes");
        observedEvents.Should().BeEmpty();
        (await presence.TryGetAsync(InstanceA)).Should().NotBeNull();
    }

    [Fact]
    public async Task Evacuating_an_instance_with_no_session_anywhere_is_a_noop()
    {
        var registry = NewRegistry();

        (await registry.EvacuateLocalAsync(InstanceA, "reloading")).Should().BeFalse();
        bus.Published.Should().BeEmpty();
        observedEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task OnTerminateNudge_force_closes_a_locally_owned_session()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        await registry.OnTerminateNudgeAsync(new WorkloadSessionTerminateNudge(InstanceA, "revoked on a peer"), CancellationToken.None);

        handle.Closed.Should().BeTrue();
        handle.CloseReason.Should().Be("revoked on a peer");
        handle.CloseCause.Should().BeNull("a terminate is not a supersede");
    }

    [Fact]
    public async Task OnTerminateNudge_for_a_supersede_on_a_peer_closes_the_local_session_as_superseded()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        await registry.OnTerminateNudgeAsync(
            new WorkloadSessionTerminateNudge(InstanceA, "superseded by a newer session on another replica", Superseded: true),
            CancellationToken.None);

        handle.Closed.Should().BeTrue();
        handle.CloseCause.Should().Be(WorkloadSessionDisconnectCause.Superseded);
        handle.LastFrame.Should().BeNull("only an evacuation for a reload sends a CLOSE frame");
    }

    [Fact]
    public async Task OnCommandNudge_two_concurrent_nudges_for_one_pending_row_send_exactly_once()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        var correlation = Guid.NewGuid();
        var row = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOn", correlation, "{}", Now);
        await commands.CreateAsync(row);

        var nudge = new WorkloadCommandNudge(InstanceA, row.Id, correlation);
        await Task.WhenAll(
            Task.Run(() => registry.OnCommandNudgeAsync(nudge, CancellationToken.None)),
            Task.Run(() => registry.OnCommandNudgeAsync(nudge, CancellationToken.None)));

        handle.FrameSendCount.Should().Be(1, "the atomic Pending→Delivered claim lets only one nudge deliver");
        commands.Rows.Single().State.Should().Be(WorkloadCommandState.Delivered);
    }

    [Fact]
    public async Task OnCommandNudge_sends_a_deterministic_messageId_derived_from_the_row_id()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        var row = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOn", Guid.NewGuid(), "{}", Now);
        await commands.CreateAsync(row);

        await registry.OnCommandNudgeAsync(new WorkloadCommandNudge(InstanceA, row.Id, row.CorrelationId), CancellationToken.None);

        handle.LastFrame.Should().NotBeNull();
        handle.LastFrame!.Type.Should().Be(SessionFrameType.Command);
        handle.LastFrame.MessageId.Should().Be(row.Id.ToString(), "the wire messageId is derived from the durable row id, not a fresh GUID");
    }


    [Fact]
    public async Task Register_on_a_new_replica_nudges_the_prior_owning_replica_to_close()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);
        var priorSession = (await presence.TryGetAsync(InstanceA))!.SessionId;

        await registry.RegisterAsync(NewHandle(InstanceA));

        var nudges = bus.Published
            .Where(p => p.Channel == ClusterChannels.GatewaySessionTerminate)
            .Select(p => p.Payload).OfType<WorkloadSessionTerminateNudge>().ToList();
        nudges.Should().ContainSingle(n => n.InstanceId == InstanceA && n.Superseded);
        (await presence.TryGetAsync(InstanceA))!.ReplicaId.Should().Be(LocalReplica);
        priorSession.Should().NotBe(Guid.Empty);
    }


    [Fact]
    public async Task Reconcile_closes_a_local_orphan_whose_presence_was_taken_over_by_a_peer()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        await presence.UpsertAsync(new WorkloadPresenceEntry(
            InstanceA, RemoteReplica, Guid.NewGuid(), "spec-hash", "1.0.0", null, "1", "1", Now, Now, HeartbeatPolicy.DefaultHeartbeatSeconds));

        (await registry.ReconcileLocalSessionsAsync()).Should().Be(0, "first orphan observation defers (may be transient)");
        handle.Closed.Should().BeFalse();

        var closed = await registry.ReconcileLocalSessionsAsync();

        closed.Should().Be(1);
        handle.Closed.Should().BeTrue("the confirmed local orphan is force-closed even though the terminate nudge was dropped");
    }

    [Fact]
    public async Task RemoveAsync_resets_a_prior_orphan_strike_before_the_instance_reconnects()
    {
        var registry = NewRegistry();
        var first = NewHandle(InstanceA);
        await registry.RegisterAsync(first);
        await presence.RemoveAsync(InstanceA);
        (await registry.ReconcileLocalSessionsAsync()).Should().Be(0);

        await registry.RemoveAsync(InstanceA, first.SessionId);
        var reconnected = NewHandle(InstanceA);
        await registry.RegisterAsync(reconnected);
        await presence.RemoveAsync(InstanceA);

        (await registry.ReconcileLocalSessionsAsync()).Should().Be(0);
        reconnected.Closed.Should().BeFalse();
    }

    [Fact]
    public async Task Reconcile_leaves_a_healthy_locally_owned_session_open()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        var closed = await registry.ReconcileLocalSessionsAsync();

        closed.Should().Be(0);
        handle.Closed.Should().BeFalse();
    }


    [Fact]
    public async Task Reconcile_force_closes_a_local_session_whose_token_has_expired()
    {
        var registry = NewRegistry();
        var expiredHandle = new FakeHandle(InstanceA, Guid.NewGuid(), Now) { };
        await registry.RegisterAsync(expiredHandle);
        var entry = (await presence.TryGetAsync(InstanceA))!;
        await presence.UpsertAsync(entry with { TokenExpiresAtUtc = Now.AddMinutes(-1) });

        var closed = await registry.ReconcileLocalSessionsAsync();

        closed.Should().Be(1);
        expiredHandle.Closed.Should().BeTrue("a session whose token has expired is force-closed");
        (await registry.IsOnlineAsync(InstanceA)).Should().BeFalse("expiry removes presence authoritatively");
    }

    [Fact]
    public async Task Reconcile_closes_nothing_and_leaves_sockets_intact_when_the_presence_store_faults()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        presence.FaultReads = true;
        var closed = await registry.ReconcileLocalSessionsAsync();

        closed.Should().Be(0, "a presence fault is not absence — the reconciler skips the pass");
        handle.Closed.Should().BeFalse("a Redis blip must never force-close a healthy local socket");
    }

    [Fact]
    public async Task Reconcile_does_not_close_a_single_transient_absence_but_closes_two_consecutive()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);
        await presence.RemoveAsync(InstanceA);

        var firstPass = await registry.ReconcileLocalSessionsAsync();
        firstPass.Should().Be(0, "one orphan observation is not enough — it may be a transient post-supersede gap");
        handle.Closed.Should().BeFalse();

        var secondPass = await registry.ReconcileLocalSessionsAsync();
        secondPass.Should().Be(1, "two consecutive orphan observations confirm a real orphan → close");
        handle.Closed.Should().BeTrue();
    }

    [Fact]
    public async Task Reconcile_resets_the_orphan_strike_when_presence_returns_between_passes()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);
        var goodEntry = (await presence.TryGetAsync(InstanceA))!;

        await presence.RemoveAsync(InstanceA);
        (await registry.ReconcileLocalSessionsAsync()).Should().Be(0);

        await presence.UpsertAsync(goodEntry);
        (await registry.ReconcileLocalSessionsAsync()).Should().Be(0, "a recovered presence resets the strike");
        handle.Closed.Should().BeFalse();
    }

    [Fact]
    public async Task Reconcile_closes_a_foreign_owner_orphan_after_two_consecutive_observations()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);
        await presence.UpsertAsync(new WorkloadPresenceEntry(
            InstanceA, RemoteReplica, Guid.NewGuid(), "spec-hash", "1.0.0", null, "1", "1", Now, Now, HeartbeatPolicy.DefaultHeartbeatSeconds));

        (await registry.ReconcileLocalSessionsAsync()).Should().Be(0);
        handle.Closed.Should().BeFalse();
        (await registry.ReconcileLocalSessionsAsync()).Should().Be(1);
        handle.Closed.Should().BeTrue("a confirmed foreign-owner orphan is closed");
    }

    [Fact]
    public async Task Reconcile_expiry_closes_immediately_without_waiting_for_a_second_strike()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);
        var entry = (await presence.TryGetAsync(InstanceA))!;
        await presence.UpsertAsync(entry with { TokenExpiresAtUtc = Now.AddMinutes(-1) });

        var closed = await registry.ReconcileLocalSessionsAsync();

        closed.Should().Be(1, "expiry closes immediately, no strike delay");
        handle.Closed.Should().BeTrue();
    }

    [Fact]
    public async Task OnCommandNudge_marks_the_row_failed_when_the_local_send_fails()
    {
        var dbTruth = new EfLikeDb();
        var registry = NewRegistryWith(dbTruth);
        var handle = new FakeHandle(InstanceA, Guid.NewGuid(), Now) { Writable = false };
        await registry.RegisterAsync(handle);

        var correlation = Guid.NewGuid();
        var row = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOn", correlation, "{}", Now);
        await dbTruth.NewScope().CreateAsync(row);

        await registry.OnCommandNudgeAsync(new WorkloadCommandNudge(InstanceA, row.Id, correlation), CancellationToken.None);

        dbTruth.StateOf(row.Id).Should().Be(WorkloadCommandState.Failed,
            "a send failure after the claim must terminally fail the row, not leave it stuck Delivered (I-fail)");
    }

    [Fact]
    public async Task SendCommand_to_a_remote_session_returns_SendFailed_promptly_when_the_owner_send_fails()
    {
        var dbTruth = new EfLikeDb();
        var options = new WorkloadGatewayOptions { CommandTimeoutSeconds = 300, CommandPollIntervalMilliseconds = 50 };
        var registry = NewRegistryWith(dbTruth, options: options);

        await SeedRemotePresence(InstanceA);
        var command = new AdapterCommand("turnOn", Guid.NewGuid());
        var sendTask = registry.SendCommandAsync(InstanceA, command).AsTask();

        await WaitUntil(() => dbTruth.AnyRow());
        var rowId = dbTruth.SingleRowId();
        var failingHandle = new FakeHandle(InstanceA, (await presence.TryGetAsync(InstanceA))!.SessionId, Now) { Writable = false };
        await registry.RegisterAsync(failingHandle);
        await registry.FlushPendingCommandsAsync(InstanceA);

        var result = await sendTask;
        result.Should().Be(WorkloadCommandDispatch.SendFailed);
        dbTruth.StateOf(rowId).Should().Be(WorkloadCommandState.Failed, "the caller is released via a Failed row, not a timeout");
    }


    [Fact]
    public async Task A_fire_and_forget_remote_command_is_Delivered_once_the_owner_wrote_it_without_waiting_for_the_adapter()
    {
        var dbTruth = new EfLikeDb();
        var options = new WorkloadGatewayOptions { CommandTimeoutSeconds = 300, CommandPollIntervalMilliseconds = 50 };
        var registry = NewRegistryWith(dbTruth, options: options);
        await SeedRemotePresence(InstanceA);
        var command = new AdapterCommand("zwave.node.refresh", Guid.NewGuid());

        var sendTask = registry.SendCommandAsync(InstanceA, command).AsTask();
        await WaitUntil(() => dbTruth.AnyRow());
        var rowId = dbTruth.SingleRowId();
        var owner = new FakeHandle(InstanceA, (await presence.TryGetAsync(InstanceA))!.SessionId, Now);
        await registry.RegisterAsync(owner);
        await registry.FlushPendingCommandsAsync(InstanceA);

        (await sendTask).Should().Be(WorkloadCommandDispatch.Delivered);
        owner.LastFrame.Should().NotBeNull();
        dbTruth.StateOf(rowId).Should().Be(WorkloadCommandState.Succeeded, "the row ends once the caller has its answer, so a later response is not kept");
    }

    [Fact]
    public async Task A_pending_row_past_its_callers_deadline_is_never_delivered_to_an_owner_that_attaches_later()
    {
        var registry = NewRegistry();
        var row = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "garage.open", Guid.NewGuid(), "{}", Now, Now.AddSeconds(30));
        await commands.CreateAsync(row);
        clock.Advance(TimeSpan.FromSeconds(31));
        var owner = NewHandle(InstanceA);

        await registry.RegisterAsync(owner);
        await registry.FlushPendingCommandsAsync(InstanceA);

        owner.LastFrame.Should().BeNull("nobody waits for a command whose caller's deadline has passed");
        commands.Rows.Single().State.Should().Be(WorkloadCommandState.TimedOut);
    }

    [Fact]
    public async Task A_REMOTE_correlated_await_ends_as_NoSession_when_the_owners_session_closes_before_answering()
    {
        var registry = NewRegistry();
        await SeedRemotePresence(InstanceA);
        var command = new AdapterCommand("zwave.node.redescribe", Guid.NewGuid());
        var awaitTask = registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(120)).AsTask();
        await WaitUntil(() => commands.Rows.FirstOrDefault() is not null);
        var owner = new FakeHandle(InstanceA, (await presence.TryGetAsync(InstanceA))!.SessionId, Now);
        await registry.RegisterAsync(owner);
        await registry.FlushPendingCommandsAsync(InstanceA);
        owner.LastFrame.Should().NotBeNull();

        await registry.RemoveAsync(InstanceA, owner.SessionId);

        (await awaitTask.WaitAsync(TimeSpan.FromSeconds(10))).Status.Should().Be(WorkloadCommandAwaitStatus.NoSession);
    }

    [Fact]
    public async Task OnCommandNudge_does_not_claim_or_send_when_presence_names_another_replica()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        await presence.UpsertAsync(new WorkloadPresenceEntry(
            InstanceA, RemoteReplica, Guid.NewGuid(), "spec-hash", "1.0.0", null, "1", "1", Now, Now, HeartbeatPolicy.DefaultHeartbeatSeconds));

        var correlation = Guid.NewGuid();
        var row = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOn", correlation, "{}", Now);
        await commands.CreateAsync(row);

        await registry.OnCommandNudgeAsync(new WorkloadCommandNudge(InstanceA, row.Id, correlation), CancellationToken.None);

        commands.Rows.Single().State.Should().Be(WorkloadCommandState.Pending,
            "presence names another replica → we must not claim/send; the true owner delivers");
        handle.LastFrame.Should().BeNull("nothing is sent into a socket presence says we no longer own");
    }

    [Fact]
    public async Task OnCommandNudge_does_not_claim_or_send_when_presence_names_a_different_session()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        var entry = (await presence.TryGetAsync(InstanceA))!;
        await presence.UpsertAsync(entry with { SessionId = Guid.NewGuid() });

        var correlation = Guid.NewGuid();
        var row = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOn", correlation, "{}", Now);
        await commands.CreateAsync(row);

        await registry.OnCommandNudgeAsync(new WorkloadCommandNudge(InstanceA, row.Id, correlation), CancellationToken.None);

        commands.Rows.Single().State.Should().Be(WorkloadCommandState.Pending);
        handle.LastFrame.Should().BeNull();
    }

    [Fact]
    public async Task OnCommandNudge_does_not_claim_or_send_when_the_presence_read_faults()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        var correlation = Guid.NewGuid();
        var row = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOn", correlation, "{}", Now);
        await commands.CreateAsync(row);

        presence.FaultReads = true;
        await registry.OnCommandNudgeAsync(new WorkloadCommandNudge(InstanceA, row.Id, correlation), CancellationToken.None);

        commands.Rows.Single().State.Should().Be(WorkloadCommandState.Pending, "a presence fault cannot confirm ownership → no claim");
    }

    [Fact]
    public async Task OnCommandNudge_delivers_when_presence_confirms_this_replica_and_session()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        var correlation = Guid.NewGuid();
        var row = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOn", correlation, "{}", Now);
        await commands.CreateAsync(row);

        await registry.OnCommandNudgeAsync(new WorkloadCommandNudge(InstanceA, row.Id, correlation), CancellationToken.None);

        handle.LastFrame.Should().NotBeNull();
        commands.Rows.Single().State.Should().Be(WorkloadCommandState.Delivered);
    }

    [Fact]
    public async Task SendCommand_to_a_locally_held_but_migrated_session_routes_remote_instead_of_delivering_locally()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        await presence.UpsertAsync(new WorkloadPresenceEntry(
            InstanceA, RemoteReplica, Guid.NewGuid(), "spec-hash", "1.0.0", null, "1", "1", Now, Now, HeartbeatPolicy.DefaultHeartbeatSeconds));

        var command = new AdapterCommand("turnOn", Guid.NewGuid());
        var sendTask = registry.SendCommandAsync(InstanceA, command).AsTask();

        WorkloadCommand row = null!;
        await WaitUntil(() => (row = commands.Rows.FirstOrDefault()!) is not null);
        row.State.Should().Be(WorkloadCommandState.Pending);
        row.InstanceId.Should().Be(InstanceA);
        bus.Published.Should().Contain(p => p.Channel == ClusterChannels.GatewayCommandNudge);
        handle.LastCommand.Should().BeNull("the command must not be delivered into the migrated (non-owned) local socket");

        await registry.CompleteCommandFromResponseAsync(
            InstanceA,
            new AdapterCommandResponse(command.CorrelationId, Success: true, PayloadJson: "{\"ok\":true}"),
            CancellationToken.None);

        (await sendTask).Should().Be(WorkloadCommandDispatch.Delivered);
    }

    [Fact]
    public async Task SendCommand_still_delivers_directly_to_a_genuinely_owned_local_session()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        var result = await registry.SendCommandAsync(InstanceA, new AdapterCommand("turnOn", Guid.NewGuid()));

        result.Should().Be(WorkloadCommandDispatch.Delivered);
        handle.LastCommand!.CommandKind.Should().Be("turnOn");
        commands.Rows.Should().BeEmpty("a genuinely-owned local session is delivered directly, no durable row");
    }

    [Fact]
    public async Task SendCommandAndAwait_to_a_locally_held_but_migrated_session_routes_through_the_durable_row()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);
        await presence.UpsertAsync(new WorkloadPresenceEntry(
            InstanceA, RemoteReplica, Guid.NewGuid(), "spec-hash", "1.0.0", null, "1", "1", Now, Now, HeartbeatPolicy.DefaultHeartbeatSeconds));

        var command = new AdapterCommand("matterCluster.read", Guid.NewGuid());
        var awaitTask = registry.SendCommandAndAwaitAsync(InstanceA, command, TimeSpan.FromSeconds(5)).AsTask();

        WorkloadCommand row = null!;
        await WaitUntil(() => (row = commands.Rows.FirstOrDefault()!) is not null);
        row.State.Should().Be(WorkloadCommandState.Pending);
        row.CorrelationId.Should().Be(command.CorrelationId);
        bus.Published.Should().Contain(p => p.Channel == ClusterChannels.GatewayCommandNudge);
        handle.LastCommand.Should().BeNull("a correlated await must not complete against the migrated local socket");
        awaiter.PendingCount.Should().Be(0, "no in-process waiter is registered for a session we no longer own");

        await registry.CompleteCommandFromResponseAsync(
            InstanceA,
            new AdapterCommandResponse(command.CorrelationId, Success: true, PayloadJson: "{\"v\":1}"),
            CancellationToken.None);

        var outcome = await awaitTask;
        outcome.Status.Should().Be(WorkloadCommandAwaitStatus.Completed);
        outcome.Response!.PayloadJson.Should().Be("{\"v\":1}");
    }

    [Fact]
    public async Task SendFrame_to_a_locally_held_but_migrated_session_nudges_the_peer_instead_of_the_dead_socket()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);
        await presence.UpsertAsync(new WorkloadPresenceEntry(
            InstanceA, RemoteReplica, Guid.NewGuid(), "spec-hash", "1.0.0", null, "1", "1", Now, Now, HeartbeatPolicy.DefaultHeartbeatSeconds));

        var reauth = SessionProtocol.CreateReauth(new ReauthFrame("near expiry"));
        (await registry.SendFrameAsync(InstanceA, reauth)).Should().BeTrue();

        bus.Published.Should().Contain(p => p.Channel == ClusterChannels.GatewayFrameNudge);
        handle.LastFrame.Should().BeNull("the frame must not be delivered into the migrated (non-owned) local socket");
    }

    [Fact]
    public async Task SendFrame_prefers_the_held_local_socket_when_the_presence_read_faults()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        presence.FaultReads = true;
        var reauth = SessionProtocol.CreateReauth(new ReauthFrame("near expiry"));

        (await registry.SendFrameAsync(InstanceA, reauth)).Should().BeTrue("a presence fault is not a confirmed migration; prefer the held socket");
        handle.LastFrame!.Type.Should().Be(SessionFrameType.Reauth);
        bus.Published.Should().NotContain(p => p.Channel == ClusterChannels.GatewayFrameNudge);
    }


    [Fact]
    public async Task FlushPendingCommands_delivers_outstanding_pending_rows_for_the_instance_via_the_local_socket()
    {
        var registry = NewRegistry();

        var correlation = Guid.NewGuid();
        var row = WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOn", correlation, "{}", Now);
        await commands.CreateAsync(row);

        IWorkloadSessionRegistry asEndpointSeesIt = registry;
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);
        await asEndpointSeesIt.FlushPendingCommandsAsync(InstanceA);

        handle.LastFrame.Should().NotBeNull("flushing after the ack must deliver outstanding Pending rows (I-migrate)");
        handle.LastFrame!.Type.Should().Be(SessionFrameType.Command);
        handle.LastFrame.MessageId.Should().Be(row.Id.ToString());
        commands.Rows.Single().State.Should().Be(WorkloadCommandState.Delivered);
    }

    [Fact]
    public async Task Register_does_not_push_pending_rows_before_the_handshake_can_be_acked()
    {
        var registry = NewRegistry();
        await commands.CreateAsync(WorkloadCommand.Create(Guid.NewGuid(), InstanceA, "turnOn", Guid.NewGuid(), "{}", Now));

        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);

        handle.LastFrame.Should().BeNull("registering must not put a COMMAND on a socket whose handshake is not acked yet");
        commands.Rows.Single().State.Should().Be(WorkloadCommandState.Pending, "an unflushed row must stay claimable, not burn its one delivery");
    }


    [Fact]
    public async Task A_registration_whose_presence_write_faulted_is_written_by_its_next_heartbeat()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        presence.FaultUpserts = true;
        await registry.RegisterAsync(handle);
        (await presence.TryGetAsync(InstanceA)).Should().BeNull();

        presence.FaultUpserts = false;
        await registry.TouchAsync(InstanceA, handle.SessionId, Now.AddSeconds(30));

        var entry = await presence.TryGetAsync(InstanceA);
        entry!.SessionId.Should().Be(handle.SessionId);
        entry.ReplicaId.Should().Be(LocalReplica);
        entry.LastHeartbeatUtc.Should().Be(Now.AddSeconds(30));
    }

    [Fact]
    public async Task A_heartbeat_does_not_bring_back_an_entry_its_registration_wrote()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        await registry.RegisterAsync(handle);
        presence.Drop(InstanceA);

        await registry.TouchAsync(InstanceA, handle.SessionId, Now.AddSeconds(30));

        (await presence.TryGetAsync(InstanceA)).Should().BeNull("an evicted or terminated session stays gone");
    }

    [Fact]
    public async Task Reconcile_writes_a_presence_entry_registration_could_not_write_instead_of_closing_the_session()
    {
        var registry = NewRegistry();
        var handle = NewHandle(InstanceA);
        presence.FaultUpserts = true;
        await registry.RegisterAsync(handle);
        presence.FaultUpserts = false;

        await registry.ReconcileLocalSessionsAsync();
        await registry.ReconcileLocalSessionsAsync();

        handle.Closed.Should().BeFalse();
        (await presence.TryGetAsync(InstanceA))!.SessionId.Should().Be(handle.SessionId);
    }

    [Fact]
    public async Task A_registration_completes_when_the_presence_store_faults()
    {
        var registry = NewRegistry();
        presence.FaultReads = true;

        var register = async () => await registry.RegisterAsync(NewHandle(InstanceA));

        await register.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Touch_does_not_overwrite_a_superseding_owners_presence_entry()
    {
        var registry = NewRegistry();
        var first = NewHandle(InstanceA);
        await registry.RegisterAsync(first);

        var supersedingSession = Guid.NewGuid();
        var firstEntry = (await presence.TryGetAsync(InstanceA))!;

        presence.OnUpsertIfSessionAfterRead = async () =>
        {
            await presence.UpsertAsync(firstEntry with { SessionId = supersedingSession, ReplicaId = RemoteReplica });
            presence.OnUpsertIfSessionAfterRead = null;
        };

        await registry.TouchAsync(InstanceA, first.SessionId, Now.AddSeconds(30));

        var after = (await presence.TryGetAsync(InstanceA))!;
        after.SessionId.Should().Be(supersedingSession, "the touch must not clobber the superseding owner (I-touch)");
        after.ReplicaId.Should().Be(RemoteReplica);
    }


    private async Task SeedRemotePresence(Guid instanceId)
    {
        await presence.UpsertAsync(new WorkloadPresenceEntry(
            instanceId, RemoteReplica, Guid.NewGuid(), "spec-hash", "1.0.0", null, "1", "1", Now, Now, HeartbeatPolicy.DefaultHeartbeatSeconds));
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 2000)
    {
        await Spin.UntilAsync(condition, TimeSpan.FromMilliseconds(timeoutMs));
    }

    private sealed class MutableClock(DateTimeOffset now) : ISystemClock, IWorkloadClock
    {
        private DateTimeOffset _now = now;
        private TimeSpan _autoStep = TimeSpan.Zero;

        public DateTimeOffset UtcNow
        {
            get
            {
                var value = _now;
                _now = _now.Add(_autoStep);
                return value;
            }
        }

        public void Advance(TimeSpan by) => _now = _now.Add(by);

        public void AutoAdvanceEachRead(TimeSpan step) => _autoStep = step;
    }

    private sealed class FakeHandle(Guid instanceId, Guid sessionId, DateTimeOffset connectedAt) : IWorkloadSessionHandle
    {
        public Guid InstanceId { get; } = instanceId;
        public Guid SessionId { get; } = sessionId;
        public WorkloadSessionInfo Info { get; } = new(
            instanceId, sessionId, "spec-hash", new ProtocolRange("1", "1"), "1.0.0", null, connectedAt, connectedAt);

        private readonly CancellationTokenSource _closing = new();

        public CancellationToken ClosingToken => _closing.Token;

        public void Drop() => _closing.Cancel();

        public bool Writable { get; set; } = true;
        public bool Closed { get; private set; }
        public string? CloseReason { get; private set; }
        public AdapterCommand? LastCommand { get; private set; }
        public SessionEnvelope? LastFrame { get; private set; }
        public bool? ClosedWhenLastFrameSent { get; private set; }

        private int _frameSendCount;
        public int FrameSendCount => Volatile.Read(ref _frameSendCount);

        public ValueTask<bool> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken = default)
        {
            if (!Writable) return ValueTask.FromResult(false);
            LastCommand = command;
            return ValueTask.FromResult(true);
        }

        public Func<CancellationToken, ValueTask<bool>>? OnSend { get; set; }

        public ValueTask<bool> SendAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default)
        {
            if (OnSend is { } onSend) return onSend(cancellationToken);
            if (!Writable) return ValueTask.FromResult(false);
            LastFrame = envelope;
            ClosedWhenLastFrameSent = Closed;
            Interlocked.Increment(ref _frameSendCount);
            return ValueTask.FromResult(true);
        }

        public ValueTask CloseAsync(string reason, CancellationToken cancellationToken = default)
        {
            Closed = true;
            CloseReason = reason;
            return ValueTask.CompletedTask;
        }

        public WorkloadSessionDisconnectCause? CloseCause { get; private set; }

        public ValueTask CloseAsync(string reason, WorkloadSessionDisconnectCause? cause, CancellationToken cancellationToken)
        {
            CloseCause = cause;
            return CloseAsync(reason, cancellationToken);
        }
    }

    private sealed class CountingHandle : IWorkloadSessionHandle
    {
        public CancellationToken ClosingToken => CancellationToken.None;

        public CountingHandle(Guid instanceId)
        {
            InstanceId = instanceId;
            SessionId = Guid.NewGuid();
            Info = new(instanceId, SessionId, "spec-hash", new ProtocolRange("1", "1"), "1.0.0", null, Now, Now);
        }

        public Guid InstanceId { get; }
        public Guid SessionId { get; }
        public WorkloadSessionInfo Info { get; }

        private int _sendCount;
        public int SendCount => Volatile.Read(ref _sendCount);

        public ValueTask<bool> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _sendCount);
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> SendAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _sendCount);
            return ValueTask.FromResult(true);
        }

        public ValueTask CloseAsync(string reason, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class EfLikeDb
    {
        public readonly object Gate = new();
        public readonly Dictionary<Guid, DbRow> Rows = new();

        public bool AnyRow() { lock (Gate) { return Rows.Count > 0; } }
        public Guid SingleRowId() { lock (Gate) { return Rows.Keys.Single(); } }
        public WorkloadCommandState StateOf(Guid id) { lock (Gate) { return Rows[id].State; } }

        public IWorkloadCommandStore NewScope() => new EfLikeCommandStore(this);

        public sealed record DbRow(Guid InstanceId, Guid CorrelationId, WorkloadCommandState State, int Version, DateTimeOffset CreatedAtUtc, Guid? SentTo = null);
    }

    private sealed class EfLikeCommandStore(EfLikeDb db) : IWorkloadCommandStore
    {
        private readonly Dictionary<Guid, WorkloadCommand> _tracked = new();

        public Task CreateAsync(WorkloadCommand command, CancellationToken cancellationToken = default)
        {
            lock (db.Gate)
            {
                db.Rows[command.Id] = new EfLikeDb.DbRow(command.InstanceId, command.CorrelationId, command.State, command.Version, command.CreatedAtUtc);
                _tracked[command.Id] = command;
            }

            return Task.CompletedTask;
        }

        public Task<WorkloadCommand?> GetAsync(Guid commandId, CancellationToken cancellationToken = default)
        {
            lock (db.Gate)
            {
                return Task.FromResult<WorkloadCommand?>(_tracked.TryGetValue(commandId, out var c) ? c : Materialize(commandId));
            }
        }

        public Task<WorkloadCommand?> GetByCorrelationAsync(Guid instanceId, Guid correlationId, CancellationToken cancellationToken = default)
        {
            lock (db.Gate)
            {
                var id = db.Rows.FirstOrDefault(kv => kv.Value.InstanceId == instanceId && kv.Value.CorrelationId == correlationId).Key;
                return Task.FromResult<WorkloadCommand?>(id == Guid.Empty ? null : (_tracked.TryGetValue(id, out var c) ? c : Materialize(id)));
            }
        }

        public Task<PendingWorkloadCommands> GetPendingForInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default)
        {
            lock (db.Gate)
            {
                var result = db.Rows
                    .Where(kv => kv.Value.InstanceId == instanceId && kv.Value.State == WorkloadCommandState.Pending)
                    .OrderBy(kv => kv.Value.CreatedAtUtc)
                    .Select(kv => _tracked.TryGetValue(kv.Key, out var c) ? c : Materialize(kv.Key)!)
                    .ToList();
                return Task.FromResult(new PendingWorkloadCommands(result, []));
            }
        }

        public Task<int> ExpireOverdueAsync(Guid instanceId, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public Task<int> FailSentToSessionAsync(Guid instanceId, Guid sessionId, string error, string errorCode, DateTimeOffset nowUtc,
            CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public Task<bool> TryClaimForDeliveryAsync(Guid commandId, CancellationToken cancellationToken = default)
        {
            lock (db.Gate)
            {
                if (db.Rows.TryGetValue(commandId, out var row) && row.State == WorkloadCommandState.Pending)
                {
                    db.Rows[commandId] = row with { State = WorkloadCommandState.Delivered, Version = row.Version + 1 };
                    return Task.FromResult(true);
                }

                return Task.FromResult(false);
            }
        }

        public Task<bool> MarkSentAsync(Guid commandId, Guid sessionId, CancellationToken cancellationToken = default)
        {
            lock (db.Gate)
            {
                if (db.Rows.TryGetValue(commandId, out var row) && row.SentTo is null)
                {
                    db.Rows[commandId] = row with { SentTo = sessionId };
                    _tracked.Remove(commandId);
                    return Task.FromResult(true);
                }

                return Task.FromResult(false);
            }
        }

        public Task<bool> TryMarkDeliveryFailedAsync(Guid commandId, string error, DateTimeOffset nowUtc, CancellationToken cancellationToken = default)
        {
            lock (db.Gate)
            {
                if (db.Rows.TryGetValue(commandId, out var row) && row.State == WorkloadCommandState.Delivered)
                {
                    db.Rows[commandId] = row with { State = WorkloadCommandState.Failed, Version = row.Version + 1 };
                    return Task.FromResult(true);
                }

                return Task.FromResult(false);
            }
        }

        public Task<bool> UpdateAsync(WorkloadCommand command, CancellationToken cancellationToken = default)
        {
            lock (db.Gate)
            {
                if (!db.Rows.TryGetValue(command.Id, out var row)
                    || row.State is not (WorkloadCommandState.Pending or WorkloadCommandState.Delivered))
                {
                    return Task.FromResult(false);
                }

                db.Rows[command.Id] = row with { State = command.State, Version = row.Version + 1 };
                _tracked[command.Id] = command;
                return Task.FromResult(true);
            }
        }

        public Task ScrubAsync(Guid commandId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<int> DeleteStaleAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        private WorkloadCommand? Materialize(Guid id)
        {
            if (!db.Rows.TryGetValue(id, out var row))
            {
                return null;
            }

            var cmd = WorkloadCommand.Create(id, row.InstanceId, "turnOn", row.CorrelationId, "{}", row.CreatedAtUtc);
            if (row.SentTo is { } sentTo)
            {
                cmd.MarkSentTo(sentTo);
            }

            if (row.State is WorkloadCommandState.Delivered or WorkloadCommandState.Succeeded or WorkloadCommandState.Failed or WorkloadCommandState.TimedOut)
            {
                cmd.MarkDelivered();
            }

            switch (row.State)
            {
                case WorkloadCommandState.Succeeded:
                    cmd.CompleteWithResponse(true, "{}", null, row.CreatedAtUtc);
                    break;
                case WorkloadCommandState.Failed:
                    cmd.Fail("failed", row.CreatedAtUtc);
                    break;
                case WorkloadCommandState.TimedOut:
                    cmd.TimeOut(row.CreatedAtUtc);
                    break;
            }

            _tracked[id] = cmd;
            return cmd;
        }
    }
}
