using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Configuration.Live;

internal sealed record ConfigPart<TRows>(
    IReadOnlyList<Type> Entities, Func<ReeveDbContext, TRows, CancellationToken, Task<TRows>> Read)
    where TRows : class;

internal sealed class ConfigParts<TRows>(TRows empty, params ConfigPart<TRows>[] parts)
    where TRows : class
{
    public async Task<TRows> ReadAsync(
        ReeveDbContext db, TRows? held, IReadOnlySet<Type>? changed, CancellationToken cancellationToken)
    {
        var partial = held is not null && changed is not null && changed.All(entity => parts.Any(part => part.Entities.Contains(entity)));
        var rows = partial ? held! : empty;
        foreach (var part in partial ? parts.Where(part => part.Entities.Any(changed!.Contains)) : parts)
        {
            rows = await part.Read(db, rows, cancellationToken).ConfigureAwait(false);
        }

        return rows;
    }
}

internal sealed class PartedLoad<TRows>(
    ConfigParts<TRows> parts,
    Func<Func<ReeveDbContext, CancellationToken, Task<TRows>>, CancellationToken, Task<TRows>> inSnapshot)
    where TRows : class
{
    private TRows? held;

    public async Task<TRows> LoadAsync(IReadOnlySet<Type>? changed, CancellationToken cancellationToken) =>
        held = await inSnapshot((db, token) => parts.ReadAsync(db, held, changed, token), cancellationToken).ConfigureAwait(false);
}
