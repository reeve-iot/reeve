using AwesomeAssertions;
using Reeve.Infrastructure.Startup;
using Xunit;

namespace Reeve.Infrastructure.Tests.Startup;

public sealed class SchemaDecisionTests
{
    private const string First = "20260101000000_First";
    private const string Second = "20260201000000_Second";
    private const string Squashed = "20251201000000_SquashedAway";
    private const string Future = "20270101000000_Future";

    private static readonly SchemaMigrations UpToDate = new([First, Second], [First, Second]);

    public static TheoryData<string, string[], bool, Type> Cases() => new()
    {
        { "a fresh database, alone", [], false, typeof(SchemaDecision.Migrate) },
        { "a fresh database beside others", [], true, typeof(SchemaDecision.OthersAlive) },
        { "nothing pending, alone", [First, Second], false, typeof(SchemaDecision.NothingToDo) },
        { "nothing pending beside others", [First, Second], true, typeof(SchemaDecision.NothingToDo) },
        { "pending, alone", [First], false, typeof(SchemaDecision.Migrate) },
        { "pending beside others", [First], true, typeof(SchemaDecision.OthersAlive) },
        { "a newer database, alone", [First, Second, Future], false, typeof(SchemaDecision.NewerDatabase) },
        { "a newer database beside others", [First, Second, Future], true, typeof(SchemaDecision.NewerDatabase) },
        { "a newer database with a gap", [First, Future], false, typeof(SchemaDecision.NewerDatabase) },
        { "an old id this build squashed away", [Squashed, First, Second], true, typeof(SchemaDecision.NothingToDo) },
        { "an old id this build squashed away and a pending one", [Squashed, First], false, typeof(SchemaDecision.Migrate) },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_schema_and_the_live_backends_decide(string situation, string[] applied, bool othersAlive, Type expected)
    {
        LiveBackend[] others = othersAlive ? [new LiveBackend("backend-1", "1.0.0")] : [];

        SchemaDecision.Decide([UpToDate, new SchemaMigrations([First, Second], applied)], others)
            .Should().BeOfType(expected, situation);
    }

    [Fact]
    public void Newer_is_measured_against_the_context_that_applied_the_migration()
    {
        var decision = SchemaDecision.Decide([new SchemaMigrations([First], [First, Second]), UpToDate], []);

        decision.Should().BeOfType<SchemaDecision.NewerDatabase>().Which.Ids.Should().Equal(Second);
    }

    [Fact]
    public void A_wait_names_everyone_who_is_still_running()
    {
        LiveBackend[] others = [new("backend-1", "1.0.0"), new("backend-2", "1.1.0")];

        SchemaDecision.Decide([new SchemaMigrations([First], [])], others)
            .Should().BeOfType<SchemaDecision.OthersAlive>().Which.Others.Should().Equal(others);
    }
}
