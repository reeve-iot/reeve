using Reeve.Application.Authorization;
using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads;

public sealed class WorkloadActorAccessor : IWorkloadActorAccessor
{
    private readonly ICurrentUserAccessor currentUser;

    public WorkloadActorAccessor(ICurrentUserAccessor currentUser) => this.currentUser = currentUser;

    public Guid? ActorUserId => currentUser.UserId;
}
