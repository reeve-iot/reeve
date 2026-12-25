namespace Reeve.Mobile.Infrastructure;

public static class PrivacyPolicy
{
    private static readonly Uri Address = new("https://reeve-iot.dev/privacy/");

    public static async void Open()
    {
        try
        {
            await Launcher.Default.OpenAsync(Address);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"The privacy policy could not be opened: {exception.Message}");
        }
    }
}
