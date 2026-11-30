using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Locations;

namespace Reeve.Infrastructure.Tests.Locations;

public sealed class LocationReporterTests
{
    [Theory]
    [InlineData("Pixel 8", "pixel 8")]
    [InlineData(" PIXEL 8 ", "pixel 8")]
    [InlineData("pixel 8", "pixel 8")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("default", null)]
    [InlineData(" Default ", null)]
    [InlineData(ReporterLabels.Unlabelled, null)]
    public void Every_spelling_of_one_reporter_reaches_one_label(string? sent, string? stored)
    {
        LocationReporter.NormaliseLabel(sent).Should().Be(stored);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("Default", "")]
    [InlineData("Pixel 8", "pixel 8")]
    public void A_read_filter_names_the_reporter_a_write_would_store(string? filter, string? scoped)
    {
        LocationReporter.NormaliseFilter(filter).Should().Be(scoped);
    }

    [Fact]
    public void Two_unlabelled_reports_of_one_user_through_two_tokens_are_two_reporters()
    {
        var first = LocationReporter.ReporterLabelFor(null, Guid.NewGuid());
        var second = LocationReporter.ReporterLabelFor(" default ", Guid.NewGuid());

        first.Should().NotBeNull().And.NotBe(second);
        second.Should().NotBeNull();
    }

    [Fact]
    public void An_unlabelled_report_through_one_token_is_one_reporter_every_time()
    {
        var token = Guid.NewGuid();

        LocationReporter.ReporterLabelFor(null, token).Should().Be(LocationReporter.ReporterLabelFor("", token));
        LocationReporter.TokenOf(LocationReporter.ReporterLabelFor(null, token)).Should().Be(token);
    }

    [Fact]
    public void A_labelled_report_keeps_its_label_whatever_token_sent_it()
    {
        LocationReporter.ReporterLabelFor(" Pixel 8 ", Guid.NewGuid()).Should().Be("pixel 8");
        LocationReporter.TokenOf("pixel 8").Should().BeNull();
    }

    [Fact]
    public void An_unlabelled_report_without_a_token_is_the_one_unlabelled_reporter()
    {
        LocationReporter.ReporterLabelFor(null, null).Should().BeNull();
    }

    [Fact]
    public void A_sent_label_cannot_take_the_label_of_a_token()
    {
        var tokenLabel = LocationReporter.ReporterLabelFor(null, Guid.NewGuid())!;

        var send = () => LocationReporter.ReporterLabelFor(tokenLabel.ToUpperInvariant(), null);

        send.Should().Throw<ArgumentException>();
    }
}
