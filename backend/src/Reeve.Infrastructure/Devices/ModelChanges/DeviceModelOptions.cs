using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class DeviceModelOptions
{
    public TimeSpan EventRetention { get; set; } = TimeSpan.FromDays(30);
    public TimeSpan RedescribeCallTimeout { get; set; } = TimeSpan.FromSeconds(120);
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan LeaseRenewalInterval { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan ErrorBackoff { get; set; } = TimeSpan.FromSeconds(5);
}

public sealed class DeviceModelOptionsValidator : IValidateOptions<DeviceModelOptions>
{
    public ValidateOptionsResult Validate(string? name, DeviceModelOptions options)
        => options.EventRetention < TimeSpan.FromDays(1) || options.EventRetention > TimeSpan.FromDays(3650)
            || options.RedescribeCallTimeout <= TimeSpan.Zero
            || options.LeaseDuration <= TimeSpan.Zero || options.LeaseRenewalInterval <= TimeSpan.Zero
            || options.LeaseRenewalInterval >= options.LeaseDuration
            || options.LeaseDuration < options.RedescribeCallTimeout || options.ErrorBackoff <= TimeSpan.Zero
            ? ValidateOptionsResult.Fail("Device model retention must be between 1 and 3650 days; the call timeout must be positive and no longer than the lease; lease and backoff timings must be positive, with renewal shorter than the lease.")
            : ValidateOptionsResult.Success;
}
