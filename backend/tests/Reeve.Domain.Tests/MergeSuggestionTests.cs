using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class MergeSuggestionTests
{
    private readonly DateTimeOffset _now = new(2026, 4, 26, 20, 0, 0, TimeSpan.Zero);
    private readonly Guid _id1 = new("11111111-1111-1111-1111-111111111111");
    private readonly Guid _id2 = new("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void Constructor_enforces_canonical_ordering_left_smaller()
    {
        var suggestion = new MergeSuggestion(_id1, _id2, MergeMatchKind.Ieee, "0xabcd", _now);

        suggestion.LeftLogicalDeviceId.Should().Be(_id1);
        suggestion.RightLogicalDeviceId.Should().Be(_id2);
        suggestion.MatchKind.Should().Be(MergeMatchKind.Ieee);
        suggestion.MatchValue.Should().Be("0xabcd");
        suggestion.CreatedAtUtc.Should().Be(_now);
        suggestion.Dismissed.Should().BeFalse();
    }

    [Fact]
    public void Constructor_enforces_canonical_ordering_right_smaller()
    {
        var suggestion = new MergeSuggestion(_id2, _id1, MergeMatchKind.Ieee, "0xabcd", _now);

        suggestion.LeftLogicalDeviceId.Should().Be(_id1);
        suggestion.RightLogicalDeviceId.Should().Be(_id2);
    }

    [Fact]
    public void Constructor_throws_for_self_merge()
    {
        Action act = () => _ = new MergeSuggestion(_id1, _id1, MergeMatchKind.Ieee, "0xabcd", _now);
        act.Should().Throw<DomainException>().WithMessage("Cannot suggest merging a device into itself.");
    }

    [Fact]
    public void Dismiss_sets_flag_and_timestamp()
    {
        var suggestion = new MergeSuggestion(_id1, _id2, MergeMatchKind.Ieee, "0xabcd", _now);
        var dismissTime = _now.AddMinutes(5);

        suggestion.Dismiss(dismissTime);

        suggestion.Dismissed.Should().BeTrue();
        suggestion.DismissedAtUtc.Should().Be(dismissTime);
    }

    [Fact]
    public void Hydrate_restores_state()
    {
        var id = Guid.NewGuid();
        var dismissTime = _now.AddMinutes(10);

        var suggestion = MergeSuggestion.Hydrate(id, _id1, _id2, MergeMatchKind.Mac, "AA:BB", true, _now, dismissTime);

        suggestion.Id.Should().Be(id);
        suggestion.LeftLogicalDeviceId.Should().Be(_id1);
        suggestion.RightLogicalDeviceId.Should().Be(_id2);
        suggestion.MatchKind.Should().Be(MergeMatchKind.Mac);
        suggestion.MatchValue.Should().Be("AA:BB");
        suggestion.Dismissed.Should().BeTrue();
        suggestion.CreatedAtUtc.Should().Be(_now);
        suggestion.DismissedAtUtc.Should().Be(dismissTime);
    }
}
