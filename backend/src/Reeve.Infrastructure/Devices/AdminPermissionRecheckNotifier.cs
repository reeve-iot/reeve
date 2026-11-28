using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Devices;

public sealed class AdminPermissionRecheckNotifier : IAdminPermissionRecheckNotifier
{
    public event Action? Requested;
    public void Request() => Requested?.Invoke();
}
