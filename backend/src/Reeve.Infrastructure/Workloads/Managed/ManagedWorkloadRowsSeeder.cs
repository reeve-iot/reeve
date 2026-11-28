using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Infrastructure.Workloads.Reconciling;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Workloads.Managed;

public interface IWorkloadRowsSeedSession
{
    Task LockAsync(CancellationToken cancellationToken);

    Task<WorkloadOrchestratorSettings> LoadAsync(CancellationToken cancellationToken);

    Task SaveAsync(WorkloadOrchestratorSettings document, WorkloadSettingsParts parts, CancellationToken cancellationToken);

    Task AnnounceAsync(CancellationToken cancellationToken);
}

public interface IWorkloadRowsSeedSessions
{
    IWorkloadRowsSeedSession Open(ReeveDbContext db);
}

public sealed class ManagedWorkloadRowsSeeder(IWorkloadRowsSeedSessions sessions, ILogger<ManagedWorkloadRowsSeeder> logger)
{
    public async Task SeedProvidersAsync(DeclaredWorkloadProviders declared, ReeveDbContext db, CancellationToken cancellationToken)
    {
        var session = sessions.Open(db);
        await session.LockAsync(cancellationToken).ConfigureAwait(false);
        var stored = await session.LoadAsync(cancellationToken).ConfigureAwait(false);
        await session.SaveAsync(
            stored with { Providers = ManagedWorkloadProjection.Entries(declared) }, WorkloadSettingsParts.Providers, cancellationToken)
            .ConfigureAwait(false);
        foreach (var field in ManagedWorkloadProjection.SecretsNotSet(declared))
        {
            logger.LogWarning(
                "Un-managing the workload providers left the {Field} of the '{Provider}' provider not set, because its secret reference did not resolve on this replica; enter it again in the workload settings.",
                field.Field, field.Provider);
        }

        await session.AnnounceAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SeedSelectionAsync(DeclaredWorkloadOrchestrator declared, ReeveDbContext db, CancellationToken cancellationToken)
    {
        var session = sessions.Open(db);
        await session.LockAsync(cancellationToken).ConfigureAwait(false);
        var stored = await session.LoadAsync(cancellationToken).ConfigureAwait(false);
        var selection = ManagedWorkloadProjection.Selection(declared);
        await session.SaveAsync(
            stored with
            {
                Provider = selection.Provider,
                AllowUnpinnedImages = selection.AllowUnpinnedImages,
                Mirrors = selection.Mirrors,
            },
            WorkloadSettingsParts.Selection, cancellationToken).ConfigureAwait(false);
        await session.AnnounceAsync(cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class EfWorkloadRowsSeedSessions(IServiceProvider services) : IWorkloadRowsSeedSessions
{
    public IWorkloadRowsSeedSession Open(ReeveDbContext db) => new EfWorkloadRowsSeedSession(db, services);
}

internal sealed class EfWorkloadRowsSeedSession : IWorkloadRowsSeedSession
{
    private readonly ReeveDbContext db;
    private readonly IServiceProvider services;
    private readonly WorkloadSettingsStore store;

    public EfWorkloadRowsSeedSession(ReeveDbContext db, IServiceProvider services)
    {
        this.db = db;
        this.services = services;
        store = new WorkloadSettingsStore(
            db,
            new RuntimeSettingsStore(
                db, services.GetRequiredService<RuntimeSettingsEncryptor>(), services.GetRequiredService<IKnownSecretRegistry>(),
                services.GetRequiredService<TimeProvider>()),
            services.GetRequiredService<WorkloadSecretProtection>(),
            services.GetRequiredService<ISystemClock>());
    }

    public Task LockAsync(CancellationToken cancellationToken) => new WorkloadSettingsWriteLock(db).RunAsync(cancellationToken);

    public async Task<WorkloadOrchestratorSettings> LoadAsync(CancellationToken cancellationToken) =>
        await store.LoadAsync(cancellationToken).ConfigureAwait(false) ?? new WorkloadOrchestratorSettings();

    public Task SaveAsync(WorkloadOrchestratorSettings document, WorkloadSettingsParts parts, CancellationToken cancellationToken) =>
        store.SaveAsync(document, parts, cancellationToken);

    public async Task AnnounceAsync(CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IChangeLog>().AppendAsync(
            db.Database.CurrentTransaction!.GetDbTransaction(), [new ChangeEntry(WorkloadSettingsReconciler.Type)], cancellationToken)
            .ConfigureAwait(false);
    }
}
