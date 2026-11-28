namespace Reeve.Contracts.Devices;

public sealed record MergeSuggestionDto(
    Guid Id,
    Guid LeftLogicalDeviceId,
    Guid RightLogicalDeviceId,
    MergeMatchKind MatchKind,
    string MatchValue,
    bool Dismissed);
