using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Dialogs;
using Xunit;

namespace Reeve.Infrastructure.Tests.Dialogs;

public sealed class DialogTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(3);

    private readonly FakeTimeProvider time = new();
    private readonly Dialog dialog;

    public DialogTests() => dialog = new Dialog(new DialogOpening("test", Owner, "first", Lifetime), time);

    [Fact]
    public void A_second_step_is_busy_until_the_first_one_saves()
    {
        var turn = dialog.Begin(Owner, Bound);

        turn.Should().Be(new DialogTurn(DialogAccess.Granted, turn.TurnId, "first"));
        dialog.Begin(Owner, Bound).Access.Should().Be(DialogAccess.Busy);
        dialog.Save(turn.TurnId, "second").Should().BeTrue();
        dialog.Begin(Owner, Bound).StateJson.Should().Be("second");
    }

    [Fact]
    public void A_released_turn_leaves_the_state_and_lets_the_next_step_in()
    {
        dialog.Release(dialog.Begin(Owner, Bound).TurnId);

        var next = dialog.Begin(Owner, Bound);

        next.Access.Should().Be(DialogAccess.Granted);
        next.StateJson.Should().Be("first");
    }

    [Fact]
    public void A_turn_whose_holder_disappeared_ends_after_its_bound_and_can_no_longer_save_or_release()
    {
        var lost = dialog.Begin(Owner, Bound);
        time.Advance(Bound);

        dialog.Save(lost.TurnId, "late").Should().BeFalse();
        var next = dialog.Begin(Owner, Bound);
        dialog.Release(lost.TurnId);

        next.Access.Should().Be(DialogAccess.Granted);
        dialog.Save(lost.TurnId, "late").Should().BeFalse();
        dialog.Begin(Owner, Bound).Access.Should().Be(DialogAccess.Busy);
        dialog.Peek(Owner).StateJson.Should().Be("first");
    }

    [Fact]
    public void Another_user_neither_sees_nor_continues_the_dialog()
    {
        var stranger = Guid.NewGuid();

        dialog.Peek(stranger).Should().Be(new DialogView(DialogAccess.NotYours));
        dialog.Begin(stranger, Bound).Should().Be(new DialogTurn(DialogAccess.NotYours));
        dialog.Begin(Owner, Bound).Access.Should().Be(DialogAccess.Granted);
    }

    [Fact]
    public void The_lifetime_counts_from_the_last_step_and_never_ends_inside_a_turn()
    {
        time.Advance(TimeSpan.FromMinutes(10));

        var turn = dialog.Begin(Owner, Bound);
        dialog.ExpiresAt.Should().Be(time.GetUtcNow() + Lifetime);
        dialog.Release(turn.TurnId);
        dialog.Begin(Owner, 2 * Lifetime);

        dialog.ExpiresAt.Should().Be(time.GetUtcNow() + (2 * Lifetime));
    }
}
