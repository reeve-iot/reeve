using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Dialogs;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Dialogs;

[Collection("InfrastructureIntegration")]
public sealed class DialogGrainTests : IAsyncLifetime
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(3);

    private static readonly string[] OrleansParts =
        ["Orleans.Membership", "Orleans.Messaging", "Orleans.SystemTimers", "Orleans.GrainDirectory", "Orleans.ActivationManagement"];

    private readonly FakeTimeProvider time = new();
    private readonly ExpiryRecorder expired = new();
    private readonly string dialogId = Guid.NewGuid().ToString("N");
    private BackendTestCluster cluster = null!;

    private IDialogGrain FirstReplica => cluster.Silos[0].Grains.GetGrain<IDialogGrain>(dialogId);

    private IDialogGrain SecondReplica => cluster.Silos[1].Grains.GetGrain<IDialogGrain>(dialogId);

    public async ValueTask InitializeAsync() =>
        cluster = await BackendTestCluster.StartAsync(2, new SiloSetup(
            (services, _) => services.AddSingleton<TimeProvider>(time).AddSingleton<IExpiredDialogHandler>(expired),
            [typeof(IDialogGrain).Assembly],
            silo =>
            {
                silo.Services.AddSingleton<TimeProvider>(time);
                foreach (var part in OrleansParts)
                {
                    silo.Services.AddKeyedSingleton(part, TimeProvider.System);
                }
            }));

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task Two_steps_at_once_on_two_replicas_give_one_turn_and_the_dialog_goes_on_from_either()
    {
        await FirstReplica.Open(new DialogOpening("test", Owner, "first", Lifetime));

        var turns = await Task.WhenAll(FirstReplica.Begin(Owner, Bound), SecondReplica.Begin(Owner, Bound));

        turns.Select(turn => turn.Access).Should().BeEquivalentTo([DialogAccess.Granted, DialogAccess.Busy]);
        var granted = turns.Single(turn => turn.Access == DialogAccess.Granted);
        (await SecondReplica.Save(granted.TurnId, "second")).Should().BeTrue();
        (await FirstReplica.Peek(Owner)).Should().Be(new DialogView(DialogAccess.Granted, "second"));
    }

    [Fact]
    public async Task Only_the_first_end_gets_the_state_and_afterwards_the_dialog_is_gone_for_everyone()
    {
        await FirstReplica.Open(new DialogOpening("test", Owner, "first", Lifetime));
        var turn = await SecondReplica.Begin(Owner, Bound);

        var ends = await Task.WhenAll(FirstReplica.End(), SecondReplica.End());

        ends.Should().BeEquivalentTo(["first", null]);
        (await SecondReplica.Save(turn.TurnId, "late")).Should().BeFalse();
        (await FirstReplica.Begin(Owner, Bound)).Access.Should().Be(DialogAccess.Gone);
        (await SecondReplica.Peek(Owner)).Access.Should().Be(DialogAccess.Gone);
    }

    [Fact]
    public async Task A_dialog_is_gone_on_the_other_replica_once_the_one_holding_it_was_killed()
    {
        await FirstReplica.Open(new DialogOpening("test", Owner, "first", Lifetime));
        var address = await cluster.Silos[0].Grains.GetGrain<IManagementGrain>(0).GetActivationAddress(FirstReplica);
        var holder = cluster.Silos.Single(silo => silo.Address.Equals(address));
        var survivor = cluster.Silos.Single(silo => silo != holder);

        await cluster.StopUngracefullyAsync(holder);

        (await survivor.Grains.GetGrain<IDialogGrain>(dialogId).Begin(Owner, Bound)).Access.Should().Be(DialogAccess.Gone);
    }

    [Fact]
    public async Task A_dialog_that_runs_out_ends_once_and_hands_its_state_to_the_handler_of_its_kind()
    {
        await FirstReplica.Open(new DialogOpening(ExpiryRecorder.OfKind, Owner, "first", Lifetime));
        var turn = await SecondReplica.Begin(Owner, Bound);
        await SecondReplica.Save(turn.TurnId, "second");

        time.Advance(Lifetime);

        (await expired.First.Task.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken)).Should().Be((dialogId, "second"));
        (await FirstReplica.End()).Should().BeNull();
        (await SecondReplica.Begin(Owner, Bound)).Access.Should().Be(DialogAccess.Gone);
        time.Advance(Lifetime);
        await FirstReplica.Peek(Owner);
        expired.Count.Should().Be(1);
    }

    private sealed class ExpiryRecorder : IExpiredDialogHandler
    {
        public const string OfKind = "test";

        private int count;

        public TaskCompletionSource<(string DialogId, string StateJson)> First { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Count => Volatile.Read(ref count);

        public string Kind => OfKind;

        public Task HandleAsync(string dialogId, string stateJson, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref count);
            First.TrySetResult((dialogId, stateJson));
            return Task.CompletedTask;
        }
    }
}
