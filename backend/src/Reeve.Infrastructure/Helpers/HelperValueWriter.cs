using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NpgsqlTypes;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Helpers;

internal sealed record HelperValueRow(
    Guid Id,
    string Name,
    HelperType Type,
    string? ResultType,
    long Version,
    string ValueJson,
    DateTimeOffset UpdatedAtUtc,
    HelperEvaluationStatus Status,
    string? Detail,
    DateTimeOffset? StatusChangedAtUtc);

internal sealed partial class HelperValueWriter(
    IServiceScopeFactory scopes, IBackendCluster cluster, TimeProvider time, ILogger<HelperValueWriter> logger)
    : HeldRowWriter<Guid, HelperValueRow>(time)
{
    internal const string WriteSql = """
        WITH reported AS (
            SELECT * FROM unnest(@id, @type, @result_type, @value, @updated, @status, @detail, @status_changed, @version)
                AS r(id, type, result_type, value_json, updated_at, status, detail, status_changed_at, version)
        ), locked AS (
            SELECT "Id" FROM automation.helpers WHERE "Id" IN (SELECT id FROM reported) ORDER BY "Id" FOR NO KEY UPDATE
        ), written AS (
            UPDATE automation.helpers h SET
                "ValueJson" = v.value_json,
                "UpdatedAtUtc" = GREATEST(h."UpdatedAtUtc", v.updated_at),
                "LastEvaluationStatus" = v.status,
                "LastEvaluationDetail" = v.detail,
                "LastEvaluationStatusChangedAtUtc" = v.status_changed_at,
                value_version = v.version
            FROM reported v
            JOIN locked ON locked."Id" = v.id
            WHERE h."Id" = v.id AND h."Type" = v.type AND h."ResultType" IS NOT DISTINCT FROM v.result_type
                AND h.value_version < v.version
            RETURNING h."Id"
        )
        SELECT reported.id AS "Id",
            written."Id" IS NOT NULL OR (existing.value_version = reported.version AND existing."Type" = reported.type
                AND existing."ResultType" IS NOT DISTINCT FROM reported.result_type) AS "Written"
        FROM reported
        JOIN automation.helpers existing ON existing."Id" = reported.id
        LEFT JOIN written ON written."Id" = reported.id
        """;

    public bool Holds(Guid helperId) => UnwrittenRows().Any(row => row.Id == helperId);

    protected override Guid KeyOf(HelperValueRow row) => row.Id;

    protected override long VersionOf(HelperValueRow row) => row.Version;

    protected override async Task<IReadOnlyDictionary<Guid, HeldRowResult>> StoreAsync(
        IReadOnlyList<HeldRow<HelperValueRow>> rows, CancellationToken cancellationToken)
    {
        var values = rows.Select(row => row.Row).ToArray();
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        object[] parameters =
        [
            ArrayParameter("id", NpgsqlDbType.Uuid, values.Select(row => row.Id).ToArray()),
            ArrayParameter("type", NpgsqlDbType.Integer, values.Select(row => (int)row.Type).ToArray()),
            ArrayParameter("result_type", NpgsqlDbType.Varchar, values.Select(row => row.ResultType).ToArray()),
            ArrayParameter("value", NpgsqlDbType.Text, values.Select(row => row.ValueJson).ToArray()),
            ArrayParameter("updated", NpgsqlDbType.TimestampTz, values.Select(row => row.UpdatedAtUtc.ToUniversalTime()).ToArray()),
            ArrayParameter("status", NpgsqlDbType.Integer, values.Select(row => (int)row.Status).ToArray()),
            ArrayParameter("detail", NpgsqlDbType.Text, values.Select(row => row.Detail).ToArray()),
            ArrayParameter("status_changed", NpgsqlDbType.TimestampTz,
                values.Select(row => row.StatusChangedAtUtc?.ToUniversalTime()).ToArray()),
            ArrayParameter("version", NpgsqlDbType.Bigint, values.Select(row => row.Version).ToArray()),
        ];
        var outcomes = await database.Database.SqlQueryRaw<WriteOutcome>(WriteSql, parameters)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return outcomes.ToDictionary(
            outcome => outcome.Id,
            outcome => outcome.Written ? HeldRowResult.Written : HeldRowResult.Refused);
    }

    protected override void OnNotNewer(HelperValueRow row) => LogNotNewer(logger, row.Name, row.Id, row.Version);

    protected override void OnRefused(HelperValueRow row)
    {
        LogRefused(logger, row.Name, row.Id, row.Version);
        _ = TellAsync(row);
    }

    protected override void OnRejected(HelperValueRow row, Exception exception) => LogRejected(logger, exception, row.Name, row.Id);

    protected override void OnGone(HelperValueRow row)
    {
        LogGone(logger, row.Name, row.Id);
        _ = TellAsync(row);
    }

    protected override void OnWriteFailed(Exception exception) => LogWriteFailed(logger, exception);

    protected override void OnWritingAgain() => LogWritingAgain(logger);

    protected override void OnNotStoredAtStop(Exception exception, int count) => LogNotStoredAtStop(logger, exception, count);

    private async Task TellAsync(HelperValueRow row)
    {
        try
        {
            await cluster.Grains.GetGrain<IHelperGrain>(row.Id).RefusedAsync(row.Version).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogNotTold(logger, exception, row.Name, row.Id);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The value of helper {HelperName} ({HelperId}) with version {Version} was refused: the stored helper has another type or a newer version.")]
    private static partial void LogRefused(ILogger logger, string helperName, Guid helperId, long version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The value of helper {HelperName} ({HelperId}) with version {Version} is not newer than the one already held.")]
    private static partial void LogNotNewer(ILogger logger, string helperName, Guid helperId, long version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A value of helper {HelperName} ({HelperId}) was dropped: the database rejected it.")]
    private static partial void LogRejected(ILogger logger, Exception exception, string helperName, Guid helperId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A value of helper {HelperName} ({HelperId}) was dropped: the helper does not exist any more.")]
    private static partial void LogGone(ILogger logger, string helperName, Guid helperId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The grain of helper {HelperName} ({HelperId}) could not be told that its value was refused.")]
    private static partial void LogNotTold(ILogger logger, Exception exception, string helperName, Guid helperId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Storing helper values failed; they are held and tried again.")]
    private static partial void LogWriteFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Storing helper values works again.")]
    private static partial void LogWritingAgain(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} helper value(s) were not stored before the replica stopped.")]
    private static partial void LogNotStoredAtStop(ILogger logger, Exception exception, int count);

    private sealed record WriteOutcome(Guid Id, bool Written);
}
