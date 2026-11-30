using System.Runtime.CompilerServices;
using System.Net.Sockets;

namespace Reeve.Mobile.UiTests;

internal static class DeviceRequirements
{
    public const string ApkPathVariable = "REEVE_APK_PATH";

    public const string DeviceUdidVariable = "REEVE_DEVICE_UDID";

    public const string AppiumUrlVariable = "REEVE_APPIUM_URL";

    public static string AppiumUrl =>
        Environment.GetEnvironmentVariable(AppiumUrlVariable) is { Length: > 0 } url ? url : "http://127.0.0.1:4723/";

    public static string? ApkPath => Environment.GetEnvironmentVariable(ApkPathVariable);

    public static string? DeviceUdid => Environment.GetEnvironmentVariable(DeviceUdidVariable);

    public static string ServerUrl =>
        Environment.GetEnvironmentVariable("REEVE_MOBILE_SERVER_URL") is { Length: > 0 } url
            ? url
            : "http://127.0.0.1:5000";

    public static int ServerPort => new Uri(ServerUrl).Port;

    public static string PackageName =>
        Environment.GetEnvironmentVariable("REEVE_MOBILE_PACKAGE") is { Length: > 0 } package
            ? package
            : "dev.reeve_iot.mobile";

    public static string? UserName => Environment.GetEnvironmentVariable("REEVE_MOBILE_USERNAME");

    public static string? Password => Environment.GetEnvironmentVariable("REEVE_MOBILE_PASSWORD");

    public static string? UnmetReason()
    {
        var apk = ApkPath;
        if (string.IsNullOrWhiteSpace(apk))
        {
            return $"{ApkPathVariable} is not set. Point it at the CI Release APK "
                 + "(a Debug build does not compile XAML and is not trimmed, so it cannot prove what ships).";
        }

        if (!File.Exists(apk))
        {
            return $"{ApkPathVariable}='{apk}' does not exist.";
        }

        if (!AppiumServerIsListening())
        {
            return $"No Appium server answering at {AppiumUrl}. Start one with `npx appium` "
                 + "(see mobile/Reeve.Mobile.UiTests/README.md).";
        }

        if (string.IsNullOrWhiteSpace(UserName) || string.IsNullOrWhiteSpace(Password))
        {
            return "REEVE_MOBILE_USERNAME / REEVE_MOBILE_PASSWORD are not set. Everything past the sign-in "
                 + "screen needs an account: the tab bar does not exist until the shell is authenticated. Use a "
                 + "PURPOSE-MADE user, not the bootstrap admin — the bootstrap account is forced through a "
                 + "password change on first login, which rotates the credential out from under the next run.";
        }

        return null;
    }

    private static bool AppiumServerIsListening()
    {
        try
        {
            var uri = new Uri(AppiumUrl);
            using var client = new TcpClient();
            return client.ConnectAsync(uri.Host, uri.Port).Wait(TimeSpan.FromSeconds(2)) && client.Connected;
        }
        catch
        {
            return false;
        }
    }
}

public sealed class RequiresDeviceFactAttribute : FactAttribute
{
    public RequiresDeviceFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (DeviceRequirements.UnmetReason() is { } reason)
        {
            Skip = reason;
        }
    }
}
