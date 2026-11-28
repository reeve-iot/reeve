using Microsoft.Maui.Graphics;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Charts;

public sealed class ColorSurfaceDrawable : IDrawable
{
    private const int HueSegments = 6;

    public double Hue { get; set; }

    public double Saturation { get; set; }

    public bool IsControllable { get; set; } = true;

    public float CornerRadius { get; set; } = 20f;

    public Color IndicatorRing { get; set; } = Colors.White;

    public Color IndicatorEdge { get; set; } = Color.FromRgba(0, 0, 0, 90);

    public float IndicatorRadius { get; set; } = 13f;

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        if (dirtyRect.Width <= 0 || dirtyRect.Height <= 0)
        {
            return;
        }

        var hueStops = new PaintGradientStop[HueSegments + 1];
        for (var segment = 0; segment <= HueSegments; segment++)
        {
            var (red, green, blue) = ColorSpaces.HsToRgb(segment * (360d / HueSegments), 100d);
            hueStops[segment] = new PaintGradientStop(segment / (float)HueSegments, Color.FromRgb(red, green, blue));
        }

        canvas.SetFillPaint(
            new LinearGradientPaint(hueStops, new Point(0d, 0d), new Point(1d, 0d)),
            dirtyRect);
        canvas.FillRoundedRectangle(dirtyRect, CornerRadius);

        canvas.SetFillPaint(
            new LinearGradientPaint(
                [
                    new PaintGradientStop(0f, Colors.White.WithAlpha(0f)),
                    new PaintGradientStop(1f, Colors.White),
                ],
                new Point(0d, 0d),
                new Point(0d, 1d)),
            dirtyRect);
        canvas.FillRoundedRectangle(dirtyRect, CornerRadius);

        if (!IsControllable)
        {
            return;
        }

        var (offsetX, offsetY) = ColorSurfaceGeometry.PositionFor(Hue, Saturation, dirtyRect.Width, dirtyRect.Height);

        var inset = IndicatorRadius + 1f;
        var centerX = Math.Clamp((float)offsetX + dirtyRect.Left, dirtyRect.Left + inset, dirtyRect.Right - inset);
        var centerY = Math.Clamp((float)offsetY + dirtyRect.Top, dirtyRect.Top + inset, dirtyRect.Bottom - inset);

        var (selectedRed, selectedGreen, selectedBlue) = ColorSpaces.HsToRgb(Hue, Saturation);
        canvas.FillColor = Color.FromRgb(selectedRed, selectedGreen, selectedBlue);
        canvas.FillCircle(centerX, centerY, IndicatorRadius);

        canvas.StrokeSize = 3f;
        canvas.StrokeColor = IndicatorRing;
        canvas.DrawCircle(centerX, centerY, IndicatorRadius);

        canvas.StrokeSize = 1f;
        canvas.StrokeColor = IndicatorEdge;
        canvas.DrawCircle(centerX, centerY, IndicatorRadius + 1.5f);
    }
}
