using System.Reflection;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Validation;

namespace Reeve.Application.Tests.Contracts;

public sealed class MaxItemsValidationTests
{
    [Theory]
    [InlineData(20, true)]
    [InlineData(21, false)]
    public void A_profile_sound_class_list_is_capped_at_twenty(int items, bool valid)
    {
        var cap = typeof(BabyMonitorProfileRequest).GetConstructors().Single().GetParameters()
            .Single(p => p.Name == nameof(BabyMonitorProfileRequest.SoundClasses))
            .GetCustomAttribute<MaxItemsAttribute>()!;

        cap.IsValid(Enumerable.Repeat("cry", items).ToList()).Should().Be(valid);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void A_lazily_enumerated_sequence_is_counted_like_a_collection(int items, bool valid)
    {
        new MaxItemsAttribute(2).IsValid(Enumerable.Range(0, items).Select(i => i)).Should().Be(valid);
    }

    [Fact]
    public void A_missing_collection_is_left_to_Required()
    {
        new MaxItemsAttribute(0).IsValid(null).Should().BeTrue();
    }

    [Fact]
    public void A_value_that_is_not_a_sequence_is_refused()
    {
        new MaxItemsAttribute(5).IsValid(42).Should().BeFalse();
    }

    [Fact]
    public void The_refusal_names_the_field_and_the_cap()
    {
        new MaxItemsAttribute(20).FormatErrorMessage("SoundClasses").Should().Contain("SoundClasses").And.Contain("20");
    }
}
