using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Utility.Hours;

internal sealed class HourFolder
{
    private readonly SortedDictionary<DateTimeOffset, (double Use, MeterHourMarks Marks)> hours = [];

    public IReadOnlyList<HourUse> ToHours() => [.. hours.Select(hour => new HourUse(hour.Key, hour.Value.Use, hour.Value.Marks))];

    public void Add(UseSegment segment)
    {
        if (segment.IsPoint)
        {
            Put(UtcHour.StartOf(segment.FromUtc), segment.Use, segment.Marks);
            return;
        }

        var span = segment.ToUtc - segment.FromUtc;
        for (var hour = UtcHour.StartOf(segment.FromUtc); hour < segment.ToUtc; hour += UtcHour.Length)
        {
            var from = hour > segment.FromUtc ? hour : segment.FromUtc;
            var to = hour + UtcHour.Length < segment.ToUtc ? hour + UtcHour.Length : segment.ToUtc;
            Put(hour, segment.Use * ((to - from) / span), segment.Marks);
        }
    }

    private void Put(DateTimeOffset hour, double use, MeterHourMarks marks)
    {
        hours.TryGetValue(hour, out var held);
        hours[hour] = (held.Use + use, held.Marks | marks);
    }
}
