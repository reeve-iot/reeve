using Reeve.Contracts.Devices;

namespace Reeve.Infrastructure.Automations;

internal static class DevicePortInputs
{
    internal static string Refusal(string portName) => $"Input '{portName}' must be a Device.";

    internal static bool TryReadId(object? value, out Guid id)
    {
        if (value is DeviceRef device)
        {
            id = device.Id;
            return true;
        }

        id = Guid.Empty;
        return false;
    }
}
