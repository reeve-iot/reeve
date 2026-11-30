using System.Diagnostics;
using AwesomeAssertions;

namespace Reeve.Infrastructure.Tests.PlanComparison;

public sealed class RoundTripCounterTests
{
    private const string SourceName = "Reeve.Tests.RoundTripCounter";
    private static readonly ActivitySource Npgsql = new(SourceName);

    [Fact]
    public void Each_command_and_batch_is_one_round_trip_and_other_spans_are_not()
    {
        using var counter = RoundTripCounter.Start(SourceName);

        using (var command = Npgsql.StartActivity("postgres", ActivityKind.Client))
            command!.SetTag("db.query.text", "SELECT 1");
        using (var batch = Npgsql.StartActivity("postgres", ActivityKind.Client))
            batch!.SetTag("db.query.text", "SELECT 1;\nSELECT 2");
        using (Npgsql.StartActivity("connection", ActivityKind.Client))
        {
        }

        counter.Count.Should().Be(2);
        counter.Statements.Should().Equal("SELECT 1", "SELECT 1;\nSELECT 2");
    }

    [Fact]
    public void A_span_of_another_trace_is_not_counted()
    {
        using var counter = RoundTripCounter.Start(SourceName);

        var scope = Activity.Current;
        Activity.Current = null;
        using (var foreign = Npgsql.StartActivity("postgres", ActivityKind.Client))
            foreign!.SetTag("db.query.text", "SELECT foreign");
        Activity.Current = scope;
        using (var own = Npgsql.StartActivity("postgres", ActivityKind.Client))
            own!.SetTag("db.query.text", "SELECT own");

        counter.Statements.Should().Equal("SELECT own");
    }

    [Fact]
    public async Task Measure_returns_the_statements_of_the_operation_only()
    {
        using (RoundTripCounter.Start(SourceName))
        using (var before = Npgsql.StartActivity("postgres", ActivityKind.Client))
            before!.SetTag("db.query.text", "SELECT before");

        var statements = await RoundTripCounter.MeasureAsync(() =>
        {
            using var inside = Npgsql.StartActivity("postgres", ActivityKind.Client);
            inside!.SetTag("db.query.text", "SELECT inside");
            return Task.CompletedTask;
        }, SourceName);

        statements.Should().Equal("SELECT inside");
    }
}
