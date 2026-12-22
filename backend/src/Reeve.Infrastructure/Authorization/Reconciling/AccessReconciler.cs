using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Domain.Authorization;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Authorization.Reconciling;

public sealed class AccessReconciler(
    ReconcileDbContextFactory contexts,
    IAdminPermissionRecheckNotifier recheck,
    DeviceAccessChangeSource changes) : IReconciler
{
    public const string Type = "access";

    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var db = contexts.Create(context);
        return ResultOf(AccessState.Build(await AccessStateLoader.LoadAsync(db, cancellationToken)));
    }

    internal ReconcileResult ResultOf(AccessState state) => new(state)
    {
        Deferred = (_, _) =>
        {
            recheck.Request();
            changes.Raise();
            return Task.CompletedTask;
        },
    };
}
