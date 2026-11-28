using System.Windows.Input;

namespace Reeve.Mobile.Controls;

public partial class SwitchPill : ContentView
{
    private const double ThumbTravel = 20d;

    private const uint ToggleDurationMs = 120;

    public static readonly BindableProperty IsOnProperty = BindableProperty.Create(
        nameof(IsOn),
        typeof(bool),
        typeof(SwitchPill),
        defaultValue: false,
        defaultBindingMode: BindingMode.TwoWay,
        propertyChanged: OnIsOnChanged);

    public static readonly BindableProperty ToggledCommandProperty = BindableProperty.Create(
        nameof(ToggledCommand),
        typeof(ICommand),
        typeof(SwitchPill),
        defaultValue: null);

    public bool IsOn
    {
        get => (bool)GetValue(IsOnProperty);
        set => SetValue(IsOnProperty, value);
    }

    public ICommand? ToggledCommand
    {
        get => (ICommand?)GetValue(ToggledCommandProperty);
        set => SetValue(ToggledCommandProperty, value);
    }

    public event EventHandler<ToggledEventArgs>? Toggled;

    public SwitchPill()
    {
        InitializeComponent();
        Loaded += (_, _) => Thumb.TranslationX = IsOn ? ThumbTravel : 0d;
    }

    private static void OnIsOnChanged(BindableObject bindable, object oldValue, object newValue)
        => ((SwitchPill)bindable).AnimateThumb((bool)newValue);

    private void AnimateThumb(bool on)
    {
        double target = on ? ThumbTravel : 0d;

        if (Thumb.Handler is null)
        {
            Thumb.TranslationX = target;
            return;
        }

        _ = Thumb.TranslateToAsync(target, 0, ToggleDurationMs);
    }

    private void OnTapped(object? sender, TappedEventArgs e)
    {
        IsOn = !IsOn;

        var args = new ToggledEventArgs(IsOn);
        Toggled?.Invoke(this, args);

        if (ToggledCommand?.CanExecute(IsOn) == true)
        {
            ToggledCommand.Execute(IsOn);
        }
    }
}
