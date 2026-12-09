using System.Collections.Concurrent;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Observability;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

internal sealed class AppliedSnapshotView : IConfigView<AppliedSnapshotState>
{
    public AppliedSnapshotState? State { get; set; } = new(new Dictionary<string, InstalledSnapshot>());

    public AppliedSnapshotState? TryGet() => State;
}

internal sealed class AppliedSnapshotResolver : ISecretResolver
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Hanging { get; } = new(StringComparer.Ordinal);

    public SemaphoreSlim Entered { get; } = new(0);

    public HashSet<string> Stuck { get; } = new(StringComparer.Ordinal);

    public SemaphoreSlim Resolved { get; } = new(0);

    private readonly TaskCompletionSource unstick = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Unstick() => unstick.TrySetResult();

    public ConcurrentQueue<CancellationToken> HangingTokens { get; } = new();

    private int inFlight;

    public int InFlight => Volatile.Read(ref inFlight);

    public Task<SecretValue> ResolveAsync(string reference, CancellationToken cancellationToken = default) =>
        ResolveUncachedAsync(reference, cancellationToken);

    public async Task<SecretValue> ResolveUncachedAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (Hanging.Contains(reference))
        {
            Interlocked.Increment(ref inFlight);
            HangingTokens.Enqueue(cancellationToken);
            Entered.Release();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }

        if (Stuck.Contains(reference))
        {
            Entered.Release();
            await unstick.Task;
        }

        if (Values.TryGetValue(reference, out var resolved))
        {
            Resolved.Release();
            return new SecretValue(resolved);
        }

        throw new SecretProviderException(SecretProviderFailureKind.NotFound, "The secret was not found.");
    }
}

internal sealed class AppliedSnapshotHarness : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("reeve-snapshot-").FullName;
    private readonly string secretDirectory = Directory.CreateTempSubdirectory("reeve-snapshot-secrets-").FullName;

    public FakeTimeProvider Time { get; } = new();

    public TimeSpan Budget { get; set; } = TimeSpan.FromSeconds(5);

    public AppliedSnapshotCheckSchedule Schedule { get; set; } = AppliedSnapshotCheckSchedule.Default;

    public ConfigurationManager Configuration { get; } = new();

    public AppliedSnapshotView View { get; } = new();

    public AppliedSnapshotResolver Resolver { get; } = new();

    public IDataProtectionProvider Protection { get; set; } = new EphemeralDataProtectionProvider();

    public AppliedSnapshotTestFeature Feature { get; private set; } = new();

    public ServiceProvider? Provider { get; private set; }

    public ManagedDirectoryState State { get; private set; } = ManagedDirectoryState.None;

    public AppliedSnapshotDeclaration<AppliedSnapshotTestConfig> Declaration =>
        Provider!.GetRequiredService<AppliedSnapshotDeclaration<AppliedSnapshotTestConfig>>();

    public IFeatureConfig<AppliedSnapshotTestConfig> Config => Provider!.GetRequiredService<IFeatureConfig<AppliedSnapshotTestConfig>>();

    public AppliedSnapshotChecker Checker => Provider!.GetRequiredService<AppliedSnapshotChecker>();

    public IAppliedSnapshotDeclarations Declarations => Provider!.GetRequiredService<IAppliedSnapshotDeclarations>();

    public ManagedConfigurationReporter Reporter => Provider!.GetRequiredService<ManagedConfigurationReporter>();

    public KnownSecretRegistry Secrets => Provider!.GetRequiredService<KnownSecretRegistry>();

    public string Declare(string section, string file = "declaration.json")
    {
        File.WriteAllText(Path.Combine(directory, file), $$"""{ "Managed": { "{{AppliedSnapshotTestFeature.SectionName}}": {{section}} } }""");
        return file;
    }

    public void Remove(string file = "declaration.json") => File.Delete(Path.Combine(directory, file));

    public void ChangeUnrelatedSetting(string value) =>
        File.WriteAllText(Path.Combine(directory, "unrelated.json"), $$"""{ "Unrelated": { "Setting": "{{value}}" } }""");

    public string SecretFile(string name, string contents)
    {
        var path = Path.Combine(secretDirectory, name);
        File.WriteAllText(path, contents);
        return path;
    }

    public void Poll() => Time.Advance(ManagedDirectoryConfiguration.PollInterval);

    public void Boot(AppliedSnapshotTestFeature? feature = null)
    {
        Feature = feature ?? new AppliedSnapshotTestFeature();
        Configuration["Managed:Directory"] = directory;
        State = Configuration.AddManagedDirectory(Time);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton(State);
        services.AddSingleton(Protection);
        services.AddSingleton(new KnownSecretRegistry(8, null, 20_000, Time));
        services.AddSingleton(new AppliedSnapshotBudget(Budget));
        services.AddSingleton(Schedule);
        services.AddSingleton<IKnownSecretRegistry>(sp => sp.GetRequiredService<KnownSecretRegistry>());
        services.AddSingleton<ISecretResolver>(Resolver);
        services.AddSingleton<IConfigView<AppliedSnapshotState>>(View);
        services.AddAppliedSnapshotKernel();
        services.AddAppliedSnapshotFeature(Configuration, Feature, c => c.Get<AppliedSnapshotTestConfig>(), _ => () => AppliedSnapshotTestFeature.VersionZero);
        Provider = services.BuildServiceProvider();
    }

    public Task ValidateAsync() => StartupOptionsValidation.ValidateAsync(Provider!);

    public Task CheckAsync() => Checker.CheckAsync(CancellationToken.None);

    public async Task<DeclaredSnapshotStatus?> StatusAsync()
    {
        await CheckAsync();
        return Declarations.Current().SingleOrDefault(status => status.Feature == AppliedSnapshotTestFeature.Key);
    }

    public void Dispose()
    {
        Provider?.Dispose();
        Configuration.Dispose();
        try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        try { Directory.Delete(secretDirectory, recursive: true); } catch (IOException) { }
    }
}
