using AwesomeAssertions;
using InfraAwait = Reeve.Infrastructure.Workloads.Gateway.WorkloadCommandAwaitOutcome;
using InfraDispatch = Reeve.Infrastructure.Workloads.Gateway.WorkloadCommandDispatch;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using SdkAwait = Reeve.PluginAbstractions.WorkloadCommandAwaitOutcome;
using SdkDispatch = Reeve.PluginAbstractions.WorkloadCommandDispatch;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class WorkloadCommandSenderTests
{
    private static readonly Guid CallerPluginInstance = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private const string PluginTypeId = "reeve.bt";
    private const string WorkloadId = "bt-adapter";

    private static WorkloadInstance Instance(Guid id, string workloadId = WorkloadId, Guid? owner = null) =>
        WorkloadInstance.Create(id, owner ?? CallerPluginInstance, PluginTypeId, workloadId, DateTimeOffset.UtcNow);

    private static (WorkloadCommandSender Sender, IWorkloadInstanceRepository Repo, IWorkloadSessionRegistry Registry) Build(
        IReadOnlyList<WorkloadInstance> ownedInstances)
    {
        var repo = Substitute.For<IWorkloadInstanceRepository>();
        repo.ListByPluginInstanceAsync(CallerPluginInstance, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ownedInstances));
        var registry = Substitute.For<IWorkloadSessionRegistry>();
        var sender = new WorkloadCommandSender(CallerPluginInstance, Substitute.For<IConfigView<DeploymentState>>(), repo, registry);
        return (sender, repo, registry);
    }

    private static AdapterCommand Command() => new("bindkey", Guid.NewGuid(), PayloadJson: "{\"key\":\"abc\"}");

    [Fact]
    public async Task Resolves_owned_instances_bound_to_the_calling_plugin_instance_id_only()
    {
        var (sender, repo, _) = Build(new[] { Instance(Guid.NewGuid()) });

        await sender.SendAdapterCommandAsync(WorkloadId, Command());

        await repo.Received(1).ListByPluginInstanceAsync(CallerPluginInstance, Arg.Any<CancellationToken>());
        await repo.DidNotReceive().ListByPluginInstanceAsync(Arg.Is<Guid>(g => g != CallerPluginInstance), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public async Task Commands_to_a_workload_held_in_memory_ask_the_database_nothing(int commands)
    {
        var target = Guid.NewGuid();
        var repo = Substitute.For<IWorkloadInstanceRepository>();
        var registry = Substitute.For<IWorkloadSessionRegistry>();
        registry.SendCommandAsync(target, Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraDispatch>(InfraDispatch.Delivered));
        var sender = new WorkloadCommandSender(
            CallerPluginInstance,
            Holding((target, CallerPluginInstance, WorkloadId), (Guid.NewGuid(), CallerPluginInstance, "other"), (Guid.NewGuid(), Guid.NewGuid(), WorkloadId)),
            repo,
            registry);

        for (var i = 0; i < commands; i++)
        {
            (await sender.SendAdapterCommandAsync(WorkloadId, Command())).Matched.Should().Be(1);
        }

        await registry.Received(commands).SendCommandAsync(target, Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>());
        await repo.DidNotReceiveWithAnyArgs().ListByPluginInstanceAsync(default, default);
    }

    [Fact]
    public async Task A_workload_the_memory_does_not_hold_yet_is_looked_up_in_the_database()
    {
        var target = Instance(Guid.NewGuid());
        var repo = Substitute.For<IWorkloadInstanceRepository>();
        repo.ListByPluginInstanceAsync(CallerPluginInstance, Arg.Any<CancellationToken>()).Returns([target]);
        var registry = Substitute.For<IWorkloadSessionRegistry>();
        registry.SendCommandAsync(target.Id, Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraDispatch>(InfraDispatch.Delivered));
        var sender = new WorkloadCommandSender(
            CallerPluginInstance, Holding((Guid.NewGuid(), CallerPluginInstance, "other")), repo, registry);

        (await sender.SendAdapterCommandAsync(WorkloadId, Command())).Delivered.Should().Be(1);
    }

    private static IConfigView<DeploymentState> Holding(params (Guid Id, Guid Owner, string WorkloadId)[] workloads)
    {
        var view = Substitute.For<IConfigView<DeploymentState>>();
        view.TryGet().Returns(new DeploymentState(
            [], [.. workloads.Select(row => new DeployedWorkload(
                row.Id, row.Owner, PluginTypeId, row.WorkloadId, WorkloadInstanceState.Healthy, null, null, DateTimeOffset.UnixEpoch))],
            [], [], []));
        return view;
    }

    [Fact]
    public async Task Sends_only_to_matched_workloadId_never_to_a_sibling_workloadId()
    {
        var target = Instance(Guid.NewGuid(), WorkloadId);
        var sibling = Instance(Guid.NewGuid(), "other-workload");
        var (sender, _, registry) = Build(new[] { target, sibling });
        registry.SendCommandAsync(Arg.Any<Guid>(), Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraDispatch>(InfraDispatch.Delivered));
        var cmd = Command();

        var result = await sender.SendAdapterCommandAsync(WorkloadId, cmd);

        await registry.Received(1).SendCommandAsync(target.Id, cmd, Arg.Any<CancellationToken>());
        await registry.DidNotReceive().SendCommandAsync(sibling.Id, Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>());
        result.Matched.Should().Be(1);
        result.Outcome.Should().Be(WorkloadCommandDispatchOutcome.Delivered);
    }

    [Fact]
    public async Task Fans_out_to_every_online_instance_of_the_workloadId()
    {
        var a = Instance(Guid.NewGuid());
        var b = Instance(Guid.NewGuid());
        var c = Instance(Guid.NewGuid());
        var (sender, _, registry) = Build(new[] { a, b, c });
        registry.SendCommandAsync(Arg.Any<Guid>(), Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraDispatch>(InfraDispatch.Delivered));
        var cmd = Command();

        var result = await sender.SendAdapterCommandAsync(WorkloadId, cmd);

        await registry.Received(1).SendCommandAsync(a.Id, cmd, Arg.Any<CancellationToken>());
        await registry.Received(1).SendCommandAsync(b.Id, cmd, Arg.Any<CancellationToken>());
        await registry.Received(1).SendCommandAsync(c.Id, cmd, Arg.Any<CancellationToken>());
        result.Matched.Should().Be(3);
        result.Delivered.Should().Be(3);
        result.Failed.Should().Be(0);
        result.Outcome.Should().Be(WorkloadCommandDispatchOutcome.Delivered);
    }

    [Fact]
    public async Task No_owned_instance_of_the_workloadId_returns_NoTarget_and_sends_nothing()
    {
        var (sender, _, registry) = Build(new[] { Instance(Guid.NewGuid(), "other-workload") });

        var result = await sender.SendAdapterCommandAsync(WorkloadId, Command());

        result.Should().Be(SdkDispatch.NoTarget);
        result.Outcome.Should().Be(WorkloadCommandDispatchOutcome.NoTarget);
        await registry.DidNotReceiveWithAnyArgs().SendCommandAsync(default, default!, default);
    }

    [Fact]
    public async Task All_instances_offline_returns_NoSession()
    {
        var a = Instance(Guid.NewGuid());
        var b = Instance(Guid.NewGuid());
        var (sender, _, registry) = Build(new[] { a, b });
        registry.SendCommandAsync(Arg.Any<Guid>(), Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraDispatch>(InfraDispatch.NoSession));

        var result = await sender.SendAdapterCommandAsync(WorkloadId, Command());

        result.Matched.Should().Be(2);
        result.Delivered.Should().Be(0);
        result.Outcome.Should().Be(WorkloadCommandDispatchOutcome.NoSession);
    }

    [Fact]
    public async Task All_live_sessions_fail_returns_SendFailed()
    {
        var a = Instance(Guid.NewGuid());
        var (sender, _, registry) = Build(new[] { a });
        registry.SendCommandAsync(Arg.Any<Guid>(), Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraDispatch>(InfraDispatch.SendFailed));

        var result = await sender.SendAdapterCommandAsync(WorkloadId, Command());

        result.Matched.Should().Be(1);
        result.Failed.Should().Be(1);
        result.Delivered.Should().Be(0);
        result.Outcome.Should().Be(WorkloadCommandDispatchOutcome.SendFailed);
    }

    [Fact]
    public async Task Mixed_delivered_and_failed_returns_PartialDelivered()
    {
        var delivered = Instance(Guid.NewGuid());
        var failed = Instance(Guid.NewGuid());
        var offline = Instance(Guid.NewGuid());
        var (sender, _, registry) = Build(new[] { delivered, failed, offline });
        registry.SendCommandAsync(delivered.Id, Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraDispatch>(InfraDispatch.Delivered));
        registry.SendCommandAsync(failed.Id, Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraDispatch>(InfraDispatch.SendFailed));
        registry.SendCommandAsync(offline.Id, Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraDispatch>(InfraDispatch.NoSession));

        var result = await sender.SendAdapterCommandAsync(WorkloadId, Command());

        result.Matched.Should().Be(3);
        result.Delivered.Should().Be(1);
        result.Failed.Should().Be(1);
        result.Outcome.Should().Be(WorkloadCommandDispatchOutcome.PartialDelivered);
    }

    [Fact]
    public async Task Delivered_to_some_while_others_offline_is_still_Delivered()
    {
        var online = Instance(Guid.NewGuid());
        var offline = Instance(Guid.NewGuid());
        var (sender, _, registry) = Build(new[] { online, offline });
        registry.SendCommandAsync(online.Id, Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraDispatch>(InfraDispatch.Delivered));
        registry.SendCommandAsync(offline.Id, Arg.Any<AdapterCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraDispatch>(InfraDispatch.NoSession));

        var result = await sender.SendAdapterCommandAsync(WorkloadId, Command());

        result.Matched.Should().Be(2);
        result.Delivered.Should().Be(1);
        result.Failed.Should().Be(0);
        result.Outcome.Should().Be(WorkloadCommandDispatchOutcome.Delivered);
    }

    [Fact]
    public async Task Blank_workloadId_is_rejected()
    {
        var (sender, _, _) = Build(new[] { Instance(Guid.NewGuid()) });

        await Assert.ThrowsAsync<ArgumentException>(
            async () => await sender.SendAdapterCommandAsync("  ", Command()));
    }

    [Fact]
    public async Task Null_command_is_rejected()
    {
        var (sender, _, _) = Build(new[] { Instance(Guid.NewGuid()) });

        await Assert.ThrowsAsync<ArgumentNullException>(
            async () => await sender.SendAdapterCommandAsync(WorkloadId, null!));
    }

    private static AdapterCommand AwaitCommand(Guid? correlation = null) =>
        new("matterCluster.read", correlation ?? Guid.NewGuid(), PayloadJson: "{\"attr\":1}");

    [Fact]
    public async Task Await_resolves_owned_instances_bound_to_the_caller_and_returns_Completed_with_the_response()
    {
        var target = Instance(Guid.NewGuid());
        var (sender, repo, registry) = Build(new[] { target });
        var cmd = AwaitCommand();
        var response = new AdapterCommandResponse(cmd.CorrelationId, Success: true, PayloadJson: "{\"value\":7}");
        registry.SendCommandAndAwaitAsync(target.Id, cmd, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraAwait>(InfraAwait.Completed(response)));

        var result = await sender.SendAdapterCommandAndAwaitAsync(WorkloadId, cmd, TimeSpan.FromSeconds(5));

        result.Outcome.Should().Be(SdkAwait.Completed);
        result.Response.Should().BeSameAs(response);
        await repo.Received(1).ListByPluginInstanceAsync(CallerPluginInstance, Arg.Any<CancellationToken>());
        await repo.DidNotReceive().ListByPluginInstanceAsync(Arg.Is<Guid>(g => g != CallerPluginInstance), Arg.Any<CancellationToken>());
        await registry.Received(1).SendCommandAndAwaitAsync(target.Id, cmd, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Await_never_dispatches_to_a_sibling_workloadId_or_another_plugins_instance()
    {
        var target = Instance(Guid.NewGuid(), WorkloadId);
        var sibling = Instance(Guid.NewGuid(), "other-workload");
        var (sender, _, registry) = Build(new[] { target, sibling });
        var cmd = AwaitCommand();
        registry.SendCommandAndAwaitAsync(Arg.Any<Guid>(), Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraAwait>(InfraAwait.NoSession));

        await sender.SendAdapterCommandAndAwaitAsync(WorkloadId, cmd, TimeSpan.FromSeconds(1));

        await registry.Received(1).SendCommandAndAwaitAsync(target.Id, cmd, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await registry.DidNotReceive().SendCommandAndAwaitAsync(sibling.Id, Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Await_returns_NoTarget_when_the_caller_owns_no_such_workload_and_dispatches_nothing()
    {
        var (sender, _, registry) = Build(new[] { Instance(Guid.NewGuid(), "other-workload") });

        var result = await sender.SendAdapterCommandAndAwaitAsync(WorkloadId, AwaitCommand(), TimeSpan.FromSeconds(1));

        result.Should().Be(WorkloadCommandAwaitResult.NoTarget);
        await registry.DidNotReceiveWithAnyArgs().SendCommandAndAwaitAsync(default, default!, default, default);
    }

    [Theory]
    [InlineData(WorkloadCommandAwaitStatus.Timeout, SdkAwait.Timeout)]
    [InlineData(WorkloadCommandAwaitStatus.NoSession, SdkAwait.NoSession)]
    [InlineData(WorkloadCommandAwaitStatus.SendFailed, SdkAwait.SendFailed)]
    public async Task Await_maps_the_registry_status_honestly_and_carries_no_response(
        WorkloadCommandAwaitStatus infraStatus, SdkAwait sdkOutcome)
    {
        var target = Instance(Guid.NewGuid());
        var (sender, _, registry) = Build(new[] { target });
        var cmd = AwaitCommand();
        registry.SendCommandAndAwaitAsync(target.Id, cmd, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<InfraAwait>(new InfraAwait(infraStatus, null)));

        var result = await sender.SendAdapterCommandAndAwaitAsync(WorkloadId, cmd, TimeSpan.FromSeconds(1));

        result.Outcome.Should().Be(sdkOutcome);
        result.Response.Should().BeNull();
    }

    [Fact]
    public async Task Await_rejects_an_empty_CorrelationId()
    {
        var (sender, _, registry) = Build(new[] { Instance(Guid.NewGuid()) });

        await Assert.ThrowsAsync<ArgumentException>(
            async () => await sender.SendAdapterCommandAndAwaitAsync(WorkloadId, AwaitCommand(Guid.Empty), TimeSpan.FromSeconds(1)));
        await registry.DidNotReceiveWithAnyArgs().SendCommandAndAwaitAsync(default, default!, default, default);
    }

    [Fact]
    public async Task Await_rejects_blank_workloadId_and_null_command()
    {
        var (sender, _, _) = Build(new[] { Instance(Guid.NewGuid()) });

        await Assert.ThrowsAsync<ArgumentException>(
            async () => await sender.SendAdapterCommandAndAwaitAsync("  ", AwaitCommand(), TimeSpan.FromSeconds(1)));
        await Assert.ThrowsAsync<ArgumentNullException>(
            async () => await sender.SendAdapterCommandAndAwaitAsync(WorkloadId, null!, TimeSpan.FromSeconds(1)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Await_rejects_a_non_positive_timeout(int timeoutSeconds)
    {
        var (sender, _, registry) = Build(new[] { Instance(Guid.NewGuid()) });

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await sender.SendAdapterCommandAndAwaitAsync(
                WorkloadId, AwaitCommand(), TimeSpan.FromSeconds(timeoutSeconds)));
        await registry.DidNotReceiveWithAnyArgs().SendCommandAndAwaitAsync(default, default!, default, default);
    }
}
