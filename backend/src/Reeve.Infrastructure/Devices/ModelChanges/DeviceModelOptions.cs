using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class DeviceModelOptions
{
    public TimeSpan EventRetention { get; set; } = TimeSpan.FromDays(30);
    public TimeSpan RedescribeCallTimeout { get; set; } = TimeSpan.FromSeconds(120);
}

public sealed class DeviceModelOptionsValidator : IValidateOptions<DeviceModelOptions>
{
    public ValidateOptionsResult Validate(string? name, DeviceModelOptions options)
        => options.EventRetention < TimeSpan.FromDays(1) || options.EventRetention > TimeSpan.FromDays(3650)
            || options.RedescribeCallTimeout <= TimeSpan.Zero
            ? ValidateOptionsResult.Fail("Device model retention must be between 1 and 3650 days, and the call timeout must be positive.")
            : ValidateOptionsResult.Success;
}
