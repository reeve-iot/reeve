using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class RedisStartupWaitValidator(IOptions<HostingOptions> hosting) : IValidateOptions<RedisOptions>
{
    internal const int OverrunSeconds = 10;

    public ValidateOptionsResult Validate(string? name, RedisOptions options)
    {
        if (!hosting.TryRead(out var hostingOptions))
        {
            return ValidateOptionsResult.Skip;
        }

        var timeout = hostingOptions.StartupTimeoutSeconds;
        return options.StartupWaitSeconds + OverrunSeconds < timeout
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"{RedisOptions.SectionName}:{nameof(RedisOptions.StartupWaitSeconds)} ({options.StartupWaitSeconds}) plus "
                + $"{OverrunSeconds} s must stay below {HostingOptions.SectionName}:{nameof(HostingOptions.StartupTimeoutSeconds)} "
                + $"({timeout}), which bounds the whole start, the Redis wait and the cluster join together. Lower the wait or "
                + "raise the start timeout together with the chart's startupProbe.");
    }
}
