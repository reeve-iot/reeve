using System.ComponentModel;
using Reeve.Mobile.Charts;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Controls;

public partial class ColorSurfaceView : ContentView
{
    public static readonly BindableProperty RowProperty = BindableProperty.Create(
        nameof(Row), typeof(ColorControlRow), typeof(ColorSurfaceView), null, propertyChanged: OnRowChanged);

    private readonly ColorSurfaceDrawable drawable = new();
    private ColorControlRow? subscribedRow;

    public ColorSurfaceView()
    {
        InitializeComponent();

        Surface.Drawable = drawable;
        Refresh();
    }

    public ColorControlRow? Row
    {
        get => (ColorControlRow?)GetValue(RowProperty);
        set => SetValue(RowProperty, value);
    }

    private static void OnRowChanged(BindableObject bindable, object oldValue, object newValue)
    {
        if (bindable is ColorSurfaceView view)
        {
            view.Resubscribe(newValue as ColorControlRow);
        }
    }

    private void Resubscribe(ColorControlRow? row)
    {
        if (subscribedRow is not null)
        {
            subscribedRow.PropertyChanged -= OnRowPropertyChanged;
        }

        subscribedRow = row;

        if (subscribedRow is not null)
        {
            subscribedRow.PropertyChanged += OnRowPropertyChanged;
        }

        Refresh();
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ColorControlRow.Hue) or nameof(ColorControlRow.Saturation))
        {
            Refresh();
        }
    }

    private void Refresh()
    {
        var row = Row;
        drawable.Hue = row?.Hue ?? 0d;
        drawable.Saturation = row?.Saturation ?? 0d;
        drawable.IsControllable = row?.IsControllable ?? false;
        Surface.Invalidate();
    }

    private void OnSurfaceInteraction(object? sender, TouchEventArgs e)
    {
        if (Row is not { IsControllable: true } row || e.Touches.Length == 0)
        {
            return;
        }

        HoldTheGesture();

        var touch = e.Touches[0];
        var (hue, saturation) = ColorSurfaceGeometry.HueSaturationAt(
            touch.X, touch.Y, Surface.Width, Surface.Height);

        row.Pick(hue, saturation);
        Refresh();
    }

    private void OnSurfaceReleased(object? sender, TouchEventArgs e) => ReleaseTheGesture();

    private void HoldTheGesture() => SetDisallowIntercept(true);

    private void ReleaseTheGesture() => SetDisallowIntercept(false);

    private void SetDisallowIntercept(bool disallow)
    {
#if ANDROID
        Platforms.Android.GestureClaim.Disallow(Surface.Handler?.PlatformView as Android.Views.View, disallow);
#endif
    }
}
