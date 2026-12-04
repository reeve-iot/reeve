using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Types;

internal sealed partial class TriggerTypeEndpoints : IPoolTypeEndpoints
{
    private readonly object gate = new();
    private readonly ConditionalWeakTable<PoolTypeContext, IReadOnlyList<ITriggerPluginFactory>> factories = new();
    private readonly ConditionalWeakTable<PoolTypeScope, ArmSlot> slots = new();

    public void Register(PoolSession session, PoolTypeHost types, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        var empty = PoolProtocolJson.Default.PoolEmpty;
        types.Handle(session, TriggerTargets.Arm, json.TriggerArmRequest, empty, ArmAsync, FaultOf);
        types.Handle(session, TriggerTargets.Stop, empty, empty, StopAsync, FaultOf);
    }

    private static PoolCallException? FaultOf(Exception exception)
    {
        if (exception is PoolCallException)
        {
            return null;
        }

        var call = PluginFailures.ToCallException(exception);
        return new PoolCallException(call.Code, PoolCallLimits.CutMessage(call.Message));
    }

    private static async Task FireAsync(PoolTypeScope scope, string? key, IReadOnlyDictionary<string, object?>? payload, CancellationToken cancellationToken)
    {
        var logger = scope.HostServices.Logger;
        try
        {
            var request = new TriggerFireRequest(scope.SubjectId, key, Carry(payload, logger, cancellationToken));
            await scope.HostServices
                .OrderedHostAsync(TriggerHostTargets.Fire, request, PoolPluginJson.Default.TriggerFireRequest, PoolProtocolJson.Default.PoolEmpty, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogFireDropped(logger, exception.GetType().Name, PoolCallLimits.CutMessage(exception.Message));
        }
    }

    private static Dictionary<string, JsonElement>? Carry(IReadOnlyDictionary<string, object?>? payload, ILogger logger, CancellationToken cancellationToken)
    {
        if (payload is null)
        {
            return null;
        }

        var written = new Dictionary<string, JsonElement>(payload.Count, StringComparer.Ordinal);
        foreach (var (name, value) in payload)
        {
            if (value is DateTime or DateTimeOffset)
            {
                LogDateDropped(logger, name);
                continue;
            }

            try
            {
                written[name] = PluginValues.ToElement(value);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogValueDropped(logger, name, value?.GetType().FullName, exception.GetType().Name);
            }
        }

        return written;
    }

    private async Task<PoolEmpty> ArmAsync(PoolTypeScope scope, TriggerArmRequest request, CancellationToken cancellationToken)
    {
        var known = await FactoriesAsync(scope.Type, cancellationToken).ConfigureAwait(false);
        var factory = known.FirstOrDefault(candidate => string.Equals(candidate.TriggerTypeId, request.TriggerTypeId, StringComparison.Ordinal))
            ?? throw new PoolCallException(PluginCallCodes.TriggerUnknown, PoolCallLimits.CutMessage($"The plugin type exports no workflow trigger '{request.TriggerTypeId}'."));
        var slot = new ArmSlot();
        if (!slots.TryAdd(scope, slot))
        {
            throw new PoolCallException(PluginCallCodes.PluginArgumentInvalid, "The binding already holds an arm.");
        }

        var kept = false;
        try
        {
            kept = await StartAsync(scope, factory, request, slot, cancellationToken).ConfigureAwait(false);
            return new PoolEmpty();
        }
        finally
        {
            if (!kept)
            {
                slots.Remove(scope);
            }
        }
    }

    private static async Task<bool> StartAsync(PoolTypeScope scope, ITriggerPluginFactory factory, TriggerArmRequest request, ArmSlot slot, CancellationToken cancellationToken)
    {
        var trigger = factory.Create(request.Config) ?? throw new InvalidOperationException("The trigger factory created no trigger.");
        var arm = new PoolTriggerArm(trigger, new CancellationTokenSource(), scope.HostServices.Logger);
        var context = new TriggerContext(request.OwnerUserId, (key, payload, token) => FireAsync(scope, key, payload, token));
        try
        {
            var registration = cancellationToken.Register(static state => _ = ((PoolTriggerArm)state!).CancelLifetime(), arm);
            try
            {
                await trigger.StartAsync(context, arm.Lifetime).ConfigureAwait(false);
            }
            finally
            {
                await registration.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            await arm.AbandonAsync().ConfigureAwait(false);
            throw;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            await arm.DisposeAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        slot.Arm = arm;
        try
        {
            await scope.OwnAsync(arm).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        return true;
    }

    private async Task<PoolEmpty> StopAsync(PoolTypeScope scope, PoolEmpty request, CancellationToken cancellationToken)
    {
        if (slots.TryGetValue(scope, out var slot) && slot.Arm is { } arm)
        {
            await arm.StopAsync(cancellationToken).ConfigureAwait(false);
        }

        return new PoolEmpty();
    }

    private async Task<IReadOnlyList<ITriggerPluginFactory>> FactoriesAsync(PoolTypeContext context, CancellationToken cancellationToken)
    {
        if (factories.TryGetValue(context, out var known))
        {
            return known;
        }

        var registrations = await context.RegistrationsAsync<ITriggerPluginRegistration>(cancellationToken).ConfigureAwait(false);
        var read = new List<ITriggerPluginFactory>();
        foreach (var registration in registrations)
        {
            try
            {
                read.AddRange(registration.GetTriggerPluginFactories());
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new PoolCallException(
                    PluginCallCodes.FactoryFailed,
                    PoolCallLimits.CutMessage($"The registration {registration.GetType().FullName} of the plugin type {context.PluginTypeId} failed to list its triggers: {exception.GetBaseException().Message}"));
            }
        }

        lock (gate)
        {
            if (factories.TryGetValue(context, out known))
            {
                return known;
            }

            factories.Add(context, read);
            return read;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A trigger fire of the binding subject was dropped: {ExceptionType}: {Reason}")]
    private static partial void LogFireDropped(ILogger logger, string exceptionType, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The payload key '{Key}' of a trigger fire holds a date and was dropped: send an ISO string or a number.")]
    private static partial void LogDateDropped(ILogger logger, string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The payload key '{Key}' of a trigger fire holds a value of type {ClrType} that cannot be carried as JSON and was dropped ({ExceptionType}).")]
    private static partial void LogValueDropped(ILogger logger, string key, string? clrType, string exceptionType);

    private sealed class ArmSlot
    {
        public PoolTriggerArm? Arm { get; set; }
    }
}
