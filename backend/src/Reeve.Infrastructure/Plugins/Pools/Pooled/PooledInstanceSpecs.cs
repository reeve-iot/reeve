using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IInstanceSpecSource
{
    Task<InstanceSpecResponse> AssembleAsync(InstanceSpecRequest request, PoolReplicaId observer, CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> ReleaseAllAsync(PoolReplicaId observer);

    bool Holds(Guid instanceId, PoolReplicaId observer);
}

internal static class InstanceSpecAdmission
{
    public static PoolCallException? Refusal(InstanceSpecRequest request, InstanceAdmission admission) => admission switch
    {
        { Refusal: { } refusal, JustRead: true } => new PoolCallException(InstanceFaults.NotStartable, refusal),
        { Refusal: { } refusal } => Unavailable(refusal),
        _ when !string.Equals(admission.Reading.Facts!.PluginTypeId, request.PluginTypeId, StringComparison.Ordinal) =>
            new PoolCallException(InstanceFaults.NotStartable, $"Plugin instance {request.InstanceId} is not an instance of '{request.PluginTypeId}'."),
        _ => null,
    };

    public static PoolCallException Unavailable(string message) => new(InstanceFaults.SpecUnavailable, message);

    public static PoolCallException VerificationRefusal(PooledTypeRefusal refusal) => refusal.Code switch
    {
        InstanceFaults.TypeNotFound => new PoolCallException(InstanceFaults.TypeNotFound, NativePluginRefusals.Occurrence(refusal.Code, refusal.Problem)),
        _ => new PoolCallException(InstanceFaults.NotStartable, refusal.Problem),
    };
}

internal static class SpecVerification
{
    public static void Check(IPooledTypeJudge judge, InstanceSpecRequest request, PooledTypeSource source, string poolId)
    {
        if (!string.Equals(source.AssemblySha256, request.AssemblySha256, StringComparison.OrdinalIgnoreCase))
        {
            throw InstanceSpecAdmission.Unavailable(
                $"This replica holds another build of '{request.PluginTypeId}' than the desired set names; the next ensure asks again.");
        }

        var between = judge.IsBetweenBuilds(poolId);
        var refusal = request switch
        {
            { Refused: { } refused } when PooledTypeVerification.RefusesTheBuild(refused.Code) && between => throw BetweenBuilds(request, $"{refused.Code}: {refused.Message}"),
            { Refused: { } refused } when PooledTypeVerification.RefusesTheBuild(refused.Code) => judge.Refuse(poolId, source, refused),
            { Refused: { } refused } => throw new PoolCallException(InstanceFaults.NotStartable, $"The start of plugin instance {request.InstanceId} reports a description failure '{refused.Code}' that does not judge a build."),
            { Described: { } described } when between && PluginDeclarations.FirstDifference(source.Declared, PluginDeclarations.Of(described)) is { } difference =>
                throw BetweenBuilds(request, $"its declaration differs at {difference}."),
            { Described: { } described } => judge.Judge(poolId, source, described),
            _ => throw new PoolCallException(InstanceFaults.NotStartable, $"The start of plugin instance {request.InstanceId} carries no description of '{request.PluginTypeId}'."),
        };
        if (refusal is not null)
        {
            throw InstanceSpecAdmission.VerificationRefusal(refusal);
        }
    }

    private static PoolCallException BetweenBuilds(InstanceSpecRequest request, string problem) =>
        InstanceSpecAdmission.Unavailable(
            $"The pool runs a build other than this replica's and the description of '{request.PluginTypeId}' it reported does not hold: {problem} This is not kept as a verdict; the next ensure repeats it.");
}

internal sealed partial class PooledInstanceSpecs(
    Func<PluginInstanceManager> managerOf,
    PooledInstanceHosts hosts,
    IPooledInstanceAssembly assembly,
    PooledBindings bindings,
    Func<PoolHostObservers> observersOf,
    IReplicaIdentity replica,
    IPooledTypeJudge judge,
    ILogger<PooledInstanceSpecs> logger) : IInstanceSpecSource
{
    public async Task<InstanceSpecResponse> AssembleAsync(InstanceSpecRequest request, PoolReplicaId observer, CancellationToken cancellationToken)
    {
        try
        {
            return await AssembleCoreAsync(request, observer, cancellationToken).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception)
        {
            LogSpecRefused(logger, request.InstanceId, request.PluginTypeId, exception.Code, exception.Message);
            throw new PoolCallException(exception.Code, exception.Message);
        }
        catch (PoolCallException exception)
        {
            LogSpecRefused(logger, request.InstanceId, request.PluginTypeId, exception.Code, exception.Message);
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogSpecFailed(logger, exception, request.InstanceId, request.PluginTypeId);
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The spec of plugin instance {InstanceId} ({PluginTypeId}) was refused to its pool ({Code}): {Message}")]
    private static partial void LogSpecRefused(ILogger logger, Guid instanceId, string pluginTypeId, string code, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The spec of plugin instance {InstanceId} ({PluginTypeId}) could not be assembled for its pool.")]
    private static partial void LogSpecFailed(ILogger logger, Exception exception, Guid instanceId, string pluginTypeId);

    public Task<IReadOnlyList<Guid>> ReleaseAllAsync(PoolReplicaId observer)
    {
        bindings.UnbindViewers(observer);
        return Task.FromResult<IReadOnlyList<Guid>>([]);
    }

    public bool Holds(Guid instanceId, PoolReplicaId observer) => bindings.FindInstance(instanceId, observer) is not null;

    private async Task<InstanceSpecResponse> AssembleCoreAsync(InstanceSpecRequest request, PoolReplicaId observer, CancellationToken cancellationToken)
    {
        var instanceId = request.InstanceId;
        var askingPoolId = observersOf().PoolOf(observer)
            ?? throw new PoolCallException(InstanceFaults.NotStartable, $"The spec of plugin instance {instanceId} was asked for over an observer of no pool.");
        if (InstanceSpecAdmission.Refusal(request, await hosts.AdmitAsync(instanceId, askingPoolId, cancellationToken).ConfigureAwait(false)) is { } refusal)
        {
            throw refusal;
        }

        var factory = assembly.FactoryOf(instanceId, request.PluginTypeId);
        var source = await factory.SourceAsync(cancellationToken).ConfigureAwait(false);
        SpecVerification.Check(judge, request, source, askingPoolId);
        managerOf().RuntimeRecords.SetStartingVersion(instanceId, request.PluginTypeId, factory.Version);
        var create = await hosts.StartAsync(
            instanceId,
            askingPoolId,
            factory,
            assembled => factory.AssembleSpecAsync(instanceId, assembled.Config, assembled.Services, askingPoolId, observer, source.AssemblySha256, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return new InstanceSpecResponse(create, replica.ReplicaId);
    }
}
