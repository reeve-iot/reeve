using Reeve.Mobile.Core.Notices;

namespace Reeve.Mobile.Controls;

public partial class LicencesSheet : ContentView
{
    private readonly Action close;

    public LicencesSheet(Action close)
    {
        InitializeComponent();
        this.close = close;
        NoticeList.ItemsSource = OpenSourceNotices.All;
    }

    private void OnCloseTapped(object? sender, TappedEventArgs e) => close();
}
