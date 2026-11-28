namespace Reeve.Mobile.Core.Abstractions;

public interface IDeviceNameProvider
{
    string DeviceName { get; }
}

public static class DeviceNameFallback
{
    public const string Value = "This phone";

    public static string Apply(string? platformName) =>
        string.IsNullOrWhiteSpace(platformName) ? Value : platformName.Trim();
}
