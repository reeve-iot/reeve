namespace Reeve.Mobile.Infrastructure;

public static class PrivacyPolicy
{
    private static readonly Uri Address = new("https://reeve-iot.dev/privacy/");

    public static void Open() => _ = Launcher.Default.TryOpenAsync(Address);
}
