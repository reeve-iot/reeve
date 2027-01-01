using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.BusinessEvents;

internal interface IBusinessEvents
{
    void Raise<TEvent>(ReeveDbContext db, TEvent happened)
        where TEvent : class;
}

internal interface IFollow<in TEvent>
    where TEvent : class
{
    Task HandleAsync(TEvent happened, IEventContext context, CancellationToken ct);
}

internal interface IEventContext
{
    ReeveDbContext Database { get; }

    void AfterCommit(Func<CancellationToken, Task> action);
}
