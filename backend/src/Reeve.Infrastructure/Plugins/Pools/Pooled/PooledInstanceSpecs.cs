using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IInstanceSpecSource
{
    Task<InstanceSpecResponse> AssembleAsync(InstanceSpecRequest request, PoolReplicaId observer, CancellationToken cancellationToken);

    Task ReleaseAsync(InstanceReleaseRequest request, PoolReplicaId observer);

    Task<IReadOnlyList<Guid>> ReleaseAllAsync(PoolReplicaId observer);

    bool Holds(Guid instanceId, PoolReplicaId observer);
}

internal readonly record struct SpecRow(PluginConfig? BuiltOn, PluginInstanceRow? Row);

internal interface IInstanceSpecRows
{
    Task<SpecRow> ReadAsync(Guid instanceId, CancellationToken cancellationToken);
}

internal sealed class ManagerSpecRows(Func<PluginInstanceManager> managerOf) : IInstanceSpecRows
{
    public async Task<SpecRow> ReadAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var manager = managerOf();
        var builtOn = manager.GenerationGuard.BeginBuild();
        return builtOn is null
            ? new SpecRow(null, null)
            : new SpecRow(builtOn, await manager.InstanceRows.LoadForStartAsync(instanceId, builtOn, cancellationToken).ConfigureAwait(false));
    }
}

internal static class InstanceSpecAdmission
{
    public static PoolCallException? Refusal(
        InstanceSpecRequest request, SpecRow read, string? assignedPoolId, string? askingPoolId)
    {
        var caughtUp = read.BuiltOn is { } built && built.Number >= request.Generation;
        return (read.Row, assignedPoolId, askingPoolId) switch
        {
            (null, _, _) => Refused(caughtUp, $"Plugin instance {request.InstanceId} is not known to the backend."),
            ({ IsEnabled: false }, _, _) => Refused(caughtUp, $"Plugin instance {request.InstanceId} is disabled."),
            ({ } row, _, _) when !string.Equals(row.PluginTypeId, request.PluginTypeId, StringComparison.Ordinal) =>
                Refused(caughtUp, $"Plugin instance {request.InstanceId} is not an instance of '{request.PluginTypeId}'."),
            (_, var assigned, { } asking) when string.Equals(assigned, asking, StringComparison.Ordinal) => null,
            _ => Refused(caughtUp, $"The plugin type '{request.PluginTypeId}' is not assigned to the pool that asked for the spec."),
        };
    }

    public static PoolCallException Unavailable(string message) => new(InstanceFaults.SpecUnavailable, message);

    public static PoolCallException VerificationRefusal(SpecRow read, long generation, PooledTypeRefusal refusal) =>
        (read.BuiltOn is { } built && built.Number >= generation, refusal.Code) switch
        {
            (true, InstanceFaults.TypeNotFound) => new PoolCallException(InstanceFaults.TypeNotFound, NativePluginRefusals.Occurrence(refusal.Code, refusal.Problem)),
            (var caughtUp, _) => Refused(caughtUp, refusal.Problem),
        };

    private static PoolCallException Refused(bool caughtUp, string message) => caughtUp
        ? new PoolCallException(InstanceFaults.NotStartable, message)
        : Unavailable($"{message} The backend has not caught up with the desired set yet.");
}

internal static class SpecVerification
{
    public static void Check(IPooledTypeJudge judge, InstanceSpecRequest request, SpecRow read, PooledTypeSource source, string poolId)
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
            throw InstanceSpecAdmission.VerificationRefusal(read, request.Generation, refusal);
        }
    }

    private static PoolCallException BetweenBuilds(InstanceSpecRequest request, string problem) =>
        InstanceSpecAdmission.Unavailable(
            $"The pool runs a build other than this replica's and the description of '{request.PluginTypeId}' it reported does not hold: {problem} This is not kept as a verdict; the next ensure repeats it.");
}

