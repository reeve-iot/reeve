using Microsoft.Extensions.Caching.Memory;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.Authentication.Reconciling;

public sealed class OidcReconciler(
    ReconcileDbContextFactory contexts,
    IMemoryCache cache,
    OidcSettingsResolver resolver) : IReconciler
{
    public const string Type = "oidc";
    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var db = contexts.Create(context);
        var stored = await SignInConfigGroup.LoadAsync(db, cancellationToken);
        return ResultOf(SignInConfigGroup.Build(stored, resolver), context.Previous as OidcConfig);
    }

    internal ReconcileResult ResultOf(OidcConfig state, OidcConfig? previous) => new(state)
    {
        Deferred = (_, _) =>
        {
            foreach (var address in SignInConfigGroup.ChangedAddresses(previous, state))
                OidcBackchannelClient.ForgetConfiguration(cache, address);
            return Task.CompletedTask;
        },
    };
}
