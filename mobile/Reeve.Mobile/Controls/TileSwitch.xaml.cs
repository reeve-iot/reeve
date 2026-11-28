using System.Windows.Input;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Controls;

public partial class TileSwitch : ContentView
{
    public static readonly BindableProperty IsOnProperty = BindableProperty.Create(
        nameof(IsOn),
        typeof(bool),
        typeof(TileSwitch),
        defaultValue: false);

    public static readonly BindableProperty ToneProperty = BindableProperty.Create(
        nameof(Tone),
        typeof(TileTone),
        typeof(TileSwitch),
        defaultValue: TileTone.None);

    public static readonly BindableProperty CommandProperty = BindableProperty.Create(
        nameof(Command),
        typeof(ICommand),
        typeof(TileSwitch),
        defaultValue: null);

    public static readonly BindableProperty CommandParameterProperty = BindableProperty.Create(
        nameof(CommandParameter),
        typeof(object),
        typeof(TileSwitch),
        defaultValue: null);

    public bool IsOn
    {
        get => (bool)GetValue(IsOnProperty);
        set => SetValue(IsOnProperty, value);
    }

    public TileTone Tone
    {
        get => (TileTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    public ICommand? Command
    {
        get => (ICommand?)GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public object? CommandParameter
    {
        get => GetValue(CommandParameterProperty);
        set => SetValue(CommandParameterProperty, value);
    }

    public TileSwitch()
    {
        InitializeComponent();
        DescribeState();
    }

    protected override void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);
        if (propertyName is nameof(IsOn) or nameof(IsEnabled))
        {
            DescribeState();
        }
    }

    private void DescribeState() =>
        SemanticProperties.SetHint(this, !IsEnabled ? "Not available until the device reports"
            : IsOn ? "On. Double tap to turn off." : "Off. Double tap to turn on.");

    private void OnTapped(object? sender, TappedEventArgs e)
    {
        if (IsEnabled && Command?.CanExecute(CommandParameter) == true)
        {
            Command.Execute(CommandParameter);
        }
    }
}
