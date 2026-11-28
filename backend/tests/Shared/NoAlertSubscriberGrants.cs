using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

internal sealed class NoAlertSubscriberGrants : IAlertSubscriberGrants
{
    public static readonly NoAlertSubscriberGrants Instance = new();

    public IReadOnlyList<AlertSubscriberGrant> SubscriberGrants() => [];

    public Task<AlertSubscriberRebuild> RebuildForGrantAsync(
        AlertSubscriberGrant seen, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("no alert subscriber is built on this replica");
}
