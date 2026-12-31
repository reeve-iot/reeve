namespace Reeve.Mobile.Controls;

public partial class SheetLayer : AbsoluteLayout
{
    public SheetLayer()
    {
        InitializeComponent();
    }

    public bool IsOpen => IsVisible;

    public void Show(View content)
    {
        Container.Content = content;
        Scrim.Opacity = 0;
        IsVisible = true;

        _ = AnimateInAsync();
    }

    public void Close()
    {
        if (IsOpen)
        {
            _ = AnimateOutAsync();
        }
    }

    public void StopAnimations()
    {
        Scrim.CancelAnimations();
        Surface.CancelAnimations();
    }

    private void OnScrimTapped(object? sender, TappedEventArgs e) => Close();

    private async Task AnimateInAsync()
    {
        await Task.Yield();
        Surface.TranslationY = SurfaceOffset();

        await Task.WhenAll(
            Scrim.FadeToAsync(0.62, 240, Easing.CubicOut),
            Surface.TranslateToAsync(0, 0, 240, Easing.CubicOut));
    }

    private async Task AnimateOutAsync()
    {
        await Task.WhenAll(
            Scrim.FadeToAsync(0, 180, Easing.CubicIn),
            Surface.TranslateToAsync(0, SurfaceOffset(), 180, Easing.CubicIn));

        IsVisible = false;
        Container.Content = null;
    }

    private double SurfaceOffset() => Surface.Height > 0 ? Surface.Height : 320;
}
