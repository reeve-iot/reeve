using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility.Hours;

internal sealed record MeterSource(Guid MeterId, Guid DeviceId, string Property, string Unit, MeasurementKind Kind);

internal abstract record MeterBook
{
    private MeterBook(MeterSource source) => Source = source;

    public MeterSource Source { get; }

    public static async Task<IReadOnlyList<MeterBook>> LoadAsync(ReeveDbContext db, CancellationToken ct)
    {
        var rows = await (
            from meter in db.UtilityMeters.AsNoTracking()
            join ledger in db.MeterLedgers.AsNoTracking() on meter.Id equals ledger.MeterId into ledgers
            from ledger in ledgers.DefaultIfEmpty()
            orderby meter.Id
            select new
            {
                Source = new MeterSource(meter.Id, meter.SourceDeviceId, meter.SourceProperty, meter.Unit, meter.MeasurementKind),
                Ledger = ledger,
            }).ToListAsync(ct);
        return [.. rows.Select(row => Of(row.Source, row.Ledger))];
    }

    public static async Task<IReadOnlyList<MeterBook>> LoadAsync(
        ReeveDbContext db,
        IReadOnlyCollection<MeterSource> sources,
        CancellationToken ct)
    {
        var ids = sources.Select(source => source.MeterId).ToList();
        var ledgers = await db.MeterLedgers.AsNoTracking()
            .Where(ledger => ids.Contains(ledger.MeterId))
            .ToDictionaryAsync(ledger => ledger.MeterId, ct);
        return [.. sources.Select(source => Of(source, ledgers.GetValueOrDefault(source.MeterId)))];
    }

    private static MeterBook Of(MeterSource source, MeterLedger? ledger) =>
        ledger is not null
        && ledger.SourceDeviceId == source.DeviceId
        && ledger.SourceProperty == source.Property
        && ledger.Unit == source.Unit
        && ledger.MeasurementKind == source.Kind
            ? new Current(
                source,
                ledger.ClosedUntilUtc,
                ledger is { LastReadingAtUtc: { } at, LastValue: { } value } ? new SourceReading(at, value) : null)
            : new Pending(source);

    public sealed record Pending(MeterSource Meter) : MeterBook(Meter);

    public sealed record Current(MeterSource Meter, DateTimeOffset ClosedUntilUtc, SourceReading? Last) : MeterBook(Meter);
}
