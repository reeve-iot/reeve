using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Orleans;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

internal sealed record Noted(int Number);

internal sealed record Echoed(int Number);

internal sealed record Glanced(int Number);

internal sealed record Unheard(int Number);

internal sealed record Committed(int Number);

internal sealed record Seen(string Domain, object Happened);

internal sealed class EventRecorder
{
    private static readonly TimeSpan HangBound = TimeSpan.FromSeconds(60);

    private readonly Channel<Seen> seen = Channel.CreateUnbounded<Seen>();
    private readonly Channel<int> receiptsAfterCommit = Channel.CreateUnbounded<int>();

    public void Saw(string domain, object happened) => seen.Writer.TryWrite(new Seen(domain, happened));

    public void CountedReceipts(int receipts) => receiptsAfterCommit.Writer.TryWrite(receipts);

    public async Task<IReadOnlyList<Seen>> NextAsync(int count)
    {
        using var hang = new CancellationTokenSource(HangBound);
        var taken = new List<Seen>();
        while (taken.Count < count)
        {
            taken.Add(await seen.Reader.ReadAsync(hang.Token));
        }

        return taken;
    }

    public async Task<int> ReceiptsAfterCommitAsync()
    {
        using var hang = new CancellationTokenSource(HangBound);
        return await receiptsAfterCommit.Reader.ReadAsync(hang.Token);
    }

    public bool SawNothingMore() => !seen.Reader.TryPeek(out _);
}

[GrainType("reeve.tests.first-domain")]
internal sealed class FirstDomainGrain(BusinessEventInbox inbox) : FollowerGrain(inbox);

[GrainType("reeve.tests.second-domain")]
internal sealed class SecondDomainGrain(BusinessEventInbox inbox) : FollowerGrain(inbox);

internal static class Domains
{
    public const string First = "reeve.tests.first-domain";
    public const string Second = "reeve.tests.second-domain";
}

internal sealed class FirstRecords<TEvent>(EventRecorder recorder) : IFollow<TEvent>
    where TEvent : class
{
    public Task HandleAsync(TEvent happened, IEventContext context, CancellationToken ct)
    {
        recorder.Saw(Domains.First, happened);
        return Task.CompletedTask;
    }
}

internal sealed class SecondRecords<TEvent>(EventRecorder recorder) : IFollow<TEvent>
    where TEvent : class
{
    public Task HandleAsync(TEvent happened, IEventContext context, CancellationToken ct)
    {
        recorder.Saw(Domains.Second, happened);
        return Task.CompletedTask;
    }
}

internal sealed class EchoesNoted(IBusinessEvents events) : IFollow<Noted>
{
    public const int Loud = 100;

    public Task HandleAsync(Noted happened, IEventContext context, CancellationToken ct)
    {
        if (happened.Number >= Loud)
        {
            events.Raise(context.Database, new Echoed(happened.Number));
        }

        return Task.CompletedTask;
    }
}

internal sealed class CountsReceiptsAfterCommit(EventRecorder recorder) : IFollow<Committed>
{
    public Task HandleAsync(Committed happened, IEventContext context, CancellationToken ct)
    {
        var connection = context.Database.Database.GetConnectionString()!;
        context.AfterCommit(async token =>
        {
            await using var elsewhere = BusinessEventsWorld.PlainContext(connection);
            recorder.CountedReceipts(await elsewhere.Set<BusinessEventReceiptRow>().CountAsync(token));
        });
        return Task.CompletedTask;
    }
}

internal sealed record Seized(int Number);

internal sealed class CommitsByItself : IFollow<Seized>
{
    public Task HandleAsync(Seized happened, IEventContext context, CancellationToken ct) =>
        context.Database.Database.CommitTransactionAsync(ct);
}
