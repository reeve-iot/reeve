using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Domain.Authorization;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Authorization.Reconciling;

public sealed class AccessReconciler(
    ReconcileDbContextFactory contexts,
    IAdminPermissionRecheckNotifier recheck,
    DeviceAccessChangeSource changes,
    ILogger<AccessReconciler> logger) : IReconciler
{
    public const string Type = "access";

    private long builds;

    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var db = contexts.Create(context);
        return ResultOf(await BuildAsync(async () => await AccessStateLoader.LoadAsync(db, cancellationToken)));
    }

    internal async Task<AccessState> BuildAsync(Func<Task<AccessRows>> load)
    {
        var version = Interlocked.Increment(ref builds);
        return AccessState.Build(await load(), version);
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
