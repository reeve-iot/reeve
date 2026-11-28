using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins.OAuth;

public sealed class OAuthReauthAlert(
    IPluginIssueRegistryFactory registries,
    IServiceScopeFactory scopeFactory,
    ILogger<OAuthReauthAlert> logger)
{
    public const string Code = "oauth.reauth_required";

    private readonly ConcurrentDictionary<Guid, byte> unraised = new();

    public async Task RaiseAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        try
        {
            await registries.Create(pluginInstanceId).RaiseIssueAsync(new IssueReport
            {
                Code = Code,
                Severity = IssueSeverity.Error,
                Message = "The provider no longer accepts this integration's sign-in, so it cannot reach the provider until someone signs in again.",
                FixHint = "On the Plugins page, choose **Edit configuration** on this instance and sign in to the provider again. " +
                    "If the plugin offers no Edit configuration, remove the instance and add it again.",
            }, cancellationToken).ConfigureAwait(false);
            unraised.TryRemove(pluginInstanceId, out _);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            unraised[pluginInstanceId] = 0;
            logger.LogWarning(ex, "The re-authorisation alert of plugin instance {InstanceId} was not raised; the next refresh pass tries again.", pluginInstanceId);
        }
    }

    public async Task RaiseOutstandingAsync(CancellationToken cancellationToken)
    {
        if (unraised.IsEmpty) return;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        foreach (var pluginInstanceId in unraised.Keys)
        {
            var stillFlagged = await db.PluginInstances.AnyAsync(p => p.Id == pluginInstanceId && p.RequiresReauth, cancellationToken)
                .ConfigureAwait(false);
            if (stillFlagged)
            {
                await RaiseAsync(pluginInstanceId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                unraised.TryRemove(pluginInstanceId, out _);
            }
        }
    }

    public async Task ClearAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        try
        {
            unraised.TryRemove(pluginInstanceId, out _);
            await registries.Create(pluginInstanceId).ClearIssueAsync(Code, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The re-authorisation alert of plugin instance {InstanceId} was not cleared.", pluginInstanceId);
        }
    }

    public async Task ReauthorisedAsync(Guid pluginInstanceId, Guid userId, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var instance = await db.PluginInstances.FirstOrDefaultAsync(p => p.Id == pluginInstanceId, cancellationToken).ConfigureAwait(false);
            if (instance is { RequiresReauth: true })
            {
                instance.SetRequiresReauth(false, DateTimeOffset.UtcNow);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await scope.ServiceProvider.GetRequiredService<IAuditWriter>().WriteAsync(new AuditEntry(userId,
                    "plugin.oauth.reauth_cleared", "PluginInstance", pluginInstanceId, new { reason = "reauthorised" }),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The re-authentication flag of plugin instance {InstanceId} was not cleared; its next successful refresh clears it.", pluginInstanceId);
        }

        await ClearAsync(pluginInstanceId, cancellationToken).ConfigureAwait(false);
    }
}
