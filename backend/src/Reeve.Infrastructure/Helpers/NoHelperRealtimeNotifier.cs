using Reeve.Application.Helpers;
using Reeve.Contracts;

namespace Reeve.Infrastructure.Helpers;

internal sealed class NoHelperRealtimeNotifier : IHelperRealtimeNotifier
{
    public void ValueChanged(Guid? attachedDeviceId, HelperValueChangedEvent change)
    {
    }
}
