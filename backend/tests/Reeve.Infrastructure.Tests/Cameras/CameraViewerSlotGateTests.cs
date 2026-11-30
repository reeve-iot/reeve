using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras;

public class CameraViewerSlotGateTests
{
    private static readonly Guid Camera = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid LibraryToken = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private readonly IClusterSlots slots = Substitute.For<IClusterSlots>();

    private ClusterCameraViewerSlotGate Gate() => new(slots, NullLogger<ClusterCameraViewerSlotGate>.Instance);

    private void AcquireAnswers(SlotAcquireResult result) =>
        slots.AcquireAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(result);

    private async Task<ClusterCameraViewerSlotGate> HoldingAsync(string slotToken = "slot", CameraSlotBudget budget = CameraSlotBudget.LiveViewer)
    {
        AcquireAnswers(new SlotAcquireResult.Acquired(LibraryToken));
        var gate = Gate();
        (await gate.TryAcquireAsync(Camera, slotToken, 2, default, budget)).Should().BeTrue();
        slots.ClearReceivedCalls();
        return gate;
    }

    [Fact]
    public async Task The_two_budgets_of_one_camera_are_different_keys()
    {
        AcquireAnswers(new SlotAcquireResult.Acquired(LibraryToken));
        var gate = Gate();

        await gate.TryAcquireAsync(Camera, "a", 2, default);
        await gate.TryAcquireAsync(Camera, "b", 4, default, CameraSlotBudget.EventMedia);

        var keys = slots.ReceivedCalls().Select(call => (string)call.GetArguments()[0]!).ToList();
        keys.Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Another_camera_has_a_key_of_its_own()
    {
        AcquireAnswers(new SlotAcquireResult.Acquired(LibraryToken));
        var gate = Gate();

        await gate.TryAcquireAsync(Camera, "a", 1, default);
        await gate.TryAcquireAsync(Guid.NewGuid(), "a", 1, default);

        slots.ReceivedCalls().Select(call => (string)call.GetArguments()[0]!).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task An_acquire_asks_for_the_callers_limit_under_the_callers_id_for_a_time_to_live_the_renewals_outrun()
    {
        AcquireAnswers(new SlotAcquireResult.Acquired(LibraryToken));
        var gate = Gate();

        await gate.TryAcquireAsync(Camera, "viewer-1", 3, default);

        await slots.Received(1).AcquireAsync(Arg.Any<string>(), "viewer-1", 3, gate.SlotTtl, Arg.Any<CancellationToken>());
        (gate.RenewInterval * 2).Should().BeLessThanOrEqualTo(gate.SlotTtl, "one missed renewal must not cost the slot");
    }

    [Fact]
    public async Task A_granted_slot_admits_the_viewer()
    {
        AcquireAnswers(new SlotAcquireResult.Acquired(LibraryToken));

        (await Gate().TryAcquireAsync(Camera, "slot", 1, default)).Should().BeTrue();
    }

    [Fact]
    public async Task A_full_budget_refuses_the_viewer()
    {
        AcquireAnswers(new SlotAcquireResult.Full());

        (await Gate().TryAcquireAsync(Camera, "slot", 1, default)).Should().BeFalse();
    }

    [Fact]
    public async Task A_replica_that_is_not_serving_refuses_the_viewer()
    {
        AcquireAnswers(new SlotAcquireResult.NotServing());

        (await Gate().TryAcquireAsync(Camera, "slot", 1, default)).Should().BeFalse();
    }

    [Fact]
    public async Task An_unknown_commit_admits_the_viewer()
    {
        AcquireAnswers(new SlotAcquireResult.Unknown());

        (await Gate().TryAcquireAsync(Camera, "slot", 1, default)).Should().BeTrue();
    }

    [Fact]
    public async Task A_database_error_admits_the_viewer()
    {
        slots.AcquireAsync(default!, default!, default, default, default).ReturnsForAnyArgs<Task<SlotAcquireResult>>(
            _ => throw new InvalidOperationException("down"));

        (await Gate().TryAcquireAsync(Camera, "slot", 1, default)).Should().BeTrue();
    }

    [Fact]
    public async Task A_cancelled_request_is_not_admitted()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = async () => await Gate().TryAcquireAsync(Camera, "slot", 1, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_request_cancelled_while_its_acquire_commits_gives_the_slot_back()
    {
        using var cancelled = new CancellationTokenSource();
        slots.AcquireAsync(default!, default!, default, default, default).ReturnsForAnyArgs<Task<SlotAcquireResult>>(_ =>
        {
            cancelled.Cancel();
            throw new OperationCanceledException(cancelled.Token);
        });

        var act = async () => await Gate().TryAcquireAsync(Camera, "slot", 1, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await slots.Received(1).ReleaseAsync(Arg.Any<string>(), "slot", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_limit_the_library_refuses_is_a_bug_and_is_not_admitted_as_an_outage()
    {
        slots.AcquireAsync(default!, default!, default, default, default).ReturnsForAnyArgs<Task<SlotAcquireResult>>(
            _ => throw new ArgumentOutOfRangeException("limit"));

        var act = async () => await Gate().TryAcquireAsync(Camera, "slot", 0, default);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_renewal_extends_the_slot_the_acquire_was_granted()
    {
        var gate = await HoldingAsync();
        slots.RenewAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(SlotRenewResult.Renewed);

        (await gate.RenewAsync(Camera, "slot", 2)).Should().Be(CameraSlotRenewalResult.Renewed);

        await slots.Received(1).RenewAsync(Arg.Any<string>(), "slot", LibraryToken, gate.SlotTtl, Arg.Any<CancellationToken>());
        await slots.DidNotReceiveWithAnyArgs().AcquireAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_lapsed_slot_is_taken_again_when_there_is_room()
    {
        var gate = await HoldingAsync();
        slots.RenewAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(SlotRenewResult.Ended);
        AcquireAnswers(new SlotAcquireResult.Acquired(Guid.NewGuid()));

        (await gate.RenewAsync(Camera, "slot", 2)).Should().Be(CameraSlotRenewalResult.Reclaimed);
    }

    [Fact]
    public async Task A_lapsed_slot_is_refused_when_a_peer_took_the_room()
    {
        var gate = await HoldingAsync();
        slots.RenewAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(SlotRenewResult.Ended);
        AcquireAnswers(new SlotAcquireResult.Full());

        (await gate.RenewAsync(Camera, "slot", 2)).Should().Be(CameraSlotRenewalResult.Refused);
    }

    [Fact]
    public async Task A_reclaimed_slot_is_renewed_under_its_new_token()
    {
        var gate = await HoldingAsync();
        var reclaimed = Guid.NewGuid();
        slots.RenewAsync(Arg.Any<string>(), Arg.Any<string>(), LibraryToken, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(SlotRenewResult.Ended);
        AcquireAnswers(new SlotAcquireResult.Acquired(reclaimed));
        await gate.RenewAsync(Camera, "slot", 2);
        slots.RenewAsync(Arg.Any<string>(), Arg.Any<string>(), reclaimed, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(SlotRenewResult.Renewed);

        (await gate.RenewAsync(Camera, "slot", 2)).Should().Be(CameraSlotRenewalResult.Renewed);
    }

    [Fact]
    public async Task A_replica_that_is_not_serving_cannot_renew()
    {
        var gate = await HoldingAsync();
        slots.RenewAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(SlotRenewResult.NotServing);

        (await gate.RenewAsync(Camera, "slot", 2)).Should().Be(CameraSlotRenewalResult.Refused);
        await slots.DidNotReceiveWithAnyArgs().AcquireAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task An_unknown_renewal_is_unavailable_and_keeps_the_slot_to_renew_again()
    {
        var gate = await HoldingAsync();
        slots.RenewAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(SlotRenewResult.Unknown, SlotRenewResult.Renewed);

        (await gate.RenewAsync(Camera, "slot", 2)).Should().Be(CameraSlotRenewalResult.Unavailable);
        (await gate.RenewAsync(Camera, "slot", 2)).Should().Be(CameraSlotRenewalResult.Renewed);
    }

    [Fact]
    public async Task A_database_error_during_a_renewal_is_unavailable()
    {
        var gate = await HoldingAsync();
        slots.RenewAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("down"));

        (await gate.RenewAsync(Camera, "slot", 2)).Should().Be(CameraSlotRenewalResult.Unavailable);
    }

    [Fact]
    public async Task A_database_error_while_taking_a_lapsed_slot_again_is_unavailable()
    {
        slots.AcquireAsync(default!, default!, default, default, default).ReturnsForAnyArgs<Task<SlotAcquireResult>>(
            _ => throw new InvalidOperationException("down"));

        (await Gate().RenewAsync(Camera, "never-held", 2)).Should().Be(CameraSlotRenewalResult.Unavailable);
    }

    [Fact]
    public async Task A_viewer_admitted_on_an_unknown_commit_takes_its_slot_at_the_first_renewal()
    {
        AcquireAnswers(new SlotAcquireResult.Unknown());
        var gate = Gate();
        await gate.TryAcquireAsync(Camera, "slot", 2, default);
        AcquireAnswers(new SlotAcquireResult.Acquired(LibraryToken));

        (await gate.RenewAsync(Camera, "slot", 2)).Should().Be(CameraSlotRenewalResult.Reclaimed);
    }

    [Fact]
    public async Task A_release_ends_the_slot_by_its_token_in_its_own_budget()
    {
        AcquireAnswers(new SlotAcquireResult.Acquired(LibraryToken));
        var gate = Gate();
        await gate.TryAcquireAsync(Camera, "slot", 2, default, CameraSlotBudget.EventMedia);
        var acquiredKey = (string)slots.ReceivedCalls().Single().GetArguments()[0]!;

        await gate.ReleaseAsync(Camera, "slot", CameraSlotBudget.EventMedia);

        await slots.Received(1).ReleaseAsync(acquiredKey, "slot", LibraryToken, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Releasing_a_slot_that_was_never_granted_ends_the_ids_own_slot()
    {
        await Gate().ReleaseAsync(Camera, "never-taken");

        await slots.Received(1).ReleaseAsync(Arg.Any<string>(), "never-taken", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Releasing_during_a_database_error_is_harmless()
    {
        slots.ReleaseAsync(default!, default!, default, default).ReturnsForAnyArgs<Task<bool>>(
            _ => throw new CommitOutcomeUnknownException());

        var act = async () => await Gate().ReleaseAsync(Camera, "slot");

        await act.Should().NotThrowAsync();
    }
}
