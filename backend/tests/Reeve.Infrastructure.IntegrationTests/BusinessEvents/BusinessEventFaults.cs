using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Orleans;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

internal sealed record Fragile(int Number);

internal sealed record Split(int Number);

internal sealed record Stalled(int Number);

internal sealed class TankEmptyException(string message) : Exception(message);

internal sealed class EventFaults
{
    public const string Reason = "the tank is empty";

    private readonly ConcurrentDictionary<(string Domain, int Number), bool> broken = new();
    private int refusedWakes;
    private int acceptedWakes;
    private volatile bool refusingWakes;
    private int failingRaises;
    private int failingClears;

    private (string Domain, Func<Task> Work)? afterDelivery;

    public FailingCommands Commands { get; } = new();

    public void AfterNextDeliveryTo(string domain, Func<Task> work) => afterDelivery = (domain, work);

    public Func<Task>? TakeAfterDelivery(string domain)
    {
        if (afterDelivery is not { } armed || armed.Domain != domain)
        {
            return null;
        }

        afterDelivery = null;
        return armed.Work;
    }

    public int RefusedWakes => Volatile.Read(ref refusedWakes);

    public int AcceptedWakes => Volatile.Read(ref acceptedWakes);

    public void Break(string domain, int number) => broken[(domain, number)] = true;

    public void Mend(string domain, int number) => broken.TryRemove((domain, number), out _);

    public bool IsBroken(string domain, int number) => broken.ContainsKey((domain, number));

    public void RefuseWakes() => refusingWakes = true;

    public void AcceptWakes() => refusingWakes = false;

    public bool RefusesWake()
    {
        var refuses = refusingWakes;
        Interlocked.Increment(ref refuses ? ref refusedWakes : ref acceptedWakes);
        return refuses;
    }

    public void FailNextRaise() => Interlocked.Increment(ref failingRaises);

    public void FailNextClear() => Interlocked.Increment(ref failingClears);

    public bool TakesRaise() => Interlocked.Decrement(ref failingRaises) >= 0 || Restore(ref failingRaises);

    public bool TakesClear() => Interlocked.Decrement(ref failingClears) >= 0 || Restore(ref failingClears);

    private static bool Restore(ref int left)
    {
        Interlocked.Increment(ref left);
        return false;
    }
}

internal sealed class FailingCommands : DbCommandInterceptor
{
    private volatile string? start;
    private int toFail;
    private int matched;

    public int Matched => Volatile.Read(ref matched);

    public void Fail(string commandStart, int times)
    {
        toFail = times;
        start = commandStart;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Check(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Check(command);
        return ValueTask.FromResult(result);
    }

    private void Check(DbCommand command)
    {
        if (start is { } wanted
            && command.CommandText.TrimStart().StartsWith(wanted, StringComparison.Ordinal)
            && command.CommandText.Contains("core.business_events AS", StringComparison.Ordinal)
            && Interlocked.Increment(ref matched) <= toFail)
        {
            throw new TimeoutException("The database is away.");
        }
    }
}

internal sealed class RefusedWakes(EventFaults faults) : IIncomingGrainCallFilter
{
    public Task Invoke(IIncomingGrainCallContext context) =>
        context.InterfaceMethod.DeclaringType == typeof(IBusinessEventDispatcher) && faults.RefusesWake()
            ? throw new InvalidOperationException("The wake is refused.")
            : context.Invoke();
}

internal sealed class AfterDeliveries(EventFaults faults) : IIncomingGrainCallFilter
{
    public async Task Invoke(IIncomingGrainCallContext context)
    {
        var work = faults.TakeAfterDelivery(context.TargetId.Type.ToString()!);
        try
        {
            await context.Invoke();
        }
        finally
        {
            if (work is not null)
            {
                await work();
            }
        }
    }
}

internal sealed class FaultyAlertRegistry(IAlertRegistry inner, EventFaults faults) : IAlertRegistry
{
    public Task RaiseAsync(AlertRaiseRequest request, int countDelta = 1, CancellationToken cancellationToken = default) =>
        faults.TakesRaise()
            ? throw new TimeoutException("The alerts are away.")
            : inner.RaiseAsync(request, countDelta, cancellationToken);

