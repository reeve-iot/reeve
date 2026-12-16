using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations.Placement;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Placement;

public sealed class FireStartForwardingTests
{
    private static readonly FireRunStart Start = new(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, object?> { ["level"] = 3L }, "{\"room\":\"hall\"}", RecordLogEntries: true, DroppedKeys: null);

    [Fact]
    public async Task A_run_placed_here_is_not_sent_anywhere()
    {
        var owners = new ScriptedOwners(new OwnerAnswer.Ran(Decided()));

        (await Forwarding(WorkflowRunPlacement.Here, owners).StartAtPoolHostAsync(Start, CancellationToken.None))
            .Should().Be(ForwardedStart.RunHere);
        owners.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_placed_at_a_pool_host_is_sent_whole_to_the_owner_of_the_first_pool_with_every_pool_it_names()
    {
        var owners = new ScriptedOwners(new OwnerAnswer.Ran(Decided()));

        var started = await Forwarding(new WorkflowRunPlacement.PoolHost(["pool-a", "pool-b"]), owners).StartAtPoolHostAsync(Start, CancellationToken.None);

        started.Should().Be(ForwardedStart.Started);
        var (key, kind, payload) = owners.Asked.Should().ContainSingle().Subject;
        key.Should().Be(PoolHostKey.Of("pool-a"));
        kind.Should().Be(FireStartForwarding.Kind);
        var sent = JsonSerializer.Deserialize(payload, FireStartJson.Default.ForwardedFireStart)!;
        sent.Pools.Should().Equal(["pool-a", "pool-b"]);
        sent.ToStart().Should().BeEquivalentTo(Start);
    }

    [Theory]
    [InlineData(OwnerNotRunReason.NoOwner)]
    [InlineData(OwnerNotRunReason.NotTaken)]
    [InlineData(OwnerNotRunReason.TooLarge)]
    public async Task A_start_the_host_did_not_run_starts_here(OwnerNotRunReason reason)
    {
        (await Forwarding(Host, new ScriptedOwners(new OwnerAnswer.NotRun(reason))).StartAtPoolHostAsync(Start, CancellationToken.None))
            .Should().Be(ForwardedStart.RunHere);
    }

    [Fact]
    public async Task A_start_the_host_declined_starts_here()
    {
        var declined = JsonSerializer.Serialize(ForwardedStartAnswer.DeclinedBecause(ForwardedStartDeclines.NotHost), FireStartJson.Default.ForwardedStartAnswer);

        (await Forwarding(Host, new ScriptedOwners(new OwnerAnswer.Ran(declined))).StartAtPoolHostAsync(Start, CancellationToken.None))
            .Should().Be(ForwardedStart.RunHere);
    }

    [Theory]
    [InlineData(OwnerUnconfirmedReason.NoAnswer)]
    [InlineData(OwnerUnconfirmedReason.Fault)]
    public async Task A_start_the_host_took_and_did_not_confirm_is_not_started_again_here(OwnerUnconfirmedReason reason)
    {
        (await Forwarding(Host, new ScriptedOwners(new OwnerAnswer.Unconfirmed(reason))).StartAtPoolHostAsync(Start, CancellationToken.None))
            .Should().Be(ForwardedStart.MayHaveStarted);
    }

    [Fact]
    public async Task A_start_the_host_ran_and_answered_unreadably_is_not_started_again_here()
    {
        (await Forwarding(Host, new ScriptedOwners(new OwnerAnswer.Ran("not json"))).StartAtPoolHostAsync(Start, CancellationToken.None))
            .Should().Be(ForwardedStart.MayHaveStarted);
    }

    [Fact]
    public void A_payload_crosses_as_the_json_shapes_a_wait_hands_a_run()
    {
        var nested = JsonSerializer.SerializeToElement(new { zone = "garden", ids = new[] { 1, 2 } });
        var guid = Guid.NewGuid();
        var payload = new Dictionary<string, object?>
        {
            ["text"] = "on",
            ["whole"] = 42,
            ["fraction"] = 0.5,
            ["flag"] = true,
            ["off"] = false,
            ["none"] = null,
            ["id"] = guid,
            ["nested"] = nested,
        };

        var read = ForwardedFirePayload.Read(ForwardedFirePayload.Write(payload))!;

        read["text"].Should().Be("on");
        read["whole"].Should().Be(42L);
        read["fraction"].Should().Be(0.5);
        read["flag"].Should().Be(true);
        read["off"].Should().Be(false);
        read["none"].Should().BeNull();
        read["id"].Should().Be(guid.ToString());
        read["nested"].Should().BeOfType<JsonElement>().Subject.GetRawText().Should().Be(nested.GetRawText());
    }

    [Fact]
    public void A_start_printed_in_a_log_or_a_failure_shows_its_ids_and_never_its_payload_or_inputs()
    {
        var secret = new FireRunStart(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, object?> { ["code"] = "4711" }, "{\"pin\":\"0000\"}", false, null);

        foreach (var printed in new[] { secret.ToString(), ForwardedFireStart.Of(["pool-a"], secret).ToString() })
        {
            printed.Should().Contain(secret.WorkflowId.ToString()).And.Contain(secret.TriggerId.ToString());
            printed.Should().NotContain("4711").And.NotContain("0000");
        }
    }

    private static readonly WorkflowRunPlacement Host = new WorkflowRunPlacement.PoolHost(["pool-a"]);

    private static string Decided() =>
        JsonSerializer.Serialize(ForwardedStartAnswer.DecidedAs("Admitted"), FireStartJson.Default.ForwardedStartAnswer);

    private static FireStartForwarding Forwarding(WorkflowRunPlacement placement, IOwnerRouter owners) =>
        new(new FixedPlacement(placement), owners, NullLogger<FireStartForwarding>.Instance);

    private sealed class FixedPlacement(WorkflowRunPlacement placement) : IWorkflowRunPlacement
    {
        public Task<WorkflowRunPlacement> ForWorkflowAsync(Guid workflowId, CancellationToken cancellationToken) => Task.FromResult(placement);

        public bool HostsAll(IReadOnlyList<string> pools) => false;
    }

    private sealed class ScriptedOwners(OwnerAnswer answer) : IOwnerRouter
    {
        public List<(OwnerKey Key, string Kind, string Payload)> Asked { get; } = [];

        public TimeSpan SendOverhead => TimeSpan.Zero;

        public Task<OwnerAnswer> AskOwnerAsync(OwnerKey key, string kind, string payload, OwnerBudget budget, CancellationToken cancellationToken)
        {
            Asked.Add((key, kind, payload));
            return Task.FromResult(answer);
        }
    }
}
