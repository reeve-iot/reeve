using Reeve.Contracts;

namespace Reeve.Application.Helpers;

public interface IHelperRealtimeNotifier
{
    void ValueChanged(Guid? attachedDeviceId, HelperValueChangedEvent change);
}
