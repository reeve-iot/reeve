using System.Collections.Concurrent;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;

namespace Reeve.Infrastructure.Workloads;

public sealed class WorkloadManifestParseMemo
{
    private const int MaxReleaseEntries = 256;

    private readonly ConcurrentDictionary<string, BundledEntry> bundled = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(Guid RepositoryId, string Version), ReleaseEntry> releases = new();
    private long parses;

    internal long ParseCount => Interlocked.Read(ref parses);

    public DeploymentManifest? Bundled(string moduleId, string? deploymentJson)
    {
        if (string.IsNullOrWhiteSpace(deploymentJson))
        {
            bundled.TryRemove(moduleId, out _);
            return null;
        }

        if (bundled.TryGetValue(moduleId, out var known)
            && (ReferenceEquals(known.Json, deploymentJson) || string.Equals(known.Json, deploymentJson, StringComparison.Ordinal)))
            return known.Manifest;

        Interlocked.Increment(ref parses);
        var manifest = BundledDeploymentManifestReader.Parse(deploymentJson, ReeveManifestExtensionValidator.Registered);
        bundled[moduleId] = new BundledEntry(deploymentJson, manifest);
        return manifest;
    }

    internal ReleaseParse Release(Guid repositoryId, string version, string manifestJson)
    {
        var key = (repositoryId, version);
        if (releases.TryGetValue(key, out var known) && string.Equals(known.Json, manifestJson, StringComparison.Ordinal))
            return known.Parse;

        Interlocked.Increment(ref parses);
        var parse = ParseRelease(manifestJson);
        if (parse.Outcome is not (ReleaseOutcome.Absent or ReleaseOutcome.Declared))
            return parse;

        if (releases.Count >= MaxReleaseEntries)
            releases.Clear();
        releases[key] = new ReleaseEntry(manifestJson, parse);
        return parse;
    }

    internal void ForgetRelease(Guid repositoryId, string version) => releases.TryRemove((repositoryId, version), out _);

    private static ReleaseParse ParseRelease(string manifestJson)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(manifestJson);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object
                || !root.TryGetProperty("deployment", out var deploymentElement))
                return new ReleaseParse(ReleaseOutcome.Absent, null, 0, null);

            var deployment = DeploymentManifestParser.Parse(
                deploymentElement, ReeveManifestExtensionValidator.Registered, out var errors);
            return errors.Count == 0 && deployment is not null && deployment.Workloads.Count > 0
                ? new ReleaseParse(ReleaseOutcome.Declared, deployment, 0, null)
                : new ReleaseParse(ReleaseOutcome.Refused, null, errors.Count, null);
        }
        catch (System.Text.Json.JsonException exception)
        {
            return new ReleaseParse(ReleaseOutcome.Unparseable, null, 0, exception);
        }
    }

    private sealed record BundledEntry(string Json, DeploymentManifest? Manifest);
    private sealed record ReleaseEntry(string Json, ReleaseParse Parse);

    internal enum ReleaseOutcome { Absent, Declared, Refused, Unparseable }

    internal sealed record ReleaseParse(
        ReleaseOutcome Outcome, DeploymentManifest? Manifest, int ErrorCount, System.Text.Json.JsonException? Failure);
}
