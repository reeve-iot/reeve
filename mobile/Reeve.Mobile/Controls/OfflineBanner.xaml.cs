using System.Windows.Input;

namespace Reeve.Mobile.Controls;

public partial class OfflineBanner : ContentView
{
    private const string CopyPrefix = "Can't reach your home server. Showing the house as it was at ";

    public static readonly BindableProperty AsOfTimeProperty = BindableProperty.Create(
        nameof(AsOfTime),
        typeof(string),
        typeof(OfflineBanner),
        defaultValue: string.Empty,
        propertyChanged: OnAsOfTimeChanged);

    public static readonly BindableProperty TryAgainCommandProperty = BindableProperty.Create(
        nameof(TryAgainCommand),
        typeof(ICommand),
        typeof(OfflineBanner),
        defaultValue: null);

    public string? AsOfTime
    {
        get => (string?)GetValue(AsOfTimeProperty);
        set => SetValue(AsOfTimeProperty, value);
    }

    public ICommand? TryAgainCommand
    {
        get => (ICommand?)GetValue(TryAgainCommandProperty);
        set => SetValue(TryAgainCommandProperty, value);
    }

    public OfflineBanner()
    {
        InitializeComponent();
        UpdateCopy(AsOfTime);
    }

    private static void OnAsOfTimeChanged(BindableObject bindable, object oldValue, object newValue)
        => ((OfflineBanner)bindable).UpdateCopy(newValue as string);

    private void UpdateCopy(string? asOf)
    {
        var when = string.IsNullOrWhiteSpace(asOf) ? "—" : asOf;
        Copy.Text = CopyPrefix + when + ".";
    }

    private void OnTryAgainTapped(object? sender, TappedEventArgs e)
    {
        if (TryAgainCommand?.CanExecute(null) == true)
        {
            TryAgainCommand.Execute(null);
        }
    }
}
