namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal static class ObjectStorageMigrationStatus
{
    public const string Pending = "pending";

    public const string Snapshotting = "snapshotting";

    public const string ResnapshotInProgress = "resnapshotting";

    public const string Copying = "copying";
    public const string Verifying = "verifying";
    public const string Cutover = "cutover";
    public const string Done = "done";
    public const string Failed = "failed";

    public static bool IsTerminal(string status) =>
        status is Done or Failed;

    public static bool IsNonTerminal(string status) =>
        !IsTerminal(status);
}
