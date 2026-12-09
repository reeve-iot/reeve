using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Observability;

namespace Reeve.Infrastructure.IntegrationTests.AppliedSnapshots;

internal sealed class AppliedSnapshotResolver : ISecretResolver
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Hanging { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Unavailable { get; } = new(StringComparer.Ordinal);

    public SemaphoreSlim Entered { get; } = new(0);

    public Task<SecretValue> ResolveAsync(string reference, CancellationToken cancellationToken = default) =>
        ResolveUncachedAsync(reference, cancellationToken);

    public async Task<SecretValue> ResolveUncachedAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (Hanging.Contains(reference))
        {
            Entered.Release();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        if (Unavailable.Contains(reference))
            throw new SecretProviderException(SecretProviderFailureKind.Unavailable, "The secret source did not answer.");

        return Values.TryGetValue(reference, out var value)
            ? new SecretValue(value)
            : throw new SecretProviderException(SecretProviderFailureKind.NotFound, "The secret was not found.");
    }
}

internal sealed class AppliedSnapshotWorld : IDisposable
{
    private readonly List<string> files = [];

    public AppliedSnapshotResolver Resolver { get; } = new();

    public AppliedSnapshotTestFeature Feature { get; } = new();

    public FakeTimeProvider Time { get; } = new();

    public KnownSecretRegistry Secrets { get; } = new();

    public string SecretFile(string contents)
    {
        var path = Path.Combine(Path.GetTempPath(), $"reeve-snapshot-secret-{Guid.NewGuid():N}");
        File.WriteAllText(path, contents);
        files.Add(path);
        return path;
    }

    public async Task<AppliedSnapshotCandidate> CandidateAsync(params (string Key, string? Value)[] section)
    {
        await using var services = Build(section);
        await StartupOptionsValidation.ValidateAsync(services);
        return services.GetRequiredService<AppliedSnapshotDeclaration<AppliedSnapshotTestConfig>>().Candidate
            ?? throw new InvalidOperationException("The declaration is not valid.");
    }

    public IReadOnlyList<IAppliedSnapshotLoader> Loaders()
    {
        var services = Build([("Name", "unused")]);
        return services.GetServices<IAppliedSnapshotLoader>().ToArray();
    }

    public IReadOnlyList<IAppliedSnapshotUnmanageTarget> UnmanageTargets(AppliedSnapshotSeeder<AppliedSnapshotTestConfig> seeder)
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton(ManagedDirectoryState.None);
        services.AddSingleton(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton<IKnownSecretRegistry>(Secrets);
        services.AddSingleton<ISecretResolver>(Resolver);
        services.AddSingleton<IConfigView<AppliedSnapshotState>>(new NoSnapshotView());
        services.AddAppliedSnapshotKernel();
        services.AddAppliedSnapshotFeature(configuration, Feature, c => c.Get<AppliedSnapshotTestConfig>(), _ => () => AppliedSnapshotTestFeature.VersionZero, seeder);
        return services.BuildServiceProvider().GetServices<IAppliedSnapshotUnmanageTarget>().ToArray();
    }

    public IAppliedSnapshotActiveReader ActiveReader(string databaseName)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton(new AppliedSnapshotBudget(TimeSpan.FromSeconds(7)));
        services.AddSingleton(ManagedDirectoryState.None);
        services.AddSingleton(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton<IKnownSecretRegistry>(Secrets);
        services.AddSingleton<ISecretResolver>(Resolver);
        services.AddSingleton<IConfigView<AppliedSnapshotState>>(new NoSnapshotView());
        services.AddScoped(_ => TestDbContextFactory.Create(databaseName, ensureFresh: false));
        services.AddAppliedSnapshotKernel();
        services.AddAppliedSnapshotFeature(new ConfigurationBuilder().Build(), Feature, c => c.Get<AppliedSnapshotTestConfig>(), _ => () => AppliedSnapshotTestFeature.VersionZero);
        return services.BuildServiceProvider().GetRequiredService<IAppliedSnapshotActiveReader>();
    }

    public IAppliedSnapshotExecution Execution(bool managed)
    {
        var configuration = managed
            ? new ConfigurationBuilder().AddInMemoryCollection([new KeyValuePair<string, string?>($"Managed:{AppliedSnapshotTestFeature.SectionName}:Name", "unused")]).Build()
            : new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton(new AppliedSnapshotBudget(TimeSpan.FromSeconds(7)));
        services.AddSingleton(ManagedDirectoryState.None);
        services.AddSingleton(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton<IKnownSecretRegistry>(Secrets);
        services.AddSingleton<ISecretResolver>(Resolver);
        services.AddSingleton<IConfigView<AppliedSnapshotState>>(new NoSnapshotView());
        services.AddAppliedSnapshotKernel();
        services.AddAppliedSnapshotFeature(configuration, Feature, c => c.Get<AppliedSnapshotTestConfig>(), _ => () => AppliedSnapshotTestFeature.VersionZero);
        return services.BuildServiceProvider().GetServices<IAppliedSnapshotExecution>().Single();
    }

    private ServiceProvider Build((string Key, string? Value)[] section)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(section.Select(pair =>
                new KeyValuePair<string, string?>($"Managed:{AppliedSnapshotTestFeature.SectionName}:{pair.Key}", pair.Value)))
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton(new AppliedSnapshotBudget(TimeSpan.FromSeconds(7)));
        services.AddSingleton(ManagedDirectoryState.None);
        services.AddSingleton(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton<IKnownSecretRegistry>(Secrets);
        services.AddSingleton<ISecretResolver>(Resolver);
        services.AddSingleton<IConfigView<AppliedSnapshotState>>(new NoSnapshotView());
        services.AddAppliedSnapshotKernel();
        services.AddAppliedSnapshotFeature(configuration, Feature, c => c.Get<AppliedSnapshotTestConfig>(), _ => () => AppliedSnapshotTestFeature.VersionZero);
        return services.BuildServiceProvider();
    }

    public void Dispose()
    {
        foreach (var file in files)
        {
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    private sealed class NoSnapshotView : IConfigView<AppliedSnapshotState>
    {
        public AppliedSnapshotState? TryGet() => null;
    }
}
