using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.HostWindow;

public sealed partial class HostWindowCheck(
    IConfiguration configuration,
    IRecoveryReplicaIdentity replica,
    HostWindowIdentity identity,
    IClusterVersionGate gate,
    ILogger<HostWindowCheck> logger) : IHostWindowCheck
{
    private const string LeasedMembers = """
        SELECT replica_id, version, state
        FROM reeve_cluster.member
        WHERE lease_expires_at > clock_timestamp() AND (@own::text IS NULL OR replica_id <> @own)
        """;

    public async Task DecideAsync(CancellationToken cancellationToken)
    {
        var others = await ReadLeasedMembersAsync(cancellationToken).ConfigureAwait(false);
        var verdict = HostWindowDecision.Decide(others, identity.OwnVersion, identity.RollFrom);
        if (!verdict.Admitted)
        {
            throw new HostWindowRefusedException(verdict.Reason!);
        }

        LogWindowCheckPassed(logger, others.Count, identity.OwnVersion, identity.RollFrom ?? "this build only");
    }

    public async Task RaiseFloorAsync(CancellationToken cancellationToken)
    {
        if (identity.RollFrom is not { } rollFrom)
        {
            return;
        }

        bool raised;
        try
        {
            raised = await gate.RequireVersionAsync(rollFrom, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException missing) when (missing.SqlState is PostgresErrorCodes.UndefinedTable)
        {
            logger.LogWarning("Window check: no cluster schema, so no version floor to raise to {RollFrom}.", rollFrom);
            return;
        }

        if (!raised)
        {
            throw new HostWindowRefusedException(
                $"The version floor could not be raised to {rollFrom}: a member below it holds a lease (one that joined after the check, or this "
                + $"replica's own previous process), or the stored floor is not one the library can compare. This build, {identity.OwnVersion}, "
                + $"runs beside builds from {rollFrom}. The restart retries.");
        }
    }

    public async Task<bool> OtherMembersLiveAsync(CancellationToken cancellationToken) =>
        (await ReadLeasedMembersAsync(cancellationToken).ConfigureAwait(false)).Count > 0;

    private async Task<IReadOnlyList<WindowMember>> ReadLeasedMembersAsync(CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("PrimaryDatabase")
            ?? throw new InvalidOperationException("Connection string 'PrimaryDatabase' is not configured.");
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(LeasedMembers, connection) { CommandTimeout = 15 };
            command.Parameters.Add("own", NpgsqlDbType.Text).Value = identity.JoinsCluster ? replica.ReplicaId : DBNull.Value;
            var members = new List<WindowMember>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                members.Add(new WindowMember(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }

            return members;
        }
        catch (PostgresException missing) when (missing.SqlState is PostgresErrorCodes.UndefinedTable)
        {
            return [];
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Window check: {Count} other leased member(s), all inside this build's window ({Own}, from {RollFrom}).")]
    private static partial void LogWindowCheckPassed(ILogger logger, int count, string own, string rollFrom);
}
