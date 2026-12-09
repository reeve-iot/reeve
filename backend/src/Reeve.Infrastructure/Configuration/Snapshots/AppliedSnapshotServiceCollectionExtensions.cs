using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.Generations;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Configuration.Snapshots;

public static class AppliedSnapshotServiceCollectionExtensions
{
    public static IServiceCollection AddAppliedSnapshotKernel(this IServiceCollection services)
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(KernelMarker))) return services;
        services.AddSingleton<KernelMarker>();
        services.AddManagedConfigurationReporting();
        services.TryAddSingleton(sp => sp.GetService<IOptions<ClusterOptions>>()?.Value.ReconcileTimeout is { } timeout && timeout > TimeSpan.Zero
            ? new AppliedSnapshotBudget(TimeSpan.FromTicks(Math.Max(timeout.Ticks / 2, TimeSpan.FromSeconds(1).Ticks)))
            : AppliedSnapshotBudget.Default);
        services.TryAddSingleton(AppliedSnapshotPassBudget.Default);
        services.AddSingleton<IHostedService>(AppliedSnapshotRecovery.Create);
        services.TryAddSingleton<AppliedSnapshotSignal>();
        services.TryAddSingleton<IAppliedSnapshotUnmanage>(sp => new AppliedSnapshotUnmanager(sp.GetServices<IAppliedSnapshotUnmanageTarget>(), sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<AppliedSnapshotIssues>(sp => new AppliedSnapshotIssues(sp.GetRequiredService<IManagedConfigurationReporter>()));
        services.TryAddSingleton<IAppliedSnapshotDeclarations>(sp => new AppliedSnapshotDeclarations(sp.GetServices<IAppliedSnapshotDeclaration>()));
        services.TryAddSingleton(AppliedSnapshotCheckSchedule.Default);
        services.TryAddSingleton(sp => new AppliedSnapshotChecker(
            sp.GetServices<IAppliedSnapshotDeclaration>(), sp.GetRequiredService<AppliedSnapshotCheckSchedule>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<AppliedSnapshotChecker>()));
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<AppliedSnapshotChecker>());
        services.TryAddSingleton<IAppliedSnapshotActiveReader, AppliedSnapshotActiveReader>();
        services.TryAddSingleton<AppliedSnapshotUnmanageProgress>();
        return services;
    }

    public static IServiceCollection AddAppliedSnapshotFeature<TConfig>(
        this IServiceCollection services,
        IConfiguration configuration,
        IAppliedSnapshotDescriptor<TConfig> feature,
        Func<IConfiguration, TConfig?> bind,
        Func<IServiceProvider, Func<TConfig?>> versionZero,
        AppliedSnapshotSeeder<TConfig>? seeder = null)
        where TConfig : class =>
        services.AddAppliedSnapshotFeature(configuration, feature, bind, versionZero, seeder is null ? null : _ => seeder);

    public static IServiceCollection AddAppliedSnapshotFeature<TConfig>(
        this IServiceCollection services,
        IConfiguration configuration,
        IAppliedSnapshotDescriptor<TConfig> feature,
        Func<IConfiguration, TConfig?> bind,
        Func<IServiceProvider, Func<TConfig?>> versionZero,
        Func<IServiceProvider, AppliedSnapshotSeeder<TConfig>>? seeder)
        where TConfig : class
    {
        ArgumentNullException.ThrowIfNull(feature);
        ArgumentNullException.ThrowIfNull(bind);
        ArgumentNullException.ThrowIfNull(versionZero);
        services.AddAppliedSnapshotKernel();
        var managed = services.AddManagedSection(configuration, feature.Feature, feature.Section);
        var codec = new AppliedSnapshotCodec<TConfig>(feature, bind);
        services.AddSingleton(codec);
        services.AddKeyedSingleton<IAppliedSnapshotLoader>(feature.Feature, (sp, _) => NewLoader(sp));
        services.AddSingleton<IAppliedSnapshotLoader>(sp => sp.GetRequiredKeyedService<IAppliedSnapshotLoader>(feature.Feature));
        if (seeder is not null && !managed)
            services.AddSingleton<IAppliedSnapshotUnmanageTarget>(sp => new AppliedSnapshotUnmanageTarget<TConfig>(
                feature, codec, sp.GetRequiredService<IDataProtectionProvider>(), sp.GetRequiredService<ISecretResolver>(), sp.GetRequiredService<IKnownSecretRegistry>(),
                sp.GetRequiredService<AppliedSnapshotBudget>(), sp.GetRequiredService<TimeProvider>(), seeder(sp)));
        services.AddSingleton<IFeatureConfig<TConfig>>(sp => new AppliedSnapshotFeatureConfig<TConfig>(
            feature.Feature, managed, () => sp.GetRequiredService<IConfigView<AppliedSnapshotState>>(), () => versionZero(sp)));
        services.AddSingleton<IAppliedSnapshotExecution>(sp => BehaviourOf(sp) is { } behaviour
            ? new AppliedSnapshotExecution<TConfig>(
                feature.Feature, managed ? sp.GetRequiredService<AppliedSnapshotDeclaration<TConfig>>() : null, NewLoader(sp), behaviour,
                sp.GetRequiredService<AppliedSnapshotPassBudget>(), sp.GetRequiredService<TimeProvider>())
            : throw new InvalidOperationException($"The feature '{feature.Feature}' has no judgement."));
        if (!managed) return services;

        services.AddSingleton(new ManagedFeatureKey(feature.Feature, feature.Section));
        services.AddSingleton(sp => new AppliedSnapshotDeclaration<TConfig>(
            feature, codec, configuration, sp.GetRequiredService<ManagedDirectoryState>(), sp.GetRequiredService<IDataProtectionProvider>(),
            sp.GetRequiredService<ISecretResolver>(), sp.GetRequiredService<IKnownSecretRegistry>(), sp.GetRequiredService<AppliedSnapshotIssues>(), sp.GetRequiredService<AppliedSnapshotPassBudget>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger($"Reeve.Managed.{feature.Feature}")));
        services.AddSingleton<IManagedFeatureRuntime>(sp => sp.GetRequiredService<AppliedSnapshotDeclaration<TConfig>>());
        services.AddSingleton<IAppliedSnapshotDeclaration>(sp => sp.GetRequiredService<AppliedSnapshotDeclaration<TConfig>>());
        return services;

        AppliedSnapshotLoader<TConfig> NewLoader(IServiceProvider sp) => new(
            feature, codec, sp.GetRequiredService<IDataProtectionProvider>(), sp.GetRequiredService<ISecretResolver>(),
            sp.GetRequiredService<IKnownSecretRegistry>(), sp.GetRequiredService<AppliedSnapshotBudget>(), sp.GetRequiredService<TimeProvider>(),
            () => BehaviourOf(sp));

        IAppliedSnapshotBehaviour<TConfig>? BehaviourOf(IServiceProvider sp) => feature as IAppliedSnapshotBehaviour<TConfig> ?? sp.GetService<IAppliedSnapshotBehaviour<TConfig>>();
    }

    private sealed class KernelMarker;
}
