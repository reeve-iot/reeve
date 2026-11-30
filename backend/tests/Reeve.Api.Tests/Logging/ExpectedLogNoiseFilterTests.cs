using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;
using Reeve.Api.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace Reeve.Api.Tests.Logging;

public sealed class ExpectedLogNoiseFilterTests
{
    private const string CommandCategory = "Microsoft.EntityFrameworkCore.Database.Command";
    private const string UpdateCategory = "Microsoft.EntityFrameworkCore.Update";
    private const string KeyManagerCategory = "Microsoft.AspNetCore.DataProtection.KeyManagement.XmlKeyManager";
    private static readonly EventId CommandError = RelationalEventId.CommandError;
    private static readonly EventId SaveChangesFailed = CoreEventId.SaveChangesFailed;

    public static TheoryData<string, LogLevel, EventId, Exception?, bool> Events => new()
    {
        { CommandCategory, LogLevel.Error, CommandError, Postgres(PostgresErrorCodes.UniqueViolation), false },
        { UpdateCategory, LogLevel.Error, SaveChangesFailed, new DbUpdateException("save", Postgres(PostgresErrorCodes.UniqueViolation)), false },
        { CommandCategory, LogLevel.Error, CommandError, Postgres(PostgresErrorCodes.ForeignKeyViolation), true },
        { UpdateCategory, LogLevel.Error, SaveChangesFailed, new DbUpdateException("save", Postgres(PostgresErrorCodes.UndefinedTable)), true },
        { CommandCategory, LogLevel.Error, CommandError, new TimeoutException("timed out"), true },
        { "Reeve.Infrastructure.Rooms", LogLevel.Error, new EventId(1, "Reeve.Custom"), Postgres(PostgresErrorCodes.UniqueViolation), true },
        { KeyManagerCategory, LogLevel.Warning, new EventId(35, "NoXMLEncryptorConfiguredKeyMayBePersistedToStorageInUnencryptedForm"), null, false },
        { KeyManagerCategory, LogLevel.Warning, new EventId(12, "KeyRingWasLoadedOnStartup"), null, true },
    };

    [Theory]
    [MemberData(nameof(Events))]
    public void Only_framework_reports_of_an_outcome_our_code_handles_are_dropped(
        string category, LogLevel level, EventId eventId, Exception? exception, bool written)
    {
        var sink = new CapturingSink();
        using var serilog = new LoggerConfiguration().MinimumLevel.Verbose()
            .Filter.ByExcluding(ExpectedLogNoiseFilter.IsExpected).WriteTo.Sink(sink).CreateLogger();
        using var factory = new SerilogLoggerFactory(serilog);

        factory.CreateLogger(category).Log(level, eventId, exception, "framework message");

        sink.Events.Should().HaveCount(written ? 1 : 0);
    }

    private static PostgresException Postgres(string sqlState) => new("message", "ERROR", "ERROR", sqlState);

    private sealed class CapturingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
