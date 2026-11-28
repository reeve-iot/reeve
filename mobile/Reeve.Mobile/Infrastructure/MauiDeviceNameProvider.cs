using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class MauiDeviceNameProvider : IDeviceNameProvider
{
    public string DeviceName => DeviceNameFallback.Apply(DeviceInfo.Current.Name);
}
