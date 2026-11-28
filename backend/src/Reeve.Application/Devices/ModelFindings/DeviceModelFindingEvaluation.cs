namespace Reeve.Application.Devices.ModelFindings;

public sealed record DeviceModelReferenceKey(string ObjectType, Guid ObjectId, string Reference);

public enum ScanScope { Complete, References, ReferencesAndOpenFindings }

public sealed record DeviceModelFindingEvaluation(
    IReadOnlySet<DeviceModelReferenceKey> EvaluatedReferences,
    IReadOnlyList<DeviceModelFindingProposal> Findings,
    ScanScope Scope,
    string? ObjectType = null,
    Guid? ObjectId = null,
    bool KeepExistingSeverity = false);
