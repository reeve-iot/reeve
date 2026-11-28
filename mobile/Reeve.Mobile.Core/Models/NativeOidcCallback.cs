namespace Reeve.Mobile.Core.Models;

public static class NativeOidcCallback
{
    public const string Scheme = "dev.reeve-iot.mobile";

    public const string Host = "auth-callback";

    public const string Url = Scheme + "://" + Host;
}
