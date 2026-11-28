namespace Reeve.Application.Helpers;

public interface IHelperDeviceRenameHandler
{
    void OnDeviceRenamed(string? oldFriendlyName, string? newFriendlyName);
}
