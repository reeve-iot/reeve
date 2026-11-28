using Microsoft.Maui.Graphics;
using Reeve.Mobile.Core.Qr;

namespace Reeve.Mobile.Controls;

public partial class QrPlateView : ContentView
{
    public const string FallbackWithManualCode =
        "This code is too long to show as a square. Type the code below instead.";

    public const string FallbackWithoutManualCode =
        "This code cannot be shown as a square, and no typed version came with it. Close this and open a new pairing code.";

    public static readonly BindableProperty PayloadProperty = BindableProperty.Create(
        nameof(Payload),
        typeof(string),
        typeof(QrPlateView),
        string.Empty,
        propertyChanged: OnPayloadChanged);

    public static readonly BindableProperty HasManualCodeProperty = BindableProperty.Create(
        nameof(HasManualCode),
        typeof(bool),
        typeof(QrPlateView),
        false,
        propertyChanged: OnHasManualCodeChanged);

    private readonly QrPlateDrawable drawable = new();

    public QrPlateView()
    {
        InitializeComponent();
        PlateCanvas.Drawable = drawable;
        ApplyFallbackText();
    }

    public string Payload
    {
        get => (string)GetValue(PayloadProperty);
        set => SetValue(PayloadProperty, value);
    }

    public bool HasManualCode
    {
        get => (bool)GetValue(HasManualCodeProperty);
        set => SetValue(HasManualCodeProperty, value);
    }

    private static void OnPayloadChanged(BindableObject bindable, object oldValue, object newValue)
    {
        if (bindable is QrPlateView view)
        {
            view.Render(newValue as string);
        }
    }

    private static void OnHasManualCodeChanged(BindableObject bindable, object oldValue, object newValue)
    {
        if (bindable is QrPlateView view)
        {
            view.ApplyFallbackText();
        }
    }

    private void ApplyFallbackText() =>
        Fallback.Text = HasManualCode ? FallbackWithManualCode : FallbackWithoutManualCode;

    private void Render(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            drawable.Matrix = null;
            Fallback.IsVisible = false;
            PlateCanvas.IsVisible = true;
            PlateCanvas.Invalidate();
            return;
        }

        try
        {
            drawable.Matrix = QrMatrix.Encode(payload);
            Fallback.IsVisible = false;
            PlateCanvas.IsVisible = true;
        }
        catch (Exception)
        {
            drawable.Matrix = null;
            Fallback.IsVisible = true;
            PlateCanvas.IsVisible = false;
        }

        PlateCanvas.Invalidate();
    }

    private sealed class QrPlateDrawable : IDrawable
    {
        private static readonly Color PlateColour = Color.FromArgb("#FFFFFF");

        private static readonly Color ModuleColour = Color.FromArgb("#000000");

        private const float Bleed = 0.5f;

        public QrMatrix? Matrix { get; set; }

        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            canvas.FillColor = PlateColour;
            canvas.FillRectangle(dirtyRect);

            if (Matrix is not { Size: > 0 } matrix)
            {
                return;
            }

            var side = MathF.Min(dirtyRect.Width, dirtyRect.Height);
            if (side <= 0f)
            {
                return;
            }

            var modules = matrix.Size;
            var module = side / modules;
            var drawn = module * modules;
            var originX = dirtyRect.Left + ((dirtyRect.Width - drawn) / 2f);
            var originY = dirtyRect.Top + ((dirtyRect.Height - drawn) / 2f);

            canvas.FillColor = ModuleColour;

            for (var y = 0; y < modules; y++)
            {
                var x = 0;
                while (x < modules)
                {
                    if (!matrix[x, y])
                    {
                        x++;
                        continue;
                    }

                    var run = 1;
                    while (x + run < modules && matrix[x + run, y])
                    {
                        run++;
                    }

                    canvas.FillRectangle(
                        originX + (x * module),
                        originY + (y * module),
                        (run * module) + Bleed,
                        module + Bleed);

                    x += run;
                }
            }
        }
    }
}