internal sealed partial class PooledInstanceSpecs(
    Func<PluginInstanceManager> managerOf,
    IInstanceSpecRows rows,
    PooledBindings bindings,
    Func<PoolHostObservers> observersOf,
    Func<IPoolAssignments> assignmentsOf,
    IReplicaIdentity replica,
    IPooledTypeJudge judge,
    ILogger<PooledInstanceSpecs> logger) : IInstanceSpecSource
{
    private PluginInstanceManager manager => managerOf();

    [SingleNodeState("The host services and event sinks of the instance bindings this process issued to its pool observers, kept until the binding ends. A peer replica issues and ends its own, and a restarted process holds none because every binding it issued ended with it.")]
    private readonly ConcurrentDictionary<Guid, (IPluginHostServices Host, IAsyncDisposable Sink)> resources = new();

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

    public async Task ReleaseAsync(InstanceReleaseRequest request, PoolReplicaId observer)
    {
        if (bindings.Find(request.BindingId, observer) is not { Kind: PooledBindingKind.Instance } binding || binding.SubjectId != request.InstanceId)
        {
            return;
        }

        var current = bindings.FindInstance(request.InstanceId, observer)?.BindingId == binding.BindingId;
        var held = Take(binding.BindingId);
        bindings.Unbind(binding);
        await DisposeAsync(held).ConfigureAwait(false);
        if (current)
        {
            await manager.WorkloadIngestion.RetireAsync(request.InstanceId, blockFutureResolutions: false).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<Guid>> ReleaseAllAsync(PoolReplicaId observer)
    {
        var released = new List<Guid>();
        bindings.UnbindViewers(observer);
        foreach (var instanceId in bindings.InstancesBoundTo(observer))
        {
            if (bindings.FindInstance(instanceId, observer) is { } binding)
            {
                await ReleaseAsync(new InstanceReleaseRequest(instanceId, binding.BindingId), observer).ConfigureAwait(false);
                released.Add(instanceId);
            }
        }

        return released;
    }

    public bool Holds(Guid instanceId, PoolReplicaId observer) => bindings.FindInstance(instanceId, observer) is not null;

    public void Hold(PooledBinding binding, IPluginHostServices host, IAsyncDisposable sink)
    {
        resources[binding.BindingId] = (host, sink);
        _ = binding.Ended.Register(() => _ = DisposeAsync(Take(binding.BindingId)));
    }

    private (IPluginHostServices Host, IAsyncDisposable Sink)? Take(Guid bindingId) =>
        resources.TryRemove(bindingId, out var held) ? held : null;

    private async Task<InstanceSpecResponse> AssembleCoreAsync(InstanceSpecRequest request, PoolReplicaId observer, CancellationToken cancellationToken)
    {
        var instanceId = request.InstanceId;
        var read = await rows.ReadAsync(instanceId, cancellationToken).ConfigureAwait(false);
        var askingPoolId = observersOf().PoolOf(observer);
        if (InstanceSpecAdmission.Refusal(request, read, assignmentsOf().PoolOf(request.PluginTypeId), askingPoolId) is { } refusal)
        {
            throw refusal;
        }

        var builtOn = read.BuiltOn;

        var factory = FactoryOf(instanceId, request.PluginTypeId);
        var source = await factory.SourceAsync(cancellationToken).ConfigureAwait(false);
        SpecVerification.Check(judge, request, read, source, askingPoolId!);
        manager.RuntimeRecords.SetStartingVersion(instanceId, request.PluginTypeId, factory.Version);
        var sensitiveFields = factory.ConfigurationSchema
            .Where(field => field.Sensitive)
            .Select(field => field.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var config = await new PluginInstanceConfigReader(manager, instanceId, request.PluginTypeId)
            .ReadAsync(factory, sensitiveFields, cancellationToken).ConfigureAwait(false);
        var issues = manager.CreateIssueRegistry(instanceId, request.PluginTypeId);
        if (await PluginInstanceStartInputs.RefuseUnreadableSecretsAsync(instanceId, config.Read.UnreadableFields, issues, cancellationToken).ConfigureAwait(false) is { } unreadable)
        {
            throw new PoolCallException(InstanceFaults.SecretsUnreadable, unreadable);
        }

        var builtIn = PluginRequestedPermissionsResolver.FromFactory(factory);
        var systemUserId = await manager.SystemUserResolver.GetSystemUserIdAsync(cancellationToken).ConfigureAwait(false);
        var (repositoryId, requested, _) = await manager.ResolveRequestedAsync(builtIn, request.PluginTypeId, logFailure: true, cancellationToken).ConfigureAwait(false);
        using var scope = manager.ScopeFactory.CreateScope();
        var sink = manager.CreateEventSink(instanceId, request.PluginTypeId, scope.ServiceProvider.GetRequiredService<DeviceIngestViewCache>());
        IPluginHostServices? host = null;
        AssembledSpec? assembled = null;
        try
        {
            host = await PluginInstanceStartInputs.CreateHostServicesAsync(
                manager, instanceId, request.PluginTypeId, repositoryId, requested, systemUserId, sink, issues, builtOn, config.Config, factory.ConfigurationSchema, cancellationToken).ConfigureAwait(false);
            if (!manager.GenerationGuard.TryRegister(instanceId, builtOn, static () => true))
            {
                throw InstanceSpecAdmission.Unavailable($"Plugin instance {instanceId} changed while its spec was assembled; the next ensure asks again.");
            }

            assembled = await factory.AssembleSpecAsync(instanceId, config.Config, host, observer, source.AssemblySha256, cancellationToken).ConfigureAwait(false);
            Hold(assembled.Value.Binding, host, sink);
            await PluginInstanceStartInputs.ClearUnreadableSecretsIssueAsync(instanceId, issues, logger).ConfigureAwait(false);
            await manager.WorkloadIngestion.ActivateAsync(instanceId).ConfigureAwait(false);
            return new InstanceSpecResponse(assembled.Value.Request, replica.ReplicaId);
        }
        catch
        {
            var issued = assembled?.Binding;
            var current = issued is not null && bindings.FindInstance(instanceId, observer)?.BindingId == issued.BindingId;
            if (issued is not null)
            {
                bindings.Unbind(issued);
            }
            else
            {
                await DisposeAsync(host, sink).ConfigureAwait(false);
            }

            if (current)
            {
                await manager.WorkloadIngestion.RetireAsync(instanceId, blockFutureResolutions: false).ConfigureAwait(false);
            }

            throw;
        }
    }

    private PooledPluginFactory FactoryOf(Guid instanceId, string pluginTypeId)
    {
        var resolved = manager.ResolveAssemblyPathAndPin(pluginTypeId);
        return resolved switch
        {
            PluginAssemblyPathSelection.Resolved selected => manager.SelectNativeType(instanceId, pluginTypeId, selected.Path) switch
            {
                PooledTypeSelection.Selected { Factory: PooledPluginFactory pooled } => pooled,
                PooledTypeSelection.Refused refused => throw InstanceSpecAdmission.Unavailable(refused.Problem),
                _ => throw InstanceSpecAdmission.Unavailable($"The plugin type '{pluginTypeId}' does not run in a pool."),
            },
            PluginAssemblyPathSelection.Refused refused => throw InstanceSpecAdmission.Unavailable(PluginInstanceManager.DescribeEntryRefusal(refused.Reason).Reason),
            _ => throw InstanceSpecAdmission.Unavailable(manager.NotLoadedText(pluginTypeId)),
        };
    }

    private Task DisposeAsync((IPluginHostServices Host, IAsyncDisposable Sink)? held) =>
        held is { } both ? DisposeAsync(both.Host, both.Sink) : Task.CompletedTask;

    private async Task DisposeAsync(IPluginHostServices? host, IAsyncDisposable? sink)
    {
        foreach (var resource in new object?[] { host, sink })
        {
            try
            {
                if (resource is IAsyncDisposable disposable)
                {
                    await disposable.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogDisposeFailed(logger, exception);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Disposing a part of a released instance binding failed.")]
    private static partial void LogDisposeFailed(ILogger logger, Exception exception);
}
