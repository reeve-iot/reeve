using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

internal sealed partial class HelperQueryCounter : DbCommandInterceptor
{
    private int _async;
    private int _sync;

    public int Asynchronous => Volatile.Read(ref _async);

    public int Synchronous => Volatile.Read(ref _sync);

    public int Total => Asynchronous + Synchronous;

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (ReadsHelpers(command))
            Interlocked.Increment(ref _async);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        if (ReadsHelpers(command))
            Interlocked.Increment(ref _sync);
        return base.ReaderExecuting(command, eventData, result);
    }

    private static bool ReadsHelpers(DbCommand command) => HelpersTable.IsMatch(command.CommandText.Replace("\"", string.Empty, StringComparison.Ordinal));

    [GeneratedRegex(@"\bautomation\.helpers\b", RegexOptions.CultureInvariant)]
    private static partial Regex HelpersTable { get; }
}
