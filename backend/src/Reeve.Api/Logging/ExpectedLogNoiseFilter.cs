using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Reeve.Infrastructure.Persistence;
using Serilog.Events;

namespace Reeve.Api.Logging;

internal static class ExpectedLogNoiseFilter
{
    private static readonly HashSet<string> EfFailureEvents = new(StringComparer.Ordinal)
    {
        RelationalEventId.CommandError.Name!,
        CoreEventId.SaveChangesFailed.Name!,
        CoreEventId.QueryIterationFailed.Name!,
    };

    private const string XmlKeyManagerSource = "Microsoft.AspNetCore.DataProtection.KeyManagement.XmlKeyManager";
    private const int NoXmlEncryptorEventId = 35;

    public static bool IsExpected(LogEvent logEvent) =>
        IsEfUniqueViolation(logEvent) || IsNoXmlEncryptorWarning(logEvent);

    private static bool IsEfUniqueViolation(LogEvent logEvent) =>
        logEvent.Exception is { } exception
        && EventName(logEvent) is { } name && EfFailureEvents.Contains(name)
        && IsUniqueViolation(exception);

    private static bool IsNoXmlEncryptorWarning(LogEvent logEvent) =>
        logEvent.Level == LogEventLevel.Warning
        && SourceContext(logEvent) == XmlKeyManagerSource
        && EventId(logEvent) == NoXmlEncryptorEventId;

    private static bool IsUniqueViolation(Exception exception) =>
        DatabaseContention.FindProviderException<PostgresException>(exception) is { SqlState: PostgresErrorCodes.UniqueViolation };

    private static string? SourceContext(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue("SourceContext", out var value) && value is ScalarValue { Value: string source } ? source : null;

    private static string? EventName(LogEvent logEvent) => EventIdMember(logEvent, "Name") as string;

    private static int? EventId(LogEvent logEvent) => EventIdMember(logEvent, "Id") as int?;

    private static object? EventIdMember(LogEvent logEvent, string member)
    {
        if (!logEvent.Properties.TryGetValue("EventId", out var value) || value is not StructureValue structure)
            return null;
        foreach (var property in structure.Properties)
        {
            if (property.Name == member && property.Value is ScalarValue scalar)
                return scalar.Value;
        }

        return null;
    }
}
