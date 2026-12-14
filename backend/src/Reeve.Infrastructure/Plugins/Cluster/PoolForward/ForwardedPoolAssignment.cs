using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class ForwardedPoolAssignment(IServiceScopeFactory scopes) : IPoolTypeOperation
{
    public string Name => PoolTypeForwardOperations.PoolAssign;

    public async Task<JsonElement> RunAsync(PoolTypeForwardRequest request, CancellationToken cancellationToken)
    {
        var assignment = PoolTypeForwardWire.ReadAssignRequest(request.Body);
        await using var scope = scopes.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<PluginPoolService>();
        try
        {
            await service.AssignHereAsync(assignment.ActorUserId, request.PluginTypeId, request.PoolId, assignment.Caller, cancellationToken).ConfigureAwait(false);
            return PoolTypeForwardWire.WriteAssignAnswer();
        }
        catch (PoolAssignmentRefusedException exception)
        {
            throw new PoolCallException(exception.Code, exception.Message);
        }
        catch (PluginTypeNotFoundException exception)
        {
            throw new PoolCallException(PoolAssignCodes.TypeNotFound, exception.Message);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new PoolCallException(PoolAssignCodes.Forbidden, exception.Message);
        }
        catch (PluginFilesUnreadableException exception)
        {
            throw new PoolCallException(PluginFilesUnreadableException.Code, exception.Message);
        }
        catch (FeatureManagedException exception)
        {
            throw new PoolCallException(FeatureManagedException.ErrorCode, exception.Message);
        }
        catch (CapabilitySwitchedOffException exception)
        {
            throw new PoolCallException(CapabilitySwitchedOffException.ErrorCode, exception.Message);
        }
    }
}
