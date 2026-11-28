using Microsoft.Maui.Graphics;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Charts;

public sealed class HistoryChartDrawable : IDrawable
{
    public HistoryChartSeries Series { get; set; } = HistoryChartSeries.Empty;

    public Color Trace { get; set; } = Colors.Gray;

    public Color Area { get; set; } = Colors.Gray.WithAlpha(0.12f);

    public Color Mut { get; set; } = Colors.Gray;

    public Color Live { get; set; } = Colors.Orange;

    public IReadOnlyList<string> ValueLabels { get; set; } = [];

    public double? ScrubFraction { get; set; }

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        var series = Series;
        var points = series.Points;
        if (points.Count == 0)
        {
            return;
        }

        const float padRight = 6f, padTop = 16f, padBottom = 10f;
        var padLeft = GutterFor(ValueLabels);
        var left = dirtyRect.Left + padLeft;
        var right = dirtyRect.Right - padRight;
        var top = dirtyRect.Top + padTop;
        var bottom = dirtyRect.Bottom - padBottom;
        var width = right - left;
        var height = bottom - top;

        var min = series.Min;
        var max = series.Max;
        var range = max - min;
        if (range <= 0)
        {
            range = 1;
        }

        var count = points.Count;
        float X(int index) => count == 1 ? left + (width / 2f) : left + (width * index / (count - 1));
        float Y(double value) => bottom - (float)((value - min) / range * height);

        var trace = new PathF();
        var area = new PathF();
        for (var i = 0; i < count; i++)
        {
            var x = X(i);
            var y = Y(points[i].Value);
            if (i == 0)
            {
                trace.MoveTo(x, y);
                area.MoveTo(x, bottom);
                area.LineTo(x, y);
            }
            else
            {
                trace.LineTo(x, y);
                area.LineTo(x, y);
            }
        }

        area.LineTo(X(count - 1), bottom);
        area.Close();

        canvas.FillColor = Area;
        canvas.FillPath(area);

        canvas.StrokeColor = Trace;
        canvas.StrokeSize = 2f;
        canvas.StrokeLineCap = LineCap.Round;
        canvas.StrokeLineJoin = LineJoin.Round;
        canvas.DrawPath(trace);

        var meanY = Y(series.Mean);
        canvas.StrokeColor = Mut;
        canvas.StrokeSize = 1f;
        canvas.StrokeDashPattern = [4f, 4f];
        canvas.DrawLine(left, meanY, right, meanY);
        canvas.StrokeDashPattern = null;

        canvas.FontColor = Mut;
        canvas.FontSize = 11f;
        var suffix = CanonicalValueFormatter.Unit(series.Unit);
        var mean = series.Mean.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        canvas.DrawString($"average {mean}{suffix}", right, meanY - 4f, HorizontalAlignment.Right);

        canvas.FillColor = Mut;
        MarkFirstMatching(canvas, points, min, X, Y, 3f);
        MarkFirstMatching(canvas, points, max, X, Y, 3f);

        var last = count - 1;
        canvas.FillColor = Live;
        canvas.FillCircle(X(last), Y(points[last].Value), 4f);

        DrawValueAxis(canvas, dirtyRect.Left, top, bottom);
        DrawScrubber(canvas, points, X, Y, top, bottom);
    }

    private const float AxisFontSize = 11f;

    internal static float GutterFor(IReadOnlyList<string> labels)
    {
        if (labels.Count == 0)
        {
            return 6f;
        }

        var longest = 0;
        foreach (var label in labels)
        {
            if (label.Length > longest)
            {
                longest = label.Length;
            }
        }

        return (longest * AxisFontSize * 0.62f) + 8f;
    }

    private void DrawValueAxis(ICanvas canvas, float viewLeft, float top, float bottom)
    {
        if (ValueLabels.Count == 0)
        {
            return;
        }

        canvas.FontColor = Mut;
        canvas.FontSize = AxisFontSize;

        var gutter = GutterFor(ValueLabels);

        for (var i = 0; i < ValueLabels.Count; i++)
        {
            var y = ValueLabels.Count == 1
                ? (top + bottom) / 2f
                : top + ((bottom - top) * i / (ValueLabels.Count - 1));

            var baseline = i == 0 ? y + 8f : i == ValueLabels.Count - 1 ? y : y + 4f;
            canvas.DrawString(ValueLabels[i], viewLeft + gutter - 8f, baseline, HorizontalAlignment.Right);
        }
    }

    private void DrawScrubber(ICanvas canvas, IReadOnlyList<ChartPoint> points, Func<int, float> x, Func<double, float> y, float top, float bottom)
    {
        if (ScrubFraction is not { } fraction)
        {
            return;
        }

        var count = points.Count;
        var index = count == 1 ? 0 : (int)Math.Round(Math.Clamp(fraction, 0d, 1d) * (count - 1), MidpointRounding.AwayFromZero);
        var px = x(index);
        var py = y(points[index].Value);

        canvas.StrokeColor = Mut;
        canvas.StrokeSize = 1f;
        canvas.DrawLine(px, top, px, bottom);

        canvas.StrokeColor = Trace;
        canvas.StrokeSize = 2f;
        canvas.DrawCircle(px, py, 5f);
    }

    private static void MarkFirstMatching(ICanvas canvas, IReadOnlyList<ChartPoint> points, double target, Func<int, float> x, Func<double, float> y, float radius)
    {
        for (var i = 0; i < points.Count; i++)
        {
            if (points[i].Value == target)
            {
                canvas.FillCircle(x(i), y(points[i].Value), radius);
                return;
            }
        }
    }
}
