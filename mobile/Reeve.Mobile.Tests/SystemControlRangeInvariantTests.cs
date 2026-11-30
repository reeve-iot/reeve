using System.Reflection;
using AwesomeAssertions;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Tests;

public sealed class SystemControlRangeInvariantTests
{
    [Fact]
    public void SystemControlRange_exposes_no_public_constructor()
    {
        var reachable = typeof(SystemControlRange)
            .GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(ctor => ctor.IsPublic || ctor.IsAssembly || ctor.IsFamilyOrAssembly)
            .Select(ctor => string.Join(", ", ctor.GetParameters().Select(p => p.ParameterType.Name)))
            .ToArray();

        reachable.Should().BeEmpty(
            "TryCreate must be the only door in — a reachable constructor lets unvalidated values reach "
            + "RangeTemplate, which throws and silently drops the control from the panel");
    }

    [Fact]
    public void SystemControlRange_exposes_no_public_setters_so_with_expressions_cannot_reopen_it()
    {
        var writable = typeof(SystemControlRange)
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(property => property.SetMethod is { IsPublic: true })
            .Select(property => property.Name)
            .ToArray();

        writable.Should().BeEmpty(
            "a public init setter would let `range with { Current = 999f }` produce an out-of-range instance "
            + "that never passed TryCreate");
    }

    [Fact]
    public void TryCreate_accepts_a_valid_range_and_carries_the_values_through_verbatim()
    {
        var range = SystemControlRange.TryCreate("temp_range", 5f, 30f, 21.5f, 0.5f, "%.1f°C");

        range.Should().NotBeNull();
        range!.TemplateId.Should().Be("temp_range");
        range.Min.Should().Be(5f);
        range.Max.Should().Be(30f);
        range.Current.Should().Be(21.5f);
        range.Step.Should().Be(0.5f);
        range.Format.Should().Be("%.1f°C");
    }

    [Fact]
    public void TryCreate_accepts_the_degenerate_but_legal_range_where_min_equals_current_equals_max()
    {
        SystemControlRange.TryCreate("position_range", 100f, 100f, 100f, 1f, "%.0f%%").Should().NotBeNull();
    }

    [Theory]
    [InlineData("min > max", 30f, 5f, 20f, 1f)]
    [InlineData("min > current", 10f, 30f, 5f, 1f)]
    [InlineData("current > max", 10f, 30f, 40f, 1f)]
    [InlineData("step == 0", 5f, 30f, 20f, 0f)]
    [InlineData("step < 0", 5f, 30f, 20f, -1f)]
    [InlineData("min is NaN", float.NaN, 30f, 20f, 1f)]
    [InlineData("max is NaN", 5f, float.NaN, 20f, 1f)]
    [InlineData("current is NaN", 5f, 30f, float.NaN, 1f)]
    [InlineData("step is NaN", 5f, 30f, 20f, float.NaN)]
    [InlineData("min is -Infinity", float.NegativeInfinity, 30f, 20f, 1f)]
    [InlineData("max is Infinity", 5f, float.PositiveInfinity, 20f, 1f)]
    [InlineData("current is Infinity", 5f, 30f, float.PositiveInfinity, 1f)]
    [InlineData("step is Infinity", 5f, 30f, 20f, float.PositiveInfinity)]
    public void TryCreate_refuses_every_value_set_that_would_break_the_head(
        string because,
        float min,
        float max,
        float current,
        float step)
    {
        SystemControlRange
            .TryCreate("temp_range", min, max, current, step, "%.1f")
            .Should()
            .BeNull($"the head builds RangeTemplate unguarded and {because}");
    }

    [Fact]
    public void TryCreate_refuses_a_range_with_a_zero_step()
    {
        SystemControlRange.TryCreate("temp_range", 30f, 5f, 40f, 0f, "%.1f").Should().BeNull();
    }
}
