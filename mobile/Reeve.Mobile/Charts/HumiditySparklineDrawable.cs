using Microsoft.Maui.Graphics;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Charts;

public sealed class HumiditySparklineDrawable : IDrawable
{
    public HistoryChartSeries Series { get; set; } = HistoryChartSeries.Empty;

    public Color Trace { get; set; } = Colors.Gray;

    public Color Area { get; set; } = Colors.Gray.WithAlpha(0.10f);

    public Color Live { get; set; } = Colors.Orange;

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        var points = Series.Points;
        if (points.Count == 0)
        {
            return;
        }

        const float pad = 4f;
        var left = dirtyRect.Left + pad;
        var right = dirtyRect.Right - pad;
        var top = dirtyRect.Top + pad;
        var bottom = dirtyRect.Bottom - pad;
        var width = right - left;
        var height = bottom - top;

        var min = Series.Min;
        var max = Series.Max;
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
        canvas.StrokeSize = 1.5f;
        canvas.StrokeLineCap = LineCap.Round;
        canvas.StrokeLineJoin = LineJoin.Round;
        canvas.DrawPath(trace);

        var last = count - 1;
        canvas.FillColor = Live;
        canvas.FillCircle(X(last), Y(points[last].Value), 3f);
    }
}
