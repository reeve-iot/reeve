using Microsoft.Maui.Graphics;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Charts;

public sealed class TemperatureDialDrawable : IDrawable
{
    public double Fraction { get; set; }

    public bool IsControllable { get; set; } = true;

    public Color Track { get; set; } = Colors.Gray;

    public Color Progress { get; set; } = Colors.Orange;

    public Color HandleFill { get; set; } = Colors.White;

    public float StrokeWidth { get; set; } = 14f;

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        var handleRadius = StrokeWidth * 1.1f;
        var inset = (StrokeWidth / 2f) + handleRadius;
        var size = Math.Min(dirtyRect.Width, dirtyRect.Height);
        var centerX = dirtyRect.Center.X;
        var centerY = dirtyRect.Top + (size / 2f);
        var radius = (size / 2f) - inset;
        if (radius <= 0)
        {
            return;
        }

        canvas.StrokeSize = StrokeWidth;
        canvas.StrokeLineCap = LineCap.Round;

        var startCanvas = -(float)DialGeometry.StartAngle;
        var endCanvas = -(float)(DialGeometry.StartAngle + DialGeometry.SweepAngle);

        var bounds = new RectF(centerX - radius, centerY - radius, radius * 2f, radius * 2f);

        canvas.StrokeColor = Track;
        canvas.DrawArc(bounds, startCanvas, endCanvas, clockwise: true, closed: false);

        var fraction = Math.Clamp(Fraction, 0d, 1d);
        if (fraction > 0)
        {
            canvas.StrokeColor = Progress;
            canvas.DrawArc(
                bounds,
                startCanvas,
                -(float)(DialGeometry.StartAngle + (DialGeometry.SweepAngle * fraction)),
                clockwise: true,
                closed: false);
        }

        if (!IsControllable)
        {
            return;
        }

        var handleAngle = (DialGeometry.StartAngle + (DialGeometry.SweepAngle * fraction)) * Math.PI / 180d;
        var handleX = centerX + (radius * (float)Math.Cos(handleAngle));
        var handleY = centerY + (radius * (float)Math.Sin(handleAngle));

        canvas.FillColor = HandleFill;
        canvas.FillCircle(handleX, handleY, handleRadius);
        canvas.StrokeColor = Progress;
        canvas.StrokeSize = 3f;
        canvas.DrawCircle(handleX, handleY, handleRadius);
    }
}
