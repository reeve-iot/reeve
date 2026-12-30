using Orleans;

namespace Reeve.Infrastructure.Helpers;

[Alias("reeve.helpers.IHelperGrain")]
internal interface IHelperGrain : IGrainWithGuidKey
{
    [Alias("Read"), ResponseTimeout("00:00:02")]
    Task<HelperAnswer> ReadAsync();

    [Alias("Set")]
    Task<HelperAnswer> SetAsync(string valueJson);

    [Alias("Increment")]
    Task<HelperAnswer> IncrementAsync(long delta);

    [Alias("InputsChanged")]
    Task InputsChangedAsync();

    [Alias("SourceSwitched")]
    Task SourceSwitchedAsync(Guid logicalDeviceId);

    [Alias("Reset"), ResponseTimeout("00:00:02")]
    Task ResetAsync();

    [Alias("Refused"), ResponseTimeout("00:00:02")]
    Task RefusedAsync(long version);
}
