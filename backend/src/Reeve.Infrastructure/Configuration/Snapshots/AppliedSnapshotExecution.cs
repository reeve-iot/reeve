using Reeve.Application.Configuration.Snapshots;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal interface IAppliedSnapshotExecution
{
    string Feature { get; }

    AppliedSnapshotCandidate? Candidate { get; }

    Task<AppliedSnapshotVerdict> JudgeAsync(AppliedSnapshotCandidate candidate, CancellationToken cancellationToken);

    Task RunEffectsAsync(AppliedSnapshotVersionRecord activated, CancellationToken cancellationToken);
}

internal sealed class AppliedSnapshotExecution<TConfig>(
    string feature,
    AppliedSnapshotDeclaration<TConfig>? declaration,
    IAppliedSnapshotLoader loader,
    IAppliedSnapshotBehaviour<TConfig> behaviour,
    AppliedSnapshotPassBudget budget,
    TimeProvider time) : IAppliedSnapshotExecution
    where TConfig : class
{
    public const string UnresolvedCode = "references_unresolved";

    public const string DeclarationChangedCode = "declaration_changed";

    public string Feature { get; } = feature;

    public AppliedSnapshotCandidate? Candidate => declaration?.Candidate;

    public async Task<AppliedSnapshotVerdict> JudgeAsync(AppliedSnapshotCandidate candidate, CancellationToken cancellationToken)
    {
        var held = declaration ?? throw new InvalidOperationException($"The feature '{Feature}' has no declaration to judge.");
        var material = await held.ResolveAsync(candidate, cancellationToken).ConfigureAwait(false);
        if (material is null)
            return AppliedSnapshotVerdict.Pending(DeclarationChangedCode, "The declaration of this replica changed while the pass ran; the next pass judges the new one.");
        if (material.Config is { } config) return await behaviour.JudgeAsync(config, cancellationToken).ConfigureAwait(false);
        return AppliedSnapshotVerdict.Pending(UnresolvedCode, material.Problem ?? "A reference of the declaration does not resolve on this replica.");
    }

    public async Task RunEffectsAsync(AppliedSnapshotVersionRecord activated, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(budget.Resolution, time);
        var installed = await loader.LoadAsync(activated.Version, activated.Sha, activated.Document, deadline.Token, cancellationToken).ConfigureAwait(false);
        if (installed.Record is TConfig record)
        {
            await behaviour.RunActivationEffectsAsync(record, new AppliedSnapshotVersionIdentity(activated.Version, activated.Sha), cancellationToken).ConfigureAwait(false);
            return;
        }

        var why = installed.Problem
            ?? (installed.Unresolved.Count > 0
                ? "cannot resolve " + string.Join(", ", installed.Unresolved.Select(item => $"{item.Field} ({item.Reference})"))
                : "the record is not available");
        throw new AppliedSnapshotEffectsException($"The activated version {activated.Version} cannot be read on this replica: {why}.");
    }
}

public sealed class AppliedSnapshotEffectsException(string message) : Exception(message);
