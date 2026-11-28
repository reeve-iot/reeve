namespace Reeve.Application.Abstractions;

public interface IAdminPermissionRecheckNotifier
{
    event Action? Requested;
    void Request();
}
