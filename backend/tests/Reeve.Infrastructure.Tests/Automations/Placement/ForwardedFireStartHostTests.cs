using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations.Placement;
using Reeve.Infrastructure.Cluster;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Placement;

public sealed class ForwardedFireStartHostTests
{
    private static readonly FireRunStart Start = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, false, null);

    private readonly ReplicaEligibility eligibility = new();

    private readonly Placement placement = new() { Hosted = { "pool-a", "pool-b" } };

    private readonly Runs runs = new();

    [Fact]
    public async Task A_start_the_host_holds_every_pool_of_runs_on_its_trigger_run_lane_and_answers_at_the_admission_decision()
    {
        var answering = Host().HandleAsync(Sent("pool-a", "pool-b"), CancellationToken.None);

        var queued = runs.Queued.Should().ContainSingle().Subject;
        queued.Start.Should().BeEquivalentTo(Start);
        answering.IsCompleted.Should().BeFalse("the host answers once admission has decided, not when the start is queued");

        queued.Decided(new WorkflowAdmissionDecision(Start.WorkflowId, WorkflowAdmissionDecisionKind.Admitted));

        Read(await answering).Should().Be(ForwardedStartAnswer.DecidedAs("Admitted"));
    }

    [Fact]
    public async Task A_start_that_ends_before_admission_decides_still_answers_that_it_was_handled()
    {
        var answering = Host().HandleAsync(Sent("pool-a"), CancellationToken.None);

        runs.Queued.Single().Decided(null);

        Read(await answering).Should().Be(ForwardedStartAnswer.DecidedAs(null));
    }

    [Fact]
    public async Task A_host_that_does_not_publish_every_pool_of_the_run_declines_and_starts_nothing()
    {
        Read(await Host().HandleAsync(Sent("pool-a", "pool-c"), CancellationToken.None))
            .Should().Be(ForwardedStartAnswer.DeclinedBecause(ForwardedStartDeclines.NotHost));
        runs.Queued.Should().BeEmpty();
    }

    [Fact]
    public async Task A_fenced_host_declines_and_starts_nothing()
    {
        eligibility.Fence();

        Read(await Host().HandleAsync(Sent("pool-a"), CancellationToken.None))
            .Should().Be(ForwardedStartAnswer.DeclinedBecause(ForwardedStartDeclines.Fenced));
        runs.Queued.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_without_a_free_run_worker_declines_so_the_sender_starts_the_run()
    {
        runs.Full = true;

        Read(await Host().HandleAsync(Sent("pool-a"), CancellationToken.None))
            .Should().Be(ForwardedStartAnswer.DeclinedBecause(ForwardedStartDeclines.Busy));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"pools\":[\"pool-a\"],\"automationId\":\"00000000-0000-0000-0000-000000000001\",\"triggerId\":\"00000000-0000-0000-0000-000000000002\",\"workflowId\":\"00000000-0000-0000-0000-000000000003\",\"addedLater\":1}")]
    public async Task A_start_the_host_cannot_read_is_declined_so_the_sender_starts_it(string payload)
    {
        Read(await Host().HandleAsync(payload, CancellationToken.None))
            .Should().Be(ForwardedStartAnswer.DeclinedBecause(ForwardedStartDeclines.Unreadable));
        runs.Queued.Should().BeEmpty();
    }

    [Fact]
    public async Task The_host_serves_forwarded_fire_starts_under_their_relay_kind()
    {
        var relay = Substitute.For<IReplicaRequestRelay>();
        Func<string, CancellationToken, Task<string>>? served = null;
        relay.Handle(FireStartForwarding.Kind, Arg.Any<Func<string, CancellationToken, Task<string>>>())
            .Returns(call =>
            {
                served = call.ArgAt<Func<string, CancellationToken, Task<string>>>(1);
                return Substitute.For<IDisposable>();
            });
        using var handler = new ForwardedFireStartRelayHandler(relay, Host());
        await handler.StartAsync(CancellationToken.None);

        Read(await served!(Sent("pool-c"), CancellationToken.None))
            .Should().Be(ForwardedStartAnswer.DeclinedBecause(ForwardedStartDeclines.NotHost));
    }

    private ForwardedFireStartHost Host() => new(eligibility, placement, runs, NullLogger<ForwardedFireStartHost>.Instance);

    private static string Sent(params string[] pools) =>
        JsonSerializer.Serialize(ForwardedFireStart.Of(pools, Start), FireStartJson.Default.ForwardedFireStart);

    private static ForwardedStartAnswer Read(string answer) => JsonSerializer.Deserialize(answer, FireStartJson.Default.ForwardedStartAnswer)!;

    private sealed class Placement : IWorkflowRunPlacement
    {
        public HashSet<string> Hosted { get; } = new(StringComparer.Ordinal);

        public Task<WorkflowRunPlacement> ForWorkflowAsync(Guid workflowId, CancellationToken cancellationToken) =>
            Task.FromResult(WorkflowRunPlacement.Here);

        public bool HostsAll(IReadOnlyList<string> pools) => pools.Count > 0 && pools.All(Hosted.Contains);
    }

    private sealed class Runs : IForwardedFireRuns
    {
        public bool Full { get; set; }

        public List<(FireRunStart Start, Action<WorkflowAdmissionDecision?> Decided)> Queued { get; } = [];

        public bool TryEnqueue(FireRunStart start, Action<WorkflowAdmissionDecision?> decided)
        {
            if (Full)
                return false;
            Queued.Add((start, decided));
            return true;
        }
    }
}
