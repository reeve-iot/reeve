using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.EntityFrameworkCore;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Workloads.Testing;

internal static class HostModuleStore
{
    public static GrantDeploymentConsentStore ConsentStore(ReeveDbContext db) => new(db);

    public static WorkloadInstanceRepository InstanceRepository(ReeveDbContext db)
        => new(WorkloadsTestContext.For(db), new NullWorkloadStatusRealtimeNotifier());

    public static WorkloadsDbContext Context(ReeveDbContext db) => WorkloadsTestContext.For(db);
}
