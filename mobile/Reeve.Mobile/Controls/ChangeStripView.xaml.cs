using Microsoft.Maui.Controls;

namespace Reeve.Mobile.Controls;

public partial class ChangeStripView : ContentView
{
    public static readonly BindableProperty MessageProperty = BindableProperty.Create(
        nameof(Message),
        typeof(string),
        typeof(ChangeStripView),
        defaultValue: string.Empty);

    public string Message
    {
        get => (string)GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public ChangeStripView() => InitializeComponent();
}
