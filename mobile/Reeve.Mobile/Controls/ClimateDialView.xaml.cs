using System.ComponentModel;
using Reeve.Mobile.Charts;
using Reeve.Mobile.Core.ViewModels.Climate;

namespace Reeve.Mobile.Controls;

using Application = Microsoft.Maui.Controls.Application;

public partial class ClimateDialView : ContentView
{
    private readonly TemperatureDialDrawable dial = new();
    private ClimateSheetModel? model;
    private ClimateSetpoint? setpoint;

    public ClimateDialView()
    {
        InitializeComponent();
        DialView.Drawable = dial;
    }

    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();

        if (model is not null)
        {
            model.PropertyChanged -= OnModelChanged;
        }

        model = BindingContext as ClimateSheetModel;
        if (model is not null)
        {
            model.PropertyChanged += OnModelChanged;
        }

        Refresh();
    }

    protected override void OnHandlerChanged()
    {
        base.OnHandlerChanged();

        if (Handler is null)
        {
            Application.Current?.RequestedThemeChanged -= OnThemeChanged;
            if (model is not null)
            {
                model.PropertyChanged -= OnModelChanged;
            }

            Watch(null);
        }
        else
        {
            Application.Current?.RequestedThemeChanged -= OnThemeChanged;
            Application.Current?.RequestedThemeChanged += OnThemeChanged;
            if (model is not null)
            {
                model.PropertyChanged -= OnModelChanged;
                model.PropertyChanged += OnModelChanged;
            }

            Refresh();
        }
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e) => OnUi(Refresh);

    private void OnSetpointChanged(object? sender, PropertyChangedEventArgs e) => OnUi(Refresh);

    private void OnThemeChanged(object? sender, AppThemeChangedEventArgs e) => OnUi(Refresh);

    private void OnUi(Action action)
    {
        if (Dispatcher.IsDispatchRequired)
        {
            Dispatcher.Dispatch(action);
        }
        else
        {
            action();
        }
    }

    private void Watch(ClimateSetpoint? next)
    {
        if (ReferenceEquals(next, setpoint))
        {
            return;
        }

        if (setpoint is not null)
        {
            setpoint.PropertyChanged -= OnSetpointChanged;
        }

        setpoint = next;
        if (setpoint is not null)
        {
            setpoint.PropertyChanged += OnSetpointChanged;
        }
    }

    private void Refresh()
    {
        Watch(model?.Setpoint);

        var tint = model?.Tint ?? ClimateTint.Neutral;
        var (arc, text, badgeFill) = tint switch
        {
            ClimateTint.Heat => (Token("Err"), Token("ErrText"), Token("Err").WithAlpha(0.2f)),
            ClimateTint.Cool => (Token("Info"), Token("InfoText"), Token("Info").WithAlpha(0.2f)),
            ClimateTint.Off => (Token("Mut"), Token("Mut"), Token("Sur2")),
            _ => (Token("Brand"), Token("Txt"), Token("Sur2")),
        };

        dial.Track = Token("Line");
        dial.Progress = arc;
        dial.HandleFill = Token("Sur2");
        dial.Fraction = setpoint?.Fraction ?? 0d;
        dial.IsControllable = setpoint is { IsControllable: true, HasValue: true };
        DialView.Invalidate();

        SetpointLabel.Text = setpoint?.Text ?? string.Empty;
        SetpointLabel.TextColor = text;
        StepRow.IsVisible = setpoint is { ShowsStepper: true };
        StepRow.Opacity = setpoint is { IsLocked: true } ? 0.4 : 1d;

        CurrentLabel.Text = model?.CurrentText ?? string.Empty;
        CurrentLabel.IsVisible = model?.HasCurrent == true;

        BadgeLabel.Text = model?.Badge ?? string.Empty;
        BadgeLabel.TextColor = tint == ClimateTint.Off ? Token("Mut") : text;
        BadgeBorder.BackgroundColor = badgeFill;
        BadgeBorder.IsVisible = model?.HasBadge == true;
    }

    private void OnDialStart(object? sender, TouchEventArgs e)
    {
        if (setpoint is not null && FromCentre(e, out var x, out var y))
        {
            setpoint.TouchDown(x, y);
        }
    }

    private void OnDialDrag(object? sender, TouchEventArgs e)
    {
        if (setpoint is not null && FromCentre(e, out var x, out var y))
        {
            setpoint.TouchMove(x, y);
        }
    }

    private void OnDialEnd(object? sender, TouchEventArgs e)
    {
        if (setpoint is null)
        {
            return;
        }

        if (FromCentre(e, out var x, out var y))
        {
            setpoint.TouchUp(x, y);
        }
        else
        {
            setpoint.TouchCancel();
        }
    }

    private void OnDialCancel(object? sender, EventArgs e) => setpoint?.TouchCancel();

    private bool FromCentre(TouchEventArgs e, out double x, out double y)
    {
        x = 0d;
        y = 0d;
        var size = Math.Min(DialView.Width, DialView.Height);
        if (e.Touches.Length == 0 || size <= 0)
        {
            return false;
        }

        x = e.Touches[0].X - (DialView.Width / 2d);
        y = e.Touches[0].Y - (size / 2d);
        return true;
    }

    private void OnStepDown(object? sender, TappedEventArgs e) => setpoint?.Nudge(-1);

    private void OnStepUp(object? sender, TappedEventArgs e) => setpoint?.Nudge(1);

    private static Color Token(string name)
    {
        var key = name + (Application.Current?.RequestedTheme == AppTheme.Light ? "Light" : "Dark");
        return Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Color color
            ? color
            : Colors.Gray;
    }
}
