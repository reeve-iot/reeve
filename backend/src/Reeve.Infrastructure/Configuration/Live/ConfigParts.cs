namespace Reeve.Infrastructure.Configuration.Live;

internal sealed record ConfigPart<TSource, TRows>(
    IReadOnlyList<Type> Entities, Func<TSource, TRows, CancellationToken, Task<TRows>> Read)
    where TRows : class;

internal sealed record PlannedRead<TSource, TRows>(TRows Start, IReadOnlyList<ConfigPart<TSource, TRows>> Parts)
    where TRows : class
{
    public bool NeedsSnapshot => Parts.Count > 1;

    public async Task<TRows> ReadAsync(TSource source, CancellationToken cancellationToken)
    {
        var rows = Start;
        foreach (var part in Parts)
        {
            rows = await part.Read(source, rows, cancellationToken).ConfigureAwait(false);
        }

        return rows;
    }
}

internal sealed class ConfigParts<TSource, TRows>(TRows empty, params ConfigPart<TSource, TRows>[] parts)
    where TRows : class
{
    public PlannedRead<TSource, TRows> Plan(TRows? held, IReadOnlySet<Type>? changed) =>
        held is not null && changed is not null && changed.All(entity => parts.Any(part => part.Entities.Contains(entity)))
            ? new(held, [.. parts.Where(part => part.Entities.Any(changed.Contains))])
            : new(empty, parts);

    public Task<TRows> ReadAsync(TSource source, TRows? held, IReadOnlySet<Type>? changed, CancellationToken cancellationToken) =>
        Plan(held, changed).ReadAsync(source, cancellationToken);
}

internal sealed class PartedLoad<TSource, TRows>(
    ConfigParts<TSource, TRows> parts,
    Func<Func<TSource, CancellationToken, Task<TRows>>, bool, CancellationToken, Task<TRows>> read)
    where TRows : class
{
    private TRows? held;

    public async Task<TRows> LoadAsync(IReadOnlySet<Type>? changed, CancellationToken cancellationToken)
    {
        var planned = parts.Plan(held, changed);
        return held = await read(planned.ReadAsync, planned.NeedsSnapshot, cancellationToken).ConfigureAwait(false);
    }
}
