using AwesomeAssertions;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Infrastructure.Tests.Alerts;

public sealed class AlertDeliverySettingsTests
{
    [Theory]
    [InlineData(IssueSeverity.Warning)]
    [InlineData(IssueSeverity.Error)]
    [InlineData(IssueSeverity.Critical)]
    public void A_threshold_from_warning_up_is_accepted(IssueSeverity severity)
    {
        var settings = new AlertDeliverySettings(severity, [Guid.NewGuid()]);

        settings.IsValid().Should().BeTrue();
    }

    [Theory]
    [InlineData(IssueSeverity.Info)]
    [InlineData((IssueSeverity)7)]
    public void A_threshold_outside_warning_to_critical_is_refused(IssueSeverity severity)
    {
        var settings = new AlertDeliverySettings(severity, []);

        var act = () => settings.Validate();

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Duplicate_empty_or_excess_sinks_are_refused()
    {
        var sink = Guid.NewGuid();
        var tooMany = Enumerable.Range(0, 21).Select(_ => Guid.NewGuid()).ToList();

        new AlertDeliverySettings(IssueSeverity.Error, [sink, sink]).IsValid().Should().BeFalse();
        new AlertDeliverySettings(IssueSeverity.Error, [Guid.Empty]).IsValid().Should().BeFalse();
        new AlertDeliverySettings(IssueSeverity.Error, tooMany).IsValid().Should().BeFalse();
        new AlertDeliverySettings(IssueSeverity.Error, tooMany.Take(20).ToList()).IsValid().Should().BeTrue();
    }

    [Fact]
    public void Parse_reads_the_stored_shape()
    {
        var sink = Guid.NewGuid();

        var settings = AlertDeliverySettings.Parse($"{{\"minSeverity\":1,\"sinkInstanceIds\":[\"{sink}\"]}}");

        settings.MinSeverity.Should().Be(IssueSeverity.Warning);
        settings.SinkInstanceIds.Should().Equal(sink);
    }

    [Fact]
    public void Parse_refuses_a_threshold_delivery_does_not_allow()
    {
        var act = () => AlertDeliverySettings.Parse("{\"minSeverity\":0,\"sinkInstanceIds\":[]}");

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData("Warning", IssueSeverity.Warning)]
    [InlineData("error", IssueSeverity.Error)]
    [InlineData("CRITICAL", IssueSeverity.Critical)]
    public void A_threshold_is_read_by_its_name_in_any_case(string value, IssueSeverity expected)
    {
        AlertDeliverySettings.TryParseSeverity(value, out var severity).Should().BeTrue();

        severity.Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Info")]
    [InlineData("2")]
    [InlineData("Warning,Error")]
    [InlineData(" Error")]
    [InlineData("Debug")]
    public void Anything_that_is_not_one_of_the_three_names_is_refused(string? value) =>
        AlertDeliverySettings.TryParseSeverity(value, out _).Should().BeFalse();

    [Fact]
    public async Task An_invalid_setting_is_never_written()
    {
        var store = Substitute.For<IRuntimeSettingsStore>();
        var invalid = new AlertDeliverySettings(IssueSeverity.Info, []);

        var act = () => invalid.WriteAsync(store);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await store.DidNotReceiveWithAnyArgs().SetAsync<AlertDeliverySettings>(default!, default!, default!, default, default);
    }
}
