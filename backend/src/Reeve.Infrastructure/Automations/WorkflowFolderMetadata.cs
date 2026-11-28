using Reeve.Application.Automations;

namespace Reeve.Infrastructure.Automations;

internal static class WorkflowFolderMetadata
{
    public const string FolderKey = "folderId";

    public static IReadOnlyDictionary<string, string>? Of(Guid? folderId) =>
        folderId is { } folder ? new Dictionary<string, string> { [FolderKey] = folder.ToString("D") } : null;

    public static Guid? Read(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
            return null;
        if (metadata.Keys.FirstOrDefault(key => key != FolderKey) is { } other)
        {
            var shown = other.Length > 64 ? other[..64] + "..." : other;
            throw new WorkflowSaveRefusedException($"Workflow host metadata holds only the key '{FolderKey}', not '{shown}'.", WorkflowFolderRefusalCodes.KeyRefused);
        }

        return Parse(metadata[FolderKey]);
    }

    public static Guid Parse(string? text) =>
        text is { Length: 36 } && Guid.TryParseExact(text, "D", out var folder)
            ? folder
            : throw new WorkflowSaveRefusedException($"Workflow host metadata '{FolderKey}' is not a folder id.", WorkflowFolderRefusalCodes.FolderMalformed);

    public static Guid? FolderOf(IReadOnlyDictionary<string, string>? metadata) =>
        metadata is not null && metadata.TryGetValue(FolderKey, out var text) && text is { Length: 36 } && Guid.TryParseExact(text, "D", out var folder) ? folder : null;
}
