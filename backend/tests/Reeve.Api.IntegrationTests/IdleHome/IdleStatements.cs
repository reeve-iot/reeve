namespace Reeve.Api.IntegrationTests.IdleHome;

internal static class IdleStatements
{
    private static readonly IReadOnlyList<Known> All =
    [
        new("update_i_am_alive_time", 150, "every silo of the backend says each 5 s and every silo of a pool each 15 s that it lives"),
        new("FROM OrleansMembershipVersionTable", 180, "every silo of the backend looks each 5 s and every silo of a pool each 15 s for a silo that fell silent, and every backend each 30 s for one that lost the database"),
        new("FROM OrleansRemindersTable", 100, "every backend looks each 5 min for the reminders of its ranges, one statement for each range"),
        new("FROM automation.automation_triggers AS a INNER JOIN automation.automations AS a0", 4, "the clock reads its schedules each minute"),
        new("FROM core.alerts AS a WHERE a.state = $2 AND a.kind = ANY", 4, "the clock compares the alerts about its triggers each minute"),
    ];

    public static IReadOnlyList<string> Unexpected(IReadOnlyList<CountedStatement> statements)
    {
        var byKnown = statements.ToLookup(statement => All.FirstOrDefault(known => known.Covers(statement)));
        var unlisted = byKnown[null]
            .Where(statement => statement.Calls > 1)
            .Select(statement => $"not listed, {statement.Calls} times: {statement.Text}");
        var tooOften = All
            .Select(known => (Known: known, Calls: byKnown[known].Sum(statement => statement.Calls)))
            .Where(counted => counted.Calls > counted.Known.AtMost)
            .Select(counted => $"{counted.Calls} times instead of at most {counted.Known.AtMost} ({counted.Known.Why}): {counted.Known.Part}");
        return [.. unlisted, .. tooOften];
    }

    private sealed record Known(string Part, int AtMost, string Why)
    {
        public bool Covers(CountedStatement statement) => statement.Text.Contains(Part, StringComparison.OrdinalIgnoreCase);
    }
}
