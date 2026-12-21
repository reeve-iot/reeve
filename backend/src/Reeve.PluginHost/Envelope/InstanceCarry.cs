using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Envelope;

internal abstract record InstanceCarry
{
    private InstanceCarry()
    {
    }

    public sealed record Idle : InstanceCarry;

    public sealed record Running(InstanceBuild Build, long Generation) : InstanceCarry;
}

internal static partial class InstanceCarryContext
{
    private const string Key = "reeve.pool.instance.carry.v1";

    public static void Write(IDehydrationContext context, InstanceCarry carry)
    {
        switch (carry)
        {
            case InstanceCarry.Running running:
                context.TryAddValue(Key, new CarriedRun(running.Build, running.Generation));
                break;
            case InstanceCarry.Idle:
                break;
            default:
                throw new InvalidOperationException($"The carry {carry.GetType().Name} is not a known case.");
        }
    }

    public static InstanceCarry Read(IRehydrationContext context, ILogger logger)
    {
        if (!context.Keys.Contains(Key))
        {
            return new InstanceCarry.Idle();
        }

        try
        {
            if (context.TryGetValue<CarriedRun>(Key, out var carried) && carried is not null)
            {
                return new InstanceCarry.Running(carried.Build, carried.Generation);
            }
        }
        catch (Exception exception)
        {
            LogUnreadable(logger, exception);
            return new InstanceCarry.Idle();
        }

        LogUnreadable(logger, null);
        return new InstanceCarry.Idle();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The context a moved plugin instance arrived with cannot be read; the instance arrives idle and the next sweep of the supervisor decides about it.")]
    private static partial void LogUnreadable(ILogger logger, Exception? exception);

    [GenerateSerializer, Immutable, Alias("reeve.pool.CarriedRun")]
    internal sealed record CarriedRun([property: Id(0)] InstanceBuild Build, [property: Id(1)] long Generation);
}
