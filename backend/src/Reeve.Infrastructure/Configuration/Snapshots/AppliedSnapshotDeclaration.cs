using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Configuration.Snapshots;

internal sealed record AppliedSnapshotCandidate(string Feature, string Sha, int SchemaVersion, Func<string> Seal)
{
    public AppliedSnapshotCandidate(string feature, string sha, int schemaVersion, string document)
        : this(feature, sha, schemaVersion, () => document)
    {
    }

    public string Document => Seal();

    public AppliedSnapshotCandidate Sealed() => new(Feature, Sha, SchemaVersion, Document);
}

internal sealed record AppliedSnapshotCheck(string Sha, IReadOnlyList<UnresolvedSnapshotReference> Unresolved, DateTimeOffset CheckedAt);

internal interface IAppliedSnapshotDeclaration
{
    string Feature { get; }

    event Action? Changed;

    string? CandidateSha { get; }

    Task CheckAsync(CancellationToken deadline, CancellationToken abandon, CancellationToken cancellationToken);

    DeclaredSnapshotStatus Status();
}

internal sealed class AppliedSnapshotDeclaration<TConfig>(
    IAppliedSnapshotDescriptor<TConfig> feature,
    AppliedSnapshotCodec<TConfig> codec,
    IConfiguration configuration,
    ManagedDirectoryState directory,
    IDataProtectionProvider protection,
    ISecretResolver resolver,
    IKnownSecretRegistry registry,
    AppliedSnapshotIssues issues,
    AppliedSnapshotPassBudget budget,
    TimeProvider time,
    ILogger logger) : IManagedFeatureRuntime, IAppliedSnapshotDeclaration, IDisposable
    where TConfig : class
{
    private const string NotChecked = "The references of the declaration have not been checked yet";

    private readonly object gate = new();
    private readonly IDataProtector protector = protection.CreateProtector(feature.DataProtectionPurpose);
    private volatile State state = State.Unevaluated;
    private volatile AppliedSnapshotCheck? check;
    private long newestCheck;
    private IDisposable? registration;
    private bool started;

    public event Action? Changed;

    public string Feature { get; } = feature.Feature;

    public AppliedSnapshotCandidate? Candidate => state.Candidate;

    public void Start()
    {
        lock (gate)
        {
            if (started) return;
            started = true;
            registration = ChangeToken.OnChange(configuration.GetReloadToken, OnChanged);
            Evaluate();
        }
    }

    public void Dispose()
    {
        lock (gate) registration?.Dispose();
    }

    public string? CandidateSha => state.Candidate?.Sha;

    public async Task CheckAsync(CancellationToken deadline, CancellationToken abandon, CancellationToken cancellationToken)
    {
        var ticket = Interlocked.Increment(ref newestCheck);
        var current = state;
        if (current.Candidate is not { } candidate || current.Declared?.Tree is not { } tree) return;
        using var abandonment = abandon.Register(() =>
        {
            lock (gate)
            {
                if (Interlocked.Read(ref newestCheck) == ticket) check = null;
            }
        });
        var material = await codec.MaterialiseAsync(tree, resolver, registry, AppliedSnapshotJson.DeclaredRole, deadline, cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            if (Interlocked.Read(ref newestCheck) == ticket) check = new AppliedSnapshotCheck(candidate.Sha, material.Unresolved, time.GetUtcNow());
        }
    }

    public async Task<AppliedSnapshotMaterial<TConfig>?> ResolveAsync(AppliedSnapshotCandidate candidate, CancellationToken cancellationToken)
    {
        var current = state;
        if (current.Candidate is not { } held || !string.Equals(held.Sha, candidate.Sha, StringComparison.Ordinal) || current.Declared?.Tree is not { } tree) return null;
        using var deadline = new CancellationTokenSource(budget.Resolution, time);
        return await codec.MaterialiseAsync(tree, resolver, registry, AppliedSnapshotJson.DeclaredRole, deadline.Token, cancellationToken).ConfigureAwait(false);
    }

    public DeclaredSnapshotStatus Status()
    {
        var current = state;
        if (current.Candidate is not { } candidate) return new DeclaredSnapshotStatus(Feature, null, current.Error, []);
        return check is { } done && string.Equals(done.Sha, candidate.Sha, StringComparison.Ordinal)
            ? new DeclaredSnapshotStatus(Feature, candidate.Sha, null, done.Unresolved)
            : new DeclaredSnapshotStatus(Feature, null, NotChecked, []);
    }

    private void OnChanged()
    {
        lock (gate)
        {
            if (!started) return;
            Evaluate();
        }
    }

    private void Evaluate()
    {
        State next;
        try
        {
            next = Read();
        }
        catch (Exception exception)
        {
            logger.LogWarning("The section {Section} could not be evaluated ({ExceptionType}).", ManagedSections.PathOf(feature.Section), exception.GetType().Name);
            next = State.Failed($"The section {ManagedSections.PathOf(feature.Section)} could not be evaluated.");
        }

        var previous = state;
        state = next;
        issues.Set(Feature, AppliedSnapshotIssueSource.Declaration, next.Error);
        if (!string.Equals(previous.Candidate?.Sha, next.Candidate?.Sha, StringComparison.Ordinal)) Changed?.Invoke();
    }

    private State Read()
    {
        var path = ManagedSections.PathOf(feature.Section);
        if (directory.Fault is { } fault) return State.Failed(fault);
        var snapshot = ManagedSections.Snapshot(configuration, feature.Section);
        if (!snapshot.Present) return State.Failed(DeclaredSnapshotStatus.DeclarationMissing);
        var declared = codec.Declare(snapshot.Section, path);
        if (declared.Problems.Count > 0) return State.Failed(ManagedSections.Summarise(declared.Problems));
        var candidate = new AppliedSnapshotCandidate(Feature, declared.Sha!, codec.SchemaVersion, () => codec.StoredDocument(declared, protector));
        return new State(candidate, declared, null);
    }

    private sealed record State(AppliedSnapshotCandidate? Candidate, AppliedSnapshotDeclared? Declared, string? Error)
    {
        public static State Unevaluated { get; } = new(null, null, null);

        public static State Failed(string error) => new(null, null, error);
    }
}
