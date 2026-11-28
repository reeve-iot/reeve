namespace Reeve.Application.Configuration.Snapshots;

public interface IAppliedSnapshotDescriptor<TConfig>
    where TConfig : class
{
    string Feature { get; }

    string Section { get; }

    int SchemaVersion { get; }

    IReadOnlyList<string> SecretFields { get; }

    string DataProtectionPurpose { get; }

    IReadOnlyList<string> Validate(TConfig declared);
}

public interface IAppliedSnapshotBehaviour<TConfig>
    where TConfig : class
{
    Task<AppliedSnapshotVerdict> JudgeAsync(TConfig candidate, CancellationToken cancellationToken);

    Task RunActivationEffectsAsync(TConfig activated, AppliedSnapshotVersionIdentity activation, CancellationToken cancellationToken);

    Task ChangedAsync(TConfig installed, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed record AppliedSnapshotVersionIdentity(int Version, string Sha);

public interface IAppliedSnapshotFeature<TConfig> : IAppliedSnapshotDescriptor<TConfig>, IAppliedSnapshotBehaviour<TConfig>
    where TConfig : class;
