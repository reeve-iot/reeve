using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.BusinessEvents;

internal sealed class BusinessEventInbox(BusinessEventRegistry registry, IServiceScopeFactory scopes, TimeProvider time)
{
    internal static readonly TimeSpan HandlingLimit = TimeSpan.FromSeconds(25);

    private enum Reception
    {
        New,
        Done,
    }

    public async Task DeliverAsync(string domain, BusinessEventEnvelope envelope, CancellationToken ct)
    {
        var followers = registry.FollowersIn(domain, envelope.Type);
        if (followers.Count == 0)
        {
            return;
        }

        using var limit = new CancellationTokenSource(HandlingLimit, time);
        using var handling = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            await HandleAsync(domain, envelope, followers, handling.Token);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            var reason = limit.IsCancellationRequested && exception is OperationCanceledException
                ? $"It did not finish within {HandlingLimit.TotalSeconds} s."
                : exception.GetBaseException().Message;
            throw new BusinessEventDeliveryException(domain, reason, exception);
        }
    }

    private async Task HandleAsync(
        string domain, BusinessEventEnvelope envelope, IReadOnlyList<BusinessEventFollower> followers, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var context = new EventContext(db);
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            if (await ReceiveAsync(db, domain, envelope, ct) == Reception.Done)
            {
                return;
            }

            foreach (var follower in followers)
            {
                await follower.HandleAsync(scope.ServiceProvider, context, envelope.Payload, ct);
                if (db.Database.CurrentTransaction != transaction)
                {
                    throw new InvalidOperationException(
                        $"A handler of {envelope.Type} in the domain {domain} ended the transaction of the delivery; " +
                        "a handler writes inside it and leaves the commit to the delivery.");
                }
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        await context.RunAfterCommitAsync(ct);
    }

    private static async Task<Reception> ReceiveAsync(
        ReeveDbContext db, string domain, BusinessEventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.Delivery == BusinessEventDelivery.Direct)
        {
            return Reception.New;
        }

        try
        {
            var taken = await db.Set<BusinessEventReceiptRow>()
                .Upsert(new BusinessEventReceiptRow { EventId = envelope.Id, Domain = domain })
                .On(receipt => new { receipt.EventId, receipt.Domain })
                .NoUpdate()
                .RunAsync(ct);
            return taken == 0 ? Reception.Done : Reception.New;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return Reception.Done;
        }
    }

    private sealed class EventContext(ReeveDbContext database) : IEventContext
    {
        private readonly List<Func<CancellationToken, Task>> actions = [];

        public ReeveDbContext Database => database;

        public void AfterCommit(Func<CancellationToken, Task> action) => actions.Add(action);

        public async Task RunAfterCommitAsync(CancellationToken ct)
        {
            foreach (var action in actions)
            {
                await action(ct);
            }
        }
    }
}
