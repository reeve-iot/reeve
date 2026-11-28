namespace Reeve.Application.Devices;

public interface IDeviceAccessChangeSource
{
    IDisposable Subscribe(Action onChanged);
}
