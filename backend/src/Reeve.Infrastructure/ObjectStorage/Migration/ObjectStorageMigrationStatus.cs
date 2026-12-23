namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal static class ObjectStorageMigrationStatus
{
    public const string Pending = "pending";
    public const string Copying = "copying";
    public const string Done = "done";
    public const string Failed = "failed";

    public static bool IsNonTerminal(string status) =>
        status is Pending or Copying;
}
