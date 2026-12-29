using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Reeve.Infrastructure.Persistence;

public static class PrimaryConnectionString
{
    public static NpgsqlConnectionStringBuilder Bound(IConfiguration configuration, string connectionString) =>
        new(connectionString)
        {
            MaxPoolSize = configuration.GetValue<int?>("Database:Pool:MaxSize") ?? 20,
            ConnectionIdleLifetime = 300,
            NoResetOnClose = true,
            Timeout = configuration.GetValue<int?>("Database:Pool:ConnectionTimeoutSeconds") ?? 15,
            // Npgsql tries GSS and then plain, each for the whole connection timeout. A command that times out on a frozen
            // server opens such a connection to cancel itself, so the caller would wait 30 seconds more instead of 15.
            GssEncryptionMode = GssEncryptionMode.Disable,
        };
}
