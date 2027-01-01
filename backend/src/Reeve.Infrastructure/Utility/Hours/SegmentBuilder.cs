using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Utility.Hours;

internal sealed record SegmentWindow(DateTimeOffset Start, DateTimeOffset End, MeterHourMarks Marks, Action<UseSegment> Emit);

internal abstract class SegmentBuilder
{
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    private readonly SegmentWindow window;

    private SegmentBuilder(SegmentWindow window, SourceReading? carried)
    {
        this.window = window;
        Last = carried;
        Carried = carried;
    }

    private SourceReading? Carried { get; }

    public SourceReading? Last { get; private set; }

    public static SegmentBuilder For(MeasurementKind kind, string unit, SegmentWindow window, SourceReading? carried)
    {
        var scale = MeterScale.Of(kind, unit);
        return kind switch
        {
            MeasurementKind.InstantaneousPower => new Power(window, carried, scale),
            MeasurementKind.CumulativeCounter => new Counter(window, carried, scale),
            MeasurementKind.DeltaUsage => new Delta(window, carried, scale),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };
    }

    public void Add(SourceReading reading)
    {
        if (Carried is { } carried && reading.AtUtc <= carried.AtUtc) return;
        if (!Accepts(reading)) return;

        var position = PositionOf(reading.AtUtc);
        if (position < window.Start) position = window.Start;
        if (position >= window.End) return;

        Consume(reading.Value, position);
        Last = reading;
    }

    public void Replay(IEnumerable<SourceReading> readings, DateTimeOffset heldUntil)
    {
        foreach (var reading in readings) Add(reading);
        Complete(heldUntil);
    }

    public void Complete(DateTimeOffset heldUntil) => Close(heldUntil < window.End ? heldUntil : window.End);

    protected virtual bool Accepts(SourceReading reading) => true;

    protected virtual DateTimeOffset PositionOf(DateTimeOffset at) => at;

    protected abstract void Consume(double value, DateTimeOffset position);

    protected abstract void Close(DateTimeOffset to);

    private void Emit(DateTimeOffset from, DateTimeOffset to, double use, MeterHourMarks marks) =>
        window.Emit(new UseSegment(from, to, use, marks | window.Marks));

    private sealed class Power : SegmentBuilder
    {
        private readonly MeterScale scale;
        private (double Watts, DateTimeOffset From)? holding;

        public Power(SegmentWindow window, SourceReading? carried, MeterScale scale)
            : base(window, carried)
        {
            this.scale = scale;
            holding = carried is { } reading ? (reading.Value, window.Start) : null;
        }

        protected override void Consume(double value, DateTimeOffset position)
        {
            Close(position);
            holding = (value, position);
        }

        protected override void Close(DateTimeOffset to)
        {
            if (holding is not { } held || to <= held.From) return;

            Emit(held.From, to, scale.Energy(held.Watts, to - held.From), MeterHourMarks.None);
            holding = (held.Watts, to);
        }
    }

    private abstract class Points(SegmentWindow window, SourceReading? carried) : SegmentBuilder(window, carried)
    {
        private DateTimeOffset? coveredUntil = carried is null ? null : window.Start;

        protected override void Consume(double value, DateTimeOffset position)
        {
            Close(position);
            coveredUntil = position;
            if (UseOf(value) is { } point) Emit(position, position, point.Use, point.Marks);
        }

        protected override void Close(DateTimeOffset to)
        {
            if (coveredUntil is not { } from || to <= from) return;

            Emit(from, to, 0, MeterHourMarks.None);
            coveredUntil = to;
        }

        protected abstract (double Use, MeterHourMarks Marks)? UseOf(double value);
    }

    private sealed class Counter(SegmentWindow window, SourceReading? carried, MeterScale scale) : Points(window, carried)
    {
        private double? previous = carried?.Value;

        protected override bool Accepts(SourceReading reading) => reading.Value >= 0;

        protected override DateTimeOffset PositionOf(DateTimeOffset at) => at - Tick;

        protected override (double Use, MeterHourMarks Marks)? UseOf(double value)
        {
            var before = previous;
            previous = value;
            if (before is not { } baseline) return null;

            var (use, reset) = CounterUse.Step(baseline, value);
            return (scale.Use(use), reset ? MeterHourMarks.CounterReset : MeterHourMarks.None);
        }
    }

    private sealed class Delta(SegmentWindow window, SourceReading? carried, MeterScale scale) : Points(window, carried)
    {
        protected override (double Use, MeterHourMarks Marks)? UseOf(double value) => (scale.Use(value), MeterHourMarks.None);
    }
}
