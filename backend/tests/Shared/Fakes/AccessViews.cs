using Reeve.Application.Generations;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Tests.Shared;

internal static class AccessViews
{
    public static IConfigView<AccessState> Over(ReeveDbContext db) => new View(() => Read(db));

    public static IConfigView<AccessState> Of(AccessState? state) => new View(() => state);

    public static AccessState Read(ReeveDbContext db) =>
        AccessState.Build(AccessStateLoader.LoadAsync(db, CancellationToken.None).GetAwaiter().GetResult());

    private sealed class View(Func<AccessState?> read) : IConfigView<AccessState>
    {
        public AccessState? TryGet() => read();
    }
}