    public Task<bool> ClearAsync(string fingerprint, DateTimeOffset now, DateTimeOffset? unlessSeenAfter = null,
        CancellationToken cancellationToken = default) =>
        faults.TakesClear()
            ? throw new TimeoutException("The alerts are away.")
            : inner.ClearAsync(fingerprint, now, unlessSeenAfter, cancellationToken);

    public Task<bool> AcknowledgeAsync(string fingerprint, Guid userId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        inner.AcknowledgeAsync(fingerprint, userId, now, cancellationToken);

    public Task<bool> SnoozeAsync(string fingerprint, TimeSpan duration, Guid? userId, string? note, DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        inner.SnoozeAsync(fingerprint, duration, userId, note, now, cancellationToken);

    public Task<bool> SilenceAsync(string fingerprint, Guid? userId, string? note, DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        inner.SilenceAsync(fingerprint, userId, note, now, cancellationToken);

    public Task<bool> RemoveSuppressionAsync(string fingerprint, AlertSuppressionMode mode, DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        inner.RemoveSuppressionAsync(fingerprint, mode, now, cancellationToken);
}

internal sealed class FirstBreaks(EventRecorder recorder, EventFaults faults) : IFollow<Fragile>
{
    public Task HandleAsync(Fragile happened, IEventContext context, CancellationToken ct) =>
        Breaks.Handle(Domains.First, happened, recorder, faults);
}

internal sealed class SecondBreaks(EventRecorder recorder, EventFaults faults) : IFollow<Fragile>
{
    public Task HandleAsync(Fragile happened, IEventContext context, CancellationToken ct) =>
        Breaks.Handle(Domains.Second, happened, recorder, faults);
}

internal static class Breaks
{
    public static Task Handle(string domain, Fragile happened, EventRecorder recorder, EventFaults faults)
    {
        if (faults.IsBroken(domain, happened.Number))
        {
            throw new TankEmptyException(EventFaults.Reason);
        }

        recorder.Saw(domain, happened);
        return Task.CompletedTask;
    }
}

internal sealed class Stall
{
    private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int calls;

    public Task Entered => entered.Task;

    public bool IsFirst() => Interlocked.Increment(ref calls) == 1;

    public Task HoldAsync(CancellationToken ct)
    {
        entered.TrySetResult();
        return new TaskCompletionSource().Task.WaitAsync(ct);
    }
}

internal sealed class StallsOnce(Stall stall, IBusinessEvents events, EventRecorder recorder) : IFollow<Stalled>
{
    public async Task HandleAsync(Stalled happened, IEventContext context, CancellationToken ct)
    {
        if (stall.IsFirst())
        {
            events.Raise(context.Database, new Echoed(happened.Number));
            await context.Database.SaveChangesAsync(ct);
            await stall.HoldAsync(ct);
        }

        recorder.Saw(Domains.First, happened);
    }
}

internal sealed class HeldDelivery
{
    private readonly TaskCompletionSource<string> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int calls;

    public Task<string> EnteredOn => entered.Task;

    public void Abandon() => released.TrySetException(new InvalidOperationException("The silo is gone."));

    public Task PassAsync(string silo)
    {
        if (Interlocked.Increment(ref calls) > 1)
        {
            return Task.CompletedTask;
        }

        entered.TrySetResult(silo);
        return released.Task;
    }
}

internal sealed class HeldOnce(HeldDelivery held, BackendSiloName silo, EventRecorder recorder) : IFollow<Split>
{
    public async Task HandleAsync(Split happened, IEventContext context, CancellationToken ct)
    {
        await held.PassAsync(silo.Format());
        recorder.Saw(Domains.Second, happened);
    }
}
