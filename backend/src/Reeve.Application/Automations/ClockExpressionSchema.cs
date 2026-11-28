using Reeve.Contracts;

namespace Reeve.Application.Automations;

public static class ClockExpressionSchema
{
    private const string UtcNote = "In UTC.";
    private const string LocalNote = "In the household's time zone.";

    public static ExpressionContextSchemaNode Now { get; } = new("now", "DateTime",
    [
        Field("year", "Int", UtcNote),
        Field("month", "Int", UtcNote),
        Field("day", "Int", UtcNote),
        Field("hour", "Int", UtcNote),
        Field("minute", "Int", UtcNote),
        Field("second", "Int", UtcNote),
        Field("dayofweek", "Int", "In UTC, 0 for Sunday through 6 for Saturday."),
        Field("iso", "String", UtcNote),
        Field("epoch", "Int", "Unix time in SECONDS since 1970-01-01, not milliseconds."),
        Field("localyear", "Int", LocalNote),
        Field("localmonth", "Int", LocalNote),
        Field("localday", "Int", LocalNote),
        Field("localhour", "Int", LocalNote),
        Field("localminute", "Int", LocalNote),
        Field("localsecond", "Int", LocalNote),
        Field("localdayofweek", "Int", "In the household's time zone, 0 for Sunday through 6 for Saturday."),
        Field("localiso", "String", LocalNote),
    ]);

    private static ExpressionContextSchemaNode Field(string name, string term, string description) =>
        new(name, term, null) { Description = description };
}
