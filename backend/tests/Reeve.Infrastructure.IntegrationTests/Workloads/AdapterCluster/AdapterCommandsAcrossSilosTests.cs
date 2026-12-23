using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.AdapterCluster;

[Collection("InfrastructureIntegration")]
public sealed class AdapterCommandsAcrossSilosTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongCommand = TimeSpan.FromMinutes(30);

    private readonly Guid workloadId = Guid.NewGuid();

    private BackendTestCluster cluster = null!;
    private ClusterSilo first = null!;
    private ClusterSilo second = null!;

    public async ValueTask InitializeAsync()
    {
        cluster = await BackendTestCluster.StartAsync(2, services => services.AddAdapterSessions());
        first = cluster.Silos[0];
        second = cluster.Silos[1];
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task A_command_asked_on_another_silo_reaches_the_adapter_and_its_answer_returns()
    {
        await using var adapter = await ConnectToFirstAsync();
        var command = Command("turn on");

        var outcome = await SendAsync(second, command);

        outcome.Should().Be(WorkloadCommandAwaitOutcome.Completed(TestAdapter.Echo(command)));
        adapter.Received.Should().Equal(command);
    }

    [Fact]
    public async Task A_command_whose_silo_is_killed_fails_at_once_and_is_not_sent_again_when_the_adapter_reconnects()
    {
        await using var adapter = await ConnectToFirstAsync();
        var switched = new TaskCompletionSource();
        adapter.Answer = async (command, _) =>
        {
            await switched.Task;
            return TestAdapter.Echo(command);
        };
        var unanswered = Command("turn on");
        var pending = SendAsync(second, unanswered);
        await adapter.ReceivesAsync(1);
        adapter.Gateway = second.Gateway();

        await cluster.KillAsync(first);

        (await pending.WaitAsync(Generous)).Should().Be(WorkloadCommandAwaitOutcome.NoSession);
        switched.SetResult();
        await cluster.EverySiloFindsAsync(workloadId, second);
        var next = Command("turn off");
        (await SendAsync(second, next)).Should().Be(WorkloadCommandAwaitOutcome.Completed(TestAdapter.Echo(next)));
        adapter.Received.Should().Equal(unanswered, next);
    }

    [Fact]
    public async Task An_adapter_that_reconnects_elsewhere_leaves_its_old_silo_which_then_sends_through_the_new_one()
    {
        await using var adapter = await ConnectToFirstAsync();
        adapter.Gateway = second.Gateway();

        adapter.LoseConnection();

        await cluster.EverySiloFindsAsync(workloadId, second);
        await Spin.UntilAsync(() => first.Sessions().ReadHere(workloadId).Length == 0, Generous, "the old silo still counts the adapter");
        var command = Command("turn on");
        (await SendAsync(first, command)).Should().Be(WorkloadCommandAwaitOutcome.Completed(TestAdapter.Echo(command)));
        adapter.ReceivedInThisSession.Should().Equal(command);
    }

    private static AdapterCommand Command(string payload) => new("test", Guid.NewGuid(), $"\"{payload}\"");

    private async Task<TestAdapter> ConnectToFirstAsync()
    {
        var adapter = new TestAdapter(workloadId, first.Gateway());
        await cluster.EverySiloFindsAsync(workloadId, first);
        return adapter;
    }

    private Task<WorkloadCommandAwaitOutcome> SendAsync(ClusterSilo silo, AdapterCommand command) =>
        silo.Sessions().SendCommandAndAwaitAsync(workloadId, command, LongCommand).AsTask();
}
