using Reeve.Application.Configuration.Snapshots;

namespace Reeve.Tests.Shared;

internal sealed class AppliedSnapshotTestConfig
{
    public string? Name { get; init; }

    public int? Limit { get; init; }

    public string? Token { get; init; }

    public List<AppliedSnapshotTestEndpoint>? Endpoints { get; init; }
}

internal sealed class AppliedSnapshotTestEndpoint
{
    public string? Url { get; init; }

    public string? Password { get; init; }
}

internal sealed class AppliedSnapshotTestFeature : IAppliedSnapshotFeature<AppliedSnapshotTestConfig>
{
    public const string Key = "snapshot-test";

    public const string SectionName = "SnapshotTest";

    public static AppliedSnapshotTestConfig VersionZero { get; } = new() { Name = "rows", Limit = 1 };

    private int effectsRun;

    public string Feature => Key;

    public string Section => SectionName;

    public string DataProtectionPurpose => "Reeve.Tests.SnapshotTest.Secrets.v1";

    public int SchemaVersion { get; init; } = 1;

    public IReadOnlyList<string> SecretFields { get; } = ["Token", "Endpoints:*:Password"];

    public Func<AppliedSnapshotTestConfig, AppliedSnapshotVerdict>? Judge { get; set; }

    public int EffectsRun => Volatile.Read(ref effectsRun);

    public List<string?> Changes { get; } = [];

    public Func<AppliedSnapshotTestConfig, Task>? OnChanged { get; set; }

    public async Task ChangedAsync(AppliedSnapshotTestConfig installed, CancellationToken cancellationToken)
    {
        lock (Changes) Changes.Add(installed.Name);
        if (OnChanged is { } hook) await hook(installed);
    }

    public IReadOnlyList<string> Validate(AppliedSnapshotTestConfig declared)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(declared.Name)) problems.Add("Name is required");
        if (declared.Limit is <= 0) problems.Add("Limit must be positive");
        return problems;
    }

    public Task<AppliedSnapshotVerdict> JudgeAsync(AppliedSnapshotTestConfig candidate, CancellationToken cancellationToken) =>
        Task.FromResult(Judge?.Invoke(candidate) ?? AppliedSnapshotVerdict.Applicable);

    public List<AppliedSnapshotTestConfig> EffectsConfigs { get; } = [];

    public Task RunActivationEffectsAsync(AppliedSnapshotTestConfig activated, AppliedSnapshotVersionIdentity activation, CancellationToken cancellationToken)
    {
        lock (EffectsConfigs) EffectsConfigs.Add(activated);
        Interlocked.Increment(ref effectsRun);
        return Task.CompletedTask;
    }
}
