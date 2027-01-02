using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Alerts.Following;

internal sealed class DeploymentAlertsAtStart(IServiceScopeFactory scopes, IBusinessEvents events)
{
    public async Task AskAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        events.Raise(db, new HomeLocationChanged());
        events.Raise(db, new PluginTypeChanged(WorkflowScriptingSwitch.ScriptPluginTypeId));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
