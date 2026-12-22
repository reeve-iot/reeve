namespace Reeve.Infrastructure.Repositories.Sync;

internal static class RepositorySyncFailure
{
    public const string DatabaseFaultCode = "database_fault";

    public const string DatabaseFaultMessage = "The sync stopped on a database fault. The log of the replica that ran it names the cause. Try again.";

    public const string Interrupted =
        "The sync did not finish: it took longer than ten minutes, or the replica that ran it stopped. Start it again.";

    public static string Describe(Exception failure, CancellationToken stop) =>
        stop.IsCancellationRequested ? Interrupted : failure.Message;
}
