using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

public sealed partial class PoolInstanceHost(IPoolCaller host, TimeProvider timeProvider, ILoggerFactory loggerFactory) : IAsyncDisposable
{
    public static readonly TimeSpan ShutdownBudget = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<Guid, PoolInstance> instances = new();
    private readonly ConcurrentDictionary<Guid, Task> abandoned = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> creating = new();
    private readonly PluginTypeDescriber describer = new();
    private readonly ILogger logger = loggerFactory.CreateLogger<PoolInstanceHost>();

    internal Action<PoolPluginLoadContext>? ContextCreated { get; init; }

    public void Register(PoolSession session)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        var instance = PoolPluginJson.Default.InstanceRef;
        var health = PoolPluginJson.Default.PluginHealthReport;

        session.Handle(
            PluginTargets.Describe,
            PoolPluginJson.Default.DescribeTypeRequest,
            PoolPluginJson.Default.PluginTypeDescriptor,
            (request, _, _) => Task.FromResult(describer.Describe(request)));
        session.Handle(PluginTargets.Create, PoolPluginJson.Default.CreateInstanceRequest, PoolPluginJson.Default.CreateInstanceResponse, (request, _, _) => CreateAsync(request));
        session.Handle(PluginTargets.Start, instance, health, (request, _, token) => Find(request.InstanceId).StartAsync(token));
        session.Handle(PluginTargets.Stop, instance, empty, async (request, _, token) =>
        {
            await Find(request.InstanceId).StopAsync(token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        session.Handle(PluginTargets.Dispose, instance, empty, async (request, _, token) =>
        {
            if (creating.TryGetValue(request.InstanceId, out var creation))
            {
                await creation.Task.WaitAsync(token).ConfigureAwait(false);
            }

            if (instances.TryRemove(request.InstanceId, out var removed))
            {
                if (removed.UnfinishedLifecycle() is { } running)
                {
                    RecordRunning(request.InstanceId, running);
                }

                await removed.DisposeAsync(token).ConfigureAwait(false);
            }

            return new PoolEmpty();
        });
        session.Handle(PluginTargets.Health, instance, health, (request, _, token) => Find(request.InstanceId).HealthAsync(token));
        session.Handle(PluginTargets.Resync, instance, empty, async (request, _, token) =>
        {
            await Find(request.InstanceId).ResyncAsync(token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        session.Handle(PluginTargets.Command, PoolPluginJson.Default.RawCommandRequest, empty, async (request, _, token) =>
        {
            await Find(request.InstanceId).CommandAsync(request, token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        session.Handle(PluginTargets.TypedCommand, PoolPluginJson.Default.TypedCommandRequest, empty, async (request, _, token) =>
        {
            await Find(request.InstanceId).TypedCommandAsync(request, token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        session.Handle(
            PluginTargets.Redescribe,
            PoolPluginJson.Default.RedescribeRequest,
            PoolPluginJson.Default.RedescribeAnswer,
            (request, _, token) => Find(request.InstanceId).RedescribeAsync(request, token));
        session.Handle(PluginTargets.Notify, PoolPluginJson.Default.NotifyRequest, empty, async (request, _, token) =>
        {
            await Find(request.InstanceId).NotifyAsync(request, token).ConfigureAwait(false);
            return new PoolEmpty();
        });
        session.Handle(
            PluginTargets.TestNotify,
            PoolPluginJson.Default.NotifyRequest,
            PoolPluginJson.Default.TestNotifyResponse,
            (request, _, token) => Find(request.InstanceId).TestNotifyAsync(request, token));
    }

    public async Task StopAllAsync(CancellationToken cancellationToken)
    {
        var stopping = new List<Task>();
        foreach (var id in instances.Keys)
        {
            if (instances.TryRemove(id, out var instance))
            {
                stopping.Add(StopAndDisposeAsync(id, instance, cancellationToken));
            }
        }

        if (stopping.Count == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(stopping).WaitAsync(ShutdownBudget, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LogShutdownBudgetExceeded(logger, ShutdownBudget);
        }
    }

    public async ValueTask DisposeAsync() => await StopAllAsync(CancellationToken.None).ConfigureAwait(false);

    private async Task StopAndDisposeAsync(Guid id, PoolInstance instance, CancellationToken cancellationToken)
    {
        try
        {
            await instance.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogStopFailed(logger, exception, id);
        }

        try
        {
            await instance.DisposeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogDisposeFailed(logger, exception, id);
        }
    }

    private PoolInstance Find(Guid instanceId) =>
        instances.TryGetValue(instanceId, out var instance)
            ? instance
            : throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is not running in this pool.");

    private async Task<CreateInstanceResponse> CreateAsync(CreateInstanceRequest request)
    {
        if (abandoned.TryGetValue(request.InstanceId, out var previous))
        {
            if (!previous.IsCompleted)
            {
                throw new PoolCallException(PluginCallCodes.PreviousCopyRunning, $"A lifecycle call of an earlier copy of the instance {request.InstanceId:N} is still running.");
            }

            abandoned.TryRemove(new KeyValuePair<Guid, Task>(request.InstanceId, previous));
        }

        var creation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!creating.TryAdd(request.InstanceId, creation))
        {
            throw InstanceExists(request.InstanceId);
        }

        try
        {
            if (instances.ContainsKey(request.InstanceId))
            {
                throw InstanceExists(request.InstanceId);
            }

            var services = new PoolHostServices(request, host, timeProvider);
            PoolInstance instance;
            try
            {
                instance = Load(request, services);
            }
            catch
            {
                await services.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            instances[request.InstanceId] = instance;
            return new CreateInstanceResponse(instance.Capabilities);
        }
        finally
        {
            creating.TryRemove(request.InstanceId, out _);
            creation.SetResult();
        }
    }

    private void RecordRunning(Guid instanceId, Task running) =>
        abandoned.AddOrUpdate(instanceId, running, (_, earlier) => earlier.IsCompleted ? running : Task.WhenAll(earlier, running));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private PoolInstance Load(CreateInstanceRequest request, PoolHostServices services)
    {
        PoolPluginLoadContext? context = null;
        try
        {
            context = NewContext(request);
            ContextCreated?.Invoke(context);
            var factory = PoolFactoryScan.Find(Assemble(context, request.AssemblyPath), request.PluginTypeId);
            var plugin = Create(factory, request, services);
            return new PoolInstance(request.InstanceId, plugin, context, services, RecordRunning);
        }
        catch
        {
            context?.Unload();
            throw;
        }
    }

    private static PoolPluginLoadContext NewContext(CreateInstanceRequest request)
    {
        try
        {
            return new PoolPluginLoadContext(request.AssemblyPath, $"Plugin.{request.PluginTypeId}.{request.InstanceId:N}");
        }
        catch (Exception exception) when (exception is not PoolCallException)
        {
            throw NotLoadable(request.AssemblyPath, exception);
        }
    }

    private static Assembly Assemble(PoolPluginLoadContext context, string assemblyPath)
    {
        try
        {
            return context.LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException or ArgumentException)
        {
            throw NotLoadable(assemblyPath, exception);
        }
    }

    private static IReevePlugin Create(IPluginFactory factory, CreateInstanceRequest request, PoolHostServices services)
    {
        try
        {
            return factory.Create(request.InstanceId, request.Config, services);
        }
        catch (Exception exception)
        {
            throw new PoolCallException(
                PluginCallCodes.FactoryFailed,
                $"The factory {factory.GetType().FullName} failed to create the instance: {exception.GetBaseException().Message}");
        }
    }

    private static PoolCallException NotLoadable(string assemblyPath, Exception exception) =>
        new(PluginCallCodes.AssemblyNotLoadable, $"The assembly {assemblyPath} cannot be loaded: {exception.Message}");

    private static PoolCallException InstanceExists(Guid instanceId) =>
        new(PluginCallCodes.InstanceExists, $"The instance {instanceId:N} already exists in this pool.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stopping the plugin instances did not end within {Budget}.")]
    private static partial void LogShutdownBudgetExceeded(ILogger logger, TimeSpan budget);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stopping the instance {InstanceId} failed.")]
    private static partial void LogStopFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Disposing the instance {InstanceId} failed.")]
    private static partial void LogDisposeFailed(ILogger logger, Exception exception, Guid instanceId);
}
