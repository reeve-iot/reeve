namespace Reeve.Infrastructure.Utility.Hours;

internal sealed class OpenSeries
{
    private readonly ILookup<(Guid LogicalDeviceId, string MetricName), MeterBook.Current> books;
    private readonly Action<MeterBook.Current, IReadOnlyList<SourceReading>> use;
    private readonly HashSet<(Guid LogicalDeviceId, string MetricName)> unread;
    private readonly List<SourceReading> readings = [];
    private (Guid LogicalDeviceId, string MetricName)? current;

    public OpenSeries(
        IReadOnlyCollection<MeterBook.Current> open, Action<MeterBook.Current, IReadOnlyList<SourceReading>> use)
    {
        this.use = use;
        books = open.ToLookup(book => (book.Source.DeviceId, book.Source.Property));
        Bounds = books.ToDictionary(series => series.Key, series => series.Min(ReadFrom));
        unread = [.. Bounds.Keys];
    }

    public IReadOnlyDictionary<(Guid LogicalDeviceId, string MetricName), DateTimeOffset> Bounds { get; }

    public void Add((Guid LogicalDeviceId, string MetricName) series, SourceReading reading)
    {
        if (current is { } finished && finished != series) Finish(finished);

        current = series;
        readings.Add(reading);
    }

    public void Complete()
    {
        if (current is { } last) Finish(last);
        foreach (var silent in unread.ToList()) Finish(silent);
    }

    private void Finish((Guid LogicalDeviceId, string MetricName) series)
    {
        foreach (var book in books[series]) use(book, readings);
        unread.Remove(series);
        readings.Clear();
    }

    private static DateTimeOffset ReadFrom(MeterBook.Current book)
    {
        var late = book.ClosedUntilUtc - ClosingTime.ReportingGrace;
        return book.Last is { } last && last.AtUtc > late ? last.AtUtc : late;
    }
}
