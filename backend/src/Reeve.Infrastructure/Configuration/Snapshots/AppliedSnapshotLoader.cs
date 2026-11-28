using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.Secrets;

namespace Reeve.Infrastructure.Configuration.Snapshots;

public interface IAppliedSnapshotLoader
{
    string Feature { get; }

    Task<InstalledSnapshot> LoadAsync(int version, string sha, string document, CancellationToken cancellationToken);

    Task<InstalledSnapshot> LoadAsync(int version, string sha, string document, CancellationToken deadline, CancellationToken cancellationToken);

    Task ChangedAsync(InstalledSnapshot installed, CancellationToken cancellationToken);
}

internal sealed class AppliedSnapshotLoader<TConfig>(
    IAppliedSnapshotDescriptor<TConfig> feature,
    AppliedSnapshotCodec<TConfig> codec,
    IDataProtectionProvider protection,
    ISecretResolver resolver,
    IKnownSecretRegistry registry,
    AppliedSnapshotBudget budget,
    TimeProvider time,
    Func<IAppliedSnapshotBehaviour<TConfig>?>? behaviour = null) : IAppliedSnapshotLoader
    where TConfig : class
{
    private readonly IDataProtector protector = protection.CreateProtector(feature.DataProtectionPurpose);

    public string Feature { get; } = feature.Feature;

    public Task ChangedAsync(InstalledSnapshot installed, CancellationToken cancellationToken) =>
        installed.Record is TConfig config && behaviour?.Invoke() is { } target ? target.ChangedAsync(config, cancellationToken) : Task.CompletedTask;

    public async Task<InstalledSnapshot> LoadAsync(int version, string sha, string document, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(budget.Resolution, time);
        return await LoadAsync(version, sha, document, deadline.Token, cancellationToken).ConfigureAwait(false);
    }

    public async Task<InstalledSnapshot> LoadAsync(int version, string sha, string document, CancellationToken deadline, CancellationToken cancellationToken)
    {
        InstalledSnapshot Unserved(string problem) => new(Feature, version, sha, null, [], problem);

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(document) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return Unserved("The stored document is not valid JSON");
        }

        if (root?[AppliedSnapshotJson.ConfigKey] is not JsonObject config || root[AppliedSnapshotJson.SchemaKey] is not JsonValue schemaNode
            || !schemaNode.TryGetValue<int>(out var schema))
            return Unserved("The stored document has no configuration or schema version");
        if (schema > codec.SchemaVersion)
            return Unserved($"The snapshot was written under schema {schema}; this build reads up to {codec.SchemaVersion}");
        if (codec.Unprotect(config, protector) is { } problem) return Unserved(problem);

        var material = await codec.MaterialiseAsync(config, resolver, registry, AppliedSnapshotJson.ActiveRole, deadline, cancellationToken).ConfigureAwait(false);
        return new InstalledSnapshot(Feature, version, sha, material.Config, material.Unresolved, material.Problem);
    }
}
